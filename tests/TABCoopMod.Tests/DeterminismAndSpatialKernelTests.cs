using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using TABCoopMod.Determinism;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class DeterminismAndSpatialKernelTests
    {
        [Fact]
        public void CausalGuidBuckets_NeverSetLow32SignBit_AndDisambiguateOrdinals()
        {
            // Regression guard for v0.2.19: (int)Entity.ID (GetHashCode()) must NEVER be negative,
            // otherwise DXComponentRandomImage.UpdateImage indexes negative array slots and crashes.
            for (int i = 0; i < 4000; i++)
            {
                ulong spawnerBucket = LockstepClock.FoldSpawnerBucket33((ulong)(i * 7919 + 1));
                ulong eventBucket = LockstepClock.FoldLevelEventGuidBucket(i, i * 17);
                ulong sysBucket = LockstepClock.FoldSystemTickGuidBucket(i * 31);
                ulong cmdBucket0 = LockstepClock.FoldCommandGuidBucket(i, (byte)((i % 3) + 1), 3, 12, new PointF(i * 0.5f, -i * 0.25f), (ulong)(1000 + i), cmdOrdinalInTick: 0);
                ulong cmdBucket1 = LockstepClock.FoldCommandGuidBucket(i, (byte)((i % 3) + 1), 3, 12, new PointF(i * 0.5f, -i * 0.25f), (ulong)(1000 + i), cmdOrdinalInTick: 1);

                Assert.NotEqual(cmdBucket0, cmdBucket1);

                foreach (ulong b in new[] { spawnerBucket, eventBucket, sysBucket, cmdBucket0, cmdBucket1 })
                {
                    Assert.True(b != 0UL && b <= 0x1FFFFFFFFUL);
                    // Bucket bit 3 corresponds to GUID bit 31 (since bucket is shifted left by 28)
                    Assert.Equal(0UL, b & 0x8UL);
                }

                ulong localUiId = LockstepClock.NextLocalUiGuid();
                Assert.True((localUiId & 0x8000000000000000UL) != 0UL);
                Assert.True(((int)(localUiId & 0xFFFFFFFFUL)) >= 0, $"NextLocalUiGuid produced negative low-32 int: 0x{localUiId:X16}");
            }

            // Verify causal GUID allocation, decoding, and monotonic watermark advance
            ulong testBucket = LockstepClock.FoldCommandGuidBucket(500, 1, 3, 99, new PointF(64f, 64f), 2048UL, 0);
            ulong id1 = LockstepClock.AllocateCausalGuidInBucket(testBucket);
            ulong id2 = LockstepClock.AllocateCausalGuidInBucket(testBucket);

            Assert.True(LockstepClock.IsCausalScopedGuid(id1));
            Assert.True(((int)(id1 & 0xFFFFFFFFUL)) >= 0);
            Assert.True(((int)(id2 & 0xFFFFFFFFUL)) >= 0);
            Assert.True(LockstepClock.TryDecodeCausalGuid(id1, out ulong decBucket1, out int seq1));
            Assert.True(LockstepClock.TryDecodeCausalGuid(id2, out ulong decBucket2, out int seq2));
            Assert.Equal(testBucket, decBucket1);
            Assert.Equal(testBucket, decBucket2);
            Assert.Equal(seq1 + 1, seq2);

            // Fast-forward watermark from a Host-spawned entity ID
            ulong aheadId = LockstepClock.SpawnerScopedGuidPrefix | (testBucket << 28) | (uint)(seq2 + 50);
            LockstepClock.AdvanceCausalBucketWatermark(aheadId);
            Assert.Equal(seq2 + 50, LockstepClock.GetCausalBucketWatermark(testBucket));

            ulong idAfterAdvance = LockstepClock.AllocateCausalGuidInBucket(testBucket);
            Assert.True(LockstepClock.TryDecodeCausalGuid(idAfterAdvance, out _, out int seqAfter));
            Assert.Equal(seq2 + 51, seqAfter);
        }

        [Fact]
        public void StatelessRngScopeStack_IsolatesEntityStreamFromNestedAndVisualDraws()
        {
            LockstepClock.EnableDeterministicSandbox(20261207);
            try
            {
                const ulong EntityA = 0x0000000000042101UL;
                const ulong EntityB = 0x0000000000099999UL;

                // Baseline pass: EntityA draws 6 random values undisturbed
                var baseline = new uint[6];
                LockstepClock.PushRngScope(EntityA, LockstepClock.RngDomainTag.BehaviourRun);
                try
                {
                    for (int i = 0; i < baseline.Length; i++)
                    {
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out baseline[i]));
                    }
                }
                finally
                {
                    LockstepClock.PopRngScope();
                }

                // Perturbed pass: interleave nested EntityB scope + Audio/Visual VFX contexts mid-way
                var perturbed = new uint[6];
                LockstepClock.PushRngScope(EntityA, LockstepClock.RngDomainTag.BehaviourRun);
                try
                {
                    for (int i = 0; i < 3; i++)
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out perturbed[i]));

                    // Nested damage/entity scope must not mutate parent frame's DrawCounter
                    LockstepClock.PushRngScope(EntityB, LockstepClock.RngDomainTag.CommandDamage);
                    try
                    {
                        for (int j = 0; j < 19; j++)
                            Assert.True(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.PopRngScope();
                    }

                    // Audio and VisualVfx contexts must suspend scoped simulation draws
                    LockstepClock.EnterAudioContext();
                    try
                    {
                        Assert.False(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.ExitAudioContext();
                    }

                    LockstepClock.EnterVisualVfxContext();
                    try
                    {
                        Assert.False(LockstepClock.TryNextScopedRandomUInt(out _));
                    }
                    finally
                    {
                        LockstepClock.ExitVisualVfxContext();
                    }

                    for (int i = 3; i < 6; i++)
                        Assert.True(LockstepClock.TryNextScopedRandomUInt(out perturbed[i]));
                }
                finally
                {
                    LockstepClock.PopRngScope();
                }

                Assert.Equal(baseline, perturbed);
            }
            finally
            {
                LockstepClock.DisableDeterministicSandbox();
            }
        }

        [Fact]
        public void DeterministicAStarSolver_IsHistoryIndependent_AndForbidsDiagonalCornerCutting()
        {
            Type solverType = typeof(DeterministicPathfindingPatch).GetNestedType("DeterministicAStarSolver", BindingFlags.NonPublic);
            Assert.NotNull(solverType);
            MethodInfo solveMethod = solverType.GetMethod("SolveSimplified", BindingFlags.Public | BindingFlags.Instance);
            Assert.NotNull(solveMethod);

            const uint WallMask = 1u;
            var grid = new uint[24, 24];
            // Place a diagonal pinch at (10,10) & (11,9) so going from (10,9) -> (11,10) diagonally would cut corners
            grid[10, 10] = WallMask;
            for (int y = 0; y < 18; y++)
            {
                if (y != 14)
                    grid[12, y] = WallMask; // Vertical wall with a single gate at (12, 14)
            }

            object freshSolver = Activator.CreateInstance(solverType, nonPublic: true);
            object warmedSolver = Activator.CreateInstance(solverType, nonPublic: true);

            // Pollute warmedSolver with 40 prior queries across another grid and the same grid
            var noiseGrid = new uint[24, 24];
            for (int q = 0; q < 40; q++)
            {
                var g = (q % 2 == 0) ? noiseGrid : grid;
                solveMethod.Invoke(warmedSolver, new object[] { g, new Point(q % 10, (q * 3) % 20), new Point(22, 22 - (q % 15)), WallMask, true, 4096 });
            }

            var pathFresh = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(20, 4), WallMask, false, 8192 });
            var pathWarmed = (List<Point>)solveMethod.Invoke(warmedSolver, new object[] { grid, new Point(2, 2), new Point(20, 4), WallMask, false, 8192 });

            Assert.NotNull(pathFresh);
            Assert.NotEmpty(pathFresh);
            Assert.Equal(pathFresh, pathWarmed); // 100% history-independent output

            // SolveSimplified compresses collinear straight/diagonal runs into corner waypoints;
            // walk each segment step-by-step to verify zero blocked cells and zero diagonal corner-cutting.
            Point prev = new Point(2, 2);
            foreach (Point waypoint in pathFresh)
            {
                int dx = waypoint.X - prev.X;
                int dy = waypoint.Y - prev.Y;
                Assert.True(dx == 0 || dy == 0 || Math.Abs(dx) == Math.Abs(dy),
                    $"Expected octile collinear segment from {prev} to {waypoint}, got dx={dx}, dy={dy}.");

                int sx = Math.Sign(dx);
                int sy = Math.Sign(dy);
                int steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
                Point cur = prev;
                for (int s = 0; s < steps; s++)
                {
                    Point next = new Point(cur.X + sx, cur.Y + sy);
                    Assert.Equal(0u, grid[next.X, next.Y] & WallMask);
                    if (sx != 0 && sy != 0)
                    {
                        Assert.Equal(0u, grid[cur.X + sx, cur.Y] & WallMask);
                        Assert.Equal(0u, grid[cur.X, cur.Y + sy] & WallMask);
                    }
                    cur = next;
                }
                prev = waypoint;
            }
            Assert.Equal(new Point(20, 4), prev);

            // Sealed destination returns null when nearPath=false, but closest reachable cell when nearPath=true
            grid[21, 20] = WallMask;
            grid[23, 20] = WallMask;
            grid[22, 19] = WallMask;
            grid[22, 21] = WallMask;
            var exactBlocked = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(22, 20), WallMask, false, 8192 });
            var nearFallback = (List<Point>)solveMethod.Invoke(freshSolver, new object[] { grid, new Point(2, 2), new Point(22, 20), WallMask, true, 8192 });
            Assert.Null(exactBlocked);
            Assert.NotNull(nearFallback);
            Assert.NotEmpty(nearFallback);
        }

        [Fact]
        public void CoopBalanceManager_ArchonAndMultiFactionProfiles_HonorThreeTierPresets()
        {
            var archonVanilla = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Vanilla);
            Assert.False(archonVanilla.IsActive);
            Assert.Equal(256, archonVanilla.TargetNCells);
            Assert.Equal(1.0f, archonVanilla.LateSwarmScale);

            var archon2P = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var archon2PPlus = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.BalancedPlus);
            Assert.True(archon2P.IsActive);
            Assert.Equal(280, archon2P.TargetNCells);
            Assert.Equal(archon2P.LateSwarmScale, archon2PPlus.LateSwarmScale);

            var archon3P = TABCoopMod.Sync.CoopBalanceManager.GetProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            Assert.Equal(304, archon3P.TargetNCells);
            Assert.True(archon3P.LateSwarmScale > archon2P.LateSwarmScale);

            var mf2P = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(2, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var mf3P = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Balanced);
            var mf3PVanilla = TABCoopMod.Sync.CoopBalanceManager.GetMultiFactionProfileForPlayerCount(3, TABCoopMod.Sync.CoopBalancePreset.Vanilla);
            Assert.Equal(360, mf2P.TargetNCells);
            Assert.Equal(416, mf3P.TargetNCells);
            Assert.Equal(1.0f / 3.0f, mf3PVanilla.EarlySwarmScale, precision: 5);
        }

        [Fact]
        public void EnergyGridMultiBasePatch_ArchonMode_UsesRefCountedRebuildAndSkipsModLoader()
        {
            // Archon co-op sessions (IsMultiFactionActive=false) still invoke RebuildEnergyGridNow()
            // during Client AsyncStructAlign / PlaceSyncedStructure and must bypass the broken vanilla
            // non-ref-counted BFS that collapses all TeslaTowers within 30 ticks.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: true,
                isDeterministicActive: false,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // Deterministic solo replay also replaces the broken vanilla rebuild.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: false,
                isDeterministicActive: true,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // Multi-Faction keeps ref-counted rebuild active.
            Assert.True(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: true,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: true,
                isOwnershipInitialized: true));

            // Outside co-op/replay in vanilla single-player, keep original vanilla untouched.
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: false,
                isMultiFactionActive: false,
                isSessionActive: false,
                isDeterministicActive: false,
                isModCreatedLevel: false,
                isOwnershipInitialized: false));

            // TABModLoader runtime rewrote UpdateEntitiesEnergy; never replace it with vanilla BFS patch.
            Assert.False(TABCoopMod.Patches.EnergyGridMultiBasePatch.ShouldUseRefCountedRebuild(
                isModLoaderRuntime: true,
                isMultiFactionActive: true,
                isSessionActive: true,
                isDeterministicActive: true,
                isModCreatedLevel: true,
                isOwnershipInitialized: true));
        }

        [Fact]
        public void EntityRefListReadinessGuard_ProtectsPendingRefEntitiesWithoutMutatingBackingList()
        {
            var e1 = new DXVision.DXEntity { ID = 1001UL };
            var e2 = new DXVision.DXEntity { ID = 1002UL };

            var refList = new DXVision.DXEntityRefList<DXVision.DXEntity>();
            var fRefEntites = typeof(DXVision.DXEntityRefList<DXVision.DXEntity>)
                .GetField("_RefEntites", BindingFlags.NonPublic | BindingFlags.Instance);
            var fEntities = typeof(DXVision.DXEntityRefList<DXVision.DXEntity>)
                .GetField("_Entities", BindingFlags.NonPublic | BindingFlags.Instance);
            var fRefId = typeof(DXVision.DXEntityRef<DXVision.DXEntity>)
                .GetField("_IDEntity", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(fRefEntites);
            Assert.NotNull(fEntities);
            Assert.NotNull(fRefId);

            DXVision.DXEntityRef<DXVision.DXEntity> MakeSerializedRef(ulong id)
            {
                object boxed = default(DXVision.DXEntityRef<DXVision.DXEntity>);
                fRefId.SetValue(boxed, id);
                return (DXVision.DXEntityRef<DXVision.DXEntity>)boxed;
            }

            // Empty _RefEntites must fail safely (vanilla RandomElement() returns null -> .Area NRE)
            fRefEntites.SetValue(refList, new List<DXVision.DXEntityRef<DXVision.DXEntity>>());
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            var rawRefs = new List<DXVision.DXEntityRef<DXVision.DXEntity>>
            {
                MakeSerializedRef(e1.ID),
                MakeSerializedRef(e2.ID)
            };
            fRefEntites.SetValue(refList, rawRefs);

            // Simulate mid-DXScene.Init where carriage e1 is registered in DXGame._EntitiesByID,
            // while trailing carriage e2 has not reached SceneChanged() yet.
            var registered = new Dictionary<ulong, DXVision.DXEntity> { { e1.ID, e1 } };
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(
                refList,
                id => registered.TryGetValue(id, out var ent) ? ent : null));

            // Critical invariant: checking readiness MUST NOT invoke .Entities (which clears _RefEntites).
            Assert.NotNull(fRefEntites.GetValue(refList));

            // Once e2 finishes SceneChanged() and enters _EntitiesByID, readiness passes.
            registered[e2.ID] = e2;
            Assert.True(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(
                refList,
                id => registered.TryGetValue(id, out var ent) ? ent : null));

            // Simulate already-converted _Entities lists (empty, valid, null element, disposed element).
            fRefEntites.SetValue(refList, null);
            var liveEntities = new List<DXVision.DXEntity> { e1, e2 };
            fEntities.SetValue(refList, liveEntities);
            Assert.True(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities[1] = null;
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities[1] = e2;
            e2.Dispose();
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));

            liveEntities.Clear();
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(refList, _ => null));
            Assert.False(TABCoopMod.Core.GameBridge.IsEntityRefListResolvedAndNonEmpty(null, _ => null));
        }

        [Fact]
        public void SwarmOptM2AndM6_WorkerGatingAndIncrementalMerge_ScaleCleanly()
        {
            // Early/mid game with 900 physics bodies (walls/buildings/sensors) but <512 awake movers stays single-threaded.
            Assert.Equal(1, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 900,
                activeUpdateCount: 320,
                hasActiveUpdateCount: true,
                dormantCount: 140,
                parkedKinematicCount: 0,
                configuredWorkers: 4));

            // Mid-size battle (512..1199 awake movers) caps at 2 workers so RenderFrame keeps ThreadPool headroom.
            Assert.Equal(2, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 3200,
                activeUpdateCount: 2800,
                hasActiveUpdateCount: true,
                dormantCount: 1600,
                parkedKinematicCount: 400,
                configuredWorkers: 4));

            // Large/late-game swarm (>=1200 awake movers) engages full configured worker count.
            Assert.Equal(4, SwarmAlgorithmicOptManager.ComputeEffectivePhys1WorkerCount(
                sliceTotal: 15000,
                activeUpdateCount: 14500,
                hasActiveUpdateCount: true,
                dormantCount: 2000,
                parkedKinematicCount: 4000,
                configuredWorkers: 4));

            // Incremental sorted merge preserves ascending ID order on both append fast path and interleaved merge.
            var existing = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 10UL },
                new DXVision.DXEntity { ID = 30UL },
                new DXVision.DXEntity { ID = 50UL }
            };
            var scratch = new List<DXVision.DXEntity>();

            var interleavedBatch = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 40UL },
                new DXVision.DXEntity { ID = 5UL },
                new DXVision.DXEntity { ID = 25UL }
            };
            SwarmAlgorithmicOptManager.MergeSortedEntitiesById(ref existing, interleavedBatch, ref scratch);
            Assert.Equal(new[] { 5UL, 10UL, 25UL, 30UL, 40UL, 50UL }, existing.ConvertAll(e => e.ID));

            var appendBatch = new List<DXVision.DXEntity>
            {
                new DXVision.DXEntity { ID = 80UL },
                new DXVision.DXEntity { ID = 60UL }
            };
            SwarmAlgorithmicOptManager.MergeSortedEntitiesById(ref existing, appendBatch, ref scratch);
            Assert.Equal(new[] { 5UL, 10UL, 25UL, 30UL, 40UL, 50UL, 60UL, 80UL }, existing.ConvertAll(e => e.ID));
        }

        [Fact]
        public void ClientCushionAndFrameBudget_EliminateSingleTickBrakeStalls()
        {
            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_HoldGate,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(-1, 2, out int cap0, out _, out bool blocked0));
            Assert.Equal(0, cap0);
            Assert.True(blocked0);

            // 1 tick shy of pre-sync cushion with readyAhead >= 1 uses smooth SoftPace instead of 0-tick freeze.
            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_SoftPace,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(1, 2, out int cap1, out double pace1, out bool blocked1));
            Assert.Equal(1, cap1);
            Assert.True(pace1 > 1.0 && pace1 < 1.5);
            Assert.False(blocked1);

            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_HoldCushion,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(0, 2, out int cap2, out _, out bool blocked2));
            Assert.Equal(0, cap2);
            Assert.False(blocked2);

            Assert.Equal(
                DeterministicSandboxPatches.ClientCushionMode_Normal,
                DeterministicSandboxPatches.EvaluateClientCushionPacing(2, 2, out int cap3, out double pace3, out bool blocked3));
            Assert.Equal(1, cap3);
            Assert.Equal(1.0, pace3);
            Assert.False(blocked3);

            // Post-render catchup budget avoids chaining synchronous heavy 1x ticks while supporting >1x speed.
            Assert.Equal(52.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 30.0, isClientCatchingUp: false));
            Assert.Equal(62.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 12.0, isClientCatchingUp: false));
            Assert.Equal(76.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(1.0, 30.0, isClientCatchingUp: true));
            Assert.Equal(112.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(4.0, 15.0, isClientCatchingUp: false));
            Assert.Equal(120.0, DeterministicSandboxPatches.ComputeCatchupFrameBudgetMs(6.0, 15.0, isClientCatchingUp: false));
        }
    }
}
