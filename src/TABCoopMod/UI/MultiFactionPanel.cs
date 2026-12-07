using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using TABCoopMod.Commands;
using TABCoopMod.Core;
using TABCoopMod.Determinism;
using TABCoopMod.Patches;
using TABCoopMod.Sync;

namespace TABCoopMod.UI
{
    /// <summary>
    /// Lightweight in-game Multi-Faction HUD panel (toggled via F7 or top-center badge):
    /// Tab 0: Ally Market Resource Transfer (20% fee, 0% when CoopMayor_ZeroTransferFee is active)
    /// Tab 1: Functional Wonder Two-Phase Crowdfunding (The Beholder, The Academy, The Lightning Spire)
    /// Attaches flat AreaInPixels DXTextObjects directly to DXIsometricGridObject.Current (matching
    /// PauseSyncController's proven screen-anchored pattern) with Z > 2147483600 so Fog of War never dims it.
    /// </summary>
    public static class MultiFactionPanel
    {
        public static bool IsOpen { get; private set; }
        public static int ActiveTab { get; private set; } // 0 = Market, 1 = Wonders
        public static FunctionalWonderType SelectedWonder { get; private set; } = FunctionalWonderType.Telescope;
        public static byte SelectedRecipientPlayer { get; private set; } = 2;

        private static readonly List<DXObject> _allPanelWidgets = new List<DXObject>();
        private static readonly List<DXObject> _marketWidgets = new List<DXObject>();
        private static readonly List<DXObject> _wonderWidgets = new List<DXObject>();

        private static NativeUiToolkit.NativeActionButton _badgeBtn;
        private static DXObject _panelInnerBg;
        private static DXObject _panelBg;
        private static DXObject _titleBarBg;
        private static DXTextObject _headerText;
        private static NativeUiToolkit.NativeActionButton _btnTabMarket;
        private static NativeUiToolkit.NativeActionButton _btnTabWonder;
        private static NativeUiToolkit.NativeActionButton _btnClose;

        // Tab 0
        private static DXTextObject _marketStatusLabel;
        private static readonly NativeUiToolkit.NativeActionButton[] _recipientButtons = new NativeUiToolkit.NativeActionButton[3];
        private static readonly DXTextObject[] _resRowLabels = new DXTextObject[5];

        // Tab 1
        private static readonly NativeUiToolkit.NativeActionButton[] _wonderSubTabs = new NativeUiToolkit.NativeActionButton[3];
        private static DXTextObject _wonderPhaseLabel;
        private static readonly DXTextObject[] _wonderResLabels = new DXTextObject[5];
        private static NativeUiToolkit.NativeActionButton _btnWithdrawAll;
        private static NativeUiToolkit.NativeProgressBar _wonderProgressBar;
        private static DXTextObject _wonderProgText;

        private static double _lastRefreshTicks = -1000.0;
        private static DXObject _attachedParent;
        private static float _lastScreenW;

        private static readonly string[] ResourceIconNames =
        {
            "IconGold", "IconWood", "IconStone", "IconIron", "IconOil"
        };

        public static void Toggle() => SetOpen(!IsOpen);

        public static void SetOpen(bool open, int? tab = null, FunctionalWonderType? wonder = null)
        {
            if (tab.HasValue) ActiveTab = tab.Value == 1 ? 1 : 0;
            if (wonder.HasValue) SelectedWonder = wonder.Value;
            IsOpen = open && CoopSessionManager.IsMultiFactionActive && CoopSessionManager.IsInSyncedLevel;
            if (IsOpen)
                EnsureDefaultRecipient();
            RefreshNow();
        }

        public static void OpenToWonderTab(FunctionalWonderType wonder) => SetOpen(true, tab: 1, wonder: wonder);

        public static void Reset()
        {
            IsOpen = false;
            ActiveTab = 0;
            _lastRefreshTicks = -1000.0;
            DestroyUi();
        }

        public static void Tick()
        {
            if (!CoopSessionManager.IsMultiFactionActive || !CoopSessionManager.IsInSyncedLevel
                || LockstepClock.LoadingLevel || GameBridge.CurrentLevelState == null)
            {
                if (_attachedParent != null) DestroyUi();
                return;
            }

            double now = DXHelper_Environment.Ticks;
            if (now - _lastRefreshTicks < 120.0 && now >= _lastRefreshTicks)
                return;
            _lastRefreshTicks = now;

            RefreshNow();
        }

        private static void EnsureDefaultRecipient()
        {
            byte me = CommandInterceptor.LocalPlayerId;
            if (SelectedRecipientPlayer >= 1 && SelectedRecipientPlayer <= 3
                && SelectedRecipientPlayer != me
                && FactionOwnershipTracker.IsSlotParticipating(SelectedRecipientPlayer)
                && !FactionOwnershipTracker.IsExiled(SelectedRecipientPlayer))
            {
                return;
            }
            for (byte p = 1; p <= 3; p++)
            {
                if (p != me && FactionOwnershipTracker.IsSlotParticipating(p) && !FactionOwnershipTracker.IsExiled(p))
                {
                    SelectedRecipientPlayer = p;
                    return;
                }
            }
        }

