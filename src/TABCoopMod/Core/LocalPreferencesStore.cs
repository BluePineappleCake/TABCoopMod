using System;
using System.IO;
using System.Text;
using DXVision;
using TABCoopMod.Patches;
using TABCoopMod.Sync;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Persistent local-only player preferences stored in My Games\They Are Billions\TABCoopMod_Prefs.txt.
    /// These settings affect strictly local UI/audio presentation and never alter lockstep simulation state.
    /// </summary>
    public static class LocalPreferencesStore
    {
        private static readonly object _ioLock = new object();
        private static volatile bool _loaded;
        private static volatile bool _muteAllyAlerts = true; // Default: mute teammate under-attack/production alerts

        // Local-only diagnostic counters for automated verification (never read by simulation logic).
        private static long _suppressedAttackAlerts;
        private static long _suppressedInfectedAlerts;
        private static long _suppressedCompletionAlerts;
        private static long _suppressedDeathVoices;
        private static long _suppressedMinimapBlinks;

        public static long SuppressedAttackAlerts => System.Threading.Interlocked.Read(ref _suppressedAttackAlerts);
        public static long SuppressedInfectedAlerts => System.Threading.Interlocked.Read(ref _suppressedInfectedAlerts);
        public static long SuppressedCompletionAlerts => System.Threading.Interlocked.Read(ref _suppressedCompletionAlerts);
        public static long SuppressedDeathVoices => System.Threading.Interlocked.Read(ref _suppressedDeathVoices);
        public static long SuppressedMinimapBlinks => System.Threading.Interlocked.Read(ref _suppressedMinimapBlinks);

        internal static void RecordSuppressedAttackAlert() => System.Threading.Interlocked.Increment(ref _suppressedAttackAlerts);
        internal static void RecordSuppressedInfectedAlert() => System.Threading.Interlocked.Increment(ref _suppressedInfectedAlerts);
        internal static void RecordSuppressedCompletionAlert() => System.Threading.Interlocked.Increment(ref _suppressedCompletionAlerts);
        internal static void RecordSuppressedDeathVoice() => System.Threading.Interlocked.Increment(ref _suppressedDeathVoices);
        internal static void RecordSuppressedMinimapBlink() => System.Threading.Interlocked.Increment(ref _suppressedMinimapBlinks);

        /// <summary>
        /// When true (default), suppresses teammate under-attack warnings, ordinary building infection alerts,
        /// teammate unit death voices, teammate ordinary building/unit completion notifications, and teammate
        /// 2-second minimap red attack blinking in Multi-Faction mode (CommandCenter infection still alerts all).
        /// </summary>
        public static bool MuteAllyAlerts
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _muteAllyAlerts;
            }
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (_ioLock)
            {
                if (_loaded) return;
                _loaded = true;
                try
                {
                    string path = GetFilePath();
                    if (!File.Exists(path)) return;

                    foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        string line = (raw ?? string.Empty).Trim();
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                            continue;

                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;

                        string key = line.Substring(0, eq).Trim();
                        string value = line.Substring(eq + 1).Trim();
                        if (key.Equals("mute_ally_alerts", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _muteAllyAlerts = false;
                            else if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _muteAllyAlerts = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalPreferencesStore] Load failed: {ex.Message}");
                }
            }
        }

        public static void SetMuteAllyAlerts(bool mute)
        {
            EnsureLoaded();
            if (_muteAllyAlerts == mute) return;
            _muteAllyAlerts = mute;
            Save();
            ModLogger.Info($"[LocalPreferencesStore] MuteAllyAlerts set to {mute} (local player P{CommandInterceptor.LocalPlayerId}).");
        }

        public static bool ToggleMuteAllyAlerts()
        {
            bool next = !MuteAllyAlerts;
            SetMuteAllyAlerts(next);
            return next;
        }

        /// <summary>
        /// Pure read-only check whether local alerts/voices/blinks for <paramref name="entity"/> should be suppressed.
        /// Never mutates FactionOwnershipTracker state so asymmetric toggle settings across peers remain 100% lockstep-safe.
        /// </summary>
        public static bool ShouldMuteAllyEntity(DXEntity entity, bool keepCommandCenter = false)
        {
            if (entity == null || !CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized || !MuteAllyAlerts)
                return false;

            if (keepCommandCenter && GameBridge.IsCommandCenter(entity))
                return false;

            byte owner = FactionOwnershipTracker.PeekOwnerReadOnly(entity);
            return owner >= 1 && owner <= 3 && owner != CommandInterceptor.LocalPlayerId;
        }

        private static void Save()
        {
            lock (_ioLock)
            {
                try
                {
                    string path = GetFilePath();
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var sb = new StringBuilder();
                    sb.AppendLine("# TABCoopMod local player preferences");
                    sb.AppendLine("mute_ally_alerts=" + (_muteAllyAlerts ? "1" : "0"));
                    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalPreferencesStore] Save failed: {ex.Message}");
                }
            }
        }

        private static string GetFilePath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "My Games",
                "They Are Billions",
                "TABCoopMod_Prefs.txt");
        }
    }
}
