using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using DXVision;
using DXVision.GUI;
using Steamworks;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Native ZXWindow-based RTS Waiting Room UI for Archon Mode Co-op.
    /// Supports Entry view (Create Steam/Loopback room, auto-probe & join local 127.0.0.1:27099)
    /// and Room view (3-slot Archon roster with player colors & Ready state, Steam friend invite,
    /// Host single-player menu reuse for Load/New Survival/Custom Map, and Client Ready toggle).
    /// </summary>
    public static class CoopLobbyWindow
    {
        private sealed class PlayerSlotRow
        {
            public DXTextObject Background;
            public DXTextObject Swatch;
            public DXTextObject NameLabel;
            public DXTextObject RoleBadge;
            public CompactLobbyButton SwapButton;
        }

        private sealed class CompactLobbyButton : DXButton
        {
            public DXTextObject Label;
            public Color BaseBg;
            public Color HoverBg;
            public Color BaseBorder;
            public Color HoverBorder;
            public Color TextColor;
            private bool _wasIluminated;

            protected override void OnSetStyle()
            {
                base.OnSetStyle();
                if (Label == null) return;
                bool hover = Enabled && Iluminated;
                if (hover != _wasIluminated)
                {
                    _wasIluminated = hover;
                    SetDynamicText(Label, Label.Text, TextColor, hover ? HoverBorder : BaseBorder, hover ? HoverBg : BaseBg);
                }
            }
        }

        private sealed class ChaosPresetDef
        {
            public string Name;
            public int LatencyMs;
            public int JitterMs;
            public double LossRate;
        }

        private static readonly ChaosPresetDef[] ChaosPresets =
        {
            new ChaosPresetDef { Name = L.T("Light", "Light", "Leicht"), LatencyMs = 40, JitterMs = 15, LossRate = 0.01 },
            new ChaosPresetDef { Name = L.T("Normal", "Normal", "Normal"), LatencyMs = 80, JitterMs = 20, LossRate = 0.02 },
            new ChaosPresetDef { Name = L.T("Poor", "Poor", "Schlecht"), LatencyMs = 140, JitterMs = 40, LossRate = 0.05 },
            new ChaosPresetDef { Name = L.T("Severe", "Severe", "Extrem"), LatencyMs = 220, JitterMs = 80, LossRate = 0.10 }
        };

        private static readonly Color[] SlotColors =
        {
            Color.DodgerBlue,
            Color.SpringGreen,
            Color.Orange
        };

        private static readonly Color PanelBgColor = Color.FromArgb(205, 14, 19, 24);
        private static readonly Color SlotBgActiveColor = Color.FromArgb(220, 22, 30, 38);
        private static readonly Color SlotBgEmptyColor = Color.FromArgb(150, 14, 18, 22);
        private static readonly Color BorderGoldColor = Color.FromArgb(180, 168, 134, 68);
        private static readonly Color BorderDimColor = Color.FromArgb(130, 72, 86, 98);

        private static DXGUIObject _window;
        private static bool _isClosing;
        private static bool _needsRefresh;
        private static bool _subscribed;
        private static double _lastLobbyStatusRefreshTicks = -100000.0;

        // Reopen tracking when Host closes waiting room temporarily to use singleplayer menus,
        // or when players return to Main Menu from a match.
        private static bool _reopenAfterSingleplayerMenu;
        private static double _reopenCooldownUntilTicks;
        private static double _noModalSinceTicks = -1.0;

        // Non-intrusive local loopback probe state
        private static LocalProbeResult _lastProbe = new LocalProbeResult { IsOnline = false };
        private static volatile bool _probeInFlight;
        private static double _lastProbeSentTicks = -100000.0;
        private static string _entryStatusMessage = string.Empty;

        // Top identity & shared view containers
        private static DXTextObject _identityLabel;
        private static DXTextObject _connLine1;
        private static DXTextObject _connLine2;
        private static DXObject _entryView;
        private static DXObject _roomView;

        // Entry View widgets
        private static DXButton _btnCreateSteam;
        private static DXButton _btnCreateLoopback;
        private static DXTextObject _probeCardText;
        private static DXButton _btnCreateLan;
        private static DXButton _btnJoinLan;
        private static DXButton _btnJoinLast;
        private static DXTextObject _lastLanAddressText;
        private static DXTextObject _entryConnectionHintText;
        private static DXButton _btnJoinLoopback;
        private static DXButton _btnRefreshProbe;
        private static DXTextObject _entryMessageText;

        // Room View widgets
        private static DXTextObject _rosterHeaderText;
        private static readonly PlayerSlotRow[] _slots = new PlayerSlotRow[3];
        private static DXTextObject _roomStatusBanner;
        private static DXButton _btnInviteSteam;
        private static DXButton _btnHostLoadSave;
        private static DXButton _btnHostNewSurvival;
        private static DXButton _btnHostCustomMap;
        private static DXTextObject _roomSettingsPanelBg;
        private static DXTextObject _lblGameMode;
        private static DXTextObject _lblBalancePreset;
        private static DXTextObject _lblSpawnMode;
        private static DXTextObject _lblDefeatRule;
        private static DXTextObject _hostSettingsHintText;
        private static DXTextComboBox _cmbGameMode;
        private static DXTextComboBox _cmbBalancePreset;
        private static DXTextComboBox _cmbSpawnMode;
        private static DXTextComboBox _cmbDefeatRule;
        private static bool _suppressComboEvents;
        private static bool _comboThemeApplied;
        private static System.Reflection.FieldInfo _comboTextField;
        private static DXButton _btnDisbandRoom;
        private static DXButton _btnClientReady;
        private static DXTextObject _clientHintText;
        private static DXButton _btnLeaveRoom;

        // Local loopback network chaos simulator panel (inside Room View)
        private static DXObject _chaosPanel;
        private static DXTextObject _chaosPanelBg;
        private static DXTextObject _chaosTitleText;
        private static CompactLobbyButton _btnChaosToggle;
        private static CompactLobbyButton _btnChaosPreset;
        private static DXTextObject _chaosLatencyText;
        private static DXTextObject _chaosJitterText;
        private static DXTextObject _chaosLossText;
        private static DXTextObject _chaosClientNoteText;
        private static readonly List<CompactLobbyButton> _chaosAdjustButtons = new List<CompactLobbyButton>();

        // LAN room recommendation notice (shown inside Room View when IsLanSession is active)
        private static DXObject _lanTipPanel;

        public static bool IsOpen => _window != null && !_isClosing;

        /// <summary>Executes an equivalent button action for automated UI verification via ControlServer.</summary>
        public static bool InvokeTestAction(string action)
        {
            switch ((action ?? string.Empty).ToLowerInvariant())
            {
                case "host_loopback":
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                    return true;
                case "join_loopback":
                    JoinLocalRoomClicked();
                    return true;
                case "host_lan":
                    CoopSessionManager.StartHostSession(useLoopback: true, lanPort: LocalTcpLoopbackTransport.DefaultPort);
                    RefreshUI();
                    return true;
                case "join_lan":
                    CoopSessionManager.JoinSession(
                        useLoopback: true,
                        targetAddressOrSteamId: "127.0.0.1:" + LocalTcpLoopbackTransport.DefaultPort,
                        lanMode: true);
                    RefreshUI();
                    return true;
                case "toggle_ready":
                    ClientReadyClicked();
                    return true;
                case "leave":
                    LeaveOrDisbandClicked();
                    return true;
                case "open_load_save":
                    OpenHostSingleplayerMenu(L.T("Host is choosing a save...", "Host is choosing a save...", "Der Host wählt einen Spielstand aus ..."), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
                    return true;
                case "open_new_survival":
                    OpenHostSingleplayerMenu(L.T("Host is configuring a new survival map...", "Host is configuring a new survival map...", "Der Host richtet eine neue Überlebenskarte ein ..."), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
                    return true;
                case "open_custom_map":
                    OpenHostSingleplayerMenu(L.T("Host is choosing a custom map...", "Host is choosing a custom map...", "Der Host wählt eine benutzerdefinierte Karte aus ..."), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
                    return true;
                case "swap_seat_1":
                    CoopSessionManager.RequestSeatSwap(1);
                    RefreshUI();
                    return true;
                case "swap_seat_2":
                    CoopSessionManager.RequestSeatSwap(2);
                    RefreshUI();
                    return true;
                case "swap_seat_3":
                    CoopSessionManager.RequestSeatSwap(3);
                    RefreshUI();
                    return true;
                case "toggle_balance_preset":
                    CoopSessionManager.ToggleBalancePreset();
                    RefreshUI();
                    return true;
                case "toggle_game_mode":
                    CoopSessionManager.ToggleGameMode();
                    RefreshUI();
                    return true;
                case "toggle_defeat_rule":
                    CoopSessionManager.ToggleDefeatRule();
                    RefreshUI();
                    return true;
                case "toggle_spawn_mode":
                    CoopSessionManager.ToggleSpawnMode();
                    RefreshUI();
                    return true;
                case "toggle_chaos":
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                    return true;
                case "cycle_chaos_preset":
                    CycleChaosPresetClicked();
                    return true;
                case "probe_now":
                    TriggerLocalProbeIfDue(force: true);
                    RefreshUI();
                    return true;
                default:
                    return false;
            }
        }

        public static void ShowLobbyWindow()
        {
            try
            {
                EnsureSubscribed();

                if (_window != null && !_isClosing && GameBridge.IsAnyModalOpen())
                {
                    RefreshUI();
                    return;
                }

                _window = null;
                _isClosing = false;
                _reopenAfterSingleplayerMenu = false;
                _noModalSinceTicks = -1.0;
                _entryStatusMessage = string.Empty;

                var win = GameBridge.CreateZXWindow(L.T($"Co-op Lobby {ModInfo.Tag}", $"Co-op Lobby {ModInfo.Tag}", $"Koop-Lobby {ModInfo.Tag}"), bigWindow: true);
                if (win == null)
                {
                    ModLogger.Error("[CoopLobbyWindow] CreateZXWindow returned null.");
                    return;
                }

                BuildWindowContents(win);
                _window = win;

                var closeBtn = GameBridge.AddZXWindowBottomButton(win, 2, L.T("Close Window", "Close Window", "Fenster schließen"), DXKeys.Escape, -120);
                if (closeBtn != null)
                {
                    closeBtn.Activated += _ => CloseLobbyModalOnly(null);
                }

                RefreshUI();
                TriggerLocalProbeIfDue(force: true);

                GameBridge.ShowZXWindow(win, null, animType: 0);
                GameBridge.ClearWaitCursor();
                ModLogger.Info($"[CoopLobbyWindow] Opened RTS Waiting Room (Active={CoopSessionManager.IsSessionActive}, Phase={CoopSessionManager.RoomPhase}).");
            }
            catch (Exception ex)
            {
                ModLogger.Error("[CoopLobbyWindow] Failed to show waiting room", ex);
            }
        }

        /// <summary>Called on Main Menu completion after boot or ReturnToMainMenu.</summary>
        public static void OnMainMenuLoadComplete()
        {
            if (CoopSessionManager.ShouldOpenLobbyOnMainMenu || CoopSessionManager.IsSessionActive)
            {
                bool shouldOpen = CoopSessionManager.ShouldOpenLobbyOnMainMenu;
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = false;
                if (shouldOpen && !GameBridge.IsAnyModalOpen() && !GameBridge.IsGameLoading())
                {
                    ShowLobbyWindow();
                }
            }
        }

        /// <summary>Called when a join attempt is rejected after returning to entry view.</summary>
        public static void NotifyEntryError(string message)
        {
            _entryStatusMessage = message ?? string.Empty;
            if (_window != null && !_isClosing)
                RefreshUI();
        }

        /// <summary>Clears stale lobby window reference when a level load resets the scene.</summary>
        internal static void ClearStaleWindowOnLevelEnter()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            _window = null;
            _isClosing = false;
        }

        /// <summary>Called from ReturnToMainMenuPrefix so no dangling modal reference remains.</summary>
        public static void ForceHideWithoutStopping()
        {
            _reopenAfterSingleplayerMenu = false;
            _noModalSinceTicks = -1.0;
            if (_window != null && !_isClosing)
            {
                _isClosing = true;
                var w = _window;
                _window = null;
                GameBridge.CloseZXWindow(w, () => { _isClosing = false; });
            }
        }

        /// <summary>Called globally once per frame from CoopSessionManager.OnFrameTick.</summary>
        public static void Tick()
        {
            try
            {
                if (_window != null && !_isClosing)
                {
                    if (!GameBridge.IsGameLoading() && DXGame.Current != null && DXGame.Current.CursorLocked)
                    {
                        GameBridge.ClearWaitCursor();
                    }
                    if (!CoopSessionManager.IsSessionActive)
                    {
                        TriggerLocalProbeIfDue(force: false);
                    }
                    else
                    {
                        double nowLobby = DXHelper_Environment.Ticks;
                        double refreshIntervalMs = CoopSessionManager.IsClientReceivingSnapshot ? 250.0 : 700.0;
                        if (nowLobby - _lastLobbyStatusRefreshTicks >= refreshIntervalMs || nowLobby < _lastLobbyStatusRefreshTicks)
                        {
                            _lastLobbyStatusRefreshTicks = nowLobby;
                            _needsRefresh = true;
                        }
                    }
                    if (_needsRefresh)
                    {
                        _needsRefresh = false;
                        RefreshUI();
                    }
                    return;
                }

                if (_reopenAfterSingleplayerMenu)
                {
                    if (GameBridge.IsGameLoading() || GameBridge.CurrentLevelState != null)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    double now = DXHelper_Environment.Ticks;
                    if (now < _reopenCooldownUntilTicks) return;

                    if (GameBridge.IsAnyModalOpen() || !GameBridge.IsOnMainMenu())
                    {
                        _noModalSinceTicks = -1.0;
                        return;
                    }

                    if (_noModalSinceTicks < 0.0)
                    {
                        _noModalSinceTicks = now;
                        return;
                    }

                    // Wait 950ms with no active modal (filters transition fade gaps between nested menus like SaveName InputBox -> New Survival Config).
                    if (now - _noModalSinceTicks >= 950.0)
                    {
                        _reopenAfterSingleplayerMenu = false;
                        _noModalSinceTicks = -1.0;
                        if (CoopSessionManager.IsSessionActive && CoopSessionManager.Transport.IsHost)
                        {
                            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                        }
                        ShowLobbyWindow();
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[CoopLobbyWindow] Tick warning: {ex.Message}");
            }
        }

        public static void HandleSteamInviteAccepted(string lobbyId)
        {
            if (string.IsNullOrEmpty(lobbyId)) return;
            try
            {
                // Consume the pending invite ID immediately so CoopSessionManager.TryHandlePendingSteamInvite()
                // does not join the exact same lobby a second time on the next frame.
                SteamP2PTransport.ConsumePendingInviteLobbyId();
                ModLogger.Info($"[CoopLobbyWindow] Handling Steam Invite for Lobby {lobbyId}...");
                if (GameBridge.CurrentLevelState != null)
                {
                    CoopSessionManager.StopSession();
                    CoopSessionManager.JoinSession(false, lobbyId);
                    CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                    GameBridge.ReturnToMainMenu();
                    return;
                }

                CoopSessionManager.JoinSession(false, lobbyId);
                CoopSessionManager.ShouldOpenLobbyOnMainMenu = true;
                if (GameBridge.IsOnMainMenu())
                {
                    ShowLobbyWindow();
                }
            }
            catch (Exception ex)
            {
                ModLogger.Error($"[CoopLobbyWindow] HandleSteamInviteAccepted({lobbyId}) failed", ex);
            }
        }

        private static void EnsureSubscribed()
        {
            if (_subscribed) return;
            _subscribed = true;
            CoopSessionManager.LobbyStateChanged += () => { _needsRefresh = true; };
        }

        private static void DismissOpenComboDropdowns()
        {
            try { _cmbGameMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbBalancePreset?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
            try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
        }

        private static void CloseLobbyModalOnly(Action onClosed)
        {
            DismissOpenComboDropdowns();
            if (_window == null)
            {
                onClosed?.Invoke();
                return;
            }
            if (_isClosing) return;

            _isClosing = true;
            var w = _window;
            _window = null;
            GameBridge.CloseZXWindow(w, () =>
            {
                _isClosing = false;
                onClosed?.Invoke();
            });
        }

        private static void BuildWindowContents(DXGUIObject win)
        {
            var content = GameBridge.GetZXWindowContent(win);
            if (content == null) return;

            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            float cw = content.Width > 50f ? content.Width : 1020f * u;
            float ch = content.Height > 50f ? content.Height : 540f * u;
            ModLogger.Info($"[CoopLobbyWindow] Layout OContent size: {cw:F1}x{ch:F1} (Unit={u:F3})");

            // All children inside OContent use parent-relative coordinates (never AreaInPixels!).
            _identityLabel = CreateTextBox(0f, 0f, cw, 22f * u, 11f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_identityLabel);

            _connLine1 = CreateTextBox(0f, 22f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine1);

            _connLine2 = CreateTextBox(0f, 40f * u, cw, 18f * u, 9.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            content.AddObject(_connLine2);

            var divider = CreateSolidBox(0f, 60f * u, cw, Math.Max(1f, 2f * u), BorderGoldColor, Color.Transparent, 0f);
            content.AddObject(divider);

            float bodyY = 66f * u;
            float bodyH = ch - bodyY;
            float gap = 28f * u;
            float leftW = cw * 0.54f;
            float rightX = leftW + gap;
            float rightW = cw - rightX;

            _entryView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_entryView);

            _roomView = new DXObject
            {
                X = 0f,
                Y = bodyY,
                Width = cw,
                Height = bodyH
            };
            content.AddObject(_roomView);

            BuildEntryView(leftW, rightX, rightW, bodyH, u);
            BuildRoomView(leftW, rightX, rightW, bodyH, u);
        }

        private static void BuildEntryView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            var leftTitle = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            leftTitle.Text = L.T("Create Co-op Room (Host)", "Create Co-op Room (Host)", "Koop-Raum erstellen (Host)");
            _entryView.AddObject(leftTitle);

            float padLeft = 10f * u;
            _btnCreateSteam = CreateNativeButton(L.T("Create Steam Room", "Create Steam Room", "Steam-Raum erstellen"), padLeft, 40f * u, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: false);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = L.T($"Failed to create Steam room: {ex.Message}", $"Failed to create Steam room: {ex.Message}", $"Steam-Raum konnte nicht erstellt werden: {ex.Message}");
                    CoopSessionManager.StopSession();
                    RefreshUI();
                    if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ControlEnabled)
                    {
                        try
                        {
                            GameBridge.ShowAlertMessageBox(L.T("Could not create Steam room", "Could not create Steam room", "Steam-Raum konnte nicht erstellt werden"), ex.Message);
                        }
                        catch { }
                    }
                }
            });
            _entryView.AddObject(_btnCreateSteam);

            float secondBtnY = 40f * u + _btnCreateSteam.Height + 18f * u;
            _btnCreateLoopback = CreateNativeButton(L.T("Local Test Room", "Local Test Room", "Lokalen Testraum erstellen"), padLeft, secondBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = L.T($"Failed to start on port 27099 (a host may already be running): {ex.Message}", $"Failed to start on port 27099 (a host may already be running): {ex.Message}", $"Start auf Port 27099 fehlgeschlagen (möglicherweise läuft bereits ein Host): {ex.Message}");
                    CoopSessionManager.StopSession();
                    RefreshUI();
                }
            });
            _entryView.AddObject(_btnCreateLoopback);

            // LAN / frp TCP room (same wire protocol, host listens on 0.0.0.0).
            float lanBtnY = secondBtnY + _btnCreateLoopback.Height + 18f * u;
            _btnCreateLan = CreateNativeButton(L.T("Create LAN Room", "Create LAN Room", "LAN-Raum erstellen"), padLeft, lanBtnY, 0, CreateLanRoomClicked);
            _entryView.AddObject(_btnCreateLan);

            float lanJoinY = lanBtnY + _btnCreateLan.Height + 22f * u;
            _btnJoinLan = CreateNativeButton(L.T("Join LAN Room", "Join LAN Room", "LAN-Raum beitreten"), padLeft, lanJoinY, -30, JoinLanRoomClicked);
            _entryView.AddObject(_btnJoinLan);

            float lastBtnX = padLeft + Math.Max(190f * u, _btnJoinLan.Width + 8f * u);
            float maxLastBtnX = leftW - 110f * u;
            if (lastBtnX > maxLastBtnX)
                lastBtnX = Math.Max(padLeft + 170f * u, maxLastBtnX);
            _btnJoinLast = CreateNativeButton(L.T("Join Last", "Join Last", "Letztem Raum beitreten"), lastBtnX, lanJoinY, 0, JoinLastLanRoomClicked, smallFont: true);
            _entryView.AddObject(_btnJoinLast);

            _lastLanAddressText = CreateTextBox(padLeft, lanJoinY + _btnJoinLan.Height + 6f * u, leftW - padLeft * 2f, 18f * u,
                9f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_lastLanAddressText);

            _entryConnectionHintText = CreateTextBox(padLeft, _lastLanAddressText.Y + _lastLanAddressText.Height + 5f * u,
                leftW - padLeft * 2f, 54f * u, 8.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.TopLeft, PanelBgColor, BorderDimColor, 1f);
            _entryConnectionHintText.Text = L.T(
                "Recommended: Steam invites for playing with friends. Use LAN only on a physical LAN; Local Test is for multiple game instances on this PC.",
                "Recommended: Steam invites for playing with friends. Use LAN only on a physical LAN; Local Test is for multiple game instances on this PC.",
                "Für das Spielen mit Freunden empfehlen wir Steam-Einladungen. LAN ist für ein echtes lokales Netzwerk gedacht; der lokale Test ist für mehrere Spielinstanzen auf diesem PC.");
            _entryView.AddObject(_entryConnectionHintText);

            // Right column: Probe & Join
            var rightTitle = CreateTextBox(rightX, 0f, rightW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightTitle.Text = L.T("Join Existing Room (Client)", "Join Existing Room (Client)", "Bestehendem Raum beitreten (Client)");
            _entryView.AddObject(rightTitle);

            _probeCardText = CreateTextBox(rightX, 40f * u, rightW, 96f * u, 10.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1.5f);
            _entryView.AddObject(_probeCardText);

            float joinBtnY = _probeCardText.Y + _probeCardText.Height + 14f * u;
            _btnJoinLoopback = CreateNativeButton(L.T("Join Local Room", "Join Local Room", "Lokalen Raum beitreten"), rightX, joinBtnY, -30, JoinLocalRoomClicked);
            _entryView.AddObject(_btnJoinLoopback);

            float refreshBtnY = joinBtnY + _btnJoinLoopback.Height + 10f * u;
            _btnRefreshProbe = CreateNativeButton(L.T("Refresh Scan", "Refresh Scan", "Lokale Suche aktualisieren"), rightX, refreshBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                TriggerLocalProbeIfDue(force: true);
                RefreshUI();
            }, smallFont: true);
            _entryView.AddObject(_btnRefreshProbe);

            float tipY = refreshBtnY + _btnRefreshProbe.Height + 14f * u;
            var joinTip = CreateTextBox(rightX, tipY, rightW, 46f * u, 10f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            joinTip.Text = L.T("  Steam friends:\n  Accepting an invite puts you in the lobby automatically.", "  Steam friends:\n  Accepting an invite puts you in the lobby automatically.", "  Steam-Freunde:\n  Nach Annahme der Einladung wirst du automatisch in die Lobby gebracht.");
            _entryView.AddObject(joinTip);

            _entryMessageText = CreateTextBox(0f, bodyH - 32f * u, rightX + rightW, 28f * u,
                10.5f * u, FontStyle.Bold, Color.OrangeRed, ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_entryMessageText);
        }

        private static void BuildRoomView(float leftW, float rightX, float rightW, float bodyH, float u)
        {
            _rosterHeaderText = CreateTextBox(0f, 0f, leftW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _roomView.AddObject(_rosterHeaderText);

            float slotY = 34f * u;
            float slotH = 50f * u;
            float slotGap = 8f * u;

            for (int i = 0; i < 3; i++)
            {
                float y = slotY + i * (slotH + slotGap);
                var bg = CreateSolidBox(0f, y, leftW, slotH, SlotBgEmptyColor, BorderDimColor, 1.5f);
                _roomView.AddObject(bg);

                // Child coordinates are relative to bg so swatches/labels render in front of slot card bg.
                var swatch = CreateSolidBox(2f * u, 2f * u, 8f * u, slotH - 4f * u, SlotColors[i], Color.Transparent, 0f);
                bg.AddObject(swatch);

                var nameLbl = CreateTextBox(18f * u, 0f, leftW - 196f * u, slotH, 11.5f * u, FontStyle.Bold, Color.WhiteSmoke,
                    ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(nameLbl);

                var badgeLbl = CreateTextBox(leftW - 174f * u, 0f, 92f * u, slotH, 10.5f * u, FontStyle.Bold, Color.Gray,
                    ContentAlignment.MiddleRight, Color.Transparent, Color.Transparent, 0f);
                bg.AddObject(badgeLbl);

                byte targetSlot = (byte)(i + 1);
                var swapBtn = CreateCompactButton(
                    L.T("Move Here", "Move Here", "Hierher verschieben"),
                    leftW - 76f * u,
                    6f * u,
                    68f * u,
                    slotH - 12f * u,
                    9.5f * u,
                    Color.FromArgb(225, 28, 42, 58),
                    BorderDimColor,
                    Color.WhiteSmoke,
                    () => CoopSessionManager.RequestSeatSwap(targetSlot));
                bg.AddObject(swapBtn);

                _slots[i] = new PlayerSlotRow
                {
                    Background = bg,
                    Swatch = swatch,
                    NameLabel = nameLbl,
                    RoleBadge = badgeLbl,
                    SwapButton = swapBtn
                };
            }

            float bannerY = slotY + 3f * slotH + 2f * slotGap + 8f * u;
            float bannerH = 52f * u;
            _roomStatusBanner = CreateTextBox(0f, bannerY, leftW, bannerH,
                10.5f * u, FontStyle.Bold, Color.Gold, ContentAlignment.MiddleCenter, PanelBgColor, BorderGoldColor, 1.5f);
            _roomView.AddObject(_roomStatusBanner);

            float bottomPanelY = bannerY + bannerH + 8f * u;
            BuildLocalChaosPanel(leftW, bottomPanelY, bodyH, u);
            BuildLanTipPanel(leftW, bottomPanelY, bodyH, u);

            // Right column: Host & Client actions using native ZXButtonSteam + native ZXComboBox selectors
            _comboThemeApplied = false;
            var rightHeader = CreateTextBox(rightX, 0f, rightW, 22f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightHeader.Text = L.T("Room Actions", "Room Actions", "Raumaktionen");
            _roomView.AddObject(rightHeader);

            float ry = 22f * u;
            float gapY = -2f * u;

            _btnInviteSteam = CreateNativeButton(L.T("Invite Friends", "Invite Friends", "Steam-Freunde einladen"), rightX, ry, 0, InviteSteamClicked);
            _roomView.AddObject(_btnInviteSteam);

            ry += _btnInviteSteam.Height + gapY;
            _btnHostLoadSave = CreateNativeButton(L.T("Load Save...", "Load Save...", "Spielstand laden ..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("Host is choosing a save...", "Host is choosing a save...", "Der Host wählt einen Spielstand aus ..."), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
            });
            _roomView.AddObject(_btnHostLoadSave);

            ry += _btnHostLoadSave.Height + gapY;
            _btnHostNewSurvival = CreateNativeButton(L.T("New Survival...", "New Survival...", "Neues Überlebensspiel ..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("Host is configuring a new survival map...", "Host is configuring a new survival map...", "Der Host richtet eine neue Überlebenskarte ein ..."), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
            });
            _roomView.AddObject(_btnHostNewSurvival);

            ry += _btnHostNewSurvival.Height + gapY;
            _btnHostCustomMap = CreateNativeButton(L.T("Custom Map...", "Custom Map...", "Benutzerdefinierte Karte ..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("Host is choosing a custom map...", "Host is choosing a custom map...", "Der Host wählt eine benutzerdefinierte Karte aus ..."), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
            });
            _roomView.AddObject(_btnHostCustomMap);

            float leaveY = bodyH - _btnInviteSteam.Height + 2f * u;
            float settingsPadX = 8f * u;
            float colGap = 10f * u;
            float colW = (rightW - settingsPadX * 2f - colGap) * 0.5f;
            float col1X = rightX + settingsPadX;
            float col2X = col1X + colW + colGap;

            float lblH = 14f * u;
            float cmbH = 22f * u;
            float settingsTop = ry + _btnHostCustomMap.Height + 2f * u;
            float row1LblY = settingsTop + 5f * u;
            float row1CmbY = row1LblY + lblH + 2f * u;
            float row2LblY = row1CmbY + cmbH + 5f * u;
            float row2CmbY = row2LblY + lblH + 2f * u;
            float settingsH = (row2CmbY + cmbH + 6f * u) - settingsTop;

            _roomSettingsPanelBg = CreateSolidBox(rightX, settingsTop, rightW, settingsH, PanelBgColor, BorderGoldColor, 1f);
            _roomSettingsPanelBg.Z = -10;
            _roomView.AddObject(_roomSettingsPanelBg);

            _lblGameMode = CreateTextBox(col1X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblGameMode.Text = L.T("Game Mode", "Game Mode", "Spielmodus");
            _lblGameMode.Z = 5;
            _roomView.AddObject(_lblGameMode);

            _cmbGameMode = CreateNativeComboBox(
                new List<string> { L.T("Archon (Shared Base)", "Archon (Shared Base)", "Archon (gemeinsame Basis)"), L.T("Separate Bases (M4)", "Separate Bases (M4)", "Getrennte Basen (M4)") },
                CoopSessionManager.GameMode == CoopGameMode.MultiFaction ? 1 : 0,
                col1X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetGameMode(idx == 1 ? CoopGameMode.MultiFaction : CoopGameMode.Archon);
                    RefreshUI();
                });
            _cmbGameMode.Z = 10;
            _roomView.AddObject(_cmbGameMode);

            _lblBalancePreset = CreateTextBox(col2X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblBalancePreset.Text = L.T("Preset", "Preset", "Voreinstellung");
            _lblBalancePreset.Z = 5;
            _roomView.AddObject(_lblBalancePreset);

            _cmbBalancePreset = CreateNativeComboBox(
                new List<string> { L.T("Co-op Balanced", "Co-op Balanced", "Koop-Balance"), L.T("Co-op Balanced+", "Co-op Balanced+", "Koop-Balance+"), L.T("Vanilla", "Vanilla", "Original") },
                PresetToComboIndex(CoopSessionManager.BalancePreset),
                col2X, row1CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetBalancePreset(ComboIndexToPreset(idx));
                    RefreshUI();
                });
            _cmbBalancePreset.Z = 10;
            _roomView.AddObject(_cmbBalancePreset);

            _lblSpawnMode = CreateTextBox(col1X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightCyan,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblSpawnMode.Text = L.T("Spawn Layout", "Spawn Layout", "Startaufstellung");
            _lblSpawnMode.Z = 5;
            _roomView.AddObject(_lblSpawnMode);

            _cmbSpawnMode = CreateNativeComboBox(
                new List<string> { L.T("Separated (Symmetric)", "Separated (Symmetric)", "Getrennt (symmetrisch)"), L.T("Clustered (Shared Grid)", "Clustered (Shared Grid)", "Zusammengelegt (gemeinsames Stromnetz)") },
                CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0,
                col1X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetSpawnMode(idx == 1 ? MultiFactionSpawnMode.Clustered : MultiFactionSpawnMode.Separated);
                    RefreshUI();
                });
            _cmbSpawnMode.Z = 10;
            _roomView.AddObject(_cmbSpawnMode);

            _lblDefeatRule = CreateTextBox(col2X, row2LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.LightSkyBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblDefeatRule.Text = L.T("Defeat Rule", "Defeat Rule", "Niederlagenregel");
            _lblDefeatRule.Z = 5;
            _roomView.AddObject(_lblDefeatRule);

            _cmbDefeatRule = CreateNativeComboBox(
                new List<string> { L.T("Exile Handover (All Lost)", "Exile Handover (All Lost)", "Exil-Übergabe (Niederlage bei Verlust aller Basen)"), L.T("Shared Fate (One Lost)", "Shared Fate (One Lost)", "Gemeinsames Schicksal (Niederlage bei Verlust einer Basis)") },
                CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0,
                col2X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetDefeatRule(idx == 1 ? MultiFactionDefeatRule.AnyBaseLost : MultiFactionDefeatRule.AllBasesLost);
                    RefreshUI();
                });
            _cmbDefeatRule.Z = 10;
            _roomView.AddObject(_cmbDefeatRule);

            float settingsHintY = settingsTop + settingsH + 4f * u;
            float settingsHintH = Math.Max(0f, leaveY - settingsHintY - 4f * u);
            _hostSettingsHintText = CreateTextBox(rightX, settingsHintY, rightW, settingsHintH,
                8.5f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.TopLeft,
                PanelBgColor, BorderDimColor, 1f);
            _hostSettingsHintText.Visible = false;
            _roomView.AddObject(_hostSettingsHintText);

            _btnDisbandRoom = CreateNativeButton(L.T("Disband Room", "Disband Room", "Raum auflösen"), rightX, leaveY, -120, LeaveOrDisbandClicked);
            _roomView.AddObject(_btnDisbandRoom);

            // Client controls share the right column when !IsHost
            _btnClientReady = CreateNativeButton(L.T("Ready Up", "Ready Up", "Bereit melden"), rightX, 40f * u, -30, ClientReadyClicked);
            _roomView.AddObject(_btnClientReady);

            float hintY = 40f * u + _btnClientReady.Height + 16f * u;
            _clientHintText = CreateTextBox(rightX, hintY, rightW, 170f * u, 10.5f * u, FontStyle.Regular, Color.LightGray,
                ContentAlignment.MiddleLeft, PanelBgColor, BorderDimColor, 1f);
            _roomView.AddObject(_clientHintText);

            _btnLeaveRoom = CreateNativeButton(L.T("Leave Room", "Leave Room", "Raum verlassen"), rightX, leaveY, -120, LeaveOrDisbandClicked);
            _roomView.AddObject(_btnLeaveRoom);
        }

        private static void BuildLocalChaosPanel(float leftW, float panelY, float bodyH, float u)
        {
            _chaosAdjustButtons.Clear();
            float chaosH = Math.Max(112f * u, bodyH - panelY - 4f * u);
            _chaosPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = chaosH
            };
            _roomView.AddObject(_chaosPanel);

            _chaosPanelBg = CreateSolidBox(0f, 0f, leftW, chaosH, PanelBgColor, BorderDimColor, 1.5f);
            _chaosPanel.AddObject(_chaosPanelBg);

            _chaosTitleText = CreateTextBox(10f * u, 7f * u, 192f * u, 24f * u, 10f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosTitleText.Text = L.T("Network Chaos Sim (Local Test)", "Network Chaos Sim (Local Test)", "Netzwerksimulation (lokaler Test)");
            _chaosPanelBg.AddObject(_chaosTitleText);

            _btnChaosToggle = CreateCompactButton(L.T("Sim: Off", "Sim: Off", "Simulation: Aus"), 206f * u, 7f * u, 90f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 32, 38, 46), BorderDimColor, Color.Silver, () =>
                {
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                });
            _chaosPanelBg.AddObject(_btnChaosToggle);

            float presetX = 301f * u;
            _btnChaosPreset = CreateCompactButton(L.T("Preset: Normal", "Preset: Normal", "Voreinstellung: Normal"), presetX, 7f * u, leftW - presetX - 9f * u, 24f * u, 9.5f * u,
                Color.FromArgb(220, 26, 36, 48), BorderGoldColor, Color.Khaki, CycleChaosPresetClicked);
            _chaosPanelBg.AddObject(_btnChaosPreset);

            float row1Y = 36f * u;
            float row2Y = 63f * u;
            float row3Y = 90f * u;
            float labelW = 190f * u;
            float rowH = 23f * u;

            _chaosLatencyText = CreateTextBox(12f * u, row1Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLatencyText);

            _chaosJitterText = CreateTextBox(12f * u, row2Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosJitterText);

            _chaosLossText = CreateTextBox(12f * u, row3Y, labelW, rowH, 9.5f * u, FontStyle.Regular, Color.WhiteSmoke,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _chaosPanelBg.AddObject(_chaosLossText);

            float btnStartX = 206f * u;
            float btnW = 44f * u;
            float btnGap = 4f * u;
            float btnH = 22f * u;

            AddChaosStepRow(row1Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-50", -50), ("-10", -10), ("+10", 10), ("+50", 50) },
                delta => AdjustChaosLatency(delta));

            AddChaosStepRow(row2Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-20", -20), ("-5", -5), ("+5", 5), ("+20", 20) },
                delta => AdjustChaosJitter(delta));

            AddChaosStepRow(row3Y, btnStartX, btnW, btnGap, btnH, u,
                new[] { ("-5%", -5), ("-1%", -1), ("+1%", 1), ("+5%", 5) },
                delta => AdjustChaosLossPercent(delta));

            _chaosClientNoteText = CreateTextBox(btnStartX, row1Y, leftW - btnStartX - 10f * u, row3Y + rowH - row1Y,
                9.5f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleLeft,
                Color.FromArgb(180, 18, 25, 32), BorderDimColor, 1f);
            _chaosPanelBg.AddObject(_chaosClientNoteText);
        }

        private static void BuildLanTipPanel(float leftW, float panelY, float bodyH, float u)
        {
            float tipH = Math.Max(104f * u, bodyH - panelY - 2f * u);
            _lanTipPanel = new DXObject
            {
                X = 0f,
                Y = panelY,
                Width = leftW,
                Height = tipH,
                Visible = false
            };
            _roomView.AddObject(_lanTipPanel);

            var bg = CreateSolidBox(0f, 0f, leftW, tipH, PanelBgColor, BorderGoldColor, 1.2f);
            _lanTipPanel.AddObject(bg);

            float padX = 11f * u;
            float textW = leftW - padX * 2f;

            var titleLbl = CreateTextBox(padX, 7f * u, textW, 20f * u, 9.8f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            titleLbl.Text = L.T("Connection tip: on a virtual LAN, prefer a Steam room", "Connection tip: on a virtual LAN, prefer a Steam room", "Verbindungstipp: In einem virtuellen LAN empfiehlt sich ein Steam-Raum");
            bg.AddObject(titleLbl);

            var bodyLbl = CreateTextBox(padX, 29f * u, textW, tipH - 35f * u, 9.2f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            bodyLbl.Text = L.T(
                "Unless you are on a real physical LAN or cannot reach Steam friends at all,\nit is recommended to create the room via Steam invite even on a virtual LAN:\nThe Steam channel works over virtual LANs and can use extra bandwidth to speed up resync downloads.",
                "Unless you are on a real physical LAN or cannot reach Steam friends at all,\nit is recommended to create the room via Steam invite even on a virtual LAN:\nThe Steam channel works over virtual LANs and can use extra bandwidth to speed up resync downloads.",
                "Außer bei einer echten kabelgebundenen LAN-Verbindung oder wenn Steam-Freunde gar nicht erreichbar sind,\nempfiehlt es sich auch in einem virtuellen LAN, den Raum über eine Steam-Einladung zu erstellen:\nDer Steam-Kanal funktioniert über virtuelle LANs und kann den erneuten Synchronisierungs-Download beschleunigen.");
            bg.AddObject(bodyLbl);
        }

        private static void AddChaosStepRow(
            float y, float startX, float w, float gap, float h, float u,
            (string Text, int Delta)[] steps, Action<int> onDelta)
        {
            Color bg = Color.FromArgb(230, 28, 36, 44);
            Color border = Color.FromArgb(180, 110, 130, 150);
            for (int i = 0; i < steps.Length; i++)
            {
                int d = steps[i].Delta;
                var b = CreateCompactButton(steps[i].Text, startX + i * (w + gap), y, w, h, 9f * u,
                    bg, border, Color.WhiteSmoke, () => onDelta(d));
                _chaosAdjustButtons.Add(b);
                _chaosPanelBg.AddObject(b);
            }
        }

        private static void RefreshUI()
        {
            if (_window == null || _isClosing) return;

            bool inSession = CoopSessionManager.IsSessionActive;
            RefreshHeaderAndConnections(inSession);

            _entryView.Visible = !inSession;
            _roomView.Visible = inSession;

            if (!inSession)
            {
                RefreshEntryView();
            }
            else
            {
                RefreshRoomView();
            }
        }

        private static void RefreshEntryView()
        {
            LanEndpointStore.EnsureLoaded();
            GameBridge.SetZXButtonSteamText(_btnCreateSteam, L.T("Create Steam Room", "Create Steam Room", "Steam-Raum erstellen"));
            GameBridge.SetZXButtonSteamHue(_btnCreateSteam, -30);
            GameBridge.SetZXButtonSteamText(_btnCreateLoopback, L.T("Local Test Room", "Local Test Room", "Lokalen Testraum erstellen"));
            GameBridge.SetZXButtonSteamText(_btnCreateLan, L.T("Create LAN Room", "Create LAN Room", "LAN-Raum erstellen"));
            GameBridge.SetZXButtonSteamText(_btnJoinLan, L.T("Join LAN Room", "Join LAN Room", "LAN-Raum beitreten"));
            GameBridge.SetZXButtonSteamText(_btnJoinLast, L.T("Join Last", "Join Last", "Letztem Raum beitreten"));

            string lastAddress = LanEndpointStore.LastJoinAddress;
            bool hasLastAddress = !string.IsNullOrWhiteSpace(lastAddress);
            if (_btnJoinLast != null)
                _btnJoinLast.Enabled = hasLastAddress;
            SetDynamicText(_lastLanAddressText,
                hasLastAddress ? L.T($"Last address: {lastAddress}", $"Last address: {lastAddress}", $"Letzte Adresse: {lastAddress}") : L.T("Last address: none", "Last address: none", "Letzte Adresse: keine"),
                textColor: hasLastAddress ? Color.LightGreen : Color.Silver);

            var probe = _lastProbe;
            if (probe != null && probe.IsOnline)
            {
                bool joinable = probe.PlayerCount < probe.MaxPlayers;
                string phaseLabel = DescribePhase((LobbyRoomPhase)probe.RoomPhase);
                SetDynamicText(
                    _probeCardText,
                    L.T($"  Local host found (127.0.0.1:27099)\n  Host: {probe.HostName}   |   Players: {probe.PlayerCount} / {probe.MaxPlayers}\n  Status: {phaseLabel}",
                        $"  Local host found (127.0.0.1:27099)\n  Host: {probe.HostName}   |   Players: {probe.PlayerCount} / {probe.MaxPlayers}\n  Status: {phaseLabel}",
                        $"  Lokaler Host gefunden (127.0.0.1:27099)\n  Host: {probe.HostName}   |   Spieler: {probe.PlayerCount} / {probe.MaxPlayers}\n  Status: {phaseLabel}"),
                    textColor: joinable ? Color.LightGreen : Color.Orange,
                    borderColor: joinable ? Color.SpringGreen : Color.OrangeRed);
                _btnJoinLoopback.Enabled = joinable;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback,
                    joinable ? L.T("Join Local Room", "Join Local Room", "Lokalen Raum beitreten") : L.T("Room Full", "Room Full", "Raum ist voll"));
                GameBridge.SetZXButtonSteamHue(_btnJoinLoopback, joinable ? -30 : 0);
            }
            else
            {
                SetDynamicText(
                    _probeCardText,
                    L.T("  No local host found (127.0.0.1:27099)\n  Click [Local Test Room] in the other window first,\n  or wait 1.5 s for auto-detection.",
                        "  No local host found (127.0.0.1:27099)\n  Click [Local Test Room] in the other window first,\n  or wait 1.5 s for auto-detection.",
                        "  Kein lokaler Host gefunden (127.0.0.1:27099)\n  Klicke zuerst im anderen Fenster auf [Lokalen Testraum erstellen]\n  oder warte 1,5 s auf die automatische Suche."),
                    textColor: Color.Silver,
                    borderColor: BorderDimColor);
                _btnJoinLoopback.Enabled = false;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback, L.T("No Host Found", "No Host Found", "Noch kein Host gefunden"));
                GameBridge.SetZXButtonSteamHue(_btnJoinLoopback, 0);
            }

            SetDynamicText(_entryMessageText, _entryStatusMessage ?? string.Empty);
        }

        private static void RefreshRoomView()
        {
            bool isHost = CoopSessionManager.Transport.IsHost;
            byte localId = CoopSessionManager.Transport.LocalPlayerId;
            var peers = CoopSessionManager.GetEffectivePeers();

            bool isMultiFaction = CoopSessionManager.GameMode == CoopGameMode.MultiFaction;
            string modeTitle = isMultiFaction
                ? L.T("Separate Bases Co-op (M4)", "Separate Bases Co-op (M4)", "Koop mit getrennten Basen (M4)")
                : L.T("Archon Mode (Shared Base)", "Archon Mode (Shared Base)", "Archon-Modus (gemeinsame Basis)");
            SetDynamicText(_rosterHeaderText, L.T($"Room Members ({peers.Count} / 3) — {modeTitle}", $"Room Members ({peers.Count} / 3) — {modeTitle}", $"Raummitglieder ({peers.Count} / 3) — {modeTitle}"));

            byte localSlot = CoopSessionManager.GetFactionSlotForTransportId(localId);
            bool canSwapSeat = CoopSessionManager.IsSessionActive
                && !CoopSessionManager.IsInSyncedLevel
                && CoopSessionManager.RoomPhase == LobbyRoomPhase.InLobby
                && localId != 0;

            for (int i = 0; i < 3; i++)
            {
                byte slotFactionId = (byte)(i + 1);
                PeerInfo match = null;
                foreach (var p in peers)
                {
                    if (p != null && p.EffectiveFactionSlot == slotFactionId) { match = p; break; }
                }

                var row = _slots[i];
                if (match != null)
                {
                    bool isMe = match.PlayerId == localId;
                    bool isSlotHost = match.PlayerId == 1;
                    SetSolidBoxColors(row.Background, SlotBgActiveColor, isMe ? SlotColors[i] : BorderGoldColor);
                    SetSolidBoxColors(row.Swatch, SlotColors[i], Color.Transparent);

                    SetDynamicText(row.NameLabel, L.T($"P{slotFactionId} · {match.PlayerName}{(isMe ? " (me)" : "")}", $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (me)" : "")}", $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (ich)" : "")}"),
                        textColor: Color.WhiteSmoke);

                    if (isSlotHost)
                    {
                        SetDynamicText(row.RoleBadge, L.T("★ Host", "★ Host", "★ Host"), textColor: Color.Gold);
                    }
                    else if (match.IsReady)
                    {
                        SetDynamicText(row.RoleBadge, L.T("✓ Ready", "✓ Ready", "✓ Bereit"), textColor: Color.SpringGreen);
                    }
                    else
                    {
                        SetDynamicText(row.RoleBadge, L.T("○ Not ready", "○ Not ready", "○ Nicht bereit"), textColor: Color.Orange);
                    }

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && !isMe;
                        if (row.SwapButton.Visible)
                        {
                            SetCompactButtonStyle(
                                row.SwapButton,
                                L.T("Swap", "Swap", "Tauschen"),
                                Color.FromArgb(225, 28, 42, 58),
                                Color.FromArgb(240, 46, 72, 100),
                                BorderGoldColor,
                                Color.Gold,
                                Color.WhiteSmoke);
                        }
                    }
                }
                else
                {
                    SetSolidBoxColors(row.Background, SlotBgEmptyColor, BorderDimColor);
                    SetSolidBoxColors(row.Swatch, Color.FromArgb(90, SlotColors[i]), Color.Transparent);

                    SetDynamicText(row.NameLabel, L.T($"P{slotFactionId} · Empty (waiting for player)", $"P{slotFactionId} · Empty (waiting for player)", $"P{slotFactionId} · Frei (wartet auf Spieler)"),
                        textColor: Color.DimGray);
                    SetDynamicText(row.RoleBadge, L.T("Empty", "Empty", "Frei"), textColor: Color.DimGray);

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && slotFactionId != localSlot;
                        if (row.SwapButton.Visible)
                        {
                            SetCompactButtonStyle(
                                row.SwapButton,
                                L.T("Move Here", "Move Here", "Hierher verschieben"),
                                Color.FromArgb(225, 28, 42, 58),
                                Color.FromArgb(240, 46, 72, 100),
                                BorderDimColor,
                                Color.Gold,
                                Color.LightGray);
                        }
                    }
                }
            }

            UpdateRoomBanner(isHost, peers.Count);

            _btnInviteSteam.Visible = isHost;
            _btnHostLoadSave.Visible = isHost;
            _btnHostNewSurvival.Visible = isHost;
            _btnHostCustomMap.Visible = isHost;
            if (_roomSettingsPanelBg != null) _roomSettingsPanelBg.Visible = isHost;
            if (_lblGameMode != null) _lblGameMode.Visible = isHost;
            if (_cmbGameMode != null) _cmbGameMode.Visible = isHost;
            if (_lblBalancePreset != null) _lblBalancePreset.Visible = isHost;
            if (_cmbBalancePreset != null) _cmbBalancePreset.Visible = isHost;
            if (_lblSpawnMode != null) _lblSpawnMode.Visible = isHost && isMultiFaction;
            if (_cmbSpawnMode != null) _cmbSpawnMode.Visible = isHost && isMultiFaction;
            if (_lblDefeatRule != null) _lblDefeatRule.Visible = isHost && isMultiFaction;
            if (_cmbDefeatRule != null) _cmbDefeatRule.Visible = isHost && isMultiFaction;
            if (!isHost || !isMultiFaction)
            {
                try { _cmbSpawnMode?.ListView?.RemoveFromScene(); } catch { }
                try { _cmbDefeatRule?.ListView?.RemoveFromScene(); } catch { }
            }
            if (!isHost) DismissOpenComboDropdowns();
            _btnDisbandRoom.Visible = isHost;

            _btnClientReady.Visible = !isHost;
            _clientHintText.Visible = !isHost;
            if (_hostSettingsHintText != null) _hostSettingsHintText.Visible = isHost;
            _btnLeaveRoom.Visible = !isHost;

            string presetDesc = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);

            if (isHost)
            {
                string modeHelp = isMultiFaction
                    ? L.T("Separate bases: each player runs a base.", "Separate bases: each player runs a base.", "Getrennte Basen: Jeder Spieler verwaltet eine eigene Basis.")
                    : L.T("Archon: the team controls one shared base.", "Archon: the team controls one shared base.", "Archon: Das Team verwaltet gemeinsam eine Basis.");
                string spawnHelp = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? L.T("Spawn: bases start close together on a connected grid.", "Spawn: bases start close together on a connected grid.", "Startaufstellung: Basen liegen nahe beieinander und sind über das Straßennetz verbunden.")
                    : L.T("Spawn: bases start apart in symmetric positions.", "Spawn: bases start apart in symmetric positions.", "Startaufstellung: Basen liegen symmetrisch voneinander entfernt.");
                string defeatHelp = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? L.T("Defeat: losing any base ends the run.", "Defeat: losing any base ends the run.", "Niederlage: Sobald eine Basis fällt, ist das Spiel für alle verloren.")
                    : L.T("Defeat: all bases must fall for the team to lose.", "Defeat: all bases must fall for the team to lose.", "Niederlage: Das Team verliert erst, wenn alle Basen gefallen sind.");
                string presetHelp = L.T(
                    $"New survival preset: {presetDesc}. Saves/custom maps use vanilla rules.",
                    $"New survival preset: {presetDesc}. Saves/custom maps use vanilla rules.",
                    $"Voreinstellung für neue Überlebensspiele: {presetDesc}. Spielstände und benutzerdefinierte Karten verwenden die Originalregeln.");
                SetDynamicText(_hostSettingsHintText,
                    isMultiFaction
                        ? $"{modeHelp}\n{spawnHelp}\n{defeatHelp}\n{presetHelp}"
                        : $"{modeHelp}\n{presetHelp}",
                    textColor: Color.LightSteelBlue);

                var unwrapped = CoopSessionManager.UnwrapTransport();
                bool isSteam = unwrapped is SteamP2PTransport;
                var steamTrans = unwrapped as SteamP2PTransport;
                bool lobbyValid = steamTrans != null && steamTrans.CurrentLobbyId.IsValid();
                string lobbyErr = steamTrans?.LobbyError;
                if (string.IsNullOrEmpty(lobbyErr))
                    lobbyErr = CoopSessionManager.SteamLobbyError;
                bool hasLobbyErr = isSteam && !lobbyValid && !string.IsNullOrEmpty(lobbyErr);
                _btnInviteSteam.Enabled = isSteam && (lobbyValid || hasLobbyErr);
                GameBridge.SetZXButtonSteamText(_btnInviteSteam,
                    hasLobbyErr
                        ? L.T("Lobby Failed", "Lobby Failed", "Lobby-Erstellung fehlgeschlagen")
                        : ((isSteam && !lobbyValid) ? L.T("Creating lobby...", "Creating lobby...", "Lobby wird erstellt ...") : L.T("Invite Friends", "Invite Friends", "Steam-Freunde einladen")));
                GameBridge.SetZXButtonSteamHue(_btnInviteSteam, hasLobbyErr ? 140 : 0);

                bool canStart = CoopSessionManager.CanHostStartGame;
                bool hasSaves = GameBridge.HasAnySaveGames();

                _btnHostLoadSave.Enabled = canStart && hasSaves;
                _btnHostNewSurvival.Enabled = canStart;
                _btnHostCustomMap.Enabled = canStart;

                GameBridge.SetZXButtonSteamHue(_btnHostLoadSave, (canStart && hasSaves) ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostNewSurvival, canStart ? -30 : 0);
                GameBridge.SetZXButtonSteamHue(_btnHostCustomMap, canStart ? -30 : 0);

                EnsureComboBoxThemeApplied();
                _suppressComboEvents = true;
                try
                {
                    if (_cmbGameMode != null)
                    {
                        int desired = isMultiFaction ? 1 : 0;
                        if (_cmbGameMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbGameMode);
                            _cmbGameMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbBalancePreset != null)
                    {
                        int desired = PresetToComboIndex(CoopSessionManager.BalancePreset);
                        if (_cmbBalancePreset.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbBalancePreset);
                            _cmbBalancePreset.SelectedIndex = desired;
                        }
                    }
                    if (_cmbSpawnMode != null)
                    {
                        int desired = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered ? 1 : 0;
                        if (_cmbSpawnMode.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbSpawnMode);
                            _cmbSpawnMode.SelectedIndex = desired;
                        }
                    }
                    if (_cmbDefeatRule != null)
                    {
                        int desired = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0;
                        if (_cmbDefeatRule.SelectedIndex != desired)
                        {
                            ResetComboTextSurface(_cmbDefeatRule);
                            _cmbDefeatRule.SelectedIndex = desired;
                        }
                    }
                }
                finally
                {
                    _suppressComboEvents = false;
                }
            }
            else
            {
                var localPeer = CoopSessionManager.LocalPeer;
                bool ready = localPeer != null && localPeer.IsReady;
                bool joined = CoopSessionManager.Transport.LocalPlayerId != 0;
                _btnClientReady.Enabled = joined;
                GameBridge.SetZXButtonSteamText(_btnClientReady,
                    !joined ? L.T("Connecting...", "Connecting...", "Verbindung zum Host wird hergestellt ...")
                        : (ready ? L.T("Cancel Ready", "Cancel Ready", "Bereitschaft zurückziehen")
                            : L.T("Ready Up", "Ready Up", "Bereit melden")));
                GameBridge.SetZXButtonSteamHue(_btnClientReady, ready ? 0 : -30);

                string defeatDesc = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? L.T("Shared Fate (lose if any base falls)", "Shared Fate (lose if any base falls)", "Gemeinsames Schicksal (Niederlage, sobald eine Basis fällt)")
                    : L.T("Exile Handover (lose only if all bases fall)", "Exile Handover (lose only if all bases fall)", "Exil-Übergabe (Niederlage erst, wenn alle Basen fallen)");
                string spawnDesc = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? L.T("Clustered (18~24 tiles, shared grid)", "Clustered (18~24 tiles, shared grid)", "Zusammengelegt (18–24 Felder, gemeinsames Stromnetz)")
                    : L.T("Separated (85~105 tiles, symmetric)", "Separated (85~105 tiles, symmetric)", "Getrennt (85–105 Felder, symmetrisch)");
                string modeDesc = isMultiFaction
                    ? L.T($"\n  Co-op mode: Separate Bases (M4)\n  Spawn layout: {spawnDesc}\n  Defeat rule: {defeatDesc}", $"\n  Co-op mode: Separate Bases (M4)\n  Spawn layout: {spawnDesc}\n  Defeat rule: {defeatDesc}", $"\n  Koop-Modus: Getrennte Basen (M4)\n  Startaufstellung: {spawnDesc}\n  Niederlagenregel: {defeatDesc}")
                    : L.T("\n  Co-op mode: Archon (Shared Base)", "\n  Co-op mode: Archon (Shared Base)", "\n  Koop-Modus: Archon (gemeinsame Basis)");

                SetDynamicText(_clientHintText, (CoopSessionManager.RoomPhase == LobbyRoomPhase.InGame
                    ? L.T("  The host is currently in a match.\n  Wait for the host to return to the lobby or resync.", "  The host is currently in a match.\n  Wait for the host to return to the lobby or resync.", "  Der Host spielt gerade.\n  Warte, bis er zur Lobby zurückkehrt oder die Synchronisierung startet.")
                    : L.T("  Click the button above to toggle ready.\n  Once everyone is ready the host can pick a map or save;\n  the game syncs and starts automatically after loading.", "  Click the button above to toggle ready.\n  Once everyone is ready the host can pick a map or save;\n  the game syncs and starts automatically after loading.", "  Klicke oben, um deine Bereitschaft umzuschalten.\n  Sobald alle bereit sind, kann der Host eine Karte oder einen Spielstand wählen.\n  Nach dem Laden wird synchronisiert und das Spiel startet automatisch."))
                    + L.T($"{modeDesc}\n  New survival preset: {presetDesc}", $"{modeDesc}\n  New survival preset: {presetDesc}", $"{modeDesc}\n  Voreinstellung für neue Überlebensspiele: {presetDesc}"));
            }

            RefreshLocalChaosPanel(isHost);
            if (_lanTipPanel != null)
                _lanTipPanel.Visible = CoopSessionManager.IsLanSession;
        }

        private static void RefreshLocalChaosPanel(bool isHost)
        {
            if (_chaosPanel == null) return;
            bool isLocal = CoopSessionManager.IsLocalLoopbackSession;
            _chaosPanel.Visible = isLocal;
            if (!isLocal) return;

            bool enabled = CoopSessionManager.LocalChaosEnabled;
            int lat = CoopSessionManager.LocalChaosLatencyMs;
            int jit = CoopSessionManager.LocalChaosJitterMs;
            double loss = CoopSessionManager.LocalChaosLossRate;
            bool lockedByEnv = CoopSessionManager.IsLocalChaosLockedByEnv;
            bool canEdit = isHost && !lockedByEnv;

            SetSolidBoxColors(_chaosPanelBg, PanelBgColor, enabled ? Color.Orange : BorderDimColor);
            SetDynamicText(_chaosTitleText,
                enabled ? L.T("Network Chaos Sim (Active)", "Network Chaos Sim (Active)", "Netzwerksimulation (aktiv)")
                    : L.T("Network Chaos Sim (Local Test)", "Network Chaos Sim (Local Test)", "Netzwerksimulation (lokaler Test)"),
                textColor: enabled ? Color.Orange : Color.Gold);

            int estRtt = lat * 2 + jit;
            SetDynamicText(_chaosLatencyText, L.T($"One-way latency: {lat} ms (RTT~{estRtt}ms)", $"One-way latency: {lat} ms (RTT~{estRtt}ms)", $"Einweg-Latenz: {lat} ms (RTT ca. {estRtt} ms)"),
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosJitterText, L.T($"Random jitter: 0~{jit} ms", $"Random jitter: 0~{jit} ms", $"Zufälliger Jitter: 0–{jit} ms"),
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);
            SetDynamicText(_chaosLossText, L.T($"Random loss: {loss * 100.0:0.#} %", $"Random loss: {loss * 100.0:0.#} %", $"Zufälliger Paketverlust: {loss * 100.0:0.#} %"),
                textColor: enabled ? Color.WhiteSmoke : Color.Silver);

            _btnChaosToggle.Visible = canEdit;
            _btnChaosPreset.Visible = canEdit;
            foreach (var b in _chaosAdjustButtons)
            {
                b.Visible = canEdit;
            }

            if (canEdit)
            {
                _chaosClientNoteText.Visible = false;
                if (enabled)
                {
                    SetCompactButtonStyle(_btnChaosToggle, L.T("Sim: On", "Sim: On", "Simulation: Ein"),
                        Color.FromArgb(220, 140, 74, 18), Color.FromArgb(240, 178, 96, 26),
                        Color.Orange, Color.Gold, Color.White);
                }
                else
                {
                    SetCompactButtonStyle(_btnChaosToggle, L.T("Sim: Off", "Sim: Off", "Simulation: Aus"),
                        Color.FromArgb(220, 34, 42, 50), Color.FromArgb(235, 50, 62, 74),
                        BorderDimColor, Color.Silver, Color.Silver);
                }

                string presetName = DetectChaosPresetName(lat, jit, loss);
                SetCompactButtonStyle(_btnChaosPreset, L.T($"Preset: {presetName}", $"Preset: {presetName}", $"Voreinstellung: {presetName}"),
                    Color.FromArgb(220, 26, 40, 54), Color.FromArgb(240, 38, 58, 78),
                    BorderGoldColor, Color.Gold, Color.Khaki);
            }
            else
            {
                _chaosClientNoteText.Visible = true;
                string note = lockedByEnv
                    ? L.T("  Parameters locked by env var\n  TABCOOP_CHAOS; cannot change here.", "  Parameters locked by env var\n  TABCOOP_CHAOS; cannot change here.", "  Parameter sind durch die Umgebungsvariable\n  TABCOOP_CHAOS gesperrt und hier nicht änderbar.")
                    : (enabled
                        ? L.T("  Currently ON (synced by host)\n  Same latency/loss applied both ways;\n  live RTT shown in the top status bar.", "  Currently ON (synced by host)\n  Same latency/loss applied both ways;\n  live RTT shown in the top status bar.", "  Aktiv (vom Host synchronisiert)\n  Latenz und Paketverlust gelten in beide Richtungen.\n  Die aktuelle RTT steht oben in der Statusleiste.")
                        : L.T("  Currently OFF (synced by host)\n  The host can enable and tune it on the left.", "  Currently OFF (synced by host)\n  The host can enable and tune it on the left.", "  Inaktiv (vom Host synchronisiert)\n  Der Host kann die Simulation links aktivieren und einstellen."));
                SetDynamicText(_chaosClientNoteText, note,
                    textColor: enabled ? Color.Orange : Color.LightSteelBlue,
                    borderColor: enabled ? Color.Orange : BorderDimColor);
            }
        }

        private static string DetectChaosPresetName(int lat, int jit, double loss)
        {
            foreach (var p in ChaosPresets)
            {
                if (p.LatencyMs == lat && p.JitterMs == jit && Math.Abs(p.LossRate - loss) < 0.0005)
                    return p.Name;
            }
            return L.T("Custom", "Custom", "Benutzerdefiniert");
        }

        private static void CycleChaosPresetClicked()
        {
            if (!CoopSessionManager.IsLocalLoopbackSession || !CoopSessionManager.Transport.IsHost || CoopSessionManager.IsLocalChaosLockedByEnv)
                return;

            int curIdx = -1;
            for (int i = 0; i < ChaosPresets.Length; i++)
            {
                var p = ChaosPresets[i];
                if (p.LatencyMs == CoopSessionManager.LocalChaosLatencyMs
                    && p.JitterMs == CoopSessionManager.LocalChaosJitterMs
                    && Math.Abs(p.LossRate - CoopSessionManager.LocalChaosLossRate) < 0.0005)
                {
                    curIdx = i;
                    break;
                }
            }
            int nextIdx = (curIdx + 1) % ChaosPresets.Length;
            var next = ChaosPresets[nextIdx];
            CoopSessionManager.SetLocalChaosSettings(true, next.LatencyMs, next.JitterMs, next.LossRate);
            RefreshUI();
        }

        private static void AdjustChaosLatency(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs + deltaMs,
                CoopSessionManager.LocalChaosJitterMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosJitter(int deltaMs)
        {
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs + deltaMs,
                CoopSessionManager.LocalChaosLossRate);
            RefreshUI();
        }

        private static void AdjustChaosLossPercent(int deltaPct)
        {
            double nextLoss = CoopSessionManager.LocalChaosLossRate + deltaPct / 100.0;
            CoopSessionManager.SetLocalChaosSettings(
                CoopSessionManager.LocalChaosEnabled,
                CoopSessionManager.LocalChaosLatencyMs,
                CoopSessionManager.LocalChaosJitterMs,
                nextLoss);
            RefreshUI();
        }

        private static void UpdateRoomBanner(bool isHost, int peerCount)
        {
            if (CoopSessionManager.HasVersionMismatch)
            {
                SetDynamicText(_roomStatusBanner,
                    L.T($"{CoopSessionManager.VersionMismatchSummary}\nAll players must install exactly the same mod version before starting",
                        $"{CoopSessionManager.VersionMismatchSummary}\nAll players must install exactly the same mod version before starting",
                        $"{CoopSessionManager.VersionMismatchSummary}\nVor dem Start müssen alle Spieler dieselbe Mod-Version installieren."),
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (!string.IsNullOrEmpty(CoopSessionManager.SteamLobbyError))
            {
                string hintLine = isHost
                    ? L.T("Click [Lobby Failed] on the right for troubleshooting, or disband and retry", "Click [Lobby Failed] on the right for troubleshooting, or disband and retry", "Klicke rechts auf [Lobby-Erstellung fehlgeschlagen], um Hinweise zu erhalten, oder löse den Raum auf und versuche es erneut.")
                    : L.T("Check that Steam is online and your network works, or leave and accept the invite again", "Check that Steam is online and your network works, or leave and accept the invite again", "Prüfe, ob Steam online und die Netzwerkverbindung verfügbar ist. Verlasse andernfalls den Raum und nimm die Einladung erneut an.");
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.SteamLobbyError}\n{hintLine}",
                    textColor: Color.OrangeRed, borderColor: Color.OrangeRed);
                return;
            }

            if (isHost)
            {
                if (!CoopSessionManager.HasJoinedClient)
                {
                    SetDynamicText(_roomStatusBanner,
                        L.T("Wait for at least 1 client to join before starting or loading a game", "Wait for at least 1 client to join before starting or loading a game", "Warte, bis mindestens ein Client beigetreten ist, bevor du ein Spiel startest oder lädst."),
                        textColor: Color.Orange, borderColor: Color.Orange);
                }
                else if (!CoopSessionManager.AreAllClientsReady)
                {
                    SetDynamicText(_roomStatusBanner,
                        L.T($"{peerCount} players in room, waiting for all clients to ready up...", $"{peerCount} players in room, waiting for all clients to ready up...", $"{peerCount} Spieler im Raum. Warte darauf, dass sich alle Clients bereitmelden ..."),
                        textColor: Color.Gold, borderColor: Color.Goldenrod);
                }
                else
                {
                    string presetLabel = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
                    SetDynamicText(_roomStatusBanner,
                        L.T($"Everyone is ready! Start the game on the right\nNew survival preset: {presetLabel} (vanilla saves/custom maps always use Archon vanilla)", $"Everyone is ready! Start the game on the right\nNew survival preset: {presetLabel} (vanilla saves/custom maps always use Archon vanilla)", $"Alle sind bereit! Starte das Spiel rechts.\nVoreinstellung für neue Überlebensspiele: {presetLabel} (Spielstände und benutzerdefinierte Karten verwenden immer die originalen Archon-Regeln)"),
                        textColor: Color.SpringGreen, borderColor: Color.SpringGreen);
                }
                return;
            }

            if (CoopSessionManager.Transport.LocalPlayerId == 0)
            {
                SetDynamicText(_roomStatusBanner,
                    L.T("Handshaking with host...", "Handshaking with host...", "Verbindungshandshake mit dem Host läuft ..."),
                    textColor: Color.Gold, borderColor: Color.Goldenrod);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
            {
                SetDynamicText(_roomStatusBanner,
                    string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                        ? L.T("Host is choosing a map or save...", "Host is choosing a map or save...", "Der Host wählt eine Karte oder einen Spielstand aus ...")
                        : CoopSessionManager.HostActionHint,
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) && snapUi.Active)
            {
                SetDynamicText(_roomStatusBanner,
                    $"{snapUi.Title} — {snapUi.Detail}",
                    textColor: Color.Cyan, borderColor: Color.DeepSkyBlue);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
            {
                SetDynamicText(_roomStatusBanner,
                    L.T("Host is loading the game; the save snapshot will be received and synced automatically...", "Host is loading the game; the save snapshot will be received and synced automatically...", "Der Host lädt das Spiel. Der Spielstand wird gleich automatisch empfangen und synchronisiert."),
                    textColor: Color.Cyan, borderColor: Color.Cyan);
                return;
            }

            bool meReady = CoopSessionManager.LocalPeer != null && CoopSessionManager.LocalPeer.IsReady;
            SetDynamicText(_roomStatusBanner,
                meReady
                    ? L.T("You are ready, waiting for the host to start...", "You are ready, waiting for the host to start...", "Du bist bereit. Warte darauf, dass der Host das Spiel startet ...")
                    : L.T("Click [Ready Up] on the right to tell the host you are ready", "Click [Ready Up] on the right to tell the host you are ready", "Klicke rechts auf [Bereit melden], um dem Host deine Bereitschaft mitzuteilen."),
                textColor: meReady ? Color.SpringGreen : Color.Orange,
                borderColor: meReady ? Color.SpringGreen : Color.Orange);
        }

        private static void RefreshHeaderAndConnections(bool inSession)
        {
            string persona = L.T("Local player", "Local player", "Lokaler Spieler");
            string steamTag = L.T("Steam not connected", "Steam not connected", "Steam nicht verbunden");
            try
            {
                persona = SteamFriends.GetPersonaName() ?? Environment.UserName ?? "Player";
                var sid = SteamUser.GetSteamID();
                if (sid.IsValid()) steamTag = $"SteamID: {sid.m_SteamID}";
            }
            catch { }

            if (!inSession)
            {
                SetDynamicText(_identityLabel, L.T($"Player: {persona} ({steamTag})   |   Status: not in a room", $"Player: {persona} ({steamTag})   |   Status: not in a room", $"Spieler: {persona} ({steamTag})   |   Status: in keinem Raum"),
                    textColor: Color.Khaki);
                if (_connLine1 != null) _connLine1.Visible = false;
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            byte mySlot = CoopSessionManager.GetFactionSlotForTransportId(CoopSessionManager.Transport.LocalPlayerId);
            string role = CoopSessionManager.Transport.IsHost
                ? L.T($"Host P{mySlot}", $"Host P{mySlot}", $"Host P{mySlot}")
                : L.T($"Client P{mySlot}", $"Client P{mySlot}", $"Client P{mySlot}");
            var snapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            int delayTicks = CoopSessionManager.InputDelayTicks;
            int delayMs = (int)Math.Round(delayTicks * Determinism.LockstepClock.MsPerLogicTick);

            if (snapshots.Count == 0)
            {
                string modeLabel = CoopSessionManager.IsLanSession
                    ? L.T("LAN TCP", "LAN TCP", "LAN-TCP")
                    : (CoopSessionManager.IsLocalLoopbackSession ? L.T("Local loopback", "Local loopback", "Lokale Schleife") : "Steam P2P");
                SetDynamicText(_identityLabel,
                    L.T($"Player: {persona}  |  Role: {role}  |  Mode: {modeLabel}", $"Player: {persona}  |  Role: {role}  |  Mode: {modeLabel}", $"Spieler: {persona}  |  Rolle: {role}  |  Modus: {modeLabel}"),
                    textColor: Color.SpringGreen);
                if (_connLine1 != null)
                {
                    _connLine1.Visible = true;
                    SetDynamicText(_connLine1, L.T("Link: after a client joins, direct/relay route and real latency will be probed...", "Link: after a client joins, direct/relay route and real latency will be probed...", "Verbindung: Sobald ein Client beitritt, werden Direkt-/Relay-Verbindung und tatsächliche Latenz ermittelt ..."),
                        textColor: Color.Silver);
                }
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            string roomSyncNote = snapshots.Count >= 2
                ? L.T($"{delayTicks}t ({delayMs}ms, 3-player)", $"{delayTicks}t ({delayMs}ms, 3-player)", $"{delayTicks} Ticks ({delayMs} ms, 3 Spieler)")
                : $"{delayTicks}t ({delayMs}ms)";
            SetDynamicText(_identityLabel,
                L.T($"Player: {persona}  |  Role: {role}  |  Room sync buffer: {roomSyncNote}", $"Player: {persona}  |  Role: {role}  |  Room sync buffer: {roomSyncNote}", $"Spieler: {persona}  |  Rolle: {role}  |  Synchronisierungspuffer: {roomSyncNote}"),
                textColor: Color.SpringGreen);

            if (_connLine1 != null)
            {
                _connLine1.Visible = true;
                FormatConnectionLine(_connLine1, snapshots[0], snapshots.Count);
            }
            if (_connLine2 != null)
            {
                if (snapshots.Count >= 2)
                {
                    _connLine2.Visible = true;
                    FormatConnectionLine(_connLine2, snapshots[1], snapshots.Count);
                }
                else
                {
                    _connLine2.Visible = false;
                }
            }
        }

        private static void FormatConnectionLine(DXTextObject target, CoopSessionManager.RoomPeerLinkSnapshot snap, int clientCount)
        {
            string pathZh = TranslatePathSummary(snap.PathSummary);
            string delayText = snap.EstimatedActualDelayMs >= 0.0
                ? L.T($"Est. real latency: ~{snap.EstimatedActualDelayMs:F0}ms (link RTT {snap.RawRttMs:F0}ms)", $"Est. real latency: ~{snap.EstimatedActualDelayMs:F0}ms (link RTT {snap.RawRttMs:F0}ms)", $"Geschätzte tatsächliche Latenz: ca. {snap.EstimatedActualDelayMs:F0} ms (Verbindungs-RTT {snap.RawRttMs:F0} ms)")
                : L.T("Est. real latency: probing...", "Est. real latency: probing...", "Geschätzte tatsächliche Latenz: wird ermittelt ...");

            Color color = snap.EstimatedActualDelayMs < 0.0
                ? Color.LightSteelBlue
                : (snap.EstimatedActualDelayMs <= 115.0
                    ? Color.SpringGreen
                    : (snap.EstimatedActualDelayMs <= 210.0 ? Color.Gold : Color.OrangeRed));

            string bulkTag = string.Empty;
            if (snap.BulkKbps > 0)
            {
                string speedStr = snap.BulkKbps >= 1024
                    ? $"{snap.BulkKbps / 1024.0:F1}MB/s"
                    : $"{snap.BulkKbps}KB/s";
                bool splitPath = !string.IsNullOrEmpty(snap.BulkPathSummary)
                    && !string.Equals(snap.BulkPathSummary, snap.PathSummary, StringComparison.Ordinal);
                bulkTag = splitPath
                    ? L.T($"  |  Save channel: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})", $"  |  Save channel: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})", $"  |  Spielstand-Kanal: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})")
                    : L.T($"  |  Save speed test: {speedStr}", $"  |  Save speed test: {speedStr}", $"  |  Spielstand-Test: {speedStr}");
            }

            string text = L.T($"  P{snap.PlayerId} ({snap.PlayerName}) ↔ Host: {pathZh}  |  {delayText}{bulkTag}", $"  P{snap.PlayerId} ({snap.PlayerName}) ↔ Host: {pathZh}  |  {delayText}{bulkTag}", $"  P{snap.PlayerId} ({snap.PlayerName}) ↔ Host: {pathZh}  |  {delayText}{bulkTag}");
            SetDynamicText(target, text, textColor: color);
        }

        private static string TranslatePathSummary(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return L.T("Probing", "Probing", "Wird ermittelt");
            if (raw.StartsWith("Direct ", StringComparison.Ordinal))
                return L.T("UDP direct (", "UDP direct (", "UDP-Direktverbindung (") + raw.Substring("Direct ".Length) + ")";
            if (raw == "Steam Relay") return L.T("Steam Relay", "Steam Relay", "Steam-Relay");
            if (raw == "Steam Direct") return L.T("Steam Direct (P2P)", "Steam Direct (P2P)", "Steam-Direktverbindung (P2P)");
            if (raw == "Steam Connecting") return L.T("Steam connecting...", "Steam connecting...", "Steam-Verbindung wird hergestellt ...");
            if (raw == "Steam Idle") return L.T("Steam awaiting handshake", "Steam awaiting handshake", "Steam wartet auf Handshake");
            if (raw.StartsWith("Local Loopback", StringComparison.Ordinal))
                return raw.Replace("Local Loopback", L.T("Local loopback", "Local loopback", "Lokale Schleife"));
            if (raw.StartsWith("LAN TCP", StringComparison.Ordinal))
                return raw.Replace("LAN TCP", L.T("LAN TCP", "LAN TCP", "LAN-TCP"));
            return raw;
        }

        private static void OpenHostSingleplayerMenu(
            string hostHint,
            Func<bool> openMenuAction,
            bool rollSeed,
            HostLaunchKind launchKind)
        {
            if (!CoopSessionManager.CanHostStartGame) return;

            // Ensure any return-to-menu fade-out object (#=zbvwh$ickzalV) is detached before opening
            // singleplayer menus; otherwise ZXGame.#=zXAMaTPI= silently no-ops on Play if still in Scene.
            GameBridge.ClearLoadingFadeOverlay();

            if (rollSeed)
            {
                CoopSessionManager.RollNewGameSeed();
            }

            CoopSessionManager.SetHostLaunchIntent(launchKind);
            CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.HostSelectingMenu, hostHint);
            _reopenAfterSingleplayerMenu = true;
            _reopenCooldownUntilTicks = DXHelper_Environment.Ticks + 600.0;
            _noModalSinceTicks = -1.0;

            CloseLobbyModalOnly(() =>
            {
                GameBridge.ClearLoadingFadeOverlay();
                bool ok = openMenuAction != null && openMenuAction();
                if (!ok)
                {
                    ModLogger.Warn("[CoopLobbyWindow] Singleplayer menu action returned false; restoring waiting room.");
                    _reopenAfterSingleplayerMenu = false;
                    CoopSessionManager.SetHostRoomPhase(LobbyRoomPhase.InLobby, string.Empty);
                    ShowLobbyWindow();
                }
            });
        }

        private static void JoinLocalRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            try
            {
                CoopSessionManager.JoinSession(useLoopback: true, "127.0.0.1");
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = L.T($"Failed to connect to local host: {ex.Message}", $"Failed to connect to local host: {ex.Message}", $"Verbindung zum lokalen Host fehlgeschlagen: {ex.Message}");
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void CreateLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            int defaultPort = LanEndpointStore.LastHostPort > 0
                ? LanEndpointStore.LastHostPort
                : LocalTcpLoopbackTransport.DefaultPort;
            string envPortText = Environment.GetEnvironmentVariable("TABCOOP_LAN_PORT");
            if (int.TryParse(envPortText, out int envPort) && envPort > 0 && envPort <= 65535)
                defaultPort = envPort;
            GameBridge.ShowInputBox(
                L.T("Create LAN Room", "Create LAN Room", "LAN-Raum erstellen"),
                L.T("Enter listen port (default 27099; for frp/nps, map this TCP port):" , "Enter listen port (default 27099; for frp/nps, map this TCP port):", "Gib den Listen-Port ein (Standard: 27099; bei frp/nps muss dieser TCP-Port weitergeleitet werden):"),
                defaultPort.ToString(),
                text =>
                {
                    if (!int.TryParse((text ?? string.Empty).Trim(), out int port) || port <= 0 || port > 65535)
                    {
                        _entryStatusMessage = L.T("Invalid port, enter 1~65535.", "Invalid port, enter 1~65535.", "Ungültiger Port. Gib einen Wert von 1 bis 65535 ein.");
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        CoopSessionManager.StartHostSession(useLoopback: true, lanPort: port);
                        LanEndpointStore.SaveLastHostPort(port);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = L.T($"Failed to create LAN room: {ex.Message}", $"Failed to create LAN room: {ex.Message}", $"LAN-Raum konnte nicht erstellt werden: {ex.Message}");
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 5);
        }

        private static void JoinLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string defaultTarget = Environment.GetEnvironmentVariable("TABCOOP_LAN_JOIN");
            if (string.IsNullOrWhiteSpace(defaultTarget))
            {
                defaultTarget = !string.IsNullOrWhiteSpace(LanEndpointStore.LastJoinAddress)
                    ? LanEndpointStore.LastJoinAddress
                    : "127.0.0.1:27099";
            }
            GameBridge.ShowInputBox(
                L.T("Join LAN Room", "Join LAN Room", "LAN-Raum beitreten"),
                L.T("Enter host address (IP or domain:port, e.g. 192.168.1.10:27099 or xxx.sakurafrp.com:37099):" , "Enter host address (IP or domain:port, e.g. 192.168.1.10:27099 or xxx.sakurafrp.com:37099):", "Gib die Adresse des Hosts ein (IP oder Domain:Port, z. B. 192.168.1.10:27099 oder xxx.sakurafrp.com:37099):"),
                defaultTarget,
                text =>
                {
                    string target = (text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(target))
                    {
                        _entryStatusMessage = L.T("Address cannot be empty.", "Address cannot be empty.", "Die Adresse darf nicht leer sein.");
                        RefreshUI();
                        return;
                    }

                    try
                    {
                        CoopSessionManager.JoinSession(
                            useLoopback: true,
                            targetAddressOrSteamId: target,
                            lanMode: true);
                        LanEndpointStore.SaveLastJoin(target);
                        RefreshUI();
                    }
                    catch (Exception ex)
                    {
                        _entryStatusMessage = L.T($"Failed to connect to LAN host: {ex.Message}", $"Failed to connect to LAN host: {ex.Message}", $"Verbindung zum LAN-Host fehlgeschlagen: {ex.Message}");
                        CoopSessionManager.StopSession();
                        RefreshUI();
                    }
                },
                maxLength: 64);
        }

        private static void JoinLastLanRoomClicked()
        {
            _entryStatusMessage = string.Empty;
            LanEndpointStore.EnsureLoaded();
            string target = LanEndpointStore.LastJoinAddress;
            if (string.IsNullOrWhiteSpace(target))
            {
                _entryStatusMessage = L.T("No previous address yet; join a LAN room manually once first.", "No previous address yet; join a LAN room manually once first.", "Es ist keine frühere Adresse gespeichert. Tritt zuerst manuell einem LAN-Raum bei.");
                RefreshUI();
                return;
            }

            try
            {
                CoopSessionManager.JoinSession(
                    useLoopback: true,
                    targetAddressOrSteamId: target,
                    lanMode: true);
                RefreshUI();
            }
            catch (Exception ex)
            {
                _entryStatusMessage = L.T($"Failed to connect to last room: {ex.Message}", $"Failed to connect to last room: {ex.Message}", $"Verbindung zum letzten Raum fehlgeschlagen: {ex.Message}");
                CoopSessionManager.StopSession();
                RefreshUI();
            }
        }

        private static void InviteSteamClicked()
        {
            if (CoopSessionManager.UnwrapTransport() is SteamP2PTransport steamTrans)
            {
                if (steamTrans.CurrentLobbyId.IsValid())
                {
                    steamTrans.OpenSteamInviteOverlay();
                }
                else if (!string.IsNullOrEmpty(steamTrans.LobbyError))
                {
                    GameBridge.ShowAlertMessageBox(
                        L.T("Steam lobby creation failed", "Steam lobby creation failed", "Steam-Lobby konnte nicht erstellt werden"),
                        steamTrans.LobbyErrorDetail ?? steamTrans.LobbyError);
                }
            }
        }

        private static void ClientReadyClicked()
        {
            var localPeer = CoopSessionManager.LocalPeer;
            bool curReady = localPeer != null && localPeer.IsReady;
            CoopSessionManager.SetLocalReady(!curReady);
            RefreshUI();
        }

        private static void LeaveOrDisbandClicked()
        {
            _reopenAfterSingleplayerMenu = false;
            _entryStatusMessage = string.Empty;
            CoopSessionManager.StopSession();
            TriggerLocalProbeIfDue(force: true);
            RefreshUI();
        }

        private static void TriggerLocalProbeIfDue(bool force)
        {
            if (_probeInFlight) return;
            double now = DXHelper_Environment.Ticks;
            if (!force && now - _lastProbeSentTicks < 1500.0) return;

            _probeInFlight = true;
            _lastProbeSentTicks = now;

            Task.Run(() =>
            {
                try
                {
                    _lastProbe = LocalTcpLoopbackTransport.ProbeLocalHost("127.0.0.1", LocalTcpLoopbackTransport.DefaultPort, 250);
                }
                catch
                {
                    _lastProbe = new LocalProbeResult { IsOnline = false };
                }
                finally
                {
                    _probeInFlight = false;
                    _needsRefresh = true;
                }
            });
        }

        private static string DescribePhase(LobbyRoomPhase phase)
        {
            switch (phase)
            {
                case LobbyRoomPhase.InLobby: return L.T("In lobby", "In lobby", "In der Lobby");
                case LobbyRoomPhase.HostSelectingMenu: return L.T("Host is choosing a map", "Host is choosing a map", "Host wählt eine Karte aus");
                case LobbyRoomPhase.HostLoadingLevel: return L.T("Loading synced level", "Loading synced level", "Synchronisiertes Level wird geladen");
                case LobbyRoomPhase.InGame: return L.T("In game (reconnect/mid-game join supported)", "In game (reconnect/mid-game join supported)", "Im Spiel (Reconnect und Beitritt während der Partie möglich)");
                default: return L.T("Ready", "Ready", "Bereit");
            }
        }

        private static void ResetComboTextSurface(DXTextComboBox cb)
        {
            if (cb == null) return;
            try
            {
                if (_comboTextField == null)
                    _comboTextField = HarmonyLib.AccessTools.Field(typeof(DXTextComboBox), "_OText");
                if (_comboTextField?.GetValue(cb) is DXTextObject txtObj)
                    ResetTextSurface(txtObj);
            }
            catch { }
        }

        private static int PresetToComboIndex(CoopBalancePreset preset)
        {
            switch (preset)
            {
                case CoopBalancePreset.BalancedPlus:
                    return 1;
                case CoopBalancePreset.Vanilla:
                    return 2;
                default:
                    return 0;
            }
        }

        private static CoopBalancePreset ComboIndexToPreset(int index)
        {
            switch (index)
            {
                case 1:
                    return CoopBalancePreset.BalancedPlus;
                case 2:
                    return CoopBalancePreset.Vanilla;
                default:
                    return CoopBalancePreset.Balanced;
            }
        }

        private static void EnsureComboBoxThemeApplied()
        {
            if (_comboThemeApplied) return;
            if (_cmbGameMode == null || _cmbGameMode.Scene == null) return;
            _comboThemeApplied = true;
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            StyleLobbyComboBox(_cmbGameMode, u);
            StyleLobbyComboBox(_cmbBalancePreset, u);
            StyleLobbyComboBox(_cmbSpawnMode, u);
            StyleLobbyComboBox(_cmbDefeatRule, u);
        }

        private static void StyleLobbyComboBox(DXTextComboBox cb, float u)
        {
            if (cb == null) return;
            try
            {
                var tr = new DXTextRenderer
                {
                    Font = new Font("Microsoft YaHei", Math.Max(8f, 9f * u), FontStyle.Bold),
                    ColorText = Color.WhiteSmoke,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ColorBackground = Color.Transparent,
                    MakeTransparent = true,
                    SizeBottomShadow = SizeF.Empty
                };
                cb.ShaderEffect = null;
                cb.ButtonTextRenderer = tr;
                cb.ItemTextRenderer = tr;
                cb.Image = DXImage.FromColor(Color.FromArgb(235, 22, 34, 44));
                cb.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                if (cb.ListView != null)
                {
                    cb.ListView.ShaderEffect = null;
                    cb.ListView.Image = DXImage.FromColor(Color.FromArgb(245, 18, 28, 36));
                    cb.ListView.Border = new DXShaderEffect_Border(BorderGoldColor, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                    cb.ListView.GridRows.DefaultRowHeight = Math.Max(18f, 20f * u);
                }
                ResetComboTextSurface(cb);
            }
            catch { }
        }

        private static DXTextComboBox CreateNativeComboBox(
            List<string> items, int selectedIndex,
            float x, float y, float w, float h,
            Action<int> onSelectedChanged)
        {
            var cb = GameBridge.CreateZXComboBox(items, selectedIndex);
            cb.X = x;
            cb.Y = y;
            cb.Width = w;
            cb.Height = h;
            cb.SelectedIndexChanged += sender =>
            {
                ResetComboTextSurface(sender as DXTextComboBox);
                if (_suppressComboEvents) return;
                try
                {
                    int idx = sender.SelectedIndex;
                    if (idx >= 0) onSelectedChanged?.Invoke(idx);
                }
                catch (Exception ex)
                {
                    ModLogger.Error("[CoopLobbyWindow] ComboBox selection callback failed", ex);
                }
            };
            return cb;
        }

        private static DXButton CreateNativeButton(string text, float x, float y, int hueRotation, Action onClick, bool smallFont = false)
        {
            var btn = GameBridge.CreateZXButtonSteam(text, DXKeys.None, hueRotation, smallFont);
            if (btn == null)
            {
                btn = new DXButton();
            }
            btn.X = x;
            btn.Y = y;
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] Button '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static CompactLobbyButton CreateCompactButton(
            string text, float x, float y, float w, float h, float fontSize,
            Color bgColor, Color borderColor, Color textColor, Action onClick)
        {
            var lbl = CreateTextBox(0f, 0f, w, h, fontSize, FontStyle.Bold, textColor,
                ContentAlignment.MiddleCenter, bgColor, borderColor, 1f);
            lbl.Text = text;

            var btn = new CompactLobbyButton
            {
                X = x,
                Y = y,
                Width = w,
                Height = h,
                Image = null,
                Border = null,
                Label = lbl,
                BaseBg = bgColor,
                HoverBg = Color.FromArgb(240, Math.Min(255, bgColor.R + 24), Math.Min(255, bgColor.G + 24), Math.Min(255, bgColor.B + 24)),
                BaseBorder = borderColor,
                HoverBorder = Color.Gold,
                TextColor = textColor
            };
            btn.AddObject(lbl);
            btn.Activated += _ =>
            {
                try
                {
                    onClick?.Invoke();
                }
                catch (Exception ex)
                {
                    ModLogger.Error($"[CoopLobbyWindow] CompactButton '{text}' action failed", ex);
                }
            };
            return btn;
        }

        private static void SetCompactButtonStyle(
            CompactLobbyButton btn, string text,
            Color baseBg, Color hoverBg, Color baseBorder, Color hoverBorder, Color textColor)
        {
            if (btn == null || btn.Label == null) return;
            btn.BaseBg = baseBg;
            btn.HoverBg = hoverBg;
            btn.BaseBorder = baseBorder;
            btn.HoverBorder = hoverBorder;
            btn.TextColor = textColor;
            bool hover = btn.Enabled && btn.Iluminated;
            SetDynamicText(btn.Label, text, textColor, hover ? hoverBorder : baseBorder, hover ? hoverBg : baseBg);
        }

        private static void ResetTextSurface(DXTextObject obj)
        {
            if (obj == null || obj.Image == null) return;
            try { obj.Image.Dispose(); } catch { }
            obj.Image = null;
        }

        private static void SetSolidBoxColors(DXTextObject box, Color bgColor, Color borderColor)
        {
            if (box == null) return;
            if (box.TextRenderer.ColorBackground == bgColor &&
                box.TextRenderer.ColorAreaBorder == borderColor)
                return;

            box.TextRenderer.ColorBackground = bgColor;
            box.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            box.TextRenderer.ColorAreaBorder = borderColor;

            // Reset GPU image so DXTextObject creates a fresh surface instead of ReLoadInGPU().
            ResetTextSurface(box);
            box.Text = "  ";
            ResetTextSurface(box);
            box.Text = " ";
        }

        private static void SetDynamicText(
            DXTextObject obj,
            string text,
            Color? textColor = null,
            Color? borderColor = null,
            Color? bgColor = null)
        {
            if (obj == null) return;
            string desired = text ?? string.Empty;
            bool colorChanged =
                (textColor.HasValue && obj.TextRenderer.ColorText != textColor.Value) ||
                (borderColor.HasValue && obj.TextRenderer.ColorAreaBorder != borderColor.Value) ||
                (bgColor.HasValue && obj.TextRenderer.ColorBackground != bgColor.Value);
            bool textChanged = !string.Equals(obj.Text, desired, StringComparison.Ordinal);

            if (!colorChanged && !textChanged) return;

            if (textColor.HasValue) obj.TextRenderer.ColorText = textColor.Value;
            if (borderColor.HasValue) obj.TextRenderer.ColorAreaBorder = borderColor.Value;
            if (bgColor.HasValue)
            {
                obj.TextRenderer.ColorBackground = bgColor.Value;
                obj.TextRenderer.MakeTransparent = bgColor.Value == Color.Transparent;
            }

            if (!textChanged)
            {
                ResetTextSurface(obj);
                obj.Text = desired == " " ? "  " : desired + " ";
            }

            ResetTextSurface(obj);
            obj.Text = desired;
        }

        private static DXTextObject CreateSolidBox(
            float x, float y, float w, float h,
            Color bgColor, Color borderColor, float borderWidth)
        {
            // Render a single space with transparent text so DXTextObject creates a properly
            // sized GPU surface (1x1 EmptyBitmap can streak when stretched across pixels).
            var obj = CreateTextBox(x, y, w, h, 8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, bgColor, borderColor, borderWidth);
            obj.Text = " ";
            return obj;
        }

        private static DXTextObject CreateTextBox(
            float x, float y, float w, float h,
            float fontSize,
            FontStyle style,
            Color textColor,
            ContentAlignment align,
            Color bgColor,
            Color borderColor,
            float borderWidth)
        {
            var obj = new DXTextObject
            {
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
            obj.TextRenderer.Font = new Font("Microsoft YaHei", Math.Max(8f, fontSize), style);
            obj.TextRenderer.ColorText = textColor;
            obj.TextRenderer.TextAlign = align;
            obj.TextRenderer.ColorBackground = bgColor;
            obj.TextRenderer.ColorAreaBorder = borderColor;
            obj.TextRenderer.AreaBorderWidth = borderWidth;
            obj.TextRenderer.MakeTransparent = bgColor == Color.Transparent;
            return obj;
        }
    }
}