        private static void RefreshNow()
        {
            var grid = DXIsometricGridObject.Current;
            if (grid == null) return;

            float sw = DXScene.ScreenArea.Width > 0 ? DXScene.ScreenArea.Width : 1920f;
            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (!object.ReferenceEquals(_attachedParent, grid) || Math.Abs(_lastScreenW - sw) > 4f)
                {
                    DestroyUi();
                    BuildUi(grid, sw);
                }

                if (_badgeBtn != null)
                {
                    _badgeBtn.Visible = true;
                    bool anyReady = false;
                    bool anyResearching = false;
                    int bestResearchPct = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        var ws = WonderCrowdfundManager.GetState((FunctionalWonderType)i);
                        if (ws == null) continue;
                        if (ws.Phase == WonderPhase.ReadyVoucher)
                            anyReady = true;
                        else if (ws.Phase == WonderPhase.Researching)
                        {
                            anyResearching = true;
                            int pct = (int)(ws.ResearchProgress01 * 100f);
                            if (pct > bestResearchPct) bestResearchPct = pct;
                        }
                    }
                    string badgeText = anyReady
                        ? L.T("[F7] 盟友/奇观 (就绪!)", "[F7] Allies/Wonders (Ready!)", "[F7] Allies/Wonders (Ready!)")
                        : (anyResearching ? L.T($"[F7] 奇观研究中 ({bestResearchPct}%)", $"[F7] Wonder research ({bestResearchPct}%)", $"[F7] Wonder research ({bestResearchPct}%)") : L.T("[F7] 盟友贸易 & 奇观", "[F7] Ally Market & Wonders", "[F7] Ally Market & Wonders"));
                    Color badgeFg = anyReady
                        ? NativeUiToolkit.MintText
                        : (anyResearching ? Color.FromArgb(255, 196, 240, 255) : NativeUiToolkit.GoldText);
                    float badgeHue = anyReady ? 105f : (anyResearching ? 175f : 0f);
                    string badgeIcon = anyReady || anyResearching ? "IconWonders" : "IconGold";
                    _badgeBtn.UpdateState(badgeText, badgeFg, hueRotation: badgeHue, colorHue: Color.White,
                        iconCategory: "Icons", iconName: badgeIcon);
                }

                for (int i = 0; i < _allPanelWidgets.Count; i++)
                    _allPanelWidgets[i].Visible = IsOpen;
                for (int i = 0; i < _marketWidgets.Count; i++)
                    _marketWidgets[i].Visible = IsOpen && ActiveTab == 0;
                for (int i = 0; i < _wonderWidgets.Count; i++)
                    _wonderWidgets[i].Visible = IsOpen && ActiveTab == 1;
                _wonderProgressBar?.SetVisible(IsOpen && ActiveTab == 1);

                if (!IsOpen) return;

                byte localPid = CommandInterceptor.LocalPlayerId;
                Color myColor = FactionOwnershipTracker.GetPlayerColor(localPid);
                string energyTag = FactionContextManager.SharedEnergyGridActive
                    ? L.T($" | 共享电网 {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}", $" | Shared grid {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}", $" | Shared grid {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}")
                    : "";
                NativeUiToolkit.SetLabelText(_headerText,
                    L.T($"多阵营协作中心 — 你: P{localPid}{energyTag}", $"Multi-Faction Co-op — You: P{localPid}{energyTag}", $"Multi-Faction Co-op — You: P{localPid}{energyTag}"),
                    myColor == Color.White ? NativeUiToolkit.GoldText : myColor);

                _btnTabMarket?.UpdateState(
                    L.T("1. 盟友贸易传输 (Market)", "1. Ally Resource Transfer (Market)", "1. Ally Resource Transfer (Market)"),
                    ActiveTab == 0 ? NativeUiToolkit.GoldText : NativeUiToolkit.MutedText,
                    hueRotation: 0f,
                    colorHue: ActiveTab == 0 ? Color.White : Color.FromArgb(255, 140, 146, 138),
                    iconCategory: "Icons", iconName: "IconGold");
                _btnTabWonder?.UpdateState(
                    L.T("2. 功能奇观众筹 (Wonders)", "2. Functional Wonder Crowdfunding (Wonders)", "2. Functional Wonder Crowdfunding (Wonders)"),
                    ActiveTab == 1 ? NativeUiToolkit.GoldText : NativeUiToolkit.MutedText,
                    hueRotation: 0f,
                    colorHue: ActiveTab == 1 ? Color.White : Color.FromArgb(255, 140, 146, 138),
                    iconCategory: "Icons", iconName: "IconWonders");

