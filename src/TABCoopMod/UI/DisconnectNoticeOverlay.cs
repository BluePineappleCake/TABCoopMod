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
    /// Non-blocking HUD alert displayed mid-game when a teammate disconnects.
    /// Does not transfer ownership; allows Host to pause &amp; wait for Steam Join-Game
    /// reconnect, Save &amp; Exit cleanly, or dismiss the alert while keeping the slot reserved.
    /// </summary>
    public static class DisconnectNoticeOverlay
    {
        private const int ZBase = 2147483602;

        private static DXObject _attachedParent;
        private static DXTextObject _panelBg;
        private static DXTextObject _lblMessage;
        private static DXButton _btnPause;
        private static DXButton _btnSaveExit;
        private static DXButton _btnHide;
        private static float _lastUnit = -1f;
        private static double _lastRefreshTicks = -1000.0;
        private static bool _lastBuiltHost;

        public static bool IsVisible => _panelBg != null && _panelBg.Visible;

        public static void Reset()
        {
            Destroy();
            _lastUnit = -1f;
            _lastRefreshTicks = -1000.0;
        }

        public static void Tick()
        {
            bool shouldShow = CoopSessionManager.IsSessionActive
                && CoopSessionManager.HasDisconnectAlert
                && !CoopSessionManager.DisconnectAlertDismissed
                && !LockstepClock.LoadingLevel
                && !GameBridge.IsGameLoading()
                && !GameBridge.IsLevelEnded()
                && GameBridge.CurrentLevelState != null;

            if (!shouldShow)
            {
                if (_panelBg != null) Destroy();
                return;
            }

            var grid = DXIsometricGridObject.Current;
            if (grid == null)
            {
                if (_panelBg != null) Destroy();
                return;
            }

            bool isHost = CoopSessionManager.Transport != null && CoopSessionManager.Transport.IsHost;
            float u = CoopHudSettings.GetEffectiveUnit();
            bool needRebuild = _panelBg == null
                || !ReferenceEquals(_attachedParent, grid)
                || Math.Abs(_lastUnit - u) > 0.02f
                || _lastBuiltHost != isHost;

            double now = DXHelper_Environment.Ticks;
            if (!needRebuild && now - _lastRefreshTicks < 180.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            if (needRebuild)
            {
                Destroy();
                Build(grid, u, isHost);
            }

            RefreshTexts(isHost);
        }

        private static void Build(DXObject grid, float u, bool isHost)
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                _attachedParent = grid;
                _lastUnit = u;
                _lastBuiltHost = isHost;

                float x = 10f * u;
                float y = 68f * u;
                float w = 468f * u;
                float h = (isHost ? 86f : 76f) * u;

                _panelBg = MakeBox(
                    x, y, w, h,
                    9f * u, FontStyle.Regular,
                    Color.Transparent, ContentAlignment.TopLeft,
                    Color.FromArgb(232, 34, 18, 16), Color.OrangeRed, 1.8f, ZBase,
                    clickable: false);
                _panelBg.Text = " ";
                grid.AddObject(_panelBg);

                _lblMessage = MakeBox(
                    x + 10f * u, y + 6f * u, w - 20f * u, 38f * u,
                    9f * u, FontStyle.Bold,
                    Color.FromArgb(255, 255, 210, 140), ContentAlignment.MiddleLeft,
                    Color.Transparent, Color.Transparent, 0f, ZBase + 1,
                    clickable: false);
                grid.AddObject(_lblMessage);

                if (isHost)
                {
                    float by = y + 48f * u;
                    float bh = 28f * u;

                    _btnPause = NativeHudButton.Create(
                        grid, new RectangleF(x + 10f * u, by, 152f * u, bh),
                        L.T("⏸ Pause & wait for reconnect", "⏸ Pause & wait for reconnect", "⏸ Pausieren und auf Reconnect warten"), ZBase + 2,
                        () => CoopSessionManager.TogglePauseForDisconnectWait());

                    _btnSaveExit = NativeHudButton.Create(
                        grid, new RectangleF(x + 170f * u, by, 138f * u, bh),
                        L.T("Save & Quit", "Save & Quit", "Speichern und beenden"), ZBase + 2,
                        () => CoopSessionManager.HostSaveAndExitFromAlert());

                    _btnHide = NativeHudButton.Create(
                        grid, new RectangleF(x + 316f * u, by, 142f * u, bh),
                        L.T("Hide notice (keep slot)", "Hide notice (keep slot)", "Hinweis ausblenden (Platz reservieren)"), ZBase + 2,
                        () =>
                        {
                            CoopSessionManager.DismissDisconnectAlert();
                            Destroy();
                        });
                }
                else
                {
                    _btnHide = NativeHudButton.Create(
                        grid, new RectangleF(x + w - 134f * u, y + 44f * u, 124f * u, 24f * u),
                        L.T("Hide notice", "Hide notice", "Hinweis ausblenden"), ZBase + 2,
                        () =>
                        {
                            CoopSessionManager.DismissDisconnectAlert();
                            Destroy();
                        });
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[DisconnectOverlay] Build failed: {ex.Message}");
                Destroy();
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void RefreshTexts(bool isHost)
        {
            if (_lblMessage == null) return;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                byte slot = CoopSessionManager.DisconnectAlertSlot;
                string name = CoopSessionManager.DisconnectAlertPlayerName;
                if (string.IsNullOrEmpty(name)) name = $"Player {slot}";
                string colorTag = GetSlotColorName(slot);

                if (isHost)
                {
                    string msg = L.T(
                        $"⚠ {name} (P{slot}·{colorTag}) disconnected (base/units kept as is)\nYou can pause and wait for them to rejoin via Steam 'Join Game', or save and quit.",
                        $"⚠ {name} (P{slot}·{colorTag}) disconnected (base/units kept as is)\nYou can pause and wait for them to rejoin via Steam 'Join Game', or save and quit.",
                        $"⚠ {name} (P{slot}·{colorTag}) ist getrennt (Basis und Einheiten bleiben erhalten).\nDu kannst pausieren und auf den Reconnect über Steam „Spiel beitreten“ warten oder speichern und beenden.");
                    if (!string.Equals(_lblMessage.Text, msg, StringComparison.Ordinal))
                        _lblMessage.Text = msg;

                    if (_btnPause != null)
                    {
                        bool paused = LockstepClock.PausedBySession || (DXGame.Current != null && DXGame.Current.Paused);
                        string pauseLabel = paused
                            ? L.T("▶ Continue", "▶ Continue", "▶ Fortsetzen")
                            : L.T("⏸ Pause & wait for reconnect", "⏸ Pause & wait for reconnect", "⏸ Pausieren und auf Reconnect warten");
                        UpdateButtonVisual(_btnPause, pauseLabel, paused);
                    }
                }
                else
                {
                    string msg = L.T(
                        $"⚠ {name} (P{slot}·{colorTag}) disconnected (base kept)\nWaiting for the host to pause for a Steam reconnect or save and quit.",
                        $"⚠ {name} (P{slot}·{colorTag}) disconnected (base kept)\nWaiting for the host to pause for a Steam reconnect or save and quit.",
                        $"⚠ {name} (P{slot}·{colorTag}) ist getrennt (Basis bleibt erhalten).\nWarte darauf, dass der Host für den Steam-Reconnect pausiert oder speichert und beendet.");
                    if (!string.Equals(_lblMessage.Text, msg, StringComparison.Ordinal))
                        _lblMessage.Text = msg;
                }
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static string GetSlotColorName(byte slot)
        {
            switch (slot)
            {
                case 1: return L.T("Blue", "Blue", "Blau");
                case 2: return L.T("Green", "Green", "Grün");
                case 3: return L.T("Orange", "Orange", "Orange");
                default: return L.T("Co-op", "Co-op", "Koop");
            }
        }

        private static void UpdateButtonVisual(DXButton btn, string text, bool paused)
        {
            NativeHudButton.SetText(btn, text);
            NativeHudButton.SetHue(btn, paused ? -30 : 0);
        }

        private static DXTextObject MakeBox(
            float x, float y, float w, float h,
            float fontSize, FontStyle style,
            Color fg, ContentAlignment align,
            Color bg, Color border, float borderW, int z,
            bool clickable)
        {
            var t = new DXTextObject
            {
                Z = z,
                InheritImageAttributes = false,
                MouseClickInteractionEnabled = clickable
            };
            t.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            t.State.Area = new RectangleF(x, y, w, h);
            t.TextRenderer.Font = new Font("Microsoft YaHei", Math.Max(8f, fontSize), style);
            t.TextRenderer.TextAlign = align;
            t.TextRenderer.ColorText = fg;
            t.TextRenderer.ColorBackground = bg;
            t.TextRenderer.ColorAreaBorder = border;
            t.TextRenderer.AreaBorderWidth = borderW;
            t.TextRenderer.MakeTransparent = bg == Color.Transparent;
            t.Text = string.Empty;
            return t;
        }

        private static void Destroy()
        {
            LockstepClock.EnterVisualVfxContext();
            try
            {
                TryRemove(ref _btnPause);
                TryRemove(ref _btnSaveExit);
                TryRemove(ref _btnHide);
                TryRemove(ref _lblMessage);
                TryRemove(ref _panelBg);
                _attachedParent = null;
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void TryRemove(ref DXTextObject obj)
        {
            if (obj == null) return;
            try { obj.RemoveFromParent(); } catch { }
            obj = null;
        }

        private static void TryRemove(ref DXButton button)
        {
            if (button == null) return;
            NativeHudButton.Remove(button);
            button = null;
        }
    }
}
