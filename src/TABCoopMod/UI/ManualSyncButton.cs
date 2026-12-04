using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Small in-game HUD button for manual co-op resync.
    /// Host click -> export/broadcast a fresh snapshot.
    /// Client click -> ask Host to broadcast a fresh snapshot.
    /// The F9 hotkey mirrors this button.
    /// </summary>
    public static class ManualSyncButton
    {
        private const int Z = 2147483600;
        private static DXButton _button;
        private static DXObject _parent;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;

        public static void Tick()
        {
            bool visible = CoopSessionManager.IsSessionActive
                && CoopSessionManager.IsInSyncedLevel
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && (DXGame.Current?.IAIterationInt ?? 0) > 0
                && GameBridge.CurrentLevelState != null;

            if (!visible)
            {
                Destroy();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                Destroy();
                return;
            }

            float u = CoopHudSettings.GetEffectiveUnit();
            bool unitChanged = Math.Abs(_lastUnit - u) > 0.02f;

            double now = DXHelper_Environment.Ticks;
            if (!unitChanged && _button != null && ReferenceEquals(_parent, grid)
                && now - _lastRefreshTicks < 200.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            if (_button == null || !ReferenceEquals(_parent, grid) || unitChanged)
            {
                Destroy();
                Build(grid);
            }

            if (_button != null)
            {
                _button.Visible = true;
                UpdateArea();
            }
        }

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
        }

        private static void Build(DXObject grid)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _parent = grid;

                float u = CoopHudSettings.GetEffectiveUnit();
                _lastUnit = u;
                _button = NativeHudButton.Create(
                    grid,
                    new RectangleF(10f * u, 38f * u, 180f * u, 24f * u),
                    L.T("Manual Sync (F9)", "Manual Sync (F9)", "Manueller Sync (F9)"),
                    Z,
                    () => CoopSessionManager.RequestManualResync());
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[ManualSyncButton] Build failed: {ex.Message}");
                _button = null;
                _parent = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void UpdateArea()
        {
            if (_button == null) return;
            float u = CoopHudSettings.GetEffectiveUnit();
            // Top-left, directly under the perf HUD (HUD is 24u tall at y=8u).
            NativeHudButton.SetArea(_button, new RectangleF(10f * u, 38f * u, 180f * u, 24f * u));
        }

        private static void Destroy()
        {
            if (_button != null)
            {
                NativeHudButton.Remove(_button);
                _button = null;
            }
            _parent = null;
        }
    }
}
