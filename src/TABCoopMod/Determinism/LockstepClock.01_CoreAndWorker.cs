using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Controls deterministic simulation stepping, GUID bifurcation (Synced Entity IDs vs Local UI IDs),
    /// and deterministic Mersenne Twister (DXRandom) seeding.
    /// </summary>
    public static class LockstepClock
    {
        public const double MsPerLogicTick = 33.333333333333336; // 30 Hz IA Update
        public const double MsPerPhysicsTick = 83.33333333333333; // 12 Hz Physics Update

        /// <summary>
        /// True when a multiplayer or deterministic replay session is active.
        /// </summary>
        public static bool IsDeterministicModeActive { get; private set; }

        /// <summary>
        /// True while the main thread is executing inside a synchronized logic tick or replaying a synced command.
        /// Used by DXGuid.New() patch to separate gameplay entity IDs from local UI object IDs.
        /// </summary>
        [ThreadStatic]
        public static bool InDeterministicContext;

        /// <summary>
        /// Cross-thread flag set while a logic tick is executing. The engine runs entity updates
        /// inside a Task on a worker thread, so [ThreadStatic] InDeterministicContext cannot reach
        /// DXGuid.New()/DXRandom there; this global flag does. Safe because the main thread blocks
        /// in WaitForGameLogic until the tick finishes.
        /// </summary>
        public static volatile bool LogicTickActive;

        /// <summary>
        /// True while a save/level is being loaded. During load, DXRandom.Global draws must use the
        /// seeded shared instance. NOTE: DXGuid is deliberately NOT routed through this flag — doing
        /// so gave load-time temp/UI objects synced low IDs, polluting the entity set with a
        /// process-varying count. Load-time GUIDs stay local (high bit) and excluded from hashing.
        /// </summary>
        public static volatile bool LoadingLevel;

        /// <summary>
        /// Controls whether the fixed-step clock is allowed to advance. Default: always ready
        /// (single-process deterministic replay). Network lockstep swaps in a gated implementation.
        /// </summary>
        public static ITickGate TickGate { get; set; } = new AlwaysReadyTickGate();

        public static int CurrentSimTick => DXGame.Current?.IAIterationInt ?? 0;

        private static long _syncedEntityIdCounter = 100000L;
        private static long _syncedProjectileIdCounter = 100000L;
        private static long _localUiIdCounter = 1L;
        [ThreadStatic] private static int _projectileGuidDepth;
        private static int _syncedRandomSeed = 1337;
        public static int EffectiveLoadSeed => HasPendingPostLoadCalibration ? PendingLoadSeed : _syncedRandomSeed;
        private static DXRandom _syncedGlobalRandom;
        private static DXRandom _auxGlobalRandom;
        private static DXRandom _renderGlobalRandom;

        /// <summary>Managed thread ID executing DXGame._TaskLogic (captured in OnStartUpdate).</summary>
        public static volatile int LogicThreadId;

        internal static void CaptureLogicThread()
        {
            LogicThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        internal static bool IsLogicWorkerActive()
        {
            if (!LogicTickActive) return false;
            int lt = LogicThreadId;
            int cur = Thread.CurrentThread.ManagedThreadId;
            if (lt != 0) return cur == lt;
            int main = MainThreadId;
            return main == 0 || cur != main;
        }

        /// <summary>True while DXGame.UpdatePhysics() is on the stack (physics callbacks run outside LogicTickActive).</summary>
        public static volatile bool InPhysicsContext;

        /// <summary>Managed thread ID executing UpdatePhysics() (used to keep async physics off MainThread render RNG/GUIDs).</summary>
        public static volatile int PhysicsThreadId;

        /// <summary>True when DeterministicTaskPatch replaced Loop 2 + Quantize with the merged Two-Phase pass in the current step.</summary>
        internal static volatile bool MergedPhysicsReadbackHandled;

        /// <summary>Deterministic dynamic body count from the last completed physics step (drives AdaptiveSolverIterations).</summary>
        public static int SyncedDynamicBodyCount;

        /// <summary>Deterministic count of dynamic bodies modified/quantized in the last physics step.</summary>
        public static int SyncedModifiedBodyCount;

        internal static bool IsPhysicsThreadActive()
        {
            if (!InPhysicsContext) return false;
            int pt = PhysicsThreadId;
            int cur = Thread.CurrentThread.ManagedThreadId;
            return pt == 0 || cur == pt || (pt != MainThreadId && cur != MainThreadId);
        }

        /// <summary>
        /// True whenever the calling thread is currently executing deterministic simulation work
        /// (sync/replay MainThread context, async _TaskLogic worker thread, or physics step thread).
        /// Command interceptors and CBehaviour UI isolation use this so worker-thread AI/weapon ticks
        /// are never misidentified as local player UI clicks.
        /// </summary>
        public static bool IsSimulationThreadActive
        {
            get
            {
                if (InDeterministicContext) return true;
                return IsLogicWorkerActive() || IsPhysicsThreadActive();
            }
        }

        /// <summary>
        /// Only true on frames where UpdateGameLogic_Prefix allowed a logic tick to advance.
        /// Prevents UpdatePhysics() from stepping ahead during MainMenu, LoadingLevel, or PausedBySession.
        /// </summary>
        public static bool AllowPhysicsThisFrame { get; set; }

        /// <summary>
        /// Same span as InPhysicsContext, but also gates DeterministicTaskPatch.
        /// </summary>
        public static volatile bool InPhysicsStep;

        /// <summary>
        /// True only after DXPhysicWorld.Step() completes (inside OnFinishPhysics..UpdatePhysics_Exit)
        /// during Loop 2 (OnNewPositionComputed), which mutates shared DXWorldGrid cells and must
        /// run sequentially. Loop 1 (StartUpdatePhysics) only writes per-entity Body forces/fields and
        /// keeps native DXHelper_Task.For multi-threading.
        /// </summary>
        public static volatile bool InPhysicsReadback;

        /// <summary>
        /// True while ZXMapDrawer.#=z0Pkwp_k=(DXLevel) runs terrain/tree/grass generation during
        /// InitLevel. Serializing DXHelper_Task.For inside this window prevents worker threads from
        /// consuming DXRandom streams in nondeterministic order.
        /// </summary>
        public static volatile bool InMapDrawer;

        /// <summary>
        /// True while executing our deterministic end-of-physics CSprite pull-animation pass so
        /// CSprite.#=zykGuoNdyOv10tsMpy8FzNkE=() runs for every pullable entity rather than only
        /// those inside the local camera viewport during render-time UpdateSceneObjectParallel.
        /// </summary>
        public static volatile bool AllowCSpritePullUpdate;

        /// <summary>
        /// Managed thread id of the render/frame thread (captured from DXGame.StartFrame). Used to
        /// tell the level-loading worker thread apart from UI/render threads that also construct
        /// DXRandom while a save is deserializing.
        /// </summary>
        public static int MainThreadId { get; private set; }

        [ThreadStatic]
        private static bool _allowRawGameTimeSet;

        /// <summary>
        /// True only while LockstepClock explicitly updates DXGame.GameTime for a simulation step.
        /// Prevents DXGame._TaskGameTime background thread from mutating GameTime/GameTimeInt
        /// mid-tick or mid-physics.
        /// </summary>
        internal static bool AllowRawGameTimeSet
        {
            get => _allowRawGameTimeSet;
            set => _allowRawGameTimeSet = value;
        }

        internal static void SetDeterministicGameTime(DXGame game, double value)
        {
            if (game == null) return;
            _allowRawGameTimeSet = true;
            try { game.GameTime = value; }
            finally { _allowRawGameTimeSet = false; }
        }

        /// <summary>
        /// Resets DXGame's clock fields to 0.0 without calling WaitForGameLogic() (safe on both
        /// MainThread and the async save-loader thread inside ZXGame.ResetWorldState). Ensures
        /// SharpSerializer property setters (such as CMovable.set_TargetPosition setting private
        /// stuck-check timestamps to DXGame.Current.GameTimeInt) always observe GameTimeInt == 0
        /// during in-level reloads, matching a clean MainMenu load bit-for-bit before RestoreTime runs.
        /// </summary>
        internal static void ZeroGameClockForWorldReset(DXGame game)
        {
            if (game == null) return;
            SetDeterministicGameTime(game, 0.0);
            game.IAIteration = 0L;
            game.IAIterationInt = 0;
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;
        }

        /// <summary>
        /// True while the game is paused by an explicit synchronized pause command. The engine's
        /// save loader sets DXGame.Paused=true for its own bookkeeping and never clears it, so the
        /// fixed-step clock must key off THIS flag rather than DXGame.Paused.
        /// </summary>
        public static bool PausedBySession { get; private set; }

        public static void SetSessionPause(bool paused)
        {
            PausedBySession = paused;
            if (paused) ResetHostTickPacing();
        }

        // Real-time monotonic pacing for live Host co-op play (offline replay remains unthrottled).
        private static double _nextHostRealTickMs;
        private static double _lastHostPaceMultiplier = 1.0;

        public static void ResetHostTickPacing()
        {
            _nextHostRealTickMs = 0.0;
            _lastHostPaceMultiplier = 1.0;
        }

        /// <summary>
        /// Advances the Host monotonic real-time accumulator and returns how many fixed 30Hz ticks
        /// should execute this frame (clamped to [0, maxTicks]). Multi-tick catchup prevents low
        /// render FPS (e.g. dual-window GPU sharing or unfocused background window) from slowing
        /// simulation below 1.0x real time and also supports >1x game speeds cleanly.
        /// </summary>
        internal static int ConsumeHostRealTimeTicks(double gameSpeed, int maxTicks = 3, double paceMultiplier = 1.0)
        {
            if (gameSpeed <= 0.001)
            {
                _nextHostRealTickMs = 0.0;
                return 0;
            }

            double clampedPace = paceMultiplier > 0.1 ? paceMultiplier : 1.0;
            _lastHostPaceMultiplier = clampedPace;
            double stepMs = (MsPerLogicTick * clampedPace) / gameSpeed;
            double nowMs = System.Diagnostics.Stopwatch.GetTimestamp() * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            // Clamp stale backlog to <= 2 ticks so a temporary GC/physics/render spike cannot
            // trap Host in an 8-tick catchup death spiral (4 FPS).
            if (_nextHostRealTickMs <= 0.0 || nowMs - _nextHostRealTickMs > Math.Max(120.0, stepMs * 3.0))
            {
                _nextHostRealTickMs = _nextHostRealTickMs <= 0.0 ? nowMs : nowMs - stepMs * 1.5;
            }

            int count = 0;
            // 1.5ms tolerance prevents ~30-31Hz frame pacing jitter from skipping alternate frames.
            while (count < maxTicks && nowMs + 1.5 >= _nextHostRealTickMs)
            {
                count++;
                _nextHostRealTickMs += stepMs;
            }
            return count;
        }

        internal static void RefundHostRealTimeTicks(double gameSpeed, int unrunTicks)
        {
            if (unrunTicks <= 0 || gameSpeed <= 0.001 || _nextHostRealTickMs <= 0.0)
                return;
            double clampedPace = _lastHostPaceMultiplier > 0.1 ? _lastHostPaceMultiplier : 1.0;
            double stepMs = (MsPerLogicTick * clampedPace) / gameSpeed;
            _nextHostRealTickMs -= stepMs * unrunTicks;
        }

        /// <summary>Executes an action under InDeterministicContext on the calling thread.</summary>
        public static void RunInDeterministicContext(Action action)
        {
            bool prev = InDeterministicContext;
            InDeterministicContext = true;
            try
            {
                EnsureBehaviourRandomOnCurrentThread();
                action?.Invoke();
            }
            finally { InDeterministicContext = prev; }
        }

        [ThreadStatic] private static int _audioRngDepth;
        [ThreadStatic] private static int _visualVfxDepth;

        /// <summary>
        /// True while executing inside ZXSystemAudio synchronous playback/selection on this thread.
        /// Audio depends on local camera frustum and singleton caches, so its PRNG draws must
        /// never consume the shared synced or scene streams.
        /// </summary>
        public static bool InAudioContext => _audioRngDepth > 0;

        /// <summary>
        /// True while executing inside the pure-visual VFX spawner (#=zg10wm6mM9hhx) on this thread.
        /// Several VFX helpers check CheckFastObjectVisibility() / IsPixelAreaVisible / VisibleCells
        /// (which depend on local camera viewport), yet draw DXRandom.Global and allocate bare DXEntities.
        /// </summary>
        public static bool InVisualVfxContext => _visualVfxDepth > 0;

        public static void EnterAudioContext() => _audioRngDepth++;

        public static void ExitAudioContext()
        {
            if (_audioRngDepth > 0) _audioRngDepth--;
        }

        public static void EnterVisualVfxContext() => _visualVfxDepth++;

        public static void ExitVisualVfxContext()
        {
            if (_visualVfxDepth > 0) _visualVfxDepth--;
        }

        public static bool ShouldUseSyncedSceneRandom()
        {
            if (InAudioContext || InVisualVfxContext) return false;
            bool onMain = Thread.CurrentThread.ManagedThreadId == MainThreadId;
            return InDeterministicContext
                || IsPhysicsThreadActive()
                || IsLogicWorkerActive()
                || (LoadingLevel && !onMain);
        }

        /// <summary>
        /// Seed stashed by the session/verifier before LoadSaveFileAndEnter. The counter must not be
        /// calibrated until the async loader finishes (see OnLevelLoadComplete), because at load start
        /// DXGame.Current.Entities still holds the OLD level and the save's GameTime is not restored.
        /// </summary>
        public static int PendingLoadSeed { get; private set; } = 1337;
        public static bool HasPendingPostLoadCalibration { get; private set; }

        /// <summary>Host's synced entity-id counter at snapshot time; applied to the Client after load.</summary>
        public static long PendingSnapshotEntityIdCounter { get; private set; }

        public static long CurrentSyncedEntityIdCounter => _syncedEntityIdCounter;

        /// <summary>
        /// Vanilla DXGuid.New() draws two non-negative 31-bit ints via System.Random.Next(), so Bit 31
        /// (0x80000000) is always 0 and DXEntity.HashCode = (int)ID is never negative. Preserve that
        /// invariant across all deterministic counters so engine modulo sites (e.g. DXComponentRandomImage)
        /// never see a negative Entity.HashCode.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long SkipNegativeLow32Id(long value)
        {
            if (value <= 0L) return 1L;
            if ((value & 0x80000000L) != 0L)
                value = ((value & ~0xFFFFFFFFL) + 0x100000000L) | 1L;
            return value;
        }

        /// <summary>Adopt the Host's entity-id counter captured in the snapshot header.</summary>
        public static void SetSyncedEntityIdCounter(long value)
        {
            if (value > 0) _syncedEntityIdCounter = SkipNegativeLow32Id(value);
        }

        /// <summary>Record the current (render/frame) thread for load-vs-UI thread classification.</summary>
        public static void CaptureMainThread() => MainThreadId = Thread.CurrentThread.ManagedThreadId;

        public static void EnableDeterministicSandbox(int initialSeed, long startingEntityIdCounter = 100000L)
        {
            _syncedRandomSeed = initialSeed;
            _syncedEntityIdCounter = SkipNegativeLow32Id(startingEntityIdCounter);
            _syncedGlobalRandom = new DXRandom(initialSeed);
            _auxGlobalRandom = new DXRandom(unchecked(initialSeed ^ 0x5EEDBEEF));
            _renderGlobalRandom = new DXRandom(unchecked(initialSeed ^ 0x1234ABCD));
            _syncedSceneRandom = new DXRandom(unchecked(initialSeed ^ 0x517CC1B7));
            _lastReanchoredSimTick = -1;

            // The parameterless-ctor seed counter must restart together with the shared RNG, otherwise
            // a run that allocated a different number of DXRandom instances before syncing starts
            // would get a permanently shifted seed sequence.
            DXRandomCtorPatch.ResetCounter();

            // Keep vanilla CMovable on the FindPathConcurrent branch instead of its buggy
            // IsMultiplayer branch (hardcodes cellSize=1 and recurses infinitely on null paths);
            // DeterministicPathfindingPatch executes FindPathConcurrent synchronously and preserves cellSize.
            SetEngineMultiplayerMode(false);

            // Set IsIADeterministic AFTER SetEngineMultiplayerMode(false), because SetPlayerMode
            // overwrites DXGame.IsIADeterministic = (mode == Multiplayer)!
            DXGame.IsIADeterministic = true;
            AllowPhysicsThisFrame = false;
            InvalidateAllStage4Caches();
            IsDeterministicModeActive = true;

            // Unload background async physics/time threads if they were already running
            DXGame.Current?.UnloadPhysics();
            DeterministicSandboxPatches.EnsureDedicatedSimWorkerStarted();

            ModLogger.Info($"[LockstepClock] Deterministic sandbox ENABLED (Seed={initialSeed}, StartEntityId={startingEntityIdCounter}, IsIADeterministic={DXGame.IsIADeterministic}).");
        }

        public static void DisableDeterministicSandbox()
        {
            DeterministicSandboxPatches.StopDedicatedSimWorker();
            IsDeterministicModeActive = false;
            InDeterministicContext = false;
            LogicTickActive = false;
            LogicThreadId = 0;
            InPhysicsContext = false;
            PhysicsThreadId = 0;
            InPhysicsStep = false;
            InPhysicsReadback = false;
            AllowPhysicsThisFrame = false;
            _lastReanchoredSimTick = -1;
            InvalidateAllStage4Caches();
            DeterministicSandboxPatches.ResetAsyncTickState();
            LoadingLevel = false;
            HasPendingPostLoadCalibration = false;
            PendingSnapshotEntityIdCounter = 0;
            PausedBySession = false;
            Testing.CommandCenterInvulnerability.ResetLevelFlag();
            TickGate = new AlwaysReadyTickGate();
            DXGame.IsIADeterministic = false;
            SetEngineMultiplayerMode(false);
            ModLogger.Info("[LockstepClock] Deterministic sandbox DISABLED.");
        }

        internal static void InvalidateAllStage4Caches()
        {
            ZombieWatcherCoarseGrid.Invalidate();
            Physics1uGrid.Invalidate();
            ActiveUpdateEntityManager.Invalidate();
            ZombieSimulationLodManager.Invalidate();
            PrecomputedPerceptionManager.Invalidate();
            DeterministicPathfindingPatch.InvalidateAllCachedData();
            AdaptivePhysicsStepPatch.Reset();
            ZombieMidpointCanceller.Reset();
            SwarmAlgorithmicOptManager.Invalidate();
            SyncedDynamicBodyCount = 0;
        }

        private static MethodInfo _setPlayerModeMethod;
        private static int _lastLoggedPlayerMode = -1;

        /// <summary>
        /// Switches ZXGame's ZXPlayerModeType. Multiplayer makes CMovable compute paths synchronously
        /// on the logic thread (DXWorldGrid.FindPath) instead of the nondeterministic background queue.
        /// </summary>
        public static void SetEngineMultiplayerMode(bool multiplayer)
        {
            try
            {
                if (_setPlayerModeMethod == null)
                {
                    _setPlayerModeMethod = AccessTools.Method(GameBridge.TypeZXGame,
                        ObfuscatedSymbols.Method_ZXGame_SetPlayerMode);
                }
                if (_setPlayerModeMethod == null) return;

                int modeInt = multiplayer ? 1 : 0;
                var paramType = _setPlayerModeMethod.GetParameters()[0].ParameterType;
                object mode = Enum.ToObject(paramType, modeInt);
                _setPlayerModeMethod.Invoke(null, new[] { mode });
                if (_lastLoggedPlayerMode != modeInt || ModLogger.IsVerbose)
                {
                    _lastLoggedPlayerMode = modeInt;
                    ModLogger.Info($"[LockstepClock] ZXPlayerModeType set to {(multiplayer ? "Multiplayer" : "Singleplayer")}.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] SetEngineMultiplayerMode failed: {ex.Message}");
            }
        }

        public static ulong NextSyncedGuid()
        {
            while (true)
            {
                long next = Interlocked.Increment(ref _syncedEntityIdCounter);
                if ((next & 0x80000000L) == 0L)
                    return (ulong)next;
                long jumped = SkipNegativeLow32Id(next);
                if (Interlocked.CompareExchange(ref _syncedEntityIdCounter, jumped, next) == next)
                    return (ulong)jumped;
            }
        }

        public static void EnterProjectileGuidContext() => _projectileGuidDepth++;
        public static void ExitProjectileGuidContext() { if (_projectileGuidDepth > 0) _projectileGuidDepth--; }
        public static bool IsInProjectileGuidContext => _projectileGuidDepth > 0;

        public static ulong NextSyncedProjectileGuid()
        {
            while (true)
            {
                long next = Interlocked.Increment(ref _syncedProjectileIdCounter);
                if ((next & 0x80000000L) == 0L)
                    return 0x4000000000000000UL | ((ulong)next & 0x1FFFFFFFFFFFFFFFUL);
                long jumped = SkipNegativeLow32Id(next);
                if (Interlocked.CompareExchange(ref _syncedProjectileIdCounter, jumped, next) == next)
                    return 0x4000000000000000UL | ((ulong)jumped & 0x1FFFFFFFFFFFFFFFUL);
            }
        }

        // Per-spawner deterministic entity ID sub-space:
        //   Bits 63..61 = 011 (0x6000000000000000UL):
        //     - Bit 63 == 0 => included in StateHasher, PosDriftSync, ControlServer, and save files.
        //     - Bits 63..62 == 01 => excluded from _syncedEntityIdCounter / hostMaxId calibration.
        //     - Bit 61 == 1 => disjoint from NextSyncedProjectileGuid (0x4000..., Bit 61 == 0).
        //   Bits 60..28 = 33-bit SplitMix64 bucket derived from owner spawner Entity.ID (with bucket Bit 3
        //                 cleared so GUID Bit 31 is always 0 and DXEntity.HashCode = (int)ID >= 0).
        //   Bits 27..0  = 28-bit monotonic per-spawner counter (up to 268M GUIDs per spawner).
        // Isolating each CUnitGenerator / CInfectionNest / InfectedHole / DoomBuilding / infected
        // building into its own ID stream ensures a 1-entity spawn difference in one nest can never
        // shift wave zombie IDs or player building IDs across the rest of the map.
        public const ulong SpawnerScopedGuidPrefix = 0x6000000000000000UL;
        public const ulong SpawnerScopedGuidMask   = 0xE000000000000000UL;
        private const int MaxSpawnerGuidScopeDepth = 8;
        private static readonly object _causalBucketSync = new object();
        private static readonly Dictionary<ulong, int> _causalBucketCounters = new Dictionary<ulong, int>(4096);
        private static readonly Dictionary<ulong, int> _entityBirthSimTicks = new Dictionary<ulong, int>(16384);
        [ThreadStatic] private static ulong[] _spawnerGuidScopeStack;
        [ThreadStatic] private static int _spawnerGuidScopeDepth;
        [ThreadStatic] private static int _syncedGuidGrantDepth;
        [ThreadStatic] public static ulong AmbientUpdatingEntityId;
        [ThreadStatic] public static ulong AmbientDamagedEntityId;
        [ThreadStatic] public static int CurrentTickCommandOrdinal;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void EnterSyncedGuidGrant() => _syncedGuidGrantDepth++;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ExitSyncedGuidGrant()
        {
            if (_syncedGuidGrantDepth > 0)
                _syncedGuidGrantDepth--;
        }

        public static bool IsInSyncedGuidGrant => _syncedGuidGrantDepth > 0;

        public static bool IsCausalScopedGuid(ulong id) => (id & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix;

        public static bool TryDecodeCausalGuid(ulong id, out ulong bucket33, out int seq28)
        {
            if ((id & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix)
            {
                bucket33 = ((id >> 28) & 0x1FFFFFFFFUL) & ~0x8UL;
                if (bucket33 == 0UL) bucket33 = 1UL;
                seq28 = (int)(id & 0x0FFFFFFFUL);
                return true;
            }
            bucket33 = 0UL;
            seq28 = 0;
            return false;
        }

        public static int GetCausalBucketWatermark(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            lock (_causalBucketSync)
            {
                return _causalBucketCounters.TryGetValue(clean, out int cur) ? cur : 0;
            }
        }

        public static void AdvanceCausalBucketWatermark(ulong id)
        {
            if (!TryDecodeCausalGuid(id, out ulong bucket33, out int seq28) || seq28 <= 0)
                return;
            lock (_causalBucketSync)
            {
                if (!_causalBucketCounters.TryGetValue(bucket33, out int cur) || seq28 > cur)
                    _causalBucketCounters[bucket33] = seq28;
            }
        }

        public static void RecordEntityBirthTick(ulong id, int simTick)
        {
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL || (id & SpawnerScopedGuidMask) == 0x4000000000000000UL)
                return;
            lock (_causalBucketSync)
            {
                _entityBirthSimTicks[id] = simTick;
            }
        }

        public static void RemoveEntityBirthTick(ulong id)
        {
            if (id == 0UL || (id & 0x8000000000000000UL) != 0UL)
                return;
            lock (_causalBucketSync)
            {
                _entityBirthSimTicks.Remove(id);
            }
        }

        public static bool TryGetEntityBirthTick(ulong id, out int birthTick)
        {
            lock (_causalBucketSync)
            {
                return _entityBirthSimTicks.TryGetValue(id, out birthTick);
            }
        }

        internal static ulong FoldSpawnerBucket33(ulong spawnerEntityId)
        {
            ulong z = spawnerEntityId + 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL; // Keep GUID Bit 31 (bucket Bit 3 << 28) == 0
            return b != 0UL ? b : 1UL;
        }

        internal static ulong FoldLevelEventGuidBucket(int eventId, int simTick)
        {
            ulong z = 0x4C56455654424B54UL ^ ((ulong)(uint)eventId * 0x9E3779B97F4A7C15UL) ^ (uint)simTick;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        internal static ulong FoldSystemTickGuidBucket(int simTick)
        {
            ulong z = 0x5359535449434B31UL ^ ((ulong)(uint)simTick * 0x9E3779B97F4A7C15UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        /// <summary>
        /// Folds a synchronized player/system command's deterministic parameters into a 33-bit
        /// SpawnerScopedGuid bucket (with Bit 3 cleared so GUID Bit 31 == 0). Isolating command
        /// entity allocations (PlaceBuilding, Mayor bonuses, Inn mercenaries, overflow pickables)
        /// into a per-command bucket prevents a rejected command on one peer (e.g. a 1-gold race
        /// or local terrain obstruction) from shifting _syncedEntityIdCounter for all future spawns.
        /// </summary>
        internal static ulong FoldCommandGuidBucket(int targetTick, byte playerId, byte cmdType, int cmdId, System.Drawing.PointF pos, ulong firstExecId, int cmdOrdinalInTick = 0)
        {
            int qx = float.IsNaN(pos.X) || float.IsInfinity(pos.X) ? 0 : (int)Math.Round(pos.X * 16.0f);
            int qy = float.IsNaN(pos.Y) || float.IsInfinity(pos.Y) ? 0 : (int)Math.Round(pos.Y * 16.0f);
            ulong z = 0x434D444755494431UL;
            z ^= (((ulong)(uint)targetTick << 16) | (ushort)cmdOrdinalInTick) * 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z ^= ((ulong)playerId << 40) | ((ulong)cmdType << 32) | (uint)cmdId;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= (((ulong)(uint)qx << 32) | (uint)qy) ^ (firstExecId * 0xD6E8FEB86659FD93UL);
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z ^= z >> 31;
            ulong b = (z & 0x1FFFFFFFFUL) & ~0x8UL;
            return b != 0UL ? b : 1UL;
        }

        internal static ulong CurrentSpawnerGuidBucket
        {
            get
            {
                if (InVisualVfxContext || InAudioContext || LoadingLevel)
                    return 0UL;

                int depth = _spawnerGuidScopeDepth;
                var stack = _spawnerGuidScopeStack;
                if (depth > 0 && stack != null)
                {
                    int idx = depth <= MaxSpawnerGuidScopeDepth ? depth - 1 : MaxSpawnerGuidScopeDepth - 1;
                    if (stack[idx] != 0UL)
                        return stack[idx];
                }

                ulong ambientEnt = AmbientUpdatingEntityId;
                if (ambientEnt != 0UL && (ambientEnt & 0x8000000000000000UL) == 0UL)
                    return FoldSpawnerBucket33(ambientEnt);

                ulong damagedEnt = AmbientDamagedEntityId;
                if (damagedEnt != 0UL && (damagedEnt & 0x8000000000000000UL) == 0UL)
                    return FoldSpawnerBucket33(damagedEnt);

                if (Sync.CoopSessionManager.IsInSyncedLevel || Testing.DeterministicReplayVerifier.IsRunning)
                    return FoldSystemTickGuidBucket(CurrentSimTick);

                return 0UL;
            }
        }

        internal static void PushSpawnerGuidScopeByEntity(ulong spawnerEntityId)
        {
            PushSpawnerGuidBucket(FoldSpawnerBucket33(spawnerEntityId));
        }

        internal static void PushSpawnerGuidBucket(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            var stack = _spawnerGuidScopeStack;
            if (stack == null)
            {
                stack = new ulong[MaxSpawnerGuidScopeDepth];
                _spawnerGuidScopeStack = stack;
            }
            int idx = _spawnerGuidScopeDepth;
            _spawnerGuidScopeDepth = idx + 1;
            if (idx < MaxSpawnerGuidScopeDepth)
                stack[idx] = clean;
        }

        internal static void PopSpawnerGuidScope()
        {
            int depth = _spawnerGuidScopeDepth;
            if (depth <= 0) return;
            depth--;
            _spawnerGuidScopeDepth = depth;
            if (depth < MaxSpawnerGuidScopeDepth && _spawnerGuidScopeStack != null)
                _spawnerGuidScopeStack[depth] = 0UL;
        }

        internal static ulong AllocateCausalGuidInBucket(ulong bucket33)
        {
            ulong clean = (bucket33 & 0x1FFFFFFFFUL) & ~0x8UL;
            if (clean == 0UL) clean = 1UL;
            var game = DXGame.Current;
            lock (_causalBucketSync)
            {
                _causalBucketCounters.TryGetValue(clean, out int cur);
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    cur++;
                    if ((uint)cur > 0x0FFFFFFFu)
                    {
                        _causalBucketCounters[clean] = cur;
                        return NextSyncedGuid();
                    }
                    ulong candidate = SpawnerScopedGuidPrefix | (clean << 28) | (uint)cur;
                    if (game == null || game.GetEntityByID(candidate) == null)
                    {
                        _causalBucketCounters[clean] = cur;
                        return candidate;
                    }
                }
                _causalBucketCounters[clean] = cur;
            }
            return NextSyncedGuid();
        }

        internal static bool TryNextSpawnerScopedGuid(out ulong guid)
        {
            ulong bucket = CurrentSpawnerGuidBucket;
            if (bucket != 0UL)
            {
                guid = AllocateCausalGuidInBucket(bucket);
                return true;
            }
            guid = 0UL;
            return false;
        }

        public static ulong NextLocalUiGuid()
        {
            long next = Interlocked.Increment(ref _localUiIdCounter);
            return 0x8000000000000000UL | ((ulong)next & 0x7FFFFFFFUL);
        }

        public static DXRandom GetSyncedGlobalRandom()
        {
            if (_syncedGlobalRandom == null)
            {
                _syncedGlobalRandom = new DXRandom(_syncedRandomSeed);
            }
            return _syncedGlobalRandom;
        }

        /// <summary>
        /// Fixed-seed RNG for Global draws made OUTSIDE the logic tick (physics callbacks, scene
        /// updates). DXRandom.Global is [ThreadStatic] and seeded from new Random(), so without this
        /// those draws are nondeterministic between processes. Kept separate from the logic stream so
        /// render-frame counts can never shift the simulation's random sequence.
        /// </summary>
        public static DXRandom GetAuxGlobalRandom()
        {
            if (_auxGlobalRandom == null)
            {
                _auxGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x5EEDBEEF));
            }
            return _auxGlobalRandom;
        }

        /// <summary>
        /// Separate fixed-seed stream for pure rendering-phase draws. Keeping it apart from the
        /// physics stream means frame/viewport-dependent visual randomness can never shift the
        /// random sequence consumed by deterministic simulation callbacks.
        /// </summary>
        public static DXRandom GetRenderGlobalRandom()
        {
            if (_renderGlobalRandom == null)
            {
                _renderGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x1234ABCD));
            }
            return _renderGlobalRandom;
        }

        private static DXRandom _syncedSceneRandom = new DXRandom(0x517CC1B7);

        /// <summary>
        /// Dedicated synced RNG backing DXScene.GlobalRandom (and DXLinq.RandomElement / DXHelper_Random)
        /// during deterministic simulation and level loading, keeping it isolated from render-thread draws.
        /// </summary>
        public static DXRandom GetSyncedSceneRandom()
        {
            if (_syncedSceneRandom == null)
            {
                _syncedSceneRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x517CC1B7));
            }
            return _syncedSceneRandom;
        }

        public static int SyncedRandomSeed => _syncedRandomSeed;

        internal enum RngDomainTag : byte
        {
            None               = 0,
            EntityUpdate       = 1,
            BehaviourRun       = 2,
            SystemUpdate       = 3,
            PhysicsCallback    = 4,
            CommandReplay      = 5,
            LevelLoad          = 6,
            PostCallback       = 7,
            CommandDamage      = 8,
            ZombieBehaviourRun = 9
        }

        internal struct RngScopeFrame
        {
            public ulong ScopeId;
            public uint DrawCounter;
            public RngDomainTag Domain;
        }

        private const int MaxRngScopeDepth = 8;
        private static int _behaviourResetGeneration;
        [ThreadStatic] private static int _behaviourResetGenerationOnThread;
        private static readonly Dictionary<Type, DXRandom> _sharedBehaviourRandoms = new Dictionary<Type, DXRandom>();
        private static DXRandom[] _sharedBehaviourRandomArray = Array.Empty<DXRandom>();
        private static readonly object _behaviourSync = new object();
        private static int _lastReanchoredSimTick = -1;
        [ThreadStatic] private static RngScopeFrame[] _rngScopeStack;
        [ThreadStatic] private static int _rngScopeDepth;

        internal static DXRandom RenderGlobalRandomRaw => _renderGlobalRandom;

        internal static bool HasActiveRngScope
        {
            get
            {
                if (InAudioContext || InVisualVfxContext || LoadingLevel) return false;
                int depth = _rngScopeDepth;
                var stack = _rngScopeStack;
                if (depth <= 0 || stack == null) return false;
                int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
                return stack[idx].ScopeId != 0UL;
            }
        }

        internal static void PushRngScope(ulong scopeId, RngDomainTag domain)
        {
            var stack = _rngScopeStack;
            if (stack == null)
            {
                stack = new RngScopeFrame[MaxRngScopeDepth];
                _rngScopeStack = stack;
            }
            int idx = _rngScopeDepth;
            _rngScopeDepth = idx + 1;
            if (idx < MaxRngScopeDepth)
            {
                stack[idx] = new RngScopeFrame
                {
                    ScopeId = scopeId,
                    DrawCounter = 0u,
                    Domain = domain
                };
            }
        }

        internal static void PopRngScope()
        {
            int depth = _rngScopeDepth;
            if (depth <= 0) return;
            depth--;
            _rngScopeDepth = depth;
            if (depth < MaxRngScopeDepth && _rngScopeStack != null)
                _rngScopeStack[depth] = default;
        }

        public static void EnterEntityBehaviourRngScope(ulong entityId)
        {
            PushRngScope(entityId, RngDomainTag.BehaviourRun);
        }

        public static void ExitEntityBehaviourRngScope()
        {
            PopRngScope();
        }

        /// <summary>
        /// Captures the active entity RngScope (salted by the caller's draw counter so multiple
        /// deferred callbacks queued by the same entity in one tick get distinct deterministic streams).
        /// </summary>
        internal static bool TryCaptureCurrentRngScopeForCallback(out ulong callbackScopeId)
        {
            callbackScopeId = 0UL;
            int depth = _rngScopeDepth;
            if (depth <= 0 || InAudioContext || InVisualVfxContext || LoadingLevel)
                return false;
            var stack = _rngScopeStack;
            if (stack == null)
                return false;
            int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
            ulong baseId = stack[idx].ScopeId;
            if (baseId == 0UL)
                return false;
            uint seq = ++stack[idx].DrawCounter;
            callbackScopeId = baseId ^ ((ulong)seq << 40);
            if (callbackScopeId == 0UL)
                callbackScopeId = baseId;
            return true;
        }

        internal static bool TryNextScopedRandomUInt(out uint value)
        {
            int depth = _rngScopeDepth;
            if (depth <= 0 || InAudioContext || InVisualVfxContext || LoadingLevel)
            {
                value = 0u;
                return false;
            }
            var stack = _rngScopeStack;
            if (stack == null)
            {
                value = 0u;
                return false;
            }
            int idx = depth <= MaxRngScopeDepth ? depth - 1 : MaxRngScopeDepth - 1;
            ulong scopeId = stack[idx].ScopeId;
            if (scopeId == 0UL)
            {
                value = 0u;
                return false;
            }

            uint drawIdx = ++stack[idx].DrawCounter;
            RngDomainTag domain = stack[idx].Domain;
            ulong domainTag = (ulong)(domain == RngDomainTag.ZombieBehaviourRun ? RngDomainTag.BehaviourRun : domain) << 56;
            uint tick = (uint)(DXGame.Current?.IAIterationInt ?? 0);
            // Bucket zombie idle/roam behaviour RNG into per-entity phase-staggered 16-tick (~533ms) epochs
            // so a 1..3-tick arrival or AsyncPosAlign transit offset on heterogeneous CPUs still draws the
            // same idle/roam decision and offset instead of amplifying into a permanent map-wide roam epidemic.
            uint effTick = domain == RngDomainTag.ZombieBehaviourRun
                ? ((tick + ((uint)((scopeId * 0x9E3779B97F4A7C15UL) >> 48) & 15u)) >> 4)
                : tick;
            ulong z = (scopeId ^ domainTag)
                + ((ulong)unchecked((uint)_syncedRandomSeed) << 32)
                + (ulong)effTick * 0x9E3779B97F4A7C15UL
                + (ulong)drawIdx * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z = z ^ (z >> 31);
            value = (uint)(z >> 32);
            return true;
        }

        public static bool TryNextEntityBehaviourRandomUInt(out uint value)
        {
            return TryNextScopedRandomUInt(out value);
        }

        private static uint MixTickSeed(int baseSeed, int tick, uint streamSalt)
        {
            uint h = unchecked((uint)baseSeed) ^ unchecked((uint)tick * 0x9E3779B9u) ^ streamSalt;
            h ^= h >> 16;
            h *= 0x85EBCA6Bu;
            h ^= h >> 13;
            h *= 0xC2B2AE35u;
            h ^= h >> 16;
            return h != 0u ? h : 1u;
        }

        /// <summary>
        /// Deterministically re-anchors the shared simulation PRNG instances and construction counter
        /// at the start of each simulation tick in O(1), isolating local 1-tick combat/projectile
        /// variance from propagating into map-wide global RNG draws. Behaviour RNG draws inside
        /// ZXBehaviour.Run() are further isolated per entity ID via ZXBehaviourRunRngScopePatch.
        /// </summary>
        public static void ReanchorSimulationRngForTick(int tick)
        {
            if (!IsDeterministicModeActive || LoadingLevel || tick < 0 || _lastReanchoredSimTick == tick)
                return;
            _lastReanchoredSimTick = tick;

            DXRandomCtorPatch.ResetSimCounterForTick(tick);

            int baseSeed = _syncedRandomSeed;
            DXRandomCtorPatch.ReseedInstance(GetSyncedGlobalRandom(), MixTickSeed(baseSeed, tick, 0x9E3779B9u));
            DXRandomCtorPatch.ReseedInstance(GetAuxGlobalRandom(), MixTickSeed(baseSeed, tick, 0x5EEDBEEFu));
            DXRandomCtorPatch.ReseedInstance(GetSyncedSceneRandom(), MixTickSeed(baseSeed, tick, 0x517CC1B7u));

            var level = DXLevel.Current;
            if (level?.Random != null)
                DXRandomCtorPatch.ReseedInstance(level.Random, MixTickSeed(baseSeed, tick, 0x243F6A88u));
        }

        /// <summary>
        /// Deterministically seeds DXLevel.Current.Random for ZXGame.ShowMayorSelection from
        /// (SyncedRandomSeed, mayorLevel) so every peer rolls identical male/female mayor choices
        /// regardless of wall-clock ExecuteWithDelay(6000) or modal-retry tick skew.
        /// </summary>
        public static void ReseedLevelRandomForMayorSelection(int mayorLevel)
        {
            var level = DXLevel.Current;
            if (!IsDeterministicModeActive || level?.Random == null) return;
            uint seed = MixTickSeed(_syncedRandomSeed, mayorLevel, 0x4D415952u);
            DXRandomCtorPatch.ReseedInstance(level.Random, seed);
            ModLogger.Info($"[MayorSync] Seeded DXLevel.Random deterministically for Mayor level={mayorLevel} (baseSeed={_syncedRandomSeed}, drawSeed=0x{seed:X8}).");
        }

        /// <summary>Re-anchors DXLevel.Current.Random back to the current simulation tick stream.</summary>
        public static void ReanchorLevelRandomToCurrentTick()
        {
            var level = DXLevel.Current;
            if (!IsDeterministicModeActive || level?.Random == null) return;
            int tick = DXGame.Current?.IAIterationInt ?? 0;
            DXRandomCtorPatch.ReseedInstance(level.Random, MixTickSeed(_syncedRandomSeed, tick, 0x243F6A88u));
        }

        /// <summary>
        /// DXBehaviour&lt;TData&gt;._GlobalRandom is [ThreadStatic], and DXGame.UpdateGameLogic runs each
        /// tick's _TaskLogic on an arbitrary ThreadPool worker thread. Giving each worker its own new
        /// DXRandom(seed) would restart or interleave per-thread sequences whenever ThreadPool picks a
        /// different worker across ticks/processes. Bind every worker thread to the SAME per-type shared
        /// DXRandom instance (safe because IsIADeterministic runs _TaskLogic sequentially under WaitForGameLogic).
        /// </summary>
        public static void EnsureBehaviourRandomOnCurrentThread()
        {
            int gen = Volatile.Read(ref _behaviourResetGeneration);
            if (_behaviourResetGenerationOnThread == gen) return;
            _behaviourResetGenerationOnThread = gen;

            try
            {
                lock (_behaviourSync)
                {
                    if (_sharedBehaviourRandoms.Count == 0) return;
                    foreach (var kv in _sharedBehaviourRandoms)
                    {
                        try
                        {
                            AccessTools.Field(kv.Key, "_Seed")?.SetValue(null, _syncedRandomSeed);
                            AccessTools.Field(kv.Key, "_GlobalRandom")?.SetValue(null, kv.Value);
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] EnsureBehaviourRandomOnCurrentThread failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Resets the shared deterministic DXRandom instance for every closed DXBehaviour&lt;TData&gt;
        /// generic type and bumps the generation counter so the active _TaskLogic thread rebinds to it.
        /// </summary>
        public static void ResetBehaviourRandom(int seed)
        {
            try
            {
                var asm = Core.GameBridge.GameAssembly;
                if (asm == null) return;

                Type open = typeof(DXBehaviour<>);
                Type baseData = typeof(DXBehaviourData);
                int resetCount = 0;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }

                lock (_behaviourSync)
                {
                    _sharedBehaviourRandoms.Clear();
                    int idx = 0;
                    foreach (var t in types)
                    {
                        if (t == null || t.IsAbstract || t.IsGenericTypeDefinition || !baseData.IsAssignableFrom(t))
                            continue;
                        try
                        {
                            Type closed = open.MakeGenericType(t);
                            var shared = new DXRandom(unchecked(seed ^ (idx * 0x45D9F3B)));
                            _sharedBehaviourRandoms[closed] = shared;
                            AccessTools.Field(closed, "_Seed")?.SetValue(null, seed);
                            AccessTools.Field(closed, "_GlobalRandom")?.SetValue(null, shared);
                            idx++;
                            resetCount++;
                        }
                        catch { /* closed generic not constructible for this T — skip */ }
                    }
                    var arr = new DXRandom[_sharedBehaviourRandoms.Count];
                    _sharedBehaviourRandoms.Values.CopyTo(arr, 0);
                    Volatile.Write(ref _sharedBehaviourRandomArray, arr);
                }

                ModLogger.Info($"[LockstepClock] Reset DXBehaviour<*>.GlobalRandom (types={resetCount}, seed={seed}).");
                Interlocked.Increment(ref _behaviourResetGeneration);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] ResetBehaviourRandom failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Scans all currently loaded entities in the level and sets _syncedEntityIdCounter
        /// strictly above the maximum existing non-UI entity ID so newly spawned entities never collide.
        /// </summary>
        public static void CalibrateEntityIdCounterFromLoadedLevel(int seed)
        {
            long maxId = 100000L;
            long maxProjId = 100000L;
            int loadedTick = DXGame.Current?.IAIterationInt ?? 0;
            lock (_causalBucketSync)
            {
                _causalBucketCounters.Clear();
                _entityBirthSimTicks.Clear();
                if (DXGame.Current?.Entities != null)
                {
                    foreach (var ent in DXGame.Current.Entities)
                    {
                        if (ent == null) continue;
                        ulong hiBits = ent.ID & 0xC000000000000000UL;
                        if ((ent.ID & 0x8000000000000000UL) == 0UL && (ent.ID & SpawnerScopedGuidMask) != 0x4000000000000000UL)
                            _entityBirthSimTicks[ent.ID] = loadedTick;

                        if (hiBits == 0)
                        {
                            if ((long)ent.ID > maxId)
                                maxId = (long)ent.ID;
                        }
                        else if ((ent.ID & SpawnerScopedGuidMask) == 0x4000000000000000UL)
                        {
                            long rawProj = (long)(ent.ID & 0x1FFFFFFFFFFFFFFFUL);
                            if (rawProj > maxProjId)
                                maxProjId = rawProj;
                        }
                        else if ((ent.ID & SpawnerScopedGuidMask) == SpawnerScopedGuidPrefix)
                        {
                            ulong bucket33 = ((ent.ID >> 28) & 0x1FFFFFFFFUL) & ~0x8UL;
                            if (bucket33 == 0UL) bucket33 = 1UL;
                            int seq28 = (int)(ent.ID & 0x0FFFFFFFUL);
                            if (seq28 < 0x0FFFFFFF - 1024)
                            {
                                int nextStart = seq28 + 64;
                                if (!_causalBucketCounters.TryGetValue(bucket33, out int prev) || nextStart > prev)
                                    _causalBucketCounters[bucket33] = nextStart;
                            }
                        }
                    }
                }
            }
            // Stay clear of long.MaxValue: saved IDs are already close to 2^63-1 on late saves.
            long start = maxId > long.MaxValue - 8192L ? long.MaxValue - 8192L : maxId + 1000L;
            _syncedProjectileIdCounter = SkipNegativeLow32Id(
                maxProjId > (long)(0x1FFFFFFFFFFFFFFFUL - 8192UL)
                    ? (long)(0x1FFFFFFFFFFFFFFFUL - 8192UL)
                    : maxProjId + 1000L);
            EnableDeterministicSandbox(seed, start);
        }

        /// <summary>
        /// Resets shared RNG streams right at the start of ZXSystemGameLevel.InitLevel so
        /// MapDrawer terrain generation always sees the exact same deterministic sequence regardless
        /// of draws made during ReadSaveFile.
        /// </summary>
        public static void ResetSyncedRandomStreamsForInitLevel()
        {
            _syncedGlobalRandom = new DXRandom(_syncedRandomSeed);
            _auxGlobalRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x5EEDBEEF));
            _syncedSceneRandom = new DXRandom(unchecked(_syncedRandomSeed ^ 0x517CC1B7));
            _lastReanchoredSimTick = -1;
            DXRandomCtorPatch.ResetCounter();
            DeterministicPathfindingPatch.InvalidatePathCache();
            CMovableSpriteProgressSyncPatch.ResetCache();
            InvalidateAllStage4Caches();
        }

        /// <summary>
        /// Called before LoadSaveFileAndEnter. The actual calibration is deferred to the level-load
        /// completion postfix, when the async loader has restored every entity and GameTime.
        /// </summary>
        public static void RequestPostLoadCalibration(int seed, long snapshotEntityIdCounter = 0, bool markLoading = true)
        {
            PendingLoadSeed = seed;
            PendingSnapshotEntityIdCounter = snapshotEntityIdCounter;
            HasPendingPostLoadCalibration = true;
            // Always synchronize LoadingLevel with markLoading so an aborted earlier save load cannot
            // leak LoadingLevel=true into a subsequent New Survival MapGenerator run.
            LoadingLevel = markLoading;
            AllowPhysicsThisFrame = false;
            DXGame.LastGameTimeIAUpdate = 0.0;
            DXPhysicWorld.LastGameTimeUpdatePhysics = 0.0;
        }

        internal static void ClearLoadingFlag()
        {
            LoadingLevel = false;
        }

        /// <summary>
        /// Applies the full deterministic baseline to a loaded level (synced entity ID counter,
        /// sorted entity/physics lists, seeded RNGs, cleared path cache, aligned logic/physics
        /// clocks, normalized CMovable speeds & body velocity/force, and frozen camera intro).
        /// Called symmetrically on both Host and Client.
        /// </summary>
        public static void ApplyDeterministicLevelBaseline(int seed, long snapshotCounter = 0)
        {
            CalibrateEntityIdCounterFromLoadedLevel(seed);

            // A Client adopts the Host's snapshot-time counter so entities spawned on either side
            // after the snapshot share one ID space. Only move forward, never rewind below loaded IDs.
            if (snapshotCounter > _syncedEntityIdCounter)
                _syncedEntityIdCounter = SkipNegativeLow32Id(snapshotCounter);
            RenderVisualInterpolationPatch.Reset();
            InvalidateAllStage4Caches();
            LoadingLevel = false;

            NormalizeGarrisonedUnits();
            GameBridge.NormalizeAllStructuresRepairState(DXGame.Current);
            GameBridge.SortEntitiesById(rebuildDynamicBodies: true);
            ResetColonistSystem();
            NormalizeMovablesAndPhysicsState();
            GameBridge.SeedLevelRandom(seed);
            ResetBehaviourRandom(seed);
            _lastReanchoredSimTick = -1;
            DXWorldGrid.ResetPathsCached();
            GameBridge.AlignSimulationClocks();
            // The 6s opening camera pan is wall-clock driven; on two processes it lands on
            // different frames, changing which cells are "watched" (and thus visibility-driven
            // RNG/sprite work). Freeze it to the save's camera for a reproducible world.
            GameBridge.DisableCameraIntroAnimation();
        }

        /// <summary>
        /// Resets SysColonists' round-robin building cursor and rebuilds its building list in sorted
        /// entity order so wandering colonists pick identical destinations across Host and Client.
        /// </summary>
        private static void ResetColonistSystem()
        {
            try
            {
                var tSys = Core.GameBridge.GameAssembly?.GetType(Core.ObfuscatedSymbols.Type_SysColonists);
                if (tSys == null) return;
                object inst = AccessTools.Method(tSys, Core.ObfuscatedSymbols.Method_SysColonists_GetCurrent)?.Invoke(null, null);
                if (inst == null) return;

                var fCursor = AccessTools.Field(tSys, Core.ObfuscatedSymbols.Field_SysColonists_Cursor);
                int prevCursor = fCursor != null ? (int)fCursor.GetValue(inst) : -1;
                fCursor?.SetValue(inst, 0);
                AccessTools.Method(tSys, Core.ObfuscatedSymbols.Method_SysColonists_RebuildList)?.Invoke(inst, null);

                int count = 0;
                var list = AccessTools.Field(tSys, Core.ObfuscatedSymbols.Field_SysColonists_List)?.GetValue(inst) as System.Collections.IList;
                if (list != null) count = list.Count;
                ModLogger.Info($"[LockstepClock] Reset SysColonists (prevCursor={prevCursor}, buildings={count}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] ResetColonistSystem failed: {ex.Message}");
            }
        }

        private static bool _movableMetaInit;
        private static Type _typeCMovable;
        private static FieldInfo _fMovableCachedSpeed;
        private static MethodInfo _mMovableComputeSpeed;

        /// <summary>
        /// Repairs garrisoned units inside CUnitsHolder towers/buildings after level load or mid-game
        /// snapshot reload. During async InitLevel, CUnitsHolder.OnSceneAdded() queues an InvokeOnStartFrame
        /// callback that MainThread can drain before all garrisoned units have been added to DXGame._Entities,
        /// leaving some garrisoned Snipers/Rangers with live Chipmunk bodies (ejected on physics step) or
        /// misaligned 1..4-slot offsets (exact 0.3536 cell shift). Running this once after all entities are
        /// present guarantees identical positions and disabled physics without touching loading-frame queues.
        /// </summary>
        private static void NormalizeGarrisonedUnits()
        {
            try
            {
                var game = DXGame.Current;
                var asm = GameBridge.GameAssembly;
                if (game == null || asm == null) return;

                Type tHolder = asm.GetType(ObfuscatedSymbols.Type_CUnitsHolder);
                if (tHolder == null) return;

                PropertyInfo pUnitsInside = tHolder.GetProperty("UnitsInside", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mLayoutUnits = AccessTools.Method(tHolder, ObfuscatedSymbols.Method_CUnitsHolder_LayoutUnits, Type.EmptyTypes);
                MethodInfo mGetSel = GameBridge.TypeZXEntity != null
                    ? AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_GetSelectable, Type.EmptyTypes)
                    : null;
                MethodInfo mUnselect = GameBridge.TypeZXEntity != null
                    ? AccessTools.Method(GameBridge.TypeZXEntity, ObfuscatedSymbols.Method_ZXEntity_Unselect, Type.EmptyTypes)
                    : null;
                PropertyInfo pSelEnabled = mGetSel?.ReturnType?.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
                if (pUnitsInside == null || mLayoutUnits == null) return;

                var holders = new List<DXComponent>(16);
                foreach (var comp in game.ComponentsOfType(tHolder))
                {
                    if (comp == null || comp.Entity == null || comp.Entity.Disposed) continue;
                    holders.Add(comp);
                }
                if (holders.Count == 0) return;

                holders.Sort((a, b) => a.Entity.ID.CompareTo(b.Entity.ID));
                int normalizedUnits = 0;
                int bodiesRemoved = 0;
                for (int i = 0; i < holders.Count; i++)
                {
                    var holder = holders[i];
                    var units = pUnitsInside.GetValue(holder) as List<DXEntity>;
                    if (units == null || units.Count == 0) continue;

                    for (int u = 0; u < units.Count; u++)
                    {
                        var unit = units[u];
                        if (unit == null || unit.Disposed) continue;
                        bool hadBody = unit.Body != null && unit.Body.Handle != IntPtr.Zero;
                        unit.PhysicsDisabled = true;
                        unit.DeleteBodySafe();
                        if (hadBody) bodiesRemoved++;
                        if (mGetSel != null && pSelEnabled != null && GameBridge.TypeZXEntity.IsInstanceOfType(unit))
                        {
                            object sel = mGetSel.Invoke(unit, null);
                            if (sel != null) pSelEnabled.SetValue(sel, false);
                        }
                        if (mUnselect != null && GameBridge.TypeZXEntity.IsInstanceOfType(unit))
                            mUnselect.Invoke(unit, null);
                        normalizedUnits++;
                    }

                    mLayoutUnits.Invoke(holder, null);
                    for (int u = 0; u < units.Count; u++)
                    {
                        var unit = units[u];
                        if (unit != null && !unit.Disposed)
                            unit.LastPosition = unit.Position;
                    }
                }

                if (normalizedUnits > 0)
                    ModLogger.Info($"[LockstepClock] Normalized {normalizedUnits} garrisoned unit(s) across {holders.Count} CUnitsHolder(s) (bodiesRemoved={bodiesRemoved}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] NormalizeGarrisonedUnits failed: {ex.Message}");
            }
        }

        private static FieldInfo _fMovableMass;
        private static FieldInfo _fMovableStopMassA;
        private static FieldInfo _fMovableStopMassB;
        private static FieldInfo _fMovableAppliedMass;
        private static FieldInfo _fMovableFastRunStep;
        private static PropertyInfo _pMovableParams;
        private static PropertyInfo _pParamsMass;
        private static PropertyInfo _pParamsRunSpeed;

        internal static void NormalizeMovablesAndPhysicsState()
        {
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;

                if (!_movableMetaInit)
                {
                    _movableMetaInit = true;
                    _typeCMovable = GameBridge.GameAssembly?.GetType("ZX.Components.CMovable");
                    if (_typeCMovable != null)
                    {
                        _fMovableCachedSpeed = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_CurrentSpeed,
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _mMovableComputeSpeed = AccessTools.Method(_typeCMovable, ObfuscatedSymbols.Method_CMovable_ComputeSpeed, Type.EmptyTypes);
                        _fMovableMass = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_BaseMass, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _fMovableStopMassA = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StopMassA, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _fMovableStopMassB = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_StopMassB, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _fMovableAppliedMass = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_AppliedMass, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _fMovableFastRunStep = _typeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_FastCornerGuard, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        _pMovableParams = AccessTools.Property(_typeCMovable, "Params");
                        if (_pMovableParams != null)
                        {
                            _pParamsMass = AccessTools.Property(_pMovableParams.PropertyType, "Mass");
                            _pParamsRunSpeed = AccessTools.Property(_pMovableParams.PropertyType, "RunSpeed");
                        }
                    }
                }

                bool multiFactionCtx = Sync.CoopSessionManager.IsMultiFactionActive && Sync.FactionContextManager.IsInitialized;

                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed) continue;

                    if (_typeCMovable != null && _fMovableCachedSpeed != null && _mMovableComputeSpeed != null && e.HasComponents)
                    {
                        var comps = e.Components;
                        if (comps != null)
                        {
                            for (int c = 0; c < comps.Count; c++)
                            {
                                var comp = comps[c];
                                if (comp != null && _typeCMovable.IsInstanceOfType(comp))
                                {
                                    bool pushed = false;
                                    if (multiFactionCtx)
                                    {
                                        byte owner = Sync.FactionOwnershipTracker.GetOwner(e);
                                        if (owner < 1 || owner > 3) owner = 1;
                                        Sync.FactionContextManager.PushContext(owner);
                                        pushed = true;
                                    }
                                    try
                                    {
                                        float spd = (float)_mMovableComputeSpeed.Invoke(comp, null);
                                        _fMovableCachedSpeed.SetValue(comp, spd);
                                        if (multiFactionCtx && _pMovableParams != null)
                                        {
                                            object prms = _pMovableParams.GetValue(comp, null);
                                            if (prms != null)
                                            {
                                                if (_pParamsMass != null && _fMovableMass != null)
                                                {
                                                    float mass = (float)_pParamsMass.GetValue(prms, null);
                                                    _fMovableMass.SetValue(comp, mass);
                                                    _fMovableStopMassA?.SetValue(comp, mass * 500f);
                                                    _fMovableStopMassB?.SetValue(comp, mass * 500f);
                                                    _fMovableAppliedMass?.SetValue(comp, mass);
                                                }
                                                if (_pParamsRunSpeed != null && _fMovableFastRunStep != null)
                                                {
                                                    float runSpd = (float)_pParamsRunSpeed.GetValue(prms, null);
                                                    _fMovableFastRunStep.SetValue(comp, (double)runSpd / 12.0 > 0.30000001192092896);
                                                }
                                            }
                                        }
                                    }
                                    finally
                                    {
                                        if (pushed) Sync.FactionContextManager.PopContext();
                                    }
                                    break;
                                }
                            }
                        }
                    }

                    PointF normPos = e.Position;
                    int baseScaleInt = EffectivePhysicsPosQuantScale;
                    if (baseScaleInt <= 0)
                        baseScaleInt = Testing.TestHarnessConfig.PhysicsQuantScale;
                    if (baseScaleInt > 0 && e.PhysicalType == DXBodyType.Dynamic && (e.ID & 0x8000000000000000UL) == 0UL
                        && IsFinite(normPos.X) && IsFinite(normPos.Y))
                    {
                        double sc = baseScaleInt;
                        double invSc = 1.0 / sc;
                        int nCells = DXWorldGrid.NCells;
                        float maxC = nCells > 1 ? nCells - (float)invSc : float.MaxValue;
                        float qx = QuantizeScalar(normPos.X, sc, invSc);
                        float qy = QuantizeScalar(normPos.Y, sc, invSc);
                        if (nCells > 1)
                        {
                            if (normPos.X >= 0f && qx < 0f) qx = 0f;
                            else if (normPos.X < nCells && qx >= nCells) qx = maxC;
                            if (normPos.Y >= 0f && qy < 0f) qy = 0f;
                            else if (normPos.Y < nCells && qy >= nCells) qy = maxC;
                        }
                        normPos = new PointF(qx, qy);
                        if (e.Position != normPos)
                            e.Position = normPos;
                    }

                    e.LastPosition = normPos;

                    var body = e.Body;
                    if (body != null && body.Handle != IntPtr.Zero && e.PhysicalType != DXBodyType.Static)
                    {
                        body.PhysicVelocity = PointF.Empty;
                        body.PhysicForce = PointF.Empty;
                        body.Velocity = PointF.Empty;
                        body.PhysicPosition = normPos;
                        body.PositionComputed = normPos;
                        body.LastPositionComputed = normPos;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] NormalizeMovablesAndPhysicsState failed: {ex.Message}");
            }
        }

        internal static void QuantizeAllDynamicBodiesBaseline(int scaleInt)
        {
            if (scaleInt <= 0) return;
            try
            {
                var game = DXGame.Current;
                if (game?.Entities == null) return;
                double sc = scaleInt;
                double invSc = 1.0 / sc;
                int nCells = DXWorldGrid.NCells;
                float maxC = nCells > 1 ? nCells - (float)invSc : float.MaxValue;
                foreach (var e in game.Entities)
                {
                    if (e == null || e.Disposed || e.PhysicalType != DXBodyType.Dynamic || (e.ID & 0x8000000000000000UL) != 0UL)
                        continue;
                    PointF p = e.Position;
                    if (!IsFinite(p.X) || !IsFinite(p.Y)) continue;
                    float qx = QuantizeScalar(p.X, sc, invSc);
                    float qy = QuantizeScalar(p.Y, sc, invSc);
                    if (nCells > 1)
                    {
                        if (p.X >= 0f && qx < 0f) qx = 0f;
                        else if (p.X < nCells && qx >= nCells) qx = maxC;
                        if (p.Y >= 0f && qy < 0f) qy = 0f;
                        else if (p.Y < nCells && qy >= nCells) qy = maxC;
                    }
                    var qp = new PointF(qx, qy);
                    if (e.Position != qp) e.Position = qp;
                    e.LastPosition = qp;
                    var body = e.Body;
                    if (body != null && body.Handle != IntPtr.Zero)
                    {
                        body.PhysicPosition = qp;
                        body.PositionComputed = qp;
                        body.LastPositionComputed = qp;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[LockstepClock] QuantizeAllDynamicBodiesBaseline failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Runs on the main thread from ZXSystemGameLevel.#=zwK_pUIeRBpbp Postfix — the first moment
        /// the loaded level is fully restored. Calibrates synced entity IDs, sorts update order,
        /// seeds level RNG and zero-phases the logic/physics clocks.
        /// </summary>
        public static void OnLevelLoadComplete()
        {
            if (!IsDeterministicModeActive)
            {
                LoadingLevel = false;
                return;
            }

            try
            {
                int seed = HasPendingPostLoadCalibration ? PendingLoadSeed : _syncedRandomSeed;
                long snapshotCounter = PendingSnapshotEntityIdCounter;
                HasPendingPostLoadCalibration = false;
                PendingSnapshotEntityIdCounter = 0;

                if (Sync.CoopSessionManager.IsSessionActive)
                {
                    bool isHost = Sync.CoopSessionManager.Transport != null && Sync.CoopSessionManager.Transport.IsHost;
                    if (isHost)
                    {
                        if (!Sync.CoopSessionManager.IsHostSnapshotReloadPending)
                        {
                            // Initial Host load before exporting coop_host_snapshot.zxsav: calibrate ID counter
                            // and suppress the 6s intro zoom/blur/HUD slide so the exported snapshot retains
                            // the normal starting camera and never leaks intro state into the snapshot reload.
                            CalibrateEntityIdCounterFromLoadedLevel(seed);
                            GameBridge.DisableCameraIntroAnimation();
                            LoadingLevel = false;
                            PausedBySession = true;
                            var initHostGame = DXGame.Current;
                            if (initHostGame != null)
                            {
                                if (initHostGame.Paused) initHostGame.Paused = false;
                                bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                                if (keepLocked)
                                {
                                    initHostGame.InputEnabled = false;
                                }
                                else if (!initHostGame.InputEnabled)
                                {
                                    initHostGame.InputEnabled = true;
                                    ModLogger.Info("[LockstepClock] Restored InputEnabled=true after initial Host level load.");
                                }
                            }
                            GameBridge.ClearWaitCursor();
                            GameBridge.ClearLoadingFadeOverlay();
                            ModLogger.Info($"[LockstepClock] Host initial level load complete: counter={_syncedEntityIdCounter}, holding paused for snapshot export. | {GameBridge.GetHudDiagSummary()}");
                            return;
                        }

                        ApplyDeterministicLevelBaseline(seed, snapshotCounter);
                        PausedBySession = true;
                        var hostGame = DXGame.Current;
                        if (hostGame != null)
                        {
                            if (hostGame.Paused) hostGame.Paused = false;
                            bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                            if (keepLocked)
                            {
                                hostGame.InputEnabled = false;
                            }
                            else if (!hostGame.InputEnabled)
                            {
                                hostGame.InputEnabled = true;
                                ModLogger.Info("[LockstepClock] Restored InputEnabled=true after Host snapshot reload (intro-zoom bypass).");
                            }
                        }
                        GameBridge.ClearWaitCursor();
                        GameBridge.ClearLoadingFadeOverlay();
                        ModLogger.Info($"[LockstepClock] Host snapshot reload complete: baseline applied (seed={seed}, counter={_syncedEntityIdCounter}). | {GameBridge.GetHudDiagSummary()}");
                        return;
                    }

                    // Client: apply baseline and keep paused until Host sends SessionStart.
                    ApplyDeterministicLevelBaseline(seed, snapshotCounter);
                    PausedBySession = true;
                    var clientGame = DXGame.Current;
                    if (clientGame != null)
                    {
                        if (clientGame.Paused)
                        {
                            clientGame.Paused = false;
                            ModLogger.Info("[LockstepClock] Cleared load-time pause on Client (session remains paused until SessionStart).");
                        }
                        bool keepLocked = Sync.CoopSessionManager.IsSessionActive;
                        if (keepLocked)
                        {
                            clientGame.InputEnabled = false;
                        }
                        else if (!clientGame.InputEnabled)
                        {
                            clientGame.InputEnabled = true;
                            ModLogger.Info("[LockstepClock] Restored InputEnabled=true on Client after snapshot load.");
                        }
                    }
                    GameBridge.ClearWaitCursor();
                    GameBridge.ClearLoadingFadeOverlay();
                    ModLogger.Info($"[LockstepClock] Client level load complete: ID counter -> {_syncedEntityIdCounter}, seed={seed}, waiting for SessionStart.");
                    return;
                }

                ApplyDeterministicLevelBaseline(seed, snapshotCounter);

                // The engine's save loader leaves DXGame.Paused = true (only the "Continue" button
                // clears it). Our fixed-step clock honors Paused by freezing, so a programmatic load
                // would never tick. Restore the running state here.
                PausedBySession = false;
                var game = DXGame.Current;
                if (game != null)
                {
                    if (game.Paused)
                    {
                        game.Paused = false;
                        ModLogger.Info("[LockstepClock] Cleared load-time pause at level completion.");
                    }
                    if (!game.InputEnabled) game.InputEnabled = true;
                }
                GameBridge.ClearWaitCursor();
                GameBridge.ClearLoadingFadeOverlay();

                ModLogger.Info($"[LockstepClock] Level load complete: ID counter -> {_syncedEntityIdCounter}, seed={seed}, clocks aligned.");
            }
            catch (Exception ex)
            {
                LoadingLevel = false;
                ModLogger.Error("[LockstepClock] OnLevelLoadComplete failed", ex);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float QuantizeScalar(float value, double scale, double invScale)
        {
            double rounded = Math.Round((double)value * scale, MidpointRounding.ToEven) * invScale;
            float q = (float)rounded;
            return q == 0f ? 0f : q;
        }

        private static readonly bool _disableVelMantissaMask =
            string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_VEL_MANTISSA_MASK"), "1", StringComparison.Ordinal);

        /// <summary>
        /// Rounds IEEE-754 float velocity to nearest-even clearing the bottom 7 mantissa bits (~16-bit
        /// mantissa precision) and flushing sub-micro noise (&lt; 2^-14 cells/s) to +0.0f. Eliminates multi-step
        /// Intel/AMD native Chipmunk velocity ULP drift without triggering m == 6 mod 12 grid resonance.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe float MaskVelocityMantissa(float val)
        {
            if (_disableVelMantissaMask) return val;
            uint bits = *(uint*)&val;
            uint exp = (bits >> 23) & 0xFFu;
            if (exp == 0u || exp == 0xFFu) return val == 0f ? 0f : val;
            if (exp < 113u) return 0f;
            uint lsb7 = (bits >> 7) & 1u;
            uint rounded = bits + 0x3Fu + lsb7;
            if (((rounded ^ bits) & 0x80000000u) != 0u || ((rounded >> 23) & 0xFFu) == 0xFFu)
                return val;
            rounded &= ~0x7Fu;
            return *(float*)&rounded;
        }

        internal static int EffectivePhysicsPosQuantScale =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedPhysicsPosQuantScale
                : Testing.TestHarnessConfig.PhysicsQuantScale;

        internal static int EffectivePhysicsVelQuantScale =>
            Sync.CoopSessionManager.IsInSyncedLevel
                ? Sync.CoopSessionManager.SyncedPhysicsVelQuantScale
                : Testing.TestHarnessConfig.PhysicsVelQuantScale;

        internal static float QuantizeCoord(float value)
        {
            int scaleInt = EffectivePhysicsPosQuantScale;
            if (scaleInt <= 0 || !IsFinite(value)) return value;
            double scale = scaleInt;
            return QuantizeScalar(value, scale, 1.0 / scale);
        }

        internal static float QuantizeVelocityScalar(float value)
        {
            int scaleInt = EffectivePhysicsVelQuantScale;
            if (scaleInt <= 0 || !IsFinite(value)) return value;
            double scale = scaleInt;
            return QuantizeScalar(value, scale, 1.0 / scale);
        }

        [System.Runtime.InteropServices.DllImport("msvcrt.dll", CallingConvention = System.Runtime.InteropServices.CallingConvention.Cdecl)]
        private static extern int _controlfp_s(out uint currentState, uint newState, uint mask);

        [ThreadStatic]
        private static bool _heteroMxcsrAppliedOnThread;

        internal static void EnsureHeteroMxcsrOnCurrentThread()
        {
            if (!Testing.TestHarnessConfig.HeteroMxcsrFtz || _heteroMxcsrAppliedOnThread)
                return;
            _heteroMxcsrAppliedOnThread = true;
            try
            {
                // _DN_FLUSH = 0x01000000u, _MCW_DN = 0x03000000u -> enables SSE FTZ + DAZ on x64
                int rc = _controlfp_s(out uint curCw, 0x01000000u, 0x03000000u);
                Core.ModLogger.Info($"[TestHarness] Applied MXCSR FTZ/DAZ (_controlfp_s rc={rc}, cw=0x{curCw:X8}) on thread {Thread.CurrentThread.ManagedThreadId} ({Thread.CurrentThread.Name ?? "unnamed"}).");
            }
            catch (Exception ex)
            {
                Core.ModLogger.Warn($"[TestHarness] Failed to apply MXCSR FTZ/DAZ: {ex.Message}");
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static unsafe float PerturbFloatUlpDeterministic(float val, ulong entityId, int simTick, uint axisSalt, int maxUlp)
        {
            if (maxUlp <= 0 || val == 0f || float.IsNaN(val) || float.IsInfinity(val))
                return val;
            ulong h = entityId ^ ((ulong)(uint)simTick * 0x9E3779B97F4A7C15UL) ^ ((ulong)axisSalt * 0xBF58476D1CE4E5B9UL);
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
            int mag = 1 + (int)((uint)h % (uint)maxUlp);
            int delta = ((h & 0x100000000UL) != 0UL) ? mag : -mag;
            int bits = *(int*)&val;
            int exp = (bits >> 23) & 0xFF;
            if (exp == 0 || exp == 0xFF) return val;
            int newBits = bits + delta;
            int newExp = (newBits >> 23) & 0xFF;
            if (newExp == 0 || newExp == 0xFF || ((newBits ^ bits) < 0)) return val;
            return *(float*)&newBits;
        }

        /// <summary>
        /// Quantizes active dynamic bodies' positions (default 1/1024 cell) and optionally velocities
        /// (default disabled to avoid m == 6 mod 12 midpoint resonance and low-speed angle distortion)
        /// at the end of each physics step so Chipmunk floating-point mantissa tail differences cannot
        /// accumulate across steps or trigger cpBBTree / broadphase boundary splits between peers.
        /// </summary>
        internal static void QuantizePhysicsBodiesPostStep()
        {
            int posScaleInt = EffectivePhysicsPosQuantScale;
            int velScaleInt = EffectivePhysicsVelQuantScale;
            if (posScaleInt <= 0 && velScaleInt <= 0) return;

            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || bodies.Count == 0) return;

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long t0 = samplePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            double posScale = posScaleInt > 0 ? posScaleInt : 0.0;
            double invPosScale = posScaleInt > 0 ? (1.0 / posScale) : 0.0;
            double velScale = velScaleInt > 0 ? velScaleInt : 0.0;
            double invVelScale = velScaleInt > 0 ? (1.0 / velScale) : 0.0;
            int nCells = DXWorldGrid.NCells;
            float maxCoord = (nCells > 1 && posScaleInt > 0) ? nCells - (float)invPosScale : float.MaxValue;
            int modified = 0;

            int dynTotal = 0;
            int heteroUlp = Testing.TestHarnessConfig.HeteroPhysUlp;
            int heteroTick = DXGame.Current?.IAIterationInt ?? 0;
            int midpointMode = ZombieMidpointCanceller.BeginPhysicsStep(posScaleInt, velScaleInt, 1);

            lock (DXGame.SyncLogic)
            {
                int count = bodies.Count;
                for (int i = 0; i < count; i++)
                {
                    DXPhysicBody body = bodies[i];
                    if (body == null || body.Handle == IntPtr.Zero) continue;

                    DXEntity ent = body.GameEntity;
                    if (ent == null || ent.Disposed) continue;
                    if (ent.PhysicalType != DXBodyType.Dynamic) continue;
                    if ((ent.ID & 0x8000000000000000UL) != 0UL) continue;
                    dynTotal++;

                    // Fast path: after DXPhysicBody.OnNewPositionComputed(), any stationary body whose
                    // managed Velocity is zero and PositionComputed == LastPositionComputed == ent.Position
                    // and already lies on the quantization grid needs zero native P/Invoke calls.
                    PointF managedVel = body.Velocity;
                    if (managedVel.X == 0f && managedVel.Y == 0f)
                    {
                        PointF managedPos = body.PositionComputed;
                        if (managedPos == body.LastPositionComputed && managedPos == ent.Position && managedPos == ent.LastPosition
                            && IsFinite(managedPos.X) && IsFinite(managedPos.Y)
                            && (posScaleInt <= 0
                                || (QuantizeScalar(managedPos.X, posScale, invPosScale) == managedPos.X
                                    && QuantizeScalar(managedPos.Y, posScale, invPosScale) == managedPos.Y)))
                        {
                            continue;
                        }
                    }

                    PointF rawPhysPos = body.PhysicPosition;
                    bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
                    PointF rawPhysVel = body.PhysicVelocity;
                    bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
                    PointF origPhysVel = rawPhysVel;
                    if (heteroUlp > 0)
                    {
                        if (posValid)
                        {
                            rawPhysPos = new PointF(
                                PerturbFloatUlpDeterministic(rawPhysPos.X, ent.ID, heteroTick, 0x11u, heteroUlp),
                                PerturbFloatUlpDeterministic(rawPhysPos.Y, ent.ID, heteroTick, 0x22u, heteroUlp));
                        }
                        if (velValid)
                        {
                            rawPhysVel = new PointF(
                                PerturbFloatUlpDeterministic(rawPhysVel.X, ent.ID, heteroTick, 0x33u, heteroUlp),
                                PerturbFloatUlpDeterministic(rawPhysVel.Y, ent.ID, heteroTick, 0x44u, heteroUlp));
                        }
                    }

                    PointF preSnapPos = rawPhysPos;
                    if (posScaleInt > 0 && posValid)
                    {
                        float pqx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                        float pqy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                        if (nCells > 1)
                        {
                            if (rawPhysPos.X >= 0f && pqx < 0f) pqx = 0f;
                            else if (rawPhysPos.X < nCells && pqx >= nCells) pqx = maxCoord;
                            if (rawPhysPos.Y >= 0f && pqy < 0f) pqy = 0f;
                            else if (rawPhysPos.Y < nCells && pqy >= nCells) pqy = maxCoord;
                        }
                        preSnapPos = new PointF(pqx, pqy);
                    }

                    if (midpointMode != ZombieMidpointCanceller.ModeOff)
                    {
                        bool hasArb = NativePhysicsDirectAccessor.IsEnabled && NativePhysicsDirectAccessor.HasActiveArbiter(body.Handle);
                        ZombieMidpointCanceller.ObserveBody(0, midpointMode, ent, rawPhysPos, rawPhysVel, preSnapPos, hasArb, posValid, velValid, posScale, velScale);
                    }

                    bool anyChanged = false;

                    if (posScaleInt > 0 && posValid)
                    {
                        float qx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                        float qy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                        if (nCells > 1)
                        {
                            if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                            else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                            if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                            else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                        }
                        var qPos = new PointF(qx, qy);

                        if (rawPhysPos.X != qx || rawPhysPos.Y != qy)
                        {
                            body.PhysicPosition = qPos;
                            anyChanged = true;
                        }

                        // Keep LastPositionComputed / ent.LastPosition untouched when the body moved this step
                        // so RenderVisualInterpolationPatch continues interpolating cleanly; only sync Last*
                        // when snapping an already-stationary body onto the grid.
                        bool wasStationary = body.LastPositionComputed == body.PositionComputed && body.PositionComputed == rawPhysPos;
                        if (body.PositionComputed.X != qx || body.PositionComputed.Y != qy)
                        {
                            body.PositionComputed = qPos;
                            anyChanged = true;
                        }
                        if (wasStationary && (body.LastPositionComputed.X != qx || body.LastPositionComputed.Y != qy))
                        {
                            body.LastPositionComputed = qPos;
                        }

                        PointF entPos = ent.Position;
                        if (entPos.X != qx || entPos.Y != qy)
                        {
                            ent.Position = qPos;
                            anyChanged = true;
                        }
                        if (wasStationary && (ent.LastPosition.X != qx || ent.LastPosition.Y != qy))
                        {
                            ent.LastPosition = qPos;
                        }
                    }

                    if (velScaleInt > 0 && velValid)
                    {
                        float qvx = QuantizeScalar(rawPhysVel.X, velScale, invVelScale);
                        float qvy = QuantizeScalar(rawPhysVel.Y, velScale, invVelScale);
                        var qVel = new PointF(qvx, qvy);

                        if (rawPhysVel.X != qvx || rawPhysVel.Y != qvy || origPhysVel.X != qvx || origPhysVel.Y != qvy)
                        {
                            body.PhysicVelocity = qVel;
                            anyChanged = true;
                        }
                        if (body.Velocity.X != qvx || body.Velocity.Y != qvy)
                        {
                            body.Velocity = qVel;
                            anyChanged = true;
                        }
                    }
                    else if (velValid)
                    {
                        float mvx = MaskVelocityMantissa(rawPhysVel.X);
                        float mvy = MaskVelocityMantissa(rawPhysVel.Y);
                        var mVel = new PointF(mvx, mvy);
                        if (mvx != origPhysVel.X || mvy != origPhysVel.Y)
                        {
                            body.PhysicVelocity = mVel;
                            anyChanged = true;
                        }
                        if (body.Velocity.X != mvx || body.Velocity.Y != mvy)
                        {
                            body.Velocity = mVel;
                            anyChanged = true;
                        }
                    }

                    if (anyChanged) modified++;
                }
            }

            if (midpointMode != ZombieMidpointCanceller.ModeOff)
            {
                int simTick = DXGame.Current?.IAIterationInt ?? 0;
                if (midpointMode == ZombieMidpointCanceller.ModeHostCollect)
                    ZombieMidpointCanceller.FinishHostPhysicsStep(simTick, posScaleInt, 1);
                else if (midpointMode == ZombieMidpointCanceller.ModeClientCapture)
                    ZombieMidpointCanceller.FinishClientPhysicsStepAndApply(simTick, posScaleInt, 1, nCells);
            }

            LockstepClock.SyncedDynamicBodyCount = dynTotal;
            if (samplePerf)
            {
                DeterministicSandboxPatches.DiagPhysQuantTicks += System.Diagnostics.Stopwatch.GetTimestamp() - t0;
                DeterministicSandboxPatches.DiagPhysQuantModified += modified;
                DeterministicSandboxPatches.DiagPhysQuantDynTotal += dynTotal;
            }
        }

        private struct NativePhysWrite
        {
            public DXPhysicBody Body;
            public bool WritePos;
            public PointF Pos;
            public bool WriteVel;
            public PointF Vel;
            public bool PreserveIdleTime;
        }

        private struct CrossedBodyWrite
        {
            public DXPhysicBody Body;
            public DXEntity Ent;
            public bool HighBitVfx;
            public bool DidMoveStep;
            public bool WriteNativePos;
            public bool WriteNativeVel;
            public bool PreserveIdleTime;
            public bool WritePosComp;
            public bool WriteLastComp;
            public bool WriteEntLastPos;
            public bool WriteManagedVel;
            public PointF TargetPos;
            public PointF TargetVel;
            public PointF EntPos;
            public PointF NewLastComp;
            public PointF NewEntLastPos;
            public bool AnyChanged;
        }

        internal struct PullCandidate
        {
            public DXEntity Ent;
            public object CSprite;
        }

        private const int MaxPhysicsWorkers = 8;
        private static bool _mergedPhysAccessorsTried;
        private static bool _mergedPhysAccessorsReady;
        private static Func<DXEntity, PointF> _physGetRawPos;
        private static Action<DXEntity, PointF> _physSetRawPos;
        private static Func<DXEntity, PointF> _physGetRawLastPos;
        private static Action<DXEntity, PointF> _physSetRawLastPos;
        private static Func<DXEntity, Point> _physGetRawCell;
        private static Func<DXEntity, int> _physGetRawIndex;
        private static List<NativePhysWrite>[] _physNativeQueues;
        private static List<CrossedBodyWrite>[] _physCrossedQueues;
        private static List<PullCandidate>[] _physPullCandidateQueues;
        internal static int _physPullWorkerCount;
        internal static DXLevel _physPullLevel;
        private static int[] _physModCounts;
        private static int[] _physDynCounts;

        internal static unsafe class NativePhysicsDirectAccessor
        {
            private const string NativeDll = "DXPhysicsNative.dll";

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr Space_Create(float gravityX, float gravityY, int iterations);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Space_Dispose(IntPtr space);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Space_Step(IntPtr space, float timeStep);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr Body_CreateCircle(IntPtr space, float mass, float x, float y, float radius);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_Dispose(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern float Body_GetMass(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetPosition(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetPosition(IntPtr body, float x, float y);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetVelocity(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetVelocity(IntPtr body, float x, float y);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern PointF Body_GetForce(IntPtr body);

            [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
            private static extern void Body_SetForce(IntPtr body, float x, float y);

            // Verified x64 Chipmunk offsets in DXPhysicsNative.dll (0xB8-byte cpBody, 0x1B8-byte cpSpace)
            private const int SpaceIterationsOffset = 0x00;
            private const int BodyStructSize = 0xB8;
            private const int BodyMassOffset = 0x10;
            private const int BodyCogOffset = 0x20;
            private const int BodyPosOffset = 0x28;
            private const int BodyVelOffset = 0x30;
            private const int BodyForceOffset = 0x38;
            private const int BodyAngleOffset = 0x40;
            private const int BodyRotOffset = 0x4C;      // 4 floats: a, b, c, d (identity = 1, 0, 0, 1)
            private const int BodyTxOffset = 0x5C;       // 2 floats: tx, ty (== p when cog == (0,0))
            private const int BodyArbiterListOffset = 0x90;
            private const int BodyConstraintListOffset = 0x98;
            private const int BodySleepingRootOffset = 0xA0;
            private const int BodyIdleTimeOffset = 0xB0;
            private const int ArbiterBodyAOffset = 0x28;
            private const int ArbiterBodyBOffset = 0x30;
            private const int ArbiterNextAOffset = 0x38;
            private const int ArbiterNextBOffset = 0x48;

            private static readonly bool _disabledByEnv =
                string.Equals(Environment.GetEnvironmentVariable("TABCOOP_DISABLE_DIRECT_PHYS"), "1", StringComparison.Ordinal);

            private static readonly object _verifyLock = new object();
            private static volatile bool _verifiedAttempted;
            private static volatile bool _enabled;

            internal static bool IsEnabled => _enabled;

            internal static bool TryVerifyAndEnable()
            {
                if (_enabled) return true;
                if (_verifiedAttempted || _disabledByEnv) return false;
                lock (_verifyLock)
                {
                    if (_verifiedAttempted) return _enabled;
                    _verifiedAttempted = true;
                    _enabled = RunSandboxVerification();
                    return _enabled;
                }
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadPos(IntPtr handle) => *(PointF*)((byte*)handle + BodyPosOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadVel(IntPtr handle) => *(PointF*)((byte*)handle + BodyVelOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static float ReadMass(IntPtr handle) => *(float*)((byte*)handle + BodyMassOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static PointF ReadForce(IntPtr handle) => *(PointF*)((byte*)handle + BodyForceOffset);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool HasActiveArbiter(IntPtr handle) =>
                handle != IntPtr.Zero && *(IntPtr*)((byte*)handle + BodyArbiterListOffset) != IntPtr.Zero;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool CanDirectWriteAwakeForce(IntPtr handle)
            {
                if (!_enabled || handle == IntPtr.Zero) return false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;

                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                int hops = 0;
                while (arb != IntPtr.Zero)
                {
                    if (++hops > 1024) return false;
                    byte* aPtr = (byte*)arb;
                    IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                    IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                    if (other == IntPtr.Zero) return false;
                    if (*(IntPtr*)((byte*)other + BodySleepingRootOffset) != IntPtr.Zero) return false;
                    arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                }
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static void WriteAwakeForceDirect(IntPtr handle, PointF newForce)
            {
                byte* b = (byte*)handle;
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                while (arb != IntPtr.Zero)
                {
                    byte* aPtr = (byte*)arb;
                    IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                    IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                    byte* oPtr = (byte*)other;
                    if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                        *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                    arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                }
                *(PointF*)(b + BodyForceOffset) = newForce;
                *(float*)(b + BodyIdleTimeOffset) = 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool IsBodyAtRestZeroVelAndForce(IntPtr handle)
            {
                if (!_enabled || handle == IntPtr.Zero) return false;
                byte* b = (byte*)handle;
                float vx = *(float*)(b + BodyVelOffset);
                float vy = *(float*)(b + BodyVelOffset + 4);
                if (vx * vx + vy * vy >= 0.0001f) return false;
                float fx = *(float*)(b + BodyForceOffset);
                float fy = *(float*)(b + BodyForceOffset + 4);
                return fx == 0f && fy == 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryDirectWritePhase1LockFree(
                IntPtr handle,
                bool writePos,
                PointF pos,
                bool writeVel,
                PointF vel,
                bool preserveIdleTime,
                bool allowAwakeArbiters,
                out bool usedArbiterWalk)
            {
                usedArbiterWalk = false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                if (arb != IntPtr.Zero && !allowAwakeArbiters) return false;
                if (*(IntPtr*)(b + BodyConstraintListOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;
                if (writePos)
                {
                    if (*(long*)(b + BodyCogOffset) != 0L) return false;
                    if (*(float*)(b + BodyAngleOffset) != 0f) return false;
                    if (*(float*)(b + BodyRotOffset) != 1f
                        || *(float*)(b + BodyRotOffset + 4) != 0f
                        || *(float*)(b + BodyRotOffset + 8) != 0f
                        || *(float*)(b + BodyRotOffset + 12) != 1f)
                        return false;
                }
                if (arb != IntPtr.Zero)
                {
                    int hops = 0;
                    IntPtr cur = arb;
                    while (cur != IntPtr.Zero)
                    {
                        if (++hops > 1024) return false;
                        byte* aPtr = (byte*)cur;
                        IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                        IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                        if (other == IntPtr.Zero) return false;
                        if (*(IntPtr*)((byte*)other + BodySleepingRootOffset) != IntPtr.Zero) return false;
                        cur = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                    }
                    if (!preserveIdleTime)
                    {
                        cur = arb;
                        while (cur != IntPtr.Zero)
                        {
                            byte* aPtr = (byte*)cur;
                            IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                            IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                            byte* oPtr = (byte*)other;
                            if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                                *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                            cur = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                        }
                    }
                    usedArbiterWalk = true;
                }
                if (writePos)
                {
                    *(PointF*)(b + BodyPosOffset) = pos;
                    *(PointF*)(b + BodyTxOffset) = pos;
                }
                if (writeVel)
                {
                    *(PointF*)(b + BodyVelOffset) = vel;
                }
                if (!preserveIdleTime)
                    *(float*)(b + BodyIdleTimeOffset) = 0f;
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal static bool TryDirectWriteSequential(
                IntPtr handle,
                bool writePos,
                PointF pos,
                bool writeVel,
                PointF vel,
                bool preserveIdleTime = false)
            {
                if (handle == IntPtr.Zero) return false;
                byte* b = (byte*)handle;
                if (*(IntPtr*)(b + BodySleepingRootOffset) != IntPtr.Zero) return false;
                if (*(IntPtr*)(b + BodyConstraintListOffset) != IntPtr.Zero) return false;
                if (*(float*)(b + BodyMassOffset) >= float.PositiveInfinity) return false;
                if (*(float*)(b + BodyIdleTimeOffset) >= float.PositiveInfinity) return false;
                if (writePos)
                {
                    if (*(long*)(b + BodyCogOffset) != 0L) return false;
                    if (*(float*)(b + BodyAngleOffset) != 0f) return false;
                    if (*(float*)(b + BodyRotOffset) != 1f
                        || *(float*)(b + BodyRotOffset + 4) != 0f
                        || *(float*)(b + BodyRotOffset + 8) != 0f
                        || *(float*)(b + BodyRotOffset + 12) != 1f)
                        return false;
                }

                // Walk arbiterList only to verify all dynamic neighbors are awake; if any neighbor
                // were sleeping we fall back cleanly to native Body_SetPosition / Body_SetVelocity.
                IntPtr arb = *(IntPtr*)(b + BodyArbiterListOffset);
                if (arb != IntPtr.Zero)
                {
                    int hops = 0;
                    while (arb != IntPtr.Zero)
                    {
                        if (++hops > 1024) return false;
                        byte* aPtr = (byte*)arb;
                        IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                        IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                        if (other == IntPtr.Zero) return false;
                        byte* oPtr = (byte*)other;
                        if (*(IntPtr*)(oPtr + BodySleepingRootOffset) != IntPtr.Zero) return false;
                        arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                    }
                    if (!preserveIdleTime)
                    {
                        // Second pass: clear dynamic neighbor idleTime (exact match to cpBodyActivate).
                        arb = *(IntPtr*)(b + BodyArbiterListOffset);
                        while (arb != IntPtr.Zero)
                        {
                            byte* aPtr = (byte*)arb;
                            IntPtr bodyA = *(IntPtr*)(aPtr + ArbiterBodyAOffset);
                            IntPtr other = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterBodyBOffset) : bodyA;
                            byte* oPtr = (byte*)other;
                            if (*(float*)(oPtr + BodyIdleTimeOffset) < float.PositiveInfinity)
                                *(float*)(oPtr + BodyIdleTimeOffset) = 0f;
                            arb = (bodyA == handle) ? *(IntPtr*)(aPtr + ArbiterNextAOffset) : *(IntPtr*)(aPtr + ArbiterNextBOffset);
                        }
                    }
                }

                if (writePos)
                {
                    *(PointF*)(b + BodyPosOffset) = pos;
                    *(PointF*)(b + BodyTxOffset) = pos;
                }
                if (writeVel)
                {
                    *(PointF*)(b + BodyVelOffset) = vel;
                }
                if (!preserveIdleTime)
                    *(float*)(b + BodyIdleTimeOffset) = 0f;
                return true;
            }

            internal static bool TrySetSpaceIterations(IntPtr spaceHandle, int iterations)
            {
                if (!_enabled || spaceHandle == IntPtr.Zero || iterations <= 0) return false;
                *(int*)((byte*)spaceHandle + SpaceIterationsOffset) = iterations;
                return true;
            }

            private static bool RunSandboxVerification()
            {
                IntPtr sp = IntPtr.Zero;
                IntPtr b1 = IntPtr.Zero;
                IntPtr b2 = IntPtr.Zero;
                try
                {
                    sp = Space_Create(1.25f, -2.5f, 10);
                    if (sp == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: Space_Create returned null.");
                        return false;
                    }
                    byte* spPtr = (byte*)sp;
                    if (*(int*)(spPtr + SpaceIterationsOffset) != 10
                        || *(float*)(spPtr + 4) != 1.25f
                        || *(float*)(spPtr + 8) != -2.5f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: cpSpace layout mismatch.");
                        return false;
                    }

                    b1 = Body_CreateCircle(sp, 2.5f, 12.25f, 34.75f, 0.5f);
                    b2 = Body_CreateCircle(sp, 2.5f, 12.75f, 34.75f, 0.5f);
                    if (b1 == IntPtr.Zero || b2 == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: Body_CreateCircle returned null.");
                        return false;
                    }

                    Body_SetVelocity(b1, -1.5f, 2.25f);
                    Body_SetForce(b1, 7.0f, -8.5f);
                    byte* p1 = (byte*)b1;

                    PointF gp = Body_GetPosition(b1);
                    PointF gv = Body_GetVelocity(b1);
                    PointF gf = Body_GetForce(b1);
                    float gm = Body_GetMass(b1);
                    if (gm != 2.5f || *(float*)(p1 + BodyMassOffset) != gm
                        || *(long*)(p1 + BodyCogOffset) != 0L
                        || gp.X != 12.25f || gp.Y != 34.75f
                        || *(float*)(p1 + BodyPosOffset) != gp.X || *(float*)(p1 + BodyPosOffset + 4) != gp.Y
                        || gv.X != -1.5f || gv.Y != 2.25f
                        || *(float*)(p1 + BodyVelOffset) != gv.X || *(float*)(p1 + BodyVelOffset + 4) != gv.Y
                        || gf.X != 7.0f || gf.Y != -8.5f
                        || *(float*)(p1 + BodyForceOffset) != gf.X || *(float*)(p1 + BodyForceOffset + 4) != gf.Y
                        || *(float*)(p1 + BodyAngleOffset) != 0f
                        || *(IntPtr*)(p1 + BodyArbiterListOffset) != IntPtr.Zero
                        || *(IntPtr*)(p1 + BodyConstraintListOffset) != IntPtr.Zero
                        || *(IntPtr*)(p1 + BodySleepingRootOffset) != IntPtr.Zero
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: cpBody field offset verification failed.");
                        return false;
                    }

                    // 1. Snapshot diff of Body_SetVelocity across all 0xB8 cpBody bytes
                    *(float*)(p1 + BodyIdleTimeOffset) = 1.25f;
                    byte[] before = new byte[BodyStructSize];
                    byte[] after = new byte[BodyStructSize];
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetVelocity(b1, 4.75f, -3.125f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyVelOffset && i < BodyVelOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetVelocity write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    if (*(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: SetVelocity did not clear idleTime.");
                        return false;
                    }

                    // 2. Snapshot diff of Body_SetPosition across all 0xB8 cpBody bytes
                    *(float*)(p1 + BodyIdleTimeOffset) = 2.5f;
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetPosition(b1, 99.5f, 123.75f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyPosOffset && i < BodyPosOffset + 8)
                            || (i >= BodyTxOffset && i < BodyTxOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetPosition write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    if (*(float*)(p1 + BodyPosOffset) != 99.5f || *(float*)(p1 + BodyPosOffset + 4) != 123.75f
                        || *(float*)(p1 + BodyTxOffset) != 99.5f || *(float*)(p1 + BodyTxOffset + 4) != 123.75f
                        || *(float*)(p1 + BodyRotOffset) != 1f || *(float*)(p1 + BodyRotOffset + 4) != 0f
                        || *(float*)(p1 + BodyRotOffset + 8) != 0f || *(float*)(p1 + BodyRotOffset + 12) != 1f
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: SetPosition transform check failed.");
                        return false;
                    }

                    // Verify direct write produces bit-identical memory vs Body_SetPosition & Body_SetForce
                    if (!TryDirectWritePhase1LockFree(b1, true, new PointF(-45.25f, 77.125f), true, new PointF(-0.5f, 1.25f), false, false, out _))
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: TryDirectWritePhase1LockFree rejected test body.");
                        return false;
                    }
                    *(float*)(p1 + BodyIdleTimeOffset) = 1.75f;
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetForce(b1, 13.5f, -21.25f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] == after[i]) continue;
                        bool allowed = (i >= BodyForceOffset && i < BodyForceOffset + 8)
                            || (i >= BodyIdleTimeOffset && i < BodyIdleTimeOffset + 4);
                        if (!allowed)
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: unexpected SetForce write at +0x{i:X2}.");
                            return false;
                        }
                    }
                    Body_SetForce(b1, 7.0f, -8.5f);
                    Marshal.Copy(b1, before, 0, BodyStructSize);
                    Body_SetPosition(b1, -45.25f, 77.125f);
                    Body_SetVelocity(b1, -0.5f, 1.25f);
                    Marshal.Copy(b1, after, 0, BodyStructSize);
                    for (int i = 0; i < BodyStructSize; i++)
                    {
                        if (before[i] != after[i])
                        {
                            ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor disabled: direct vs P/Invoke mismatch at +0x{i:X2}.");
                            return false;
                        }
                    }

                    // 3. Verify arbiterList neighbor activation loop after Space_Step collision
                    Body_SetPosition(b1, 12.25f, 34.75f);
                    Space_Step(sp, 1f / 12f);
                    if (*(IntPtr*)(p1 + BodyArbiterListOffset) == IntPtr.Zero)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: overlapping Space_Step produced no arbiter.");
                        return false;
                    }
                    byte* p2 = (byte*)b2;
                    *(float*)(p1 + BodyIdleTimeOffset) = 2.0f;
                    *(float*)(p2 + BodyIdleTimeOffset) = 3.5f;
                    if (!TryDirectWriteSequential(b1, true, new PointF(12.375f, 34.875f), true, new PointF(0.25f, -0.25f))
                        || *(float*)(p1 + BodyIdleTimeOffset) != 0f
                        || *(float*)(p2 + BodyIdleTimeOffset) != 0f)
                    {
                        ModLogger.Warn("[Perf] NativePhysicsDirectAccessor disabled: sequential arbiter neighbor activation verification failed.");
                        return false;
                    }

                    ModLogger.Info("[Perf] NativePhysicsDirectAccessor self-check VERIFIED (0xB8 cpBody + 0x1B8 cpSpace bit-exact).");
                    return true;
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[Perf] NativePhysicsDirectAccessor verification exception (falling back to P/Invoke): {ex.Message}");
                    return false;
                }
                finally
                {
                    if (b1 != IntPtr.Zero) try { Body_Dispose(b1); } catch { }
                    if (b2 != IntPtr.Zero) try { Body_Dispose(b2); } catch { }
                    if (sp != IntPtr.Zero) try { Space_Dispose(sp); } catch { }
                }
            }
        }

        private static bool EnsureMergedPhysicsAccessors()
        {
            if (_mergedPhysAccessorsTried) return _mergedPhysAccessorsReady;
            _mergedPhysAccessorsTried = true;
            try
            {
                NativePhysicsDirectAccessor.TryVerifyAndEnable();
                var fPos = typeof(DXEntity).GetField("_Position", BindingFlags.NonPublic | BindingFlags.Instance);
                var fLastPos = typeof(DXEntity).GetField("_LastPosition", BindingFlags.NonPublic | BindingFlags.Instance);
                var fCell = typeof(DXEntity).GetField("_Cell", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fPos == null || fPos.FieldType != typeof(PointF)
                    || fLastPos == null || fLastPos.FieldType != typeof(PointF)
                    || fCell == null || fCell.FieldType != typeof(Point))
                {
                    ModLogger.Warn("[Perf] Merged physics accessors missing DXEntity private fields; using sequential fallback.");
                    return false;
                }

                var mod = typeof(LockstepClock).Module;

                var dmGp = new DynamicMethod("TABCoop_PhysGetRawPos", typeof(PointF), new[] { typeof(DXEntity) }, mod, true);
                var ilGp = dmGp.GetILGenerator();
                ilGp.Emit(OpCodes.Ldarg_0); ilGp.Emit(OpCodes.Ldfld, fPos); ilGp.Emit(OpCodes.Ret);
                _physGetRawPos = (Func<DXEntity, PointF>)dmGp.CreateDelegate(typeof(Func<DXEntity, PointF>));

                var dmSp = new DynamicMethod("TABCoop_PhysSetRawPos", typeof(void), new[] { typeof(DXEntity), typeof(PointF) }, mod, true);
                var ilSp = dmSp.GetILGenerator();
                ilSp.Emit(OpCodes.Ldarg_0); ilSp.Emit(OpCodes.Ldarg_1); ilSp.Emit(OpCodes.Stfld, fPos); ilSp.Emit(OpCodes.Ret);
                _physSetRawPos = (Action<DXEntity, PointF>)dmSp.CreateDelegate(typeof(Action<DXEntity, PointF>));

                var dmGlp = new DynamicMethod("TABCoop_PhysGetRawLastPos", typeof(PointF), new[] { typeof(DXEntity) }, mod, true);
                var ilGlp = dmGlp.GetILGenerator();
                ilGlp.Emit(OpCodes.Ldarg_0); ilGlp.Emit(OpCodes.Ldfld, fLastPos); ilGlp.Emit(OpCodes.Ret);
                _physGetRawLastPos = (Func<DXEntity, PointF>)dmGlp.CreateDelegate(typeof(Func<DXEntity, PointF>));

                var dmSlp = new DynamicMethod("TABCoop_PhysSetRawLastPos", typeof(void), new[] { typeof(DXEntity), typeof(PointF) }, mod, true);
                var ilSlp = dmSlp.GetILGenerator();
                ilSlp.Emit(OpCodes.Ldarg_0); ilSlp.Emit(OpCodes.Ldarg_1); ilSlp.Emit(OpCodes.Stfld, fLastPos); ilSlp.Emit(OpCodes.Ret);
                _physSetRawLastPos = (Action<DXEntity, PointF>)dmSlp.CreateDelegate(typeof(Action<DXEntity, PointF>));

                var dmGc = new DynamicMethod("TABCoop_PhysGetRawCell", typeof(Point), new[] { typeof(DXEntity) }, mod, true);
                var ilGc = dmGc.GetILGenerator();
                ilGc.Emit(OpCodes.Ldarg_0); ilGc.Emit(OpCodes.Ldfld, fCell); ilGc.Emit(OpCodes.Ret);
                _physGetRawCell = (Func<DXEntity, Point>)dmGc.CreateDelegate(typeof(Func<DXEntity, Point>));

                var fIdx = typeof(DXEntity).GetField("_Index", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fIdx != null && fIdx.FieldType == typeof(int))
                {
                    var dmGi = new DynamicMethod("TABCoop_PhysGetRawIdx", typeof(int), new[] { typeof(DXEntity) }, mod, true);
                    var ilGi = dmGi.GetILGenerator();
                    ilGi.Emit(OpCodes.Ldarg_0); ilGi.Emit(OpCodes.Ldfld, fIdx); ilGi.Emit(OpCodes.Ret);
                    _physGetRawIndex = (Func<DXEntity, int>)dmGi.CreateDelegate(typeof(Func<DXEntity, int>));
                }

                _physNativeQueues = new List<NativePhysWrite>[MaxPhysicsWorkers];
                _physCrossedQueues = new List<CrossedBodyWrite>[MaxPhysicsWorkers];
                _physPullCandidateQueues = new List<PullCandidate>[MaxPhysicsWorkers];
                for (int w = 0; w < MaxPhysicsWorkers; w++)
                {
                    _physNativeQueues[w] = new List<NativePhysWrite>(256);
                    _physCrossedQueues[w] = new List<CrossedBodyWrite>(64);
                    _physPullCandidateQueues[w] = new List<PullCandidate>(64);
                }
                _physModCounts = new int[MaxPhysicsWorkers];
                _physDynCounts = new int[MaxPhysicsWorkers];

                _mergedPhysAccessorsReady = true;
                ModLogger.Info("[Perf] Compiled DynamicMethods for Two-Phase Merged Physics Readback+Quantize.");
            }
            catch (Exception ex)
            {
                _mergedPhysAccessorsReady = false;
                ModLogger.Warn($"[Perf] EnsureMergedPhysicsAccessors failed (using sequential fallback): {ex.Message}");
            }
            return _mergedPhysAccessorsReady;
        }

        private static bool ApplyQuantizeSingleBody(DXPhysicBody body, int scaleInt, double scale, double invScale, int nCells, float maxCoord)
        {
            if (scaleInt <= 0) return false;
            DXEntity ent = body.GameEntity;
            if (ent == null || ent.Disposed || ent.PhysicalType != DXBodyType.Dynamic || (ent.ID & 0x8000000000000000UL) != 0UL)
                return false;

            PointF rawPhysPos = body.PhysicPosition;
            bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
            PointF rawPhysVel = body.PhysicVelocity;
            bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
            bool anyChanged = false;

            if (posValid)
            {
                float qx = QuantizeScalar(rawPhysPos.X, scale, invScale);
                float qy = QuantizeScalar(rawPhysPos.Y, scale, invScale);
                if (nCells > 1)
                {
                    if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                    else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                    if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                    else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                }
                var qPos = new PointF(qx, qy);

                if (rawPhysPos.X != qx || rawPhysPos.Y != qy)
                {
                    body.PhysicPosition = qPos;
                    anyChanged = true;
                }

                bool wasStationary = body.LastPositionComputed == body.PositionComputed && body.PositionComputed == rawPhysPos;
                if (body.PositionComputed.X != qx || body.PositionComputed.Y != qy)
                {
                    body.PositionComputed = qPos;
                    anyChanged = true;
                }
                if (wasStationary && (body.LastPositionComputed.X != qx || body.LastPositionComputed.Y != qy))
                {
                    body.LastPositionComputed = qPos;
                }

                PointF entPos = ent.Position;
                if (entPos.X != qx || entPos.Y != qy)
                {
                    ent.Position = qPos;
                    anyChanged = true;
                }
                if (wasStationary && (ent.LastPosition.X != qx || ent.LastPosition.Y != qy))
                {
                    ent.LastPosition = qPos;
                }
            }

            if (velValid)
            {
                float qvx = QuantizeScalar(rawPhysVel.X, scale, invScale);
                float qvy = QuantizeScalar(rawPhysVel.Y, scale, invScale);
                var qVel = new PointF(qvx, qvy);

                if (rawPhysVel.X != qvx || rawPhysVel.Y != qvy)
                {
                    body.PhysicVelocity = qVel;
                    anyChanged = true;
                }
                if (body.Velocity.X != qvx || body.Velocity.Y != qvy)
                {
                    body.Velocity = qVel;
                    anyChanged = true;
                }
            }
            return anyChanged;
        }

        private static void ProcessPhysicsReadbackWorker(
            int workerIdx,
            IList<DXPhysicBody> bodies,
            int sliceStart,
            int sliceEnd,
            int posScaleInt,
            double posScale,
            double invPosScale,
            int velScaleInt,
            double velScale,
            double invVelScale,
            int nCells,
            float maxCoord,
            bool collectPull,
            bool pullColdScan,
            HashSet<DXEntity> activePullSet,
            int midpointMode,
            int heteroUlp,
            int heteroTick)
        {
            var nativeQ = _physNativeQueues[workerIdx];
            var crossedQ = _physCrossedQueues[workerIdx];
            var pullQ = _physPullCandidateQueues[workerIdx];
            nativeQ.Clear();
            crossedQ.Clear();
            pullQ.Clear();
            int modCount = 0;
            int dynCount = 0;

            var getPos = _physGetRawPos;
            var setPos = _physSetRawPos;
            var getLastPos = _physGetRawLastPos;
            var setLastPos = _physSetRawLastPos;
            var getCell = _physGetRawCell;
            var getIdx = _physGetRawIndex;
            bool directPhys = NativePhysicsDirectAccessor.IsEnabled;
            bool allowAwakeArb = SwarmAlgorithmicOptManager.OptPhysBridgeParActive;
            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            long arbDirectCount = 0;

            for (int i = sliceStart; i < sliceEnd; i++)
            {
                DXPhysicBody body = bodies[i];
                if (body == null) continue;
                IntPtr h = body.Handle;
                if (h == IntPtr.Zero) continue;

                DXEntity ent = body.GameEntity;
                if (ent == null || ent.Disposed) continue;
                if (ent.PhysicalType != DXBodyType.Dynamic) continue;

                if (SwarmAlgorithmicOptManager.IsKinematicBodyParked(ent))
                    continue;

                if ((ent.ID & 0x8000000000000000UL) != 0UL)
                {
                    crossedQ.Add(new CrossedBodyWrite { Body = body, Ent = ent, HighBitVfx = true });
                    continue;
                }

                dynCount++;

                PointF entPos = getPos(ent);
                PointF entLastPos = getLastPos(ent);
                PointF rawPhysPos = directPhys ? NativePhysicsDirectAccessor.ReadPos(h) : body.PhysicPosition;
                bool didMoveStep = !(entPos == rawPhysPos) || !(entLastPos == rawPhysPos);

                PointF managedVel = body.Velocity;
                PointF oldPosComp = body.PositionComputed;
                PointF oldLastComp = body.LastPositionComputed;

                if (!didMoveStep && managedVel.X == 0f && managedVel.Y == 0f && oldPosComp == oldLastComp && oldPosComp == entPos)
                {
                    if (posScaleInt <= 0
                        || (IsFinite(oldPosComp.X) && IsFinite(oldPosComp.Y)
                            && QuantizeScalar(oldPosComp.X, posScale, invPosScale) == oldPosComp.X
                            && QuantizeScalar(oldPosComp.Y, posScale, invPosScale) == oldPosComp.Y))
                    {
                        if (collectPull && (pullColdScan || (activePullSet != null && activePullSet.Contains(ent))))
                        {
                            if (CSpritePullIsolationPatch.TryPreparePullCandidate(ent, out object cs))
                                pullQ.Add(new PullCandidate { Ent = ent, CSprite = cs });
                        }
                        continue;
                    }
                }

                bool posValid = IsFinite(rawPhysPos.X) && IsFinite(rawPhysPos.Y);
                PointF origPhysPos = rawPhysPos;
                if (heteroUlp > 0 && didMoveStep && posValid)
                {
                    rawPhysPos = new PointF(
                        PerturbFloatUlpDeterministic(rawPhysPos.X, ent.ID, heteroTick, 0x11u, heteroUlp),
                        PerturbFloatUlpDeterministic(rawPhysPos.Y, ent.ID, heteroTick, 0x22u, heteroUlp));
                }
                PointF qPos = rawPhysPos;
                if (posScaleInt > 0 && posValid)
                {
                    float qx = QuantizeScalar(rawPhysPos.X, posScale, invPosScale);
                    float qy = QuantizeScalar(rawPhysPos.Y, posScale, invPosScale);
                    if (nCells > 1)
                    {
                        if (rawPhysPos.X >= 0f && qx < 0f) qx = 0f;
                        else if (rawPhysPos.X < nCells && qx >= nCells) qx = maxCoord;
                        if (rawPhysPos.Y >= 0f && qy < 0f) qy = 0f;
                        else if (rawPhysPos.Y < nCells && qy >= nCells) qy = maxCoord;
                    }
                    qPos = new PointF(qx, qy);
                }

                PointF rawPhysVel = directPhys ? NativePhysicsDirectAccessor.ReadVel(h) : body.PhysicVelocity;
                bool velValid = IsFinite(rawPhysVel.X) && IsFinite(rawPhysVel.Y);
                PointF origPhysVel = rawPhysVel;
                if (heteroUlp > 0 && didMoveStep && velValid)
                {
                    rawPhysVel = new PointF(
                        PerturbFloatUlpDeterministic(rawPhysVel.X, ent.ID, heteroTick, 0x33u, heteroUlp),
                        PerturbFloatUlpDeterministic(rawPhysVel.Y, ent.ID, heteroTick, 0x44u, heteroUlp));
                }
                PointF qVel = rawPhysVel;
                if (velScaleInt > 0 && velValid)
                {
                    qVel = new PointF(
                        QuantizeScalar(rawPhysVel.X, velScale, invVelScale),
                        QuantizeScalar(rawPhysVel.Y, velScale, invVelScale));
                }
                else if (velValid)
                {
                    qVel = new PointF(
                        MaskVelocityMantissa(rawPhysVel.X),
                        MaskVelocityMantissa(rawPhysVel.Y));
                }

                if (midpointMode != ZombieMidpointCanceller.ModeOff)
                {
                    bool hasArb = directPhys && didMoveStep && NativePhysicsDirectAccessor.HasActiveArbiter(h);
                    ZombieMidpointCanceller.ObserveBody(workerIdx, midpointMode, ent, rawPhysPos, rawPhysVel, qPos, hasArb, posValid, velValid, posScale, velScale);
                }

                PointF targetPos = (posScaleInt > 0 && posValid) ? qPos : rawPhysPos;
                PointF targetVel = velValid ? qVel : rawPhysVel;

                if (collectPull)
                {
                    PointF pullVel = (didMoveStep || velValid) ? targetVel : managedVel;
                    if (pullColdScan || pullVel.X * pullVel.X + pullVel.Y * pullVel.Y > 0.04f || (activePullSet != null && activePullSet.Contains(ent)))
                    {
                        if (CSpritePullIsolationPatch.TryPreparePullCandidate(ent, out object cs))
                            pullQ.Add(new PullCandidate { Ent = ent, CSprite = cs });
                    }
                }

                bool writeNativePos = posValid && (targetPos.X != origPhysPos.X || targetPos.Y != origPhysPos.Y);
                bool writeNativeVel = velValid && (targetVel.X != origPhysVel.X || targetVel.Y != origPhysVel.Y);
                bool smallVelMaskOnly = velScaleInt <= 0
                    && Math.Abs(targetVel.X - origPhysVel.X) <= 0.002f
                    && Math.Abs(targetVel.Y - origPhysVel.Y) <= 0.002f;
                bool preserveIdle = (writeNativePos || (writeNativeVel && smallVelMaskOnly))
                    && (velScaleInt <= 0 ? smallVelMaskOnly : !writeNativeVel)
                    && (!velValid || (origPhysVel.X * origPhysVel.X + origPhysVel.Y * origPhysVel.Y < 0.0004f))
                    && (!writeNativePos || (Math.Abs(targetPos.X - origPhysPos.X) <= 0.002f && Math.Abs(targetPos.Y - origPhysPos.Y) <= 0.002f));
                bool anyChanged = writeNativePos || writeNativeVel;

                bool wasStationary;
                PointF newLastComp;
                PointF newEntLastPos;
                bool writePosComp = false;
                bool writeLastComp = false;
                bool writeEntLastPos = false;
                bool writeManagedVel = false;

                if (didMoveStep)
                {
                    wasStationary = posScaleInt > 0 && posValid && oldPosComp == rawPhysPos;
                    newLastComp = wasStationary ? targetPos : oldPosComp;
                    newEntLastPos = wasStationary ? targetPos : entPos;

                    if (posScaleInt > 0 && posValid && (rawPhysPos.X != qPos.X || rawPhysPos.Y != qPos.Y))
                        anyChanged = true;
                    if (posScaleInt > 0 && posValid && (entPos.X != qPos.X || entPos.Y != qPos.Y))
                        anyChanged = true;
                    if (velScaleInt > 0 && velValid && (rawPhysVel.X != qVel.X || rawPhysVel.Y != qVel.Y))
                        anyChanged = true;

                    writeManagedVel = true;
                    writeLastComp = true;
                    writePosComp = true;
                    writeEntLastPos = true;
                }
                else
                {
                    wasStationary = posScaleInt > 0 && posValid && oldLastComp == oldPosComp && oldPosComp == rawPhysPos;
                    newLastComp = qPos;
                    newEntLastPos = qPos;
                    if (posScaleInt > 0 && posValid)
                    {
                        if (oldPosComp.X != qPos.X || oldPosComp.Y != qPos.Y)
                        {
                            writePosComp = true;
                            anyChanged = true;
                        }
                        if (wasStationary && (oldLastComp.X != qPos.X || oldLastComp.Y != qPos.Y))
                            writeLastComp = true;
                        if (entPos.X != qPos.X || entPos.Y != qPos.Y)
                            anyChanged = true;
                        if (wasStationary && (entLastPos.X != qPos.X || entLastPos.Y != qPos.Y))
                            writeEntLastPos = true;
                    }
                    if (velScaleInt > 0 && velValid && (managedVel.X != qVel.X || managedVel.Y != qVel.Y))
                    {
                        writeManagedVel = true;
                        anyChanged = true;
                    }
                }

                // Non-one-cell dynamic entities or any entity crossing a grid cell between entPos -> rawPhysPos / targetPos
                // are deferred to Phase 2 so DXWorldGrid.SetNewCellFor executes strictly in ascending body index order.
                bool touchesGrid = targetPos != entPos || (didMoveStep && rawPhysPos != entPos);
                if (touchesGrid)
                {
                    bool deferToCrossed = !ent.IsOneCellSize;
                    if (!deferToCrossed)
                    {
                        Point curCell = getCell(ent);
                        deferToCrossed = (int)targetPos.X != curCell.X || (int)targetPos.Y != curCell.Y
                            || (didMoveStep && ((int)rawPhysPos.X != curCell.X || (int)rawPhysPos.Y != curCell.Y));
                    }
                    if (deferToCrossed)
                    {
                        crossedQ.Add(new CrossedBodyWrite
                        {
                            Body = body,
                            Ent = ent,
                            HighBitVfx = false,
                            DidMoveStep = didMoveStep,
                            WriteNativePos = writeNativePos,
                            WriteNativeVel = writeNativeVel,
                            PreserveIdleTime = preserveIdle,
                            WritePosComp = writePosComp,
                            WriteLastComp = writeLastComp,
                            WriteEntLastPos = writeEntLastPos,
                            WriteManagedVel = writeManagedVel,
                            TargetPos = targetPos,
                            TargetVel = targetVel,
                            EntPos = entPos,
                            NewLastComp = newLastComp,
                            NewEntLastPos = newEntLastPos,
                            AnyChanged = anyChanged
                        });
                        continue;
                    }
                }

                if (writeManagedVel) body.Velocity = targetVel;
                if (writeLastComp) body.LastPositionComputed = newLastComp;
                if (writePosComp) body.PositionComputed = targetPos;
                if (writeEntLastPos) setLastPos(ent, newEntLastPos);
                if (targetPos.X != entPos.X || targetPos.Y != entPos.Y)
                    setPos(ent, targetPos);

                if (writeNativePos || writeNativeVel)
                {
                    bool usedArbWalk = false;
                    if (!directPhys || !didMoveStep
                        || !NativePhysicsDirectAccessor.TryDirectWritePhase1LockFree(h, writeNativePos, qPos, writeNativeVel, qVel, preserveIdle, allowAwakeArb, out usedArbWalk))
                    {
                        nativeQ.Add(new NativePhysWrite
                        {
                            Body = body,
                            WritePos = writeNativePos,
                            Pos = qPos,
                            WriteVel = writeNativeVel,
                            Vel = qVel,
                            PreserveIdleTime = preserveIdle
                        });
                    }
                    else if (usedArbWalk)
                    {
                        arbDirectCount++;
                    }
                }
                if (anyChanged) modCount++;
            }

            if (samplePerf && arbDirectCount > 0)
                Interlocked.Add(ref SwarmAlgorithmicOptManager.DiagPhys2ArbDirect, arbDirectCount);
            _physModCounts[workerIdx] = modCount;
            _physDynCounts[workerIdx] = dynCount;
        }

        internal static bool TryConsumeMergedPullCandidates(out List<PullCandidate>[] queues, out int workerCount)
        {
            workerCount = _physPullWorkerCount;
            _physPullWorkerCount = 0;
            if (workerCount > 0 && object.ReferenceEquals(_physPullLevel, DXLevel.Current) && _physPullCandidateQueues != null)
            {
                _physPullLevel = null;
                queues = _physPullCandidateQueues;
                return true;
            }
            _physPullLevel = null;
            queues = null;
            workerCount = 0;
            return false;
        }

        internal static bool TryRunMergedPhysicsReadbackAndQuantize(int start, int end)
        {
            if (DXProject.IsInDesigner) return false;
            var bodies = DXPhysicWorld.Bodies;
            if (bodies == null || start < 0 || end < start || end > bodies.Count)
                return false;
            if (!EnsureMergedPhysicsAccessors())
                return false;

            _physPullWorkerCount = 0;
            _physPullLevel = null;

            int total = end - start;
            if (total == 0)
            {
                LockstepClock.SyncedDynamicBodyCount = 0;
                LockstepClock.SyncedModifiedBodyCount = 0;
                MergedPhysicsReadbackHandled = true;
                return true;
            }

            bool samplePerf = DeterministicSandboxPatches.DiagPerfSamplingActive;
            int posScaleInt = EffectivePhysicsPosQuantScale;
            int velScaleInt = EffectivePhysicsVelQuantScale;
            double posScale = posScaleInt > 0 ? posScaleInt : 0.0;
            double invPosScale = posScaleInt > 0 ? (1.0 / posScale) : 0.0;
            double velScale = velScaleInt > 0 ? velScaleInt : 0.0;
            double invVelScale = velScaleInt > 0 ? (1.0 / velScale) : 0.0;
            int nCells = DXWorldGrid.NCells;
            float maxCoord = (nCells > 1 && posScaleInt > 0) ? nCells - (float)invPosScale : float.MaxValue;

            bool collectPull = CSpritePullIsolationPatch.TryBeginMergedPullCollection(out bool pullColdScan, out HashSet<DXEntity> activePullSet);

            int workerCount = total >= 512 ? Testing.TestHarnessConfig.ParallelWorkers : 1;
            if (workerCount > MaxPhysicsWorkers) workerCount = MaxPhysicsWorkers;
            if (workerCount < 1) workerCount = 1;

            int heteroUlp = Testing.TestHarnessConfig.HeteroPhysUlp;
            int heteroTick = DXGame.Current?.IAIterationInt ?? 0;
            int midpointMode = ZombieMidpointCanceller.BeginPhysicsStep(posScaleInt, velScaleInt, workerCount);

            if (workerCount == 1)
            {
                ProcessPhysicsReadbackWorker(0, bodies, start, end, posScaleInt, posScale, invPosScale, velScaleInt, velScale, invVelScale, nCells, maxCoord, collectPull, pullColdScan, activePullSet, midpointMode, heteroUlp, heteroTick);
            }
            else
            {
                Parallel.For(0, workerCount, w =>
                {
                    int wStart = start + (int)(((long)total * w) / workerCount);
                    int wEnd = start + (int)(((long)total * (w + 1)) / workerCount);
                    ProcessPhysicsReadbackWorker(w, bodies, wStart, wEnd, posScaleInt, posScale, invPosScale, velScaleInt, velScale, invVelScale, nCells, maxCoord, collectPull, pullColdScan, activePullSet, midpointMode, heteroUlp, heteroTick);
                });
            }

            if (collectPull)
            {
                _physPullWorkerCount = workerCount;
                _physPullLevel = DXLevel.Current;
            }

            int totalModified = 0;
            int totalDyn = 0;
            var setLastPos = _physSetRawLastPos;

            // Phase 2A: Drain ALL remaining native non-crossed Chipmunk writes in ascending body index order first,
            // matching workerCount==1 ordering before any CrossedBodyWrite (which invokes ent.Position / grid updates).
            bool directPhysSeq = NativePhysicsDirectAccessor.IsEnabled;
            for (int w = 0; w < workerCount; w++)
            {
                totalModified += _physModCounts[w];
                totalDyn += _physDynCounts[w];

                var nq = _physNativeQueues[w];
                for (int i = 0; i < nq.Count; i++)
                {
                    var item = nq[i];
                    IntPtr h = item.Body.Handle;
                    if (h == IntPtr.Zero) continue;
                    if (directPhysSeq && NativePhysicsDirectAccessor.TryDirectWriteSequential(h, item.WritePos, item.Pos, item.WriteVel, item.Vel, item.PreserveIdleTime))
                        continue;
                    if (item.WritePos) item.Body.PhysicPosition = item.Pos;
                    if (item.WriteVel) item.Body.PhysicVelocity = item.Vel;
                }
                nq.Clear();
            }

            // Phase 2B: Drain ALL crossed writes (Chipmunk + managed ent.Position / DXWorldGrid.SetNewCellFor)
            // sequentially in ascending worker + body index order.
            for (int w = 0; w < workerCount; w++)
            {
                var cq = _physCrossedQueues[w];
                for (int i = 0; i < cq.Count; i++)
                {
                    var c = cq[i];
                    var b = c.Body;
                    if (b == null || b.Handle == IntPtr.Zero || c.Ent == null || c.Ent.Disposed) continue;
                    if (c.HighBitVfx || (posScaleInt <= 0 && velScaleInt <= 0))
                    {
                        b.OnNewPositionComputed();
                        continue;
                    }
                    if ((c.WriteNativePos || c.WriteNativeVel)
                        && (!directPhysSeq || !NativePhysicsDirectAccessor.TryDirectWriteSequential(b.Handle, c.WriteNativePos, c.TargetPos, c.WriteNativeVel, c.TargetVel, c.PreserveIdleTime)))
                    {
                        if (c.WriteNativePos) b.PhysicPosition = c.TargetPos;
                        if (c.WriteNativeVel) b.PhysicVelocity = c.TargetVel;
                    }
                    if (c.WriteManagedVel) b.Velocity = c.TargetVel;
                    if (c.WriteLastComp) b.LastPositionComputed = c.NewLastComp;
                    if (c.WritePosComp) b.PositionComputed = c.TargetPos;
                    if (c.WriteEntLastPos) setLastPos(c.Ent, c.NewEntLastPos);
                    if (c.TargetPos.X != c.EntPos.X || c.TargetPos.Y != c.EntPos.Y)
                        c.Ent.Position = c.TargetPos;
                    if (c.AnyChanged) totalModified++;
                }
                cq.Clear();
            }

            SwarmAlgorithmicOptManager.AdvanceKinematicCrowdPostPhysicsStep();

            if (midpointMode != ZombieMidpointCanceller.ModeOff)
            {
                int simTick = DXGame.Current?.IAIterationInt ?? 0;
                if (midpointMode == ZombieMidpointCanceller.ModeHostCollect)
                    ZombieMidpointCanceller.FinishHostPhysicsStep(simTick, posScaleInt, workerCount);
                else if (midpointMode == ZombieMidpointCanceller.ModeClientCapture)
                    ZombieMidpointCanceller.FinishClientPhysicsStepAndApply(simTick, posScaleInt, workerCount, nCells);
            }

            MergedPhysicsReadbackHandled = true;
            LockstepClock.SyncedDynamicBodyCount = totalDyn;
            LockstepClock.SyncedModifiedBodyCount = totalModified;
            if (samplePerf)
            {
                DeterministicSandboxPatches.DiagPhysQuantModified += totalModified;
                DeterministicSandboxPatches.DiagPhysQuantDynTotal += totalDyn;
            }
            return true;
        }
    }
}