                if (ActiveTab == 0) RefreshMarketTab(localPid);
                else RefreshWonderTab(localPid);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[MultiFactionPanel] Refresh failed: {ex.Message}");
            }
            finally
            {
                LockstepClock.ExitVisualVfxContext();
            }
        }

        private static void RefreshMarketTab(byte localPid)
        {
            bool unlocked = FactionContextManager.HasAnyAliveMarket();
            int feePct = FactionContextManager.ZeroTransferFeeActive ? 0 : 20;
            NativeUiToolkit.SetLabelText(_marketStatusLabel,
                unlocked
                    ? L.T($"市场已连通 · 盟友传输税率: {feePct}% {(feePct == 0 ? "(零税市长生效)" : "(20% 常规税率)")}",
                        $"Market connected · Ally transfer fee: {feePct}% {(feePct == 0 ? "(zero-fee Mayor active)" : "(20% standard fee)")}",
                        $"Market connected · Ally transfer fee: {feePct}% {(feePct == 0 ? "(zero-fee Mayor active)" : "(20% standard fee)")}")
                    : L.T("市场未解锁：队伍任一玩家建成【市场】后解锁盟友资源传输", "Market locked: ally resource transfer unlocks when a teammate builds a Market", "Market locked: ally resource transfer unlocks when a teammate builds a Market"),
                unlocked ? (feePct == 0 ? NativeUiToolkit.MintText : NativeUiToolkit.GoldText) : Color.OrangeRed);

            EnsureDefaultRecipient();
            for (int i = 0; i < 3; i++)
            {
                byte pid = (byte)(i + 1);
                var btn = _recipientButtons[i];
                if (btn == null) continue;
                bool show = IsOpen && ActiveTab == 0 && FactionOwnershipTracker.IsSlotParticipating(pid) && pid != localPid;
                btn.Visible = show;
                if (!show) continue;
                bool exiled = FactionOwnershipTracker.IsExiled(pid);
                bool sel = SelectedRecipientPlayer == pid;
                Color slotColor = FactionOwnershipTracker.GetPlayerColor(pid);
                btn.UpdateState(
                    exiled ? L.T($"P{pid}(沦陷)", $"P{pid} (exiled)", $"P{pid} (exiled)") : L.T($"发送至 P{pid}", $"Send to P{pid}", $"Send to P{pid}"),
                    exiled ? Color.Gray : (sel ? slotColor : NativeUiToolkit.IvoryText),
                    hueRotation: sel ? 0f : 0f,
                    colorHue: sel ? Color.White : Color.FromArgb(255, 148, 152, 145));
            }

            var myLedger = FactionContextManager.GetLedger(localPid);
            var dstLedger = FactionContextManager.GetLedger(SelectedRecipientPlayer);
            ResourceTransferKind[] kinds =
            {
                ResourceTransferKind.Gold, ResourceTransferKind.Wood, ResourceTransferKind.Stone,
                ResourceTransferKind.Iron, ResourceTransferKind.Oil
            };
            string[] names = { L.T("金币 Gold", "Gold", "Gold"), L.T("木材 Wood", "Wood", "Wood"), L.T("石头 Stone", "Stone", "Stone"), L.T("铁矿 Iron", "Iron", "Iron"), L.T("石油 Oil", "Oil", "Oil") };
            for (int i = 0; i < 5; i++)
            {
                if (_resRowLabels[i] == null) continue;
                int mine = myLedger != null ? FactionContextManager.GetStockByResourceType(in myLedger.Economy, (int)kinds[i]) : 0;
                int theirs = dstLedger != null ? FactionContextManager.GetStockByResourceType(in dstLedger.Economy, (int)kinds[i]) : 0;
                NativeUiToolkit.SetLabelText(_resRowLabels[i], L.T($"{names[i]}:  你 {mine} -> P{SelectedRecipientPlayer} {theirs}", $"{names[i]}:  You {mine} -> P{SelectedRecipientPlayer} {theirs}", $"{names[i]}:  You {mine} -> P{SelectedRecipientPlayer} {theirs}"),
                    NativeUiToolkit.IvoryText);
            }
        }

        private static void RefreshWonderTab(byte localPid)
        {
            for (int i = 0; i < 3; i++)
            {
                var k = (FunctionalWonderType)i;
                var ws = WonderCrowdfundManager.GetState(k);
                string shortName = i == 0 ? L.T("1.观星者望远镜", "1. Stargazer Telescope", "1. Stargazer Telescope") : (i == 1 ? L.T("2.不朽者学院", "2. Academy of Immortals", "2. Academy of Immortals") : L.T("3.闪电尖塔", "3. Lightning Spire", "3. Lightning Spire"));
                string tag = "";
                if (ws != null)
                {
                    if (ws.Phase == WonderPhase.ResearchFunding && !WonderCrowdfundManager.HasRequiredWorkshopBuilt(k)) tag = L.T(" [锁]", " [Locked]", " [Locked]");
                    else if (ws.Phase == WonderPhase.Researching) tag = L.T(" [研究中]", " [Researching]", " [Researching]");
                    else if (ws.Phase == WonderPhase.ReadyVoucher) tag = L.T(" [就绪]", " [Ready]", " [Ready]");
                    else if (ws.Phase == WonderPhase.Completed) tag = L.T(" [完成]", " [Completed]", " [Completed]");
                }
                bool sel = SelectedWonder == k;
                _wonderSubTabs[i]?.UpdateState(
                    shortName + tag,
                    sel ? NativeUiToolkit.GoldText : NativeUiToolkit.IvoryText,
                    hueRotation: 0f,
                    colorHue: sel ? Color.White : Color.FromArgb(255, 148, 152, 145));
            }

            var st = WonderCrowdfundManager.GetState(SelectedWonder);
            if (st == null) return;

            bool hasReqWorkshop = WonderCrowdfundManager.HasRequiredWorkshopBuilt(SelectedWonder);
            string reqWsName = WonderCrowdfundManager.GetRequiredWorkshopDisplayNameZh(SelectedWonder);

            string phaseTxt;
            Color phaseColor = NativeUiToolkit.GoldText;
            switch (st.Phase)
            {
                case WonderPhase.ResearchFunding:
                    if (!hasReqWorkshop)
                    {
                        phaseTxt = L.T($"未解锁：需队伍任一玩家建成【{reqWsName}】方可开启研究众筹", $"Locked: a teammate must build [{reqWsName}] to start research crowdfunding", $"Locked: a teammate must build [{reqWsName}] to start research crowdfunding");
                        phaseColor = Color.OrangeRed;
                    }
                    else
                    {
                        phaseTxt = L.T($"阶段 1/2：联合研究众筹 (已满足【{reqWsName}】，倍率 {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)", $"Stage 1/2: joint research crowdfunding (requires [{reqWsName}], multiplier {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)", $"Stage 1/2: joint research crowdfunding (requires [{reqWsName}], multiplier {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)");
                    }
                    break;
                case WonderPhase.Researching:
                    if (!hasReqWorkshop)
                    {
                        phaseTxt = L.T($"研究暂停：队伍缺少【{reqWsName}】，重建后继续 ({(int)(st.ResearchProgress01 * 100f)}%)", $"Research paused: team is missing [{reqWsName}]. Progress resumes after rebuilding ({(int)(st.ResearchProgress01 * 100f)}%)", $"Research paused: team is missing [{reqWsName}]. Progress resumes after rebuilding ({(int)(st.ResearchProgress01 * 100f)}%)");
                        phaseColor = Color.OrangeRed;
                    }
                    else
                    {
                        phaseTxt = L.T($"阶段 1/2：联合研究中... {(int)(st.ResearchProgress01 * 100f)}% (剩余 {st.ResearchRemainingSeconds}s，完成后全队解锁)", $"Stage 1/2: joint research... {(int)(st.ResearchProgress01 * 100f)}% ({st.ResearchRemainingSeconds}s remaining; unlocks for the team)", $"Stage 1/2: joint research... {(int)(st.ResearchProgress01 * 100f)}% ({st.ResearchRemainingSeconds}s remaining; unlocks for the team)");
                        phaseColor = Color.DeepSkyBlue;
                    }
                    break;
                case WonderPhase.BuildFunding:
                    phaseTxt = SelectedWonder == FunctionalWonderType.Spire
                        ? L.T($"阶段 2/2：建造众筹 (供电 {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + 全局共享电网)", $"Stage 2/2: construction crowdfunding (energy {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + shared team grid)", $"Stage 2/2: construction crowdfunding (energy {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + shared team grid)")
                        : L.T("阶段 2/2：建造众筹 (集齐前可全额撤回个人出资)", "Stage 2/2: construction crowdfunding (contributions refundable until fully funded)", "Stage 2/2: construction crowdfunding (contributions refundable until fully funded)");
                    break;
                case WonderPhase.ReadyVoucher:
                    phaseTxt = L.T("已集齐建造款！任一玩家放置该奇观即可免资源动工 (0成本凭证)", "Fully funded! Any player can place this wonder to start construction for free (zero-cost voucher)", "Fully funded! Any player can place this wonder to start construction for free (zero-cost voucher)");
                    phaseColor = NativeUiToolkit.MintText;
                    break;
                case WonderPhase.Building:
                    phaseTxt = L.T($"施工中 (由 P{st.BuilderPlayerId} 承建，取消按出资比例退回)", $"Under construction (built by P{st.BuilderPlayerId}; refunds are proportional if canceled)", $"Under construction (built by P{st.BuilderPlayerId}; refunds are proportional if canceled)");
                    break;
                default:
                    phaseTxt = L.T("全局已完成！全队共享该奇观加成", "Completed! Wonder bonuses are shared by the team", "Completed! Wonder bonuses are shared by the team");
                    phaseColor = NativeUiToolkit.MintText;
                    break;
            }
            NativeUiToolkit.SetLabelText(_wonderPhaseLabel, phaseTxt, phaseColor);

            ResourceTransferKind[] kinds =
            {
                ResourceTransferKind.Gold, ResourceTransferKind.Wood, ResourceTransferKind.Stone,
                ResourceTransferKind.Iron, ResourceTransferKind.Oil
            };
            string[] names = { L.T("金币 Gold", "Gold", "Gold"), L.T("木材 Wood", "Wood", "Wood"), L.T("石头 Stone", "Stone", "Stone"), L.T("铁矿 Iron", "Iron", "Iron"), L.T("石油 Oil", "Oil", "Oil") };
            var target = st.CurrentTarget;
            var contrib = st.CurrentContributed;
            var mine = st.CurrentPlayerContrib[localPid];
            for (int i = 0; i < 5; i++)
            {
                int tVal = target.Get(kinds[i]);
                int cVal = contrib.Get(kinds[i]);
                int mVal = mine.Get(kinds[i]);
                string txt = tVal > 0
                    ? L.T($"{names[i]}: {cVal}/{tVal} (我:{mVal})", $"{names[i]}: {cVal}/{tVal} (mine: {mVal})", $"{names[i]}: {cVal}/{tVal} (mine: {mVal})")
                    : L.T($"{names[i]}: 无需投入 (0)", $"{names[i]}: no contribution needed (0)", $"{names[i]}: no contribution needed (0)");
                Color fg = (tVal > 0 && cVal >= tVal) ? NativeUiToolkit.MintText : NativeUiToolkit.IvoryText;
                NativeUiToolkit.SetLabelText(_wonderResLabels[i], txt, fg);
            }

            if (_btnWithdrawAll != null)
            {
                bool canW = IsOpen && ActiveTab == 1 && st.IsCurrentPhaseFunding;
                _btnWithdrawAll.Visible = canW;
                if (canW)
                {
                    _btnWithdrawAll.UpdateState(
                        st.Phase == WonderPhase.ResearchFunding ? L.T("撤回我当前阶段研究出资", "Withdraw my current-stage research contribution", "Withdraw my current-stage research contribution") : L.T("撤回我当前阶段建造出资", "Withdraw my current-stage construction contribution", "Withdraw my current-stage construction contribution"),
                        Color.FromArgb(255, 255, 212, 186),
                        hueRotation: -120f,
                        colorHue: Color.FromArgb(255, 240, 210, 210));
                }
            }

            bool showProg = IsOpen && ActiveTab == 1 && st.Phase == WonderPhase.Researching;
            if (_wonderProgText != null) _wonderProgText.Visible = showProg;
            _wonderProgressBar?.SetVisible(showProg);
            if (showProg)
            {
                float pct01 = st.ResearchProgress01;
                _wonderProgressBar?.SetProgress(pct01, 2f);
                int pctInt = (int)(pct01 * 100f);
                string progLabel = hasReqWorkshop
                    ? L.T($"联合研究进度：{pctInt}% (剩余 {st.ResearchRemainingSeconds} 秒)", $"Joint research progress: {pctInt}% ({st.ResearchRemainingSeconds} sec remaining)", $"Joint research progress: {pctInt}% ({st.ResearchRemainingSeconds} sec remaining)")
                    : L.T($"联合研究已暂停（需重建【{reqWsName}】）：{pctInt}%", $"Joint research paused (requires rebuilding [{reqWsName}]): {pctInt}%", $"Joint research paused (requires rebuilding [{reqWsName}]): {pctInt}%");
                NativeUiToolkit.SetLabelText(_wonderProgText, progLabel, hasReqWorkshop ? NativeUiToolkit.GoldText : Color.Orange);
            }
        }

        private static void BuildUi(DXObject grid, float sw)
        {
            float u = DXScene.Unit > 0f ? DXScene.Unit : 1f;
            _attachedParent = grid;
            _lastScreenW = sw;

            float bx = (sw - 232f * u) * 0.5f;
            _badgeBtn = NativeUiToolkit.CreateButton(
                NativeButtonStyle.RectangularSmall,
                bx, 8f * u, 232f * u, 32f * u,
                Math.Max(8.5f, 9.2f * u),
                L.T("[F7] 盟友贸易 & 奇观", "[F7] Ally Market & Wonders", "[F7] Ally Market & Wonders"),
                NativeUiToolkit.GoldText,
                () => Toggle(),
                ZBase,
                areaInPixels: true,
                iconCategory: "Icons",
                iconName: "IconGold",
                iconSizePx: 15f * u);
            grid.AddObject(_badgeBtn);

            float pw = 604f * u;
            float ph = 468f * u;
            float px = (sw - pw) * 0.5f;
            float py = 46f * u;

            _panelInnerBg = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                px + 18f * u, py + 24f * u, pw - 36f * u, ph - 40f * u,
                ZBase + 1, areaInPixels: true, tint: NativeUiToolkit.CrystalPanelTint, borderColor: null, borderPx: 0));

            _panelBg = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateSprite(
                px, py, pw, ph, "Interface", "WindowBigFrame",
                ZBase + 2, areaInPixels: true, fallbackBg: Color.Transparent, fallbackBorder: NativeUiToolkit.GoldBorder, fallbackBorderPx: 2));

            _titleBarBg = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateSprite(
                px + 16f * u, py - 8f * u, pw - 32f * u, 48f * u,
                "Interface", "WindowBigBar", ZBase + 5, areaInPixels: true));

            _headerText = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateTransparentLabel(
                px + 46f * u, py + 4f * u, pw - 92f * u, 28f * u,
                Math.Max(10f, 11f * u), FontStyle.Bold, NativeUiToolkit.GoldText, ContentAlignment.MiddleCenter,
                ZBase + 10, areaInPixels: true));

            _btnClose = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.SquareSmall,
                px + pw - 44f * u, py + 2f * u, 28f * u, 28f * u,
                Math.Max(9f, 10f * u), "X", NativeUiToolkit.GoldText, () => SetOpen(false),
                ZBase + 12, areaInPixels: true));

            float tabY = py + 44f * u;
            _btnTabMarket = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.Bar,
                px + 26f * u, tabY, 272f * u, 36f * u,
                Math.Max(9f, 10f * u), L.T("1. 盟友贸易传输 (Market)", "1. Ally Resource Transfer (Market)", "1. Ally Resource Transfer (Market)"), NativeUiToolkit.GoldText,
                () => { ActiveTab = 0; RefreshNow(); },
                ZBase + 10, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconGold", iconSizePx: 16f * u));

            _btnTabWonder = AddPanelWidget(grid, _allPanelWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.Bar,
                px + 306f * u, tabY, 272f * u, 36f * u,
                Math.Max(9f, 10f * u), L.T("2. 功能奇观众筹 (Wonders)", "2. Functional Wonder Crowdfunding (Wonders)", "2. Functional Wonder Crowdfunding (Wonders)"), NativeUiToolkit.MutedText,
                () => { ActiveTab = 1; RefreshNow(); },
                ZBase + 10, areaInPixels: true,
                iconCategory: "Icons", iconName: "IconWonders", iconSizePx: 16f * u));

            float cx = px + 26f * u;
            float cw = pw - 52f * u; // 552u
            float ty = py + 86f * u;

            // Tab 0 widgets
            AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                cx, ty, cw, 28f * u, ZBase + 12, areaInPixels: true,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1));
            _marketStatusLabel = AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateTransparentLabel(
                cx + 10f * u, ty, cw - 20f * u, 28f * u,
                Math.Max(8.5f, 9.2f * u), FontStyle.Bold, NativeUiToolkit.GoldText, ContentAlignment.MiddleLeft,
                ZBase + 15, areaInPixels: true));

            for (int i = 0; i < 3; i++)
            {
                byte pid = (byte)(i + 1);
                _recipientButtons[i] = AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    cx + i * 124f * u, ty + 34f * u, 118f * u, 30f * u,
                    Math.Max(8.5f, 9.2f * u), L.T($"发送至 P{pid}", $"Send to P{pid}", $"Send to P{pid}"), NativeUiToolkit.IvoryText,
                    () => { SelectedRecipientPlayer = pid; RefreshNow(); },
                    ZBase + 20, areaInPixels: true));
            }

            ResourceTransferKind[] rKinds =
            {
                ResourceTransferKind.Gold, ResourceTransferKind.Wood, ResourceTransferKind.Stone,
                ResourceTransferKind.Iron, ResourceTransferKind.Oil
            };
            int[] sendGoldAmounts = { 50, 100, 200, 500 };
            int[] sendMaterialAmounts = { 10, 50, 100, 200 };
            for (int row = 0; row < 5; row++)
            {
                var rKind = rKinds[row];
                int[] rowSendAmounts = rKind == ResourceTransferKind.Gold ? sendGoldAmounts : sendMaterialAmounts;
                float ry = ty + 70f * u + row * 48f * u;

                AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                    cx, ry, cw, 42f * u, ZBase + 12, areaInPixels: true,
                    tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1));
                AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateSprite(
                    cx + 8f * u, ry + 9f * u, 24f * u, 24f * u,
                    "Icons", ResourceIconNames[row], ZBase + 14, areaInPixels: true));
                _resRowLabels[row] = AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateTransparentLabel(
                    cx + 36f * u, ry, 232f * u, 42f * u,
                    Math.Max(8.5f, 9.2f * u), FontStyle.Bold, NativeUiToolkit.IvoryText, ContentAlignment.MiddleLeft,
                    ZBase + 15, areaInPixels: true));

                for (int b = 0; b < rowSendAmounts.Length; b++)
                {
                    int amt = rowSendAmounts[b];
                    AddPanelWidget(grid, _marketWidgets, NativeUiToolkit.CreateButton(
                        NativeButtonStyle.RectangularSmall,
                        cx + 272f * u + b * 69f * u, ry + 7f * u, 65f * u, 28f * u,
                        Math.Max(8f, 8.8f * u), $"+{amt}", NativeUiToolkit.GoldText,
                        () => DispatchTransfer(rKind, amt),
                        ZBase + 20, areaInPixels: true));
                }
            }

            // Tab 1 widgets
            for (int i = 0; i < 3; i++)
            {
                var k = (FunctionalWonderType)i;
                _wonderSubTabs[i] = AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    cx + i * 186f * u, ty, 180f * u, 30f * u,
                    Math.Max(8.5f, 8.8f * u), k.ToString(), NativeUiToolkit.IvoryText,
                    () => { SelectedWonder = k; RefreshNow(); },
                    ZBase + 20, areaInPixels: true));
            }

            AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                cx, ty + 35f * u, cw, 28f * u, ZBase + 12, areaInPixels: true,
                tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.BrassBorder, borderPx: 1));
            _wonderPhaseLabel = AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateTransparentLabel(
                cx + 10f * u, ty + 35f * u, cw - 20f * u, 28f * u,
                Math.Max(8.5f, 9f * u), FontStyle.Bold, NativeUiToolkit.GoldText, ContentAlignment.MiddleLeft,
                ZBase + 15, areaInPixels: true));

            int[] goldAmounts = { 50, 200, 500 };
            int[] resourceAmounts = { 10, 50, 100 };
            for (int row = 0; row < 5; row++)
            {
                var rKind = rKinds[row];
                int[] rowAmounts = rKind == ResourceTransferKind.Gold ? goldAmounts : resourceAmounts;
                float ry = ty + 69f * u + row * 42f * u;

                AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateCrystalBackdrop(
                    cx, ry, cw, 38f * u, ZBase + 12, areaInPixels: true,
                    tint: NativeUiToolkit.CrystalRowTint, borderColor: NativeUiToolkit.DimBrassBorder, borderPx: 1));
                AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateSprite(
                    cx + 8f * u, ry + 8f * u, 22f * u, 22f * u,
                    "Icons", ResourceIconNames[row], ZBase + 14, areaInPixels: true));
                _wonderResLabels[row] = AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateTransparentLabel(
                    cx + 34f * u, ry, 236f * u, 38f * u,
                    Math.Max(8.5f, 9f * u), FontStyle.Bold, NativeUiToolkit.IvoryText, ContentAlignment.MiddleLeft,
                    ZBase + 15, areaInPixels: true));

                float btnX = cx + 274f * u;
                for (int b = 0; b < rowAmounts.Length; b++)
                {
                    int amt = rowAmounts[b];
                    float btnW = 63f * u;
                    AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateButton(
                        NativeButtonStyle.RectangularSmall,
                        btnX, ry + 5f * u, btnW, 28f * u,
                        Math.Max(8f, 8.5f * u), L.T($"投+{amt}", $"Contribute +{amt}", $"Contribute +{amt}"), NativeUiToolkit.GoldText,
                        () => DispatchWonderContribute(rKind, amt),
                        ZBase + 20, areaInPixels: true));
                    btnX += btnW + 4f * u;
                }
                AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateButton(
                    NativeButtonStyle.BarSmall,
                    btnX, ry + 4f * u, (cx + cw - 6f * u) - btnX, 30f * u,
                    Math.Max(8f, 8.5f * u), L.T("投满", "Max", "Max"), NativeUiToolkit.MintText,
                    () => DispatchWonderContribute(rKind, 100000),
                    ZBase + 20, areaInPixels: true));
            }

            float footerY = ty + 286f * u;
            float withdrawW = 248f * u;
            _btnWithdrawAll = AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateButton(
                NativeButtonStyle.BarSmall,
                cx + (cw - withdrawW) * 0.5f, footerY + 6f * u, withdrawW, 34f * u,
                Math.Max(9f, 9.5f * u), L.T("撤回我当前阶段出资", "Withdraw my current-stage contribution", "Withdraw my current-stage contribution"), Color.FromArgb(255, 255, 212, 186),
                DispatchWonderWithdrawAll,
                ZBase + 20, areaInPixels: true,
                hueRotation: -120f, colorHue: Color.FromArgb(255, 240, 210, 210)));

            _wonderProgText = AddPanelWidget(grid, _wonderWidgets, NativeUiToolkit.CreateTransparentLabel(
                cx, footerY, cw, 22f * u,
                Math.Max(8.8f, 9.5f * u), FontStyle.Bold, NativeUiToolkit.GoldText,
                ContentAlignment.MiddleCenter, ZBase + 20, areaInPixels: true,
                initialText: L.T("联合研究进度：0% (剩余 45 秒)", "Joint research progress: 0% (45 sec remaining)", "Joint research progress: 0% (45 sec remaining)")));

            float progBarW = 360f * u;
            float progBarH = 36f * u;
            _wonderProgressBar = NativeUiToolkit.CreateProgressBar(
                cx + (cw - progBarW) * 0.5f, footerY + 23f * u, progBarW, progBarH,
                ZBase + 18, areaInPixels: true);
            _wonderProgressBar.SetVisible(false);
            grid.AddObject(_wonderProgressBar.Frame);
            grid.AddObject(_wonderProgressBar.Fill);
        }

        private const int ZBase = 2147483580;

        private static T AddPanelWidget<T>(DXObject grid, List<DXObject> bucket, T w) where T : DXObject
        {
            w.Visible = false;
            bucket.Add(w);
            grid.AddObject(w);
            return w;
        }

        private static void DispatchTransfer(ResourceTransferKind res, int amount)
        {
            if (SelectedRecipientPlayer < 1 || SelectedRecipientPlayer > 3) return;
            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = NetCommandType.TransferResource,
                PlayerId = CommandInterceptor.LocalPlayerId,
                MayorOptionIndex = SelectedRecipientPlayer,
                QueueSlotIndex = (byte)res,
                CommandId = amount
            });
        }

        private static void DispatchWonderContribute(ResourceTransferKind res, int amount)
        {
            var st = WonderCrowdfundManager.GetState(SelectedWonder);
            if (st != null && st.Phase == WonderPhase.ResearchFunding && !WonderCrowdfundManager.HasRequiredWorkshopBuilt(SelectedWonder))
            {
                string wsName = WonderCrowdfundManager.GetRequiredWorkshopDisplayNameZh(SelectedWonder);
                CommandExecutor.ShowBannerOutsideDet(L.T($"需队伍任一玩家建成【{wsName}】后，方可投入该奇观研究", $"A teammate must build [{wsName}] before contributing to this wonder research", $"A teammate must build [{wsName}] before contributing to this wonder research"), Color.OrangeRed, 2600);
                return;
            }
            CommandInterceptor.Dispatch(new NetCommand
            {
                Type = NetCommandType.WonderContribute,
                PlayerId = CommandInterceptor.LocalPlayerId,
                MayorOptionIndex = (byte)SelectedWonder,
                QueueSlotIndex = (byte)res,
                CommandId = amount
            });
        }

        private static void DispatchWonderWithdrawAll()
        {
            var st = WonderCrowdfundManager.GetState(SelectedWonder);
            if (st == null || !st.IsCurrentPhaseFunding) return;
            byte me = CommandInterceptor.LocalPlayerId;
            var contrib = st.CurrentPlayerContrib[me];
            foreach (ResourceTransferKind res in Enum.GetValues(typeof(ResourceTransferKind)))
            {
                int amt = contrib.Get(res);
                if (amt > 0)
                {
                    CommandInterceptor.Dispatch(new NetCommand
                    {
                        Type = NetCommandType.WonderWithdraw,
                        PlayerId = me,
                        MayorOptionIndex = (byte)SelectedWonder,
                        QueueSlotIndex = (byte)res,
                        CommandId = amt
                    });
                }
            }
        }

        private static void DestroyUi()
        {
            NativeUiToolkit.SafeRemove(ref _badgeBtn);
            _wonderProgressBar?.DisposeAndClear();
            _wonderProgressBar = null;
            for (int i = 0; i < _allPanelWidgets.Count; i++)
            {
                var w = _allPanelWidgets[i];
                NativeUiToolkit.SafeRemove(ref w);
            }
            for (int i = 0; i < _marketWidgets.Count; i++)
            {
                var w = _marketWidgets[i];
                NativeUiToolkit.SafeRemove(ref w);
            }
            for (int i = 0; i < _wonderWidgets.Count; i++)
            {
                var w = _wonderWidgets[i];
                NativeUiToolkit.SafeRemove(ref w);
            }
            _allPanelWidgets.Clear();
            _marketWidgets.Clear();
            _wonderWidgets.Clear();
            _panelInnerBg = null;
            _panelBg = null;
            _titleBarBg = null;
            _headerText = null;
            _btnTabMarket = null;
            _btnTabWonder = null;
            _btnClose = null;
            _marketStatusLabel = null;
            Array.Clear(_recipientButtons, 0, _recipientButtons.Length);
            Array.Clear(_resRowLabels, 0, _resRowLabels.Length);
            Array.Clear(_wonderSubTabs, 0, _wonderSubTabs.Length);
            _wonderPhaseLabel = null;
            Array.Clear(_wonderResLabels, 0, _wonderResLabels.Length);
            _btnWithdrawAll = null;
            _wonderProgText = null;
            _attachedParent = null;
        }
    }
}
