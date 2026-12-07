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
            public DXObject Background;
            public DXObject Swatch;
            public DXObject StatusIcon;
            public DXTextObject NameLabel;
            public DXTextObject RoleBadge;
            public NativeUiToolkit.NativeActionButton SwapButton;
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
            new ChaosPresetDef { Name = L.T("轻微", "Light", "Light"), LatencyMs = 40, JitterMs = 15, LossRate = 0.01 },
            new ChaosPresetDef { Name = L.T("常规", "Normal", "Normal"), LatencyMs = 80, JitterMs = 20, LossRate = 0.02 },
            new ChaosPresetDef { Name = L.T("较差", "Poor", "Poor"), LatencyMs = 140, JitterMs = 40, LossRate = 0.05 },
            new ChaosPresetDef { Name = L.T("恶劣", "Severe", "Severe"), LatencyMs = 220, JitterMs = 80, LossRate = 0.10 }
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
        private static DXObject _probeCardBg;
        private static DXTextObject _probeCardText;
        private static DXButton _btnCreateLan;
        private static DXButton _btnJoinLan;
        private static DXButton _btnJoinLast;
        private static DXTextObject _lastLanAddressText;
        private static DXButton _btnJoinLoopback;
        private static DXButton _btnRefreshProbe;
        private static DXTextObject _entryMessageText;

        // Room View widgets
        private static DXTextObject _rosterHeaderText;
        private static readonly PlayerSlotRow[] _slots = new PlayerSlotRow[3];
        private static DXObject _roomStatusBannerBg;
        private static DXTextObject _roomStatusBanner;
        private static DXButton _btnInviteSteam;
        private static DXButton _btnHostLoadSave;
        private static DXButton _btnHostNewSurvival;
        private static DXButton _btnHostCustomMap;
        private static DXObject _roomSettingsPanelBg;
        private static DXTextObject _lblGameMode;
        private static DXTextObject _lblBalancePreset;
        private static DXTextObject _lblSpawnMode;
        private static DXTextObject _lblDefeatRule;
        private static DXTextComboBox _cmbGameMode;
        private static DXTextComboBox _cmbBalancePreset;
        private static DXTextComboBox _cmbSpawnMode;
        private static DXTextComboBox _cmbDefeatRule;
        private static bool _suppressComboEvents;
        private static bool _comboThemeApplied;
        private static System.Reflection.FieldInfo _comboTextField;
        private static DXButton _btnDisbandRoom;
        private static DXButton _btnClientReady;
        private static DXObject _clientHintBg;
        private static DXTextObject _clientHintText;
        private static DXButton _btnLeaveRoom;

        // Local loopback network chaos simulator panel (inside Room View)
        private static DXObject _chaosPanel;
        private static DXObject _chaosPanelBg;
        private static DXTextObject _chaosTitleText;
        private static NativeUiToolkit.NativeActionButton _btnChaosToggle;
        private static NativeUiToolkit.NativeActionButton _btnChaosPreset;
        private static DXTextObject _chaosLatencyText;
        private static DXTextObject _chaosJitterText;
        private static DXTextObject _chaosLossText;
        private static DXObject _chaosClientNoteBg;
        private static DXTextObject _chaosClientNoteText;
        private static readonly List<NativeUiToolkit.NativeActionButton> _chaosAdjustButtons = new List<NativeUiToolkit.NativeActionButton>();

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
                    OpenHostSingleplayerMenu(L.T("房主正在选择存档...", "Host is choosing a save...", "Host is choosing a save..."), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
                    return true;
                case "open_new_survival":
                    OpenHostSingleplayerMenu(L.T("房主正在配置新生存地图...", "Host is configuring a new survival map...", "Host is configuring a new survival map..."), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
                    return true;
                case "open_custom_map":
                    OpenHostSingleplayerMenu(L.T("房主正在选择自定义地图...", "Host is choosing a custom map...", "Host is choosing a custom map..."), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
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

                var win = GameBridge.CreateZXWindow(L.T($"多人合作等候大厅 {ModInfo.Tag}", $"Co-op Lobby {ModInfo.Tag}", $"Co-op Lobby {ModInfo.Tag}"), bigWindow: true);
                if (win == null)
                {
                    ModLogger.Error("[CoopLobbyWindow] CreateZXWindow returned null.");
                    return;
                }

                BuildWindowContents(win);
                _window = win;

                var closeBtn = GameBridge.AddZXWindowBottomButton(win, 2, L.T("关闭窗口", "Close Window", "Close Window"), DXKeys.Escape, -120);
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

            var divider = CreateSolidBox(0f, 60f * u, cw, Math.Max(1f, 1.5f * u), NativeUiToolkit.BrassBorder, Color.Transparent, 0f);
            content.AddObject(divider);

            float ornW = Math.Min(cw * 0.36f, 220f * u);
            var orn = NativeUiToolkit.CreateSprite(
                (cw - ornW) * 0.5f, 54f * u, ornW, 12f * u,
                "Interface", "OrnamentVictorianA", 5, areaInPixels: false,
                colorHue: NativeUiToolkit.GoldText);
            content.AddObject(orn);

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
            leftTitle.Text = L.T("创建合作房间（房主）", "Create Co-op Room (Host)", "Create Co-op Room (Host)");
            _entryView.AddObject(leftTitle);

            float padLeft = 10f * u;
            _btnCreateSteam = CreateNativeButton(L.T("创建 Steam 房间", "Create Steam Room", "Create Steam Room"), padLeft, 40f * u, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: false);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = L.T($"创建 Steam 房间失败: {ex.Message}", $"Failed to create Steam room: {ex.Message}", $"Failed to create Steam room: {ex.Message}");
                    CoopSessionManager.StopSession();
                    RefreshUI();
                    if (!Testing.TestHarnessConfig.Enabled && !Testing.TestHarnessConfig.ControlEnabled)
                    {
                        try
                        {
                            GameBridge.ShowAlertMessageBox(L.T("无法创建 Steam 房间", "Could not create Steam room", "Could not create Steam room"), ex.Message);
                        }
                        catch { }
                    }
                }
            });
            _entryView.AddObject(_btnCreateSteam);

            float secondBtnY = 40f * u + _btnCreateSteam.Height + 18f * u;
            _btnCreateLoopback = CreateNativeButton(L.T("创建本地测试房间", "Local Test Room", "Local Test Room"), padLeft, secondBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                try
                {
                    CoopSessionManager.StartHostSession(useLoopback: true);
                    RefreshUI();
                }
                catch (Exception ex)
                {
                    _entryStatusMessage = L.T($"端口 27099 启动失败（可能已有房主在运行）: {ex.Message}", $"Failed to start on port 27099 (a host may already be running): {ex.Message}", $"Failed to start on port 27099 (a host may already be running): {ex.Message}");
                    CoopSessionManager.StopSession();
                    RefreshUI();
                }
            });
            _entryView.AddObject(_btnCreateLoopback);

            // LAN / frp TCP room (same wire protocol, host listens on 0.0.0.0).
            float lanBtnY = secondBtnY + _btnCreateLoopback.Height + 18f * u;
            _btnCreateLan = CreateNativeButton(L.T("创建局域网房间", "Create LAN Room", "Create LAN Room"), padLeft, lanBtnY, 0, CreateLanRoomClicked);
            _entryView.AddObject(_btnCreateLan);

            float lanJoinY = lanBtnY + _btnCreateLan.Height + 22f * u;
            _btnJoinLan = CreateNativeButton(L.T("加入局域网房间", "Join LAN Room", "Join LAN Room"), padLeft, lanJoinY, -30, JoinLanRoomClicked);
            _entryView.AddObject(_btnJoinLan);

            float lastBtnX = padLeft + Math.Max(190f * u, _btnJoinLan.Width + 8f * u);
            float maxLastBtnX = leftW - 110f * u;
            if (lastBtnX > maxLastBtnX)
                lastBtnX = Math.Max(padLeft + 170f * u, maxLastBtnX);
            _btnJoinLast = CreateNativeButton(L.T("加入上次", "Join Last", "Join Last"), lastBtnX, lanJoinY, 0, JoinLastLanRoomClicked, smallFont: true);
            _entryView.AddObject(_btnJoinLast);

            _lastLanAddressText = CreateTextBox(padLeft, lanJoinY + _btnJoinLan.Height + 6f * u, leftW - padLeft * 2f, 18f * u,
                9f * u, FontStyle.Regular, Color.Silver, ContentAlignment.MiddleLeft,
                Color.Transparent, Color.Transparent, 0f);
            _entryView.AddObject(_lastLanAddressText);

            // Right column: Probe & Join
            var rightTitle = CreateTextBox(rightX, 0f, rightW, 28f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightTitle.Text = L.T("加入已有房间（客机）", "Join Existing Room (Client)", "Join Existing Room (Client)");
            _entryView.AddObject(rightTitle);

            _probeCardBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, 40f * u, rightW, 96f * u, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1);
            _entryView.AddObject(_probeCardBg);

            _probeCardText = NativeUiToolkit.CreateTransparentLabel(rightX + 8f * u, 40f * u, rightW - 16f * u, 96f * u, 10.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _entryView.AddObject(_probeCardText);

            float joinBtnY = _probeCardBg.Y + _probeCardBg.Height + 14f * u;
            _btnJoinLoopback = CreateNativeButton(L.T("加入本地房间", "Join Local Room", "Join Local Room"), rightX, joinBtnY, -30, JoinLocalRoomClicked);
            _entryView.AddObject(_btnJoinLoopback);

            float refreshBtnY = joinBtnY + _btnJoinLoopback.Height + 10f * u;
            _btnRefreshProbe = CreateNativeButton(L.T("刷新本地探测", "Refresh Local Scan", "Refresh Local Scan"), rightX, refreshBtnY, 0, () =>
            {
                _entryStatusMessage = string.Empty;
                TriggerLocalProbeIfDue(force: true);
                RefreshUI();
            }, smallFont: true);
            _entryView.AddObject(_btnRefreshProbe);

            float tipY = refreshBtnY + _btnRefreshProbe.Height + 14f * u;
            var joinTipBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, tipY, rightW, 46f * u, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _entryView.AddObject(joinTipBg);

            var joinTip = NativeUiToolkit.CreateTransparentLabel(rightX + 8f * u, tipY, rightW - 16f * u, 46f * u, 10f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false,
                initialText: L.T("Steam 好友联机：\n接受邀请后自动进入等候房间。", "Steam friends: accept an invite to enter the lobby automatically.", "Steam friends: accept an invite to enter the lobby automatically."));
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
                var bg = NativeUiToolkit.CreateCrystalBackdrop(
                    0f, y, leftW, slotH, 0, areaInPixels: false,
                    tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
                bg.MouseClickInteractionEnabled = false;
                _roomView.AddObject(bg);

                // Child coordinates are relative to bg so swatches/labels render in front of slot card bg.
                var swatch = NativeUiToolkit.CreateSprite(
                    2f * u, 3f * u, 8f * u, slotH - 6f * u,
                    null, null, 2, areaInPixels: false,
                    fallbackBg: SlotColors[i], fallbackBorder: null, fallbackBorderPx: 0);
                bg.AddObject(swatch);

                var statusIcon = NativeUiToolkit.CreateSprite(
                    leftW - 196f * u, (slotH - 18f * u) * 0.5f, 18f * u, 18f * u,
                    "Interface", "StarGold", 3, areaInPixels: false);
                statusIcon.Visible = false;
                bg.AddObject(statusIcon);

                var nameLbl = NativeUiToolkit.CreateTransparentLabel(18f * u, 0f, leftW - 216f * u, slotH, 11.5f * u, FontStyle.Bold, NativeUiToolkit.IvoryText,
                    ContentAlignment.MiddleLeft, 3, areaInPixels: false);
                bg.AddObject(nameLbl);

                var badgeLbl = NativeUiToolkit.CreateTransparentLabel(leftW - 174f * u, 0f, 92f * u, slotH, 10.5f * u, FontStyle.Bold, Color.Gray,
                    ContentAlignment.MiddleRight, 3, areaInPixels: false);
                bg.AddObject(badgeLbl);

                byte targetSlot = (byte)(i + 1);
                var swapBtn = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    leftW - 76f * u, 8f * u, 68f * u, slotH - 16f * u,
                    Math.Max(8f, 9.2f * u), L.T("移至此", "Move here", "Move here"), NativeUiToolkit.IvoryText,
                    () => CoopSessionManager.RequestSeatSwap(targetSlot),
                    z: 4, areaInPixels: false);
                bg.AddObject(swapBtn);

                _slots[i] = new PlayerSlotRow
                {
                    Background = bg,
                    Swatch = swatch,
                    StatusIcon = statusIcon,
                    NameLabel = nameLbl,
                    RoleBadge = badgeLbl,
                    SwapButton = swapBtn
                };
            }

            float bannerY = slotY + 3f * slotH + 2f * slotGap + 8f * u;
            float bannerH = 52f * u;
            _roomStatusBannerBg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, bannerY, leftW, bannerH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _roomView.AddObject(_roomStatusBannerBg);

            _roomStatusBanner = NativeUiToolkit.CreateTransparentLabel(8f * u, bannerY, leftW - 16f * u, bannerH,
                10.5f * u, FontStyle.Bold, NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                3, areaInPixels: false);
            _roomView.AddObject(_roomStatusBanner);

            float bottomPanelY = bannerY + bannerH + 8f * u;
            BuildLocalChaosPanel(leftW, bottomPanelY, bodyH, u);
            BuildLanTipPanel(leftW, bottomPanelY, bodyH, u);

            // Right column: Host & Client actions using native ZXButtonSteam + native ZXComboBox selectors
            _comboThemeApplied = false;
            var rightHeader = CreateTextBox(rightX, 0f, rightW, 22f * u, 13.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            rightHeader.Text = L.T("房间操作", "Room Actions", "Room Actions");
            _roomView.AddObject(rightHeader);

            float ry = 22f * u;
            float gapY = -2f * u;

            _btnInviteSteam = CreateNativeButton(L.T("邀请 Steam 好友", "Invite Steam Friends", "Invite Steam Friends"), rightX, ry, 0, InviteSteamClicked);
            _roomView.AddObject(_btnInviteSteam);

            ry += _btnInviteSteam.Height + gapY;
            _btnHostLoadSave = CreateNativeButton(L.T("从存档加载...", "Load Save...", "Load Save..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("房主正在选择存档...", "Host is choosing a save...", "Host is choosing a save..."), GameBridge.OpenMainMenuLoadSave, rollSeed: false, HostLaunchKind.LoadSave);
            });
            _roomView.AddObject(_btnHostLoadSave);

            ry += _btnHostLoadSave.Height + gapY;
            _btnHostNewSurvival = CreateNativeButton(L.T("新建生存游戏...", "New Survival...", "New Survival..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("房主正在配置新生存地图...", "Host is configuring a new survival map...", "Host is configuring a new survival map..."), GameBridge.OpenMainMenuNewSurvival, rollSeed: true, HostLaunchKind.NewSurvival);
            });
            _roomView.AddObject(_btnHostNewSurvival);

            ry += _btnHostNewSurvival.Height + gapY;
            _btnHostCustomMap = CreateNativeButton(L.T("自定义地图...", "Custom Map...", "Custom Map..."), rightX, ry, -30, () =>
            {
                OpenHostSingleplayerMenu(L.T("房主正在选择自定义地图...", "Host is choosing a custom map...", "Host is choosing a custom map..."), GameBridge.OpenMainMenuCustomMap, rollSeed: true, HostLaunchKind.CustomMap);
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

            _roomSettingsPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, settingsTop, rightW, settingsH, -10, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _roomView.AddObject(_roomSettingsPanelBg);

            _lblGameMode = CreateTextBox(col1X, row1LblY, colW, lblH, 9f * u, FontStyle.Bold, Color.Khaki,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f);
            _lblGameMode.Text = L.T("新局模式", "New Game Mode", "New Game Mode");
            _lblGameMode.Z = 5;
            _roomView.AddObject(_lblGameMode);

            _cmbGameMode = CreateNativeComboBox(
                new List<string> { L.T("执政官共控", "Shared Control (Archon)", "Shared Control (Archon)"), L.T("独立基地 (M4)", "Separate Bases (M4)", "Separate Bases (M4)") },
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
            _lblBalancePreset.Text = L.T("新局预设", "New Game Preset", "New Game Preset");
            _lblBalancePreset.Z = 5;
            _roomView.AddObject(_lblBalancePreset);

            _cmbBalancePreset = CreateNativeComboBox(
                new List<string> { L.T("联机均衡", "Co-op Balanced", "Co-op Balanced"), L.T("联机均衡+", "Co-op Balanced+", "Co-op Balanced+"), L.T("原版纯净", "Vanilla", "Vanilla") },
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
            _lblSpawnMode.Text = L.T("出生布局", "Spawn Layout", "Spawn Layout");
            _lblSpawnMode.Z = 5;
            _roomView.AddObject(_lblSpawnMode);

            _cmbSpawnMode = CreateNativeComboBox(
                new List<string> { L.T("分离分城 (对称)", "Separated Bases (symmetric)", "Separated Bases (symmetric)"), L.T("聚集联城 (并网)", "Clustered Bases (connected)", "Clustered Bases (connected)") },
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
            _lblDefeatRule.Text = L.T("败北规则", "Defeat Rule", "Defeat Rule");
            _lblDefeatRule.Z = 5;
            _roomView.AddObject(_lblDefeatRule);

            _cmbDefeatRule = CreateNativeComboBox(
                new List<string> { L.T("流亡交接 (全灭败)", "Exile Transfer (team defeat)", "Exile Transfer (team defeat)"), L.T("一损俱损 (单灭败)", "All Bases Lost (individual defeat)", "All Bases Lost (individual defeat)") },
                CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost ? 1 : 0,
                col2X, row2CmbY, colW, cmbH, idx =>
                {
                    CoopSessionManager.SetDefeatRule(idx == 1 ? MultiFactionDefeatRule.AnyBaseLost : MultiFactionDefeatRule.AllBasesLost);
                    RefreshUI();
                });
            _cmbDefeatRule.Z = 10;
            _roomView.AddObject(_cmbDefeatRule);

            _btnDisbandRoom = CreateNativeButton(L.T("解散房间", "Disband Room", "Disband Room"), rightX, leaveY, -120, LeaveOrDisbandClicked);
            _roomView.AddObject(_btnDisbandRoom);

            // Client controls share the right column when !IsHost
            _btnClientReady = CreateNativeButton(L.T("进入准备状态", "Ready Up", "Ready Up"), rightX, 40f * u, -30, ClientReadyClicked);
            _roomView.AddObject(_btnClientReady);

            float hintY = 40f * u + _btnClientReady.Height + 16f * u;
            _clientHintBg = NativeUiToolkit.CreateCrystalBackdrop(
                rightX, hintY, rightW, 170f * u, -5, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1);
            _roomView.AddObject(_clientHintBg);

            _clientHintText = NativeUiToolkit.CreateTransparentLabel(rightX + 8f * u, hintY, rightW - 16f * u, 170f * u, 10.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _roomView.AddObject(_clientHintText);

            _btnLeaveRoom = CreateNativeButton(L.T("退出房间", "Leave Room", "Leave Room"), rightX, leaveY, -120, LeaveOrDisbandClicked);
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

            _chaosPanelBg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, 0f, leftW, chaosH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _chaosPanel.AddObject(_chaosPanelBg);

            _chaosTitleText = NativeUiToolkit.CreateTransparentLabel(10f * u, 7f * u, 192f * u, 24f * u, 10f * u, FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false, initialText: L.T("网络波动模拟 (本地测试)", "Network Conditions Simulator (Local Test)", "Network Conditions Simulator (Local Test)"));
            _chaosPanel.AddObject(_chaosTitleText);

            _btnChaosToggle = NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall, 206f * u, 6f * u, 92f * u, 26f * u, 9f * u,
                L.T("模拟: 已关闭", "Simulation: Off", "Simulation: Off"), Color.Silver, () =>
                {
                    CoopSessionManager.ToggleLocalChaosEnabled();
                    RefreshUI();
                }, z: 4, areaInPixels: false);
            _chaosPanel.AddObject(_btnChaosToggle);

            float presetX = 302f * u;
            _btnChaosPreset = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall, presetX, 7f * u, leftW - presetX - 9f * u, 24f * u, 9f * u,
                L.T("预设: 常规", "Preset: Normal", "Preset: Normal"), NativeUiToolkit.GoldText, CycleChaosPresetClicked, z: 4, areaInPixels: false);
            _chaosPanel.AddObject(_btnChaosPreset);

            float row1Y = 36f * u;
            float row2Y = 63f * u;
            float row3Y = 90f * u;
            float labelW = 190f * u;
            float rowH = 23f * u;

            _chaosLatencyText = NativeUiToolkit.CreateTransparentLabel(12f * u, row1Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosLatencyText);

            _chaosJitterText = NativeUiToolkit.CreateTransparentLabel(12f * u, row2Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosJitterText);

            _chaosLossText = NativeUiToolkit.CreateTransparentLabel(12f * u, row3Y, labelW, rowH, 9.5f * u, FontStyle.Regular, NativeUiToolkit.IvoryText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false);
            _chaosPanel.AddObject(_chaosLossText);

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

            _chaosClientNoteBg = NativeUiToolkit.CreateCrystalBackdrop(
                btnStartX, row1Y, leftW - btnStartX - 10f * u, row3Y + rowH - row1Y, 1, areaInPixels: false,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1);
            _chaosPanel.AddObject(_chaosClientNoteBg);

            _chaosClientNoteText = NativeUiToolkit.CreateTransparentLabel(
                btnStartX + 6f * u, row1Y, leftW - btnStartX - 22f * u, row3Y + rowH - row1Y,
                9.5f * u, FontStyle.Regular, Color.LightSteelBlue, ContentAlignment.MiddleLeft,
                3, areaInPixels: false);
            _chaosPanel.AddObject(_chaosClientNoteText);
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

            var bg = NativeUiToolkit.CreateCrystalBackdrop(
                0f, 0f, leftW, tipH, 0, areaInPixels: false,
                tint: NativeUiToolkit.CrystalPanelTint, borderColor: NativeUiToolkit.GoldBorder, borderPx: 1);
            _lanTipPanel.AddObject(bg);

            float padX = 11f * u;
            float textW = leftW - padX * 2f;

            var titleLbl = NativeUiToolkit.CreateTransparentLabel(padX, 7f * u, textW, 20f * u, 9.8f * u, FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false, initialText: L.T("联机通道建议：虚拟局域网推荐优先使用 Steam 房间", "Connection recommendation: use Steam rooms for virtual LAN", "Connection recommendation: use Steam rooms for virtual LAN"));
            _lanTipPanel.AddObject(titleLbl);

            var bodyLbl = NativeUiToolkit.CreateTransparentLabel(padX, 29f * u, textW, tipH - 35f * u, 9.2f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, 2, areaInPixels: false,
                initialText:
                L.T(
                    "除非为真实物理局域网连接，或完全无法访问 Steam 好友服务器，\n否则即便使用虚拟局域网，也建议通过 Steam 邀请通道建立房间：\nSteam 通道兼容虚拟局域网传输，且可借用更高带宽加快同步重载下载。",
                    "Unless using a physical LAN or unable to reach Steam, use Steam invites even over virtual LAN. Steam rooms support virtual LAN transport and can use higher bandwidth for snapshot downloads.",
                    "Unless using a physical LAN or unable to reach Steam, use Steam invites even over virtual LAN. Steam rooms support virtual LAN transport and can use higher bandwidth for snapshot downloads."));
            _lanTipPanel.AddObject(bodyLbl);
        }

        private static void AddChaosStepRow(
            float y, float startX, float w, float gap, float h, float u,
            (string Text, int Delta)[] steps, Action<int> onDelta)
        {
            for (int i = 0; i < steps.Length; i++)
            {
                int d = steps[i].Delta;
                var b = NativeUiToolkit.CreateButton(
                    NativeButtonStyle.RectangularSmall,
                    startX + i * (w + gap), y, w, h, Math.Max(8f, 8.8f * u),
                    steps[i].Text, NativeUiToolkit.IvoryText, () => onDelta(d),
                    z: 4, areaInPixels: false);
                _chaosAdjustButtons.Add(b);
                _chaosPanel.AddObject(b);
            }
        }

        private static void RefreshUI()
        {
            if (_window == null || _isClosing) return;

            CoopSessionManager.RefreshLocalExternalModsConflictIfDue();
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
            GameBridge.SetZXButtonSteamText(_btnCreateSteam, L.T("创建 Steam 房间", "Create Steam Room", "Create Steam Room"));
            GameBridge.SetZXButtonSteamText(_btnCreateLoopback, L.T("创建本地测试房间", "Local Test Room", "Local Test Room"));
            GameBridge.SetZXButtonSteamText(_btnCreateLan, L.T("创建局域网房间", "Create LAN Room", "Create LAN Room"));
            GameBridge.SetZXButtonSteamText(_btnJoinLan, L.T("加入局域网房间", "Join LAN Room", "Join LAN Room"));
            GameBridge.SetZXButtonSteamText(_btnJoinLast, L.T("加入上次", "Join Last", "Join Last"));

            string lastAddress = LanEndpointStore.LastJoinAddress;
            bool hasLastAddress = !string.IsNullOrWhiteSpace(lastAddress);
            if (_btnJoinLast != null)
                _btnJoinLast.Enabled = hasLastAddress;
            SetDynamicText(_lastLanAddressText,
                hasLastAddress ? L.T($"上次地址: {lastAddress}", $"Last address: {lastAddress}", $"Last address: {lastAddress}") : L.T("上次地址: 无", "Last address: none", "Last address: none"),
                textColor: hasLastAddress ? Color.LightGreen : Color.Silver);

            var probe = _lastProbe;
            if (probe != null && probe.IsOnline)
            {
                bool joinable = probe.PlayerCount < probe.MaxPlayers;
                string phaseLabel = DescribePhase((LobbyRoomPhase)probe.RoomPhase);
                SetBorder(_probeCardBg, joinable ? Color.SpringGreen : Color.OrangeRed, 1);
                SetDynamicText(
                    _probeCardText,
                    L.T($"检测到本地房主 (127.0.0.1:27099)\n房主: {probe.HostName}   |   人数: {probe.PlayerCount} / {probe.MaxPlayers}\n",
                        $"Local host detected (127.0.0.1:27099)\nHost: {probe.HostName}   |   Players: {probe.PlayerCount} / {probe.MaxPlayers}\n",
                        $"Local host detected (127.0.0.1:27099)\nHost: {probe.HostName}   |   Players: {probe.PlayerCount} / {probe.MaxPlayers}\n") +
                    L.T($"状态: {phaseLabel}", $"Status: {phaseLabel}", $"Status: {phaseLabel}"),
                    textColor: joinable ? Color.LightGreen : Color.Orange);
                _btnJoinLoopback.Enabled = joinable;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback, joinable ? L.T("加入本地房间", "Join Local Room", "Join Local Room") : L.T("本地房间已满", "Local room is full", "Local room is full"));
                GameBridge.SetZXButtonSteamHue(_btnJoinLoopback, joinable ? -30 : 0);
            }
            else
            {
                SetBorder(_probeCardBg, NativeUiToolkit.DimBrassBorder, 1);
                SetDynamicText(
                    _probeCardText,
                    L.T("未检测到本地房主 (127.0.0.1:27099)\n请先在另一窗口点击 [创建本地测试房间]，\n",
                        "No local host detected (127.0.0.1:27099)\nClick [Local Test Room] in another game window first,\n",
                        "No local host detected (127.0.0.1:27099)\nClick [Local Test Room] in another game window first,\n") +
                    L.T("或等待 1.5 秒自动探测。", "or wait 1.5 seconds for an automatic scan.", "or wait 1.5 seconds for an automatic scan."),
                    textColor: Color.Silver);
                _btnJoinLoopback.Enabled = false;
                GameBridge.SetZXButtonSteamText(_btnJoinLoopback, L.T("暂未检测到主机", "No host detected yet", "No host detected yet"));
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
            string modeTitle = isMultiFaction ? L.T("独立基地合作 (M4)", "Separate Bases (M4)", "Separate Bases (M4)") : L.T("执政官共控模式", "Shared Control (Archon)", "Shared Control (Archon)");
            SetDynamicText(_rosterHeaderText, L.T($"房间成员 ({peers.Count} / 3) — {modeTitle}", $"Room members ({peers.Count} / 3) — {modeTitle}", $"Room members ({peers.Count} / 3) — {modeTitle}"));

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
                    if (row.Background != null)
                    {
                        row.Background.Saturation = 1f;
                        row.Background.Brightness = isMe ? 1.05f : 0.94f;
                        SetBorder(row.Background, isMe ? SlotColors[i] : NativeUiToolkit.GoldBorder, isMe ? 2 : 1);
                    }
                    if (row.Swatch != null)
                        row.Swatch.Image = DXImage.FromColor(SlotColors[i]);

                    SetDynamicText(row.NameLabel, L.T($"P{slotFactionId} · {match.PlayerName}{(isMe ? " (我)" : "")}",
                        $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (You)" : "")}",
                        $"P{slotFactionId} · {match.PlayerName}{(isMe ? " (You)" : "")}"),
                        textColor: NativeUiToolkit.IvoryText);

                    if (isSlotHost)
                    {
                        if (row.StatusIcon != null)
                        {
                            row.StatusIcon.Visible = true;
                            NativeUiToolkit.ApplySprite(row.StatusIcon, "Interface", "StarGold");
                            row.StatusIcon.ColorHue = Color.White;
                        }
                        SetDynamicText(row.RoleBadge, L.T("房主", "Host", "Host"), textColor: NativeUiToolkit.GoldText);
                    }
                    else if (match.IsReady)
                    {
                        if (row.StatusIcon != null)
                        {
                            row.StatusIcon.Visible = true;
                            NativeUiToolkit.ApplySprite(row.StatusIcon, "Interface", "CheckMark");
                            row.StatusIcon.ColorHue = Color.White;
                        }
                        SetDynamicText(row.RoleBadge, L.T("已准备", "Ready", "Ready"), textColor: NativeUiToolkit.MintText);
                    }
                    else
                    {
                        if (row.StatusIcon != null) row.StatusIcon.Visible = false;
                        SetDynamicText(row.RoleBadge, L.T("未准备", "Not ready", "Not ready"), textColor: Color.Orange);
                    }

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && !isMe;
                        if (row.SwapButton.Visible)
                        {
                            row.SwapButton.UpdateState(L.T("互换", "Swap", "Swap"), NativeUiToolkit.GoldText, hueRotation: 0f, colorHue: Color.White);
                        }
                    }
                }
                else
                {
                    if (row.Background != null)
                    {
                        row.Background.Saturation = 0.35f;
                        row.Background.Brightness = 0.72f;
                        SetBorder(row.Background, NativeUiToolkit.DimBrassBorder, 1);
                    }
                    if (row.Swatch != null)
                        row.Swatch.Image = DXImage.FromColor(Color.FromArgb(90, SlotColors[i]));
                    if (row.StatusIcon != null) row.StatusIcon.Visible = false;

                    SetDynamicText(row.NameLabel, L.T($"P{slotFactionId} · 空位（等待玩家加入）",
                        $"P{slotFactionId} · Open slot (waiting for a player)",
                        $"P{slotFactionId} · Open slot (waiting for a player)"),
                        textColor: Color.DimGray);
                    SetDynamicText(row.RoleBadge, L.T("空位", "Open slot", "Open slot"), textColor: Color.DimGray);

                    if (row.SwapButton != null)
                    {
                        row.SwapButton.Visible = canSwapSeat && slotFactionId != localSlot;
                        if (row.SwapButton.Visible)
                        {
                            row.SwapButton.UpdateState(L.T("移至此", "Move here", "Move here"), NativeUiToolkit.IvoryText, hueRotation: 52f, colorHue: Color.White);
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
            if (_clientHintBg != null) _clientHintBg.Visible = !isHost;
            _clientHintText.Visible = !isHost;
            _btnLeaveRoom.Visible = !isHost;

            string presetDesc = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);

            if (isHost)
            {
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
                        ? L.T("大厅创建失败", "Lobby creation failed", "Lobby creation failed")
                        : ((isSteam && !lobbyValid) ? L.T("正在创建大厅...", "Creating lobby...", "Creating lobby...") : L.T("邀请 Steam 好友", "Invite Steam Friends", "Invite Steam Friends")));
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
                bool blockedByMismatch = CoopSessionManager.HasVersionMismatch || CoopSessionManager.HasLocalExternalModsConflict;
                _btnClientReady.Enabled = joined && (!blockedByMismatch || ready);
                string readyBtnLabel = !joined
                    ? L.T("正在连接房主...", "Connecting to host...", "Connecting to host...")
                    : (ready
                        ? L.T("取消准备", "Cancel Ready", "Cancel Ready")
                        : (CoopSessionManager.HasLocalExternalModsConflict
                            ? L.T("请先禁用外部模组", "Disable external mods first", "Disable external mods first")
                            : (CoopSessionManager.HasVersionMismatch ? L.T("版本/环境不一致", "Version/environment mismatch", "Version/environment mismatch") : L.T("进入准备状态", "Ready Up", "Ready Up"))));
                GameBridge.SetZXButtonSteamText(_btnClientReady, readyBtnLabel);
                GameBridge.SetZXButtonSteamHue(_btnClientReady, (ready || blockedByMismatch) ? 0 : -30);

                string defeatDesc = CoopSessionManager.DefeatRule == MultiFactionDefeatRule.AnyBaseLost
                    ? L.T("一损俱损 (任意基地沦陷即败)", "All Bases Lost (any base lost means defeat)", "All Bases Lost (any base lost means defeat)")
                    : L.T("流亡交接 (全员基地沦陷才败)", "Exile Transfer (defeat only when all bases are lost)", "Exile Transfer (defeat only when all bases are lost)");
                string spawnDesc = CoopSessionManager.SpawnMode == MultiFactionSpawnMode.Clustered
                    ? L.T("聚集联城 (18~24格并网)", "Clustered Bases (18–24 tile connection)", "Clustered Bases (18–24 tile connection)")
                    : L.T("分离分城 (85~105格对称)", "Separated Bases (symmetric, 85–105 tiles)", "Separated Bases (symmetric, 85–105 tiles)");
                string modeDesc = isMultiFaction
                    ? $"\n  合作模式: 独立基地 (M4)\n  出生布局: {spawnDesc}\n  败北规则: {defeatDesc}"
                    : "\n  合作模式: 执政官共控";

                SetDynamicText(_clientHintText, (CoopSessionManager.RoomPhase == LobbyRoomPhase.InGame
                    ? L.T("  房主当前正在对局中，\n  等待房主返回大厅或同步重连。",
                        "  The host is currently in a match.\n  Wait for the host to return to the lobby or reconnect.",
                        "  The host is currently in a match.\n  Wait for the host to return to the lobby or reconnect.")
                    : L.T("  点击上方按钮切换准备状态。\n  全员准备后房主即可选图或读档，\n  加载完毕后将自动同步并开始。",
                        "  Click the button above to toggle readiness.\n  Once everyone is ready, the host can select a map or load a save.\n  The game will sync and start automatically after loading.",
                        "  Click the button above to toggle readiness.\n  Once everyone is ready, the host can select a map or load a save.\n  The game will sync and start automatically after loading."))
                    + $"{modeDesc}\n  {L.T("新生存预设", "New survival preset", "New survival preset")}: {presetDesc}");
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

            SetBorder(_chaosPanelBg, enabled ? Color.Orange : NativeUiToolkit.DimBrassBorder, 1);
            SetDynamicText(_chaosTitleText,
                enabled ? L.T("网络波动模拟 (模拟中)", "Network Conditions Simulator (active)", "Network Conditions Simulator (active)") : L.T("网络波动模拟 (本地测试)", "Network Conditions Simulator (Local Test)", "Network Conditions Simulator (Local Test)"),
                textColor: enabled ? Color.Orange : NativeUiToolkit.GoldText);

            int estRtt = lat * 2 + jit;
            SetDynamicText(_chaosLatencyText, L.T($"单向延迟: {lat} ms (RTT~{estRtt}ms)", $"One-way latency: {lat} ms (RTT ~{estRtt} ms)", $"One-way latency: {lat} ms (RTT ~{estRtt} ms)"),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);
            SetDynamicText(_chaosJitterText, L.T($"随机抖动: 0~{jit} ms", $"Random jitter: 0–{jit} ms", $"Random jitter: 0–{jit} ms"),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);
            SetDynamicText(_chaosLossText, L.T($"随机丢包: {loss * 100.0:0.#} %", $"Random packet loss: {loss * 100.0:0.#}%", $"Random packet loss: {loss * 100.0:0.#}%"),
                textColor: enabled ? NativeUiToolkit.IvoryText : Color.Silver);

            _btnChaosToggle.Visible = canEdit;
            _btnChaosPreset.Visible = canEdit;
            foreach (var b in _chaosAdjustButtons)
            {
                b.Visible = canEdit;
            }

            if (canEdit)
            {
                if (_chaosClientNoteBg != null) _chaosClientNoteBg.Visible = false;
                _chaosClientNoteText.Visible = false;
                if (enabled)
                {
                    _btnChaosToggle.UpdateState(L.T("模拟: 已开启", "Simulation: On", "Simulation: On"), NativeUiToolkit.GoldText, hueRotation: -30f, colorHue: Color.White);
                }
                else
                {
                    _btnChaosToggle.UpdateState(L.T("模拟: 已关闭", "Simulation: Off", "Simulation: Off"), Color.Silver, hueRotation: 0f, colorHue: Color.FromArgb(255, 148, 152, 145));
                }

                string presetName = DetectChaosPresetName(lat, jit, loss);
                _btnChaosPreset.UpdateState(L.T($"预设: {presetName}", $"Preset: {presetName}", $"Preset: {presetName}"), NativeUiToolkit.GoldText, hueRotation: 0f, colorHue: Color.White);
            }
            else
            {
                if (_chaosClientNoteBg != null) _chaosClientNoteBg.Visible = true;
                _chaosClientNoteText.Visible = true;
                string note = lockedByEnv
                    ? "已由环境变量 TABCOOP_CHAOS\n锁定参数，界面不可修改。"
                    : (enabled
                        ? "当前已开启（由房主同步）\n双向均已应用相同延迟/丢包，\n顶部状态栏可查看实时 RTT。"
                        : "当前未开启（由房主同步）\n房主可在左侧实时开启并调参。");
                SetBorder(_chaosClientNoteBg, enabled ? Color.Orange : NativeUiToolkit.DimBrassBorder, 1);
                SetDynamicText(_chaosClientNoteText, note,
                    textColor: enabled ? Color.Orange : Color.LightSteelBlue);
            }
        }

        private static string DetectChaosPresetName(int lat, int jit, double loss)
        {
            foreach (var p in ChaosPresets)
            {
                if (p.LatencyMs == lat && p.JitterMs == jit && Math.Abs(p.LossRate - loss) < 0.0005)
                    return p.Name;
            }
            return L.T("自定义", "Custom", "Custom");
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
            if (CoopSessionManager.HasLocalExternalModsConflict)
            {
                SetBorder(_roomStatusBannerBg, Color.OrangeRed, 2);
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.LocalExternalModsSummary}\n请在主菜单【模组】界面禁用上述影响同步的模组（纯客户端辅助模组无需关闭）",
                    textColor: Color.OrangeRed);
                return;
            }

            if (CoopSessionManager.HasVersionMismatch)
            {
                SetBorder(_roomStatusBannerBg, Color.OrangeRed, 2);
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.VersionMismatchSummary}\n请双方统一 Mod 版本与运行环境（禁用影响同步的子模组）后重连房间",
                    textColor: Color.OrangeRed);
                return;
            }

            if (!string.IsNullOrEmpty(CoopSessionManager.SteamLobbyError))
            {
                string hintLine = isHost
                    ? L.T("请点击右侧 [大厅创建失败] 查看排查建议，或解散房间重试", "Click [Lobby creation failed] on the right for troubleshooting, or disband and retry.", "Click [Lobby creation failed] on the right for troubleshooting, or disband and retry.")
                    : L.T("请确认 Steam 在线状态与网络连接正常，或退出后重新接受邀请", "Check Steam status and your network connection, or exit and accept the invite again.", "Check Steam status and your network connection, or exit and accept the invite again.");
                SetBorder(_roomStatusBannerBg, Color.OrangeRed, 2);
                SetDynamicText(_roomStatusBanner,
                    $"{CoopSessionManager.SteamLobbyError}\n{hintLine}",
                    textColor: Color.OrangeRed);
                return;
            }

            string safeModsSuffix = string.IsNullOrEmpty(CoopSessionManager.LocalClientSafeModsSummary)
                ? string.Empty
                : $"\n{CoopSessionManager.LocalClientSafeModsSummary}";

            if (isHost)
            {
                if (!CoopSessionManager.HasJoinedClient)
                {
                    SetBorder(_roomStatusBannerBg, Color.Orange, 1);
                    SetDynamicText(_roomStatusBanner,
                        L.T("等待至少 1 名客机加入房间后，方可开启或读取游戏", "Wait for at least one client to join before starting or loading a game", "Wait for at least one client to join before starting or loading a game") + safeModsSuffix,
                        textColor: Color.Orange);
                }
                else if (!CoopSessionManager.AreAllClientsReady)
                {
                    SetBorder(_roomStatusBannerBg, NativeUiToolkit.GoldBorder, 1);
                    SetDynamicText(_roomStatusBanner,
                        L.T($"已有 {peerCount} 名玩家在房间，等待所有客机进入准备状态...", $"{peerCount} player(s) are in the room. Waiting for all clients to ready up...", $"{peerCount} player(s) are in the room. Waiting for all clients to ready up...") + safeModsSuffix,
                        textColor: NativeUiToolkit.GoldText);
                }
                else
                {
                    string presetLabel = CoopBalanceManager.DescribePreset(CoopSessionManager.BalancePreset);
                    SetBorder(_roomStatusBannerBg, Color.SpringGreen, 2);
                    SetDynamicText(_roomStatusBanner,
                        (!string.IsNullOrEmpty(CoopSessionManager.LocalClientSafeModsSummary)
                            ? L.T($"全员已准备就绪！请在右侧开启游戏（新生存预设: {presetLabel}）{safeModsSuffix}", $"Everyone is ready! Start on the right (new survival preset: {presetLabel}){safeModsSuffix}", $"Everyone is ready! Start on the right (new survival preset: {presetLabel}){safeModsSuffix}")
                            : L.T($"全员已准备就绪！请在右侧开启游戏\n新生存预设: {presetLabel}（读原版档/自定义图固定为执政官原版）",
                                $"Everyone is ready! Start using the controls on the right.\nNew survival preset: {presetLabel} (vanilla saves/custom maps use vanilla Archon rules)",
                                $"Everyone is ready! Start using the controls on the right.\nNew survival preset: {presetLabel} (vanilla saves/custom maps use vanilla Archon rules)")),
                        textColor: NativeUiToolkit.MintText);
                }
                return;
            }

            if (CoopSessionManager.Transport.LocalPlayerId == 0)
            {
                SetBorder(_roomStatusBannerBg, NativeUiToolkit.GoldBorder, 1);
                SetDynamicText(_roomStatusBanner,
                    L.T("正在与房主建立联机握手...", "Establishing a network handshake with the host...", "Establishing a network handshake with the host..."),
                    textColor: NativeUiToolkit.GoldText);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostSelectingMenu)
            {
                SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                SetDynamicText(_roomStatusBanner,
                    string.IsNullOrEmpty(CoopSessionManager.HostActionHint)
                        ? L.T("房主正在选择地图或存档...", "The host is selecting a map or save...", "The host is selecting a map or save...")
                        : CoopSessionManager.HostActionHint,
                    textColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.TryGetSnapshotProgressUiState(out var snapUi) && snapUi.Active)
            {
                SetBorder(_roomStatusBannerBg, Color.DeepSkyBlue, 1);
                SetDynamicText(_roomStatusBanner,
                    $"{snapUi.Title} — {snapUi.Detail}",
                    textColor: Color.Cyan);
                return;
            }

            if (CoopSessionManager.RoomPhase == LobbyRoomPhase.HostLoadingLevel)
            {
                SetBorder(_roomStatusBannerBg, Color.Cyan, 1);
                SetDynamicText(_roomStatusBanner,
                    L.T("房主正在加载游戏，即将自动接收存档快照并同步进入...", "The host is loading. The save snapshot will be received and synchronized automatically...", "The host is loading. The save snapshot will be received and synchronized automatically..."),
                    textColor: Color.Cyan);
                return;
            }

            bool meReady = CoopSessionManager.LocalPeer != null && CoopSessionManager.LocalPeer.IsReady;
            SetBorder(_roomStatusBannerBg, meReady ? Color.SpringGreen : Color.Orange, meReady ? 2 : 1);
            SetDynamicText(_roomStatusBanner,
                (meReady ? L.T("您已准备就绪，等待房主开始游戏...", "You are ready; waiting for the host to start...", "You are ready; waiting for the host to start...") : L.T("请点击右侧 [进入准备状态] 以通知房主开局", "Click [Ready Up] on the right to notify the host that you are ready", "Click [Ready Up] on the right to notify the host that you are ready")) + safeModsSuffix,
                textColor: meReady ? NativeUiToolkit.MintText : Color.Orange);
        }

        private static void RefreshHeaderAndConnections(bool inSession)
        {
            string persona = L.T("本地玩家", "Local player", "Local player");
            string steamTag = L.T("未连接 Steam", "Steam not connected", "Steam not connected");
            try
            {
                persona = SteamFriends.GetPersonaName() ?? Environment.UserName ?? "Player";
                var sid = SteamUser.GetSteamID();
                if (sid.IsValid()) steamTag = $"SteamID: {sid.m_SteamID}";
            }
            catch { }

            if (!inSession)
            {
                SetDynamicText(_identityLabel, L.T($"当前玩家: {persona} ({steamTag})   |   状态: 未加入房间", $"Player: {persona} ({steamTag})   |   Status: not in a room", $"Player: {persona} ({steamTag})   |   Status: not in a room"),
                    textColor: Color.Khaki);
                if (_connLine1 != null) _connLine1.Visible = false;
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            byte mySlot = CoopSessionManager.GetFactionSlotForTransportId(CoopSessionManager.Transport.LocalPlayerId);
            string role = CoopSessionManager.Transport.IsHost ? L.T($"房主 P{mySlot}", $"Host P{mySlot}", $"Host P{mySlot}") : L.T($"客机 P{mySlot}", $"Client P{mySlot}", $"Client P{mySlot}");
            var snapshots = CoopSessionManager.GetRoomPeerConnectionSnapshots();
            int delayTicks = CoopSessionManager.InputDelayTicks;
            int delayMs = (int)Math.Round(delayTicks * Determinism.LockstepClock.MsPerLogicTick);

            if (snapshots.Count == 0)
            {
                string modeLabel = CoopSessionManager.IsLanSession
                    ? L.T("局域网 TCP", "LAN TCP", "LAN TCP")
                    : (CoopSessionManager.IsLocalLoopbackSession ? L.T("本地回环", "Local loopback", "Local loopback") : "Steam P2P");
                SetDynamicText(_identityLabel,
                    L.T($"当前玩家: {persona}  |  角色: {role}  |  模式: {modeLabel}", $"Player: {persona}  |  Role: {role}  |  Mode: {modeLabel}", $"Player: {persona}  |  Role: {role}  |  Mode: {modeLabel}"),
                    textColor: Color.SpringGreen);
                if (_connLine1 != null)
                {
                    _connLine1.Visible = true;
                    SetDynamicText(_connLine1, L.T("链路状态: 等待客机加入后探测直连/中继方式与推算实际延迟...", "Link status: waiting for a client before probing direct/relay path and estimated latency...", "Link status: waiting for a client before probing direct/relay path and estimated latency..."),
                        textColor: Color.Silver);
                }
                if (_connLine2 != null) _connLine2.Visible = false;
                return;
            }

            string roomSyncNote = snapshots.Count >= 2
                ? $"{delayTicks}t ({delayMs}ms, {L.T("3人协同", "3-player co-op", "3-player co-op")})"
                : $"{delayTicks}t ({delayMs}ms)";
            SetDynamicText(_identityLabel,
                L.T($"当前玩家: {persona}  |  角色: {role}  |  全房同步缓冲: {roomSyncNote}",
                    $"Player: {persona}  |  Role: {role}  |  Room sync buffer: {roomSyncNote}",
                    $"Player: {persona}  |  Role: {role}  |  Room sync buffer: {roomSyncNote}"),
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
                ? L.T($"推算实际延迟: ~{snap.EstimatedActualDelayMs:F0}ms (链路RTT {snap.RawRttMs:F0}ms)", $"Estimated actual latency: ~{snap.EstimatedActualDelayMs:F0} ms (link RTT {snap.RawRttMs:F0} ms)", $"Estimated actual latency: ~{snap.EstimatedActualDelayMs:F0} ms (link RTT {snap.RawRttMs:F0} ms)")
                : L.T("推算实际延迟: 探测中...", "Estimated actual latency: probing...", "Estimated actual latency: probing...");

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
                    ? L.T($"  |  存档通道: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})", $"  |  Snapshot path: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})", $"  |  Snapshot path: {TranslatePathSummary(snap.BulkPathSummary)} ({speedStr})")
                    : L.T($"  |  存档测速: {speedStr}", $"  |  Snapshot throughput: {speedStr}", $"  |  Snapshot throughput: {speedStr}");
            }

            string text = L.T($"  P{snap.PlayerId} ({snap.PlayerName}) ↔ 房主: {pathZh}  |  {delayText}{bulkTag}", $"  P{snap.PlayerId} ({snap.PlayerName}) ↔ Host: {pathZh}  |  {delayText}{bulkTag}", $"  P{snap.PlayerId} ({snap.PlayerName}) ↔ Host: {pathZh}  |  {delayText}{bulkTag}");
            SetDynamicText(target, text, textColor: color);
        }

        private static string TranslatePathSummary(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return L.T("探测中", "Probing", "Probing");
            if (raw.StartsWith("Direct ", StringComparison.Ordinal))
                return L.T("UDP直连 (", "UDP direct (", "UDP direct (") + raw.Substring("Direct ".Length) + ")";
            if (raw == "Steam Relay") return L.T("Steam 中继 (Relay)", "Steam Relay", "Steam Relay");
            if (raw == "Steam Direct") return L.T("Steam 直连 (P2P)", "Steam Direct (P2P)", "Steam Direct (P2P)");
            if (raw == "Steam Connecting") return L.T("Steam 连接中...", "Steam connecting...", "Steam connecting...");
            if (raw == "Steam Idle") return L.T("Steam 待握手", "Steam handshake pending", "Steam handshake pending");
            if (raw.StartsWith(L.T("Local Loopback", "Local Loopback", "Local Loopback"), StringComparison.Ordinal))
                return raw.Replace(L.T("Local Loopback", "Local Loopback", "Local Loopback"), L.T("本地回环", "Local loopback", "Local loopback"));
            if (raw.StartsWith(L.T("LAN TCP", "LAN TCP", "LAN TCP"), StringComparison.Ordinal))
                return raw.Replace(L.T("LAN TCP", "LAN TCP", "LAN TCP"), L.T("局域网 TCP", "LAN TCP", "LAN TCP"));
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
                _entryStatusMessage = L.T($"连接本地房主失败: {ex.Message}", $"Failed to connect to local host: {ex.Message}", $"Failed to connect to local host: {ex.Message}");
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
                L.T("创建局域网房间", "Create LAN Room", "Create LAN Room"),
                L.T("请输入监听端口（默认 27099；frp/nps 请映射这个 TCP 端口）：", "Enter the listen port (default 27099; map this TCP port in frp/nps):", "Enter the listen port (default 27099; map this TCP port in frp/nps):"),
                defaultPort.ToString(),
                text =>
                {
                    if (!int.TryParse((text ?? string.Empty).Trim(), out int port) || port <= 0 || port > 65535)
                    {
                        _entryStatusMessage = L.T("端口无效，请输入 1~65535。", "Invalid port. Enter a value from 1 to 65535.", "Invalid port. Enter a value from 1 to 65535.");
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
                        _entryStatusMessage = L.T($"创建局域网房间失败: {ex.Message}", $"Failed to create LAN room: {ex.Message}", $"Failed to create LAN room: {ex.Message}");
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
                L.T("加入局域网房间", "Join LAN Room", "Join LAN Room"),
                L.T("请输入房主地址（IP 或域名:端口，例如 192.168.1.10:27099 或 xxx.sakurafrp.com:37099）：", "Enter the host address (IP or hostname:port, e.g. 192.168.1.10:27099 or xxx.sakurafrp.com:37099):", "Enter the host address (IP or hostname:port, e.g. 192.168.1.10:27099 or xxx.sakurafrp.com:37099):"),
                defaultTarget,
                text =>
                {
                    string target = (text ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(target))
                    {
                        _entryStatusMessage = L.T("地址不能为空。", "Address cannot be empty.", "Address cannot be empty.");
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
                        _entryStatusMessage = L.T($"连接局域网房主失败: {ex.Message}", $"Failed to connect to LAN host: {ex.Message}", $"Failed to connect to LAN host: {ex.Message}");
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
                _entryStatusMessage = L.T("还没有可用的上次地址，请先手动加入一次局域网房间。", "No previous address available. Join a LAN room manually first.", "No previous address available. Join a LAN room manually first.");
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
                _entryStatusMessage = L.T($"连接上次房间失败: {ex.Message}", $"Failed to connect to the previous room: {ex.Message}", $"Failed to connect to the previous room: {ex.Message}");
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
                        L.T("Steam 大厅创建失败", "Steam lobby creation failed", "Steam lobby creation failed"),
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
                case LobbyRoomPhase.InLobby: return L.T("等候大厅中", "In lobby", "In lobby");
                case LobbyRoomPhase.HostSelectingMenu: return L.T("房主正在选图", "Host selecting a map", "Host selecting a map");
                case LobbyRoomPhase.HostLoadingLevel: return L.T("正在加载同步关卡", "Loading synchronized level", "Loading synchronized level");
                case LobbyRoomPhase.InGame: return L.T("游戏中（支持重连/中途加入）", "In game (reconnect/late join supported)", "In game (reconnect/late join supported)");
                default: return "就绪";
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
                cb.Image = DXImage.FromColor(NativeUiToolkit.CrystalDarkBg);
                cb.Border = new DXShaderEffect_Border(NativeUiToolkit.GoldBorder, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
                if (cb.ListView != null)
                {
                    cb.ListView.ShaderEffect = null;
                    cb.ListView.Image = DXImage.FromColor(Color.FromArgb(245, 10, 24, 18));
                    cb.ListView.Border = new DXShaderEffect_Border(NativeUiToolkit.GoldBorder, 1, DXShaderEffect_Border.TBorderUnit.InPixels, DXShaderEffect_Border.TBorderType.Inside);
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

        private static void SetBorder(DXObject obj, Color borderColor, int widthPx)
        {
            if (obj == null) return;
            obj.ShaderEffect = new DXShaderEffect_Border(
                borderColor,
                widthPx,
                DXShaderEffect_Border.TBorderUnit.InPixels,
                DXShaderEffect_Border.TBorderType.Inside);
        }

        private static void ResetTextSurface(DXTextObject obj)
        {
            NativeUiToolkit.ResetTextSurface(obj);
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
