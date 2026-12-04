using System;
using System.Collections.Generic;
using System.Drawing;
using DXVision;
using DXVision.GUI;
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

        private static DXButton _badgeBtn;
        private static DXTextObject _panelBg;
        private static DXTextObject _headerText;
        private static DXButton _btnTabMarket;
        private static DXButton _btnTabWonder;
        private static DXButton _btnClose;

        // Tab 0
        private static DXTextObject _marketStatusLabel;
        private static readonly DXButton[] _recipientButtons = new DXButton[3];
        private static readonly DXTextObject[] _resRowLabels = new DXTextObject[5];
        private static readonly List<Tuple<DXButton, int>> _marketAmountButtons = new List<Tuple<DXButton, int>>();

        // Tab 1
        private static readonly DXButton[] _wonderSubTabs = new DXButton[3];
        private static DXTextObject _wonderPhaseLabel;
        private static DXTextObject _wonderHelpLabel;
        private static readonly DXTextObject[] _wonderResLabels = new DXTextObject[5];
        private static DXButton _btnWithdrawAll;
        private static DXTextObject _wonderProgBg;
        private static DXTextObject _wonderProgFill;
        private static DXTextObject _wonderProgText;
        private static RectangleF _wonderProgFillFullRect;

        private static double _lastRefreshTicks = -1000.0;
        private static DXObject _attachedParent;
        private static float _lastScreenW;
        private static float _lastUnit = -1f;

        private static readonly Color BgDark = Color.FromArgb(242, 16, 22, 26);
        private static readonly Color BgRow = Color.FromArgb(236, 26, 36, 44);
        private static readonly Color BorderGold = Color.Goldenrod;
        private static readonly Color BorderDim = Color.FromArgb(235, 86, 108, 120);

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
            float sh = DXScene.ScreenArea.Height > 0 ? DXScene.ScreenArea.Height : 1080f;
            float maxWidthUnit = (sw - 24f) / 548f;
            float maxHeightUnit = (sh - 20f) / 452f;
            float u = Math.Min(CoopHudSettings.GetEffectiveUnit(), Math.Max(0.5f, Math.Min(maxWidthUnit, maxHeightUnit)));
            LockstepClock.EnterVisualVfxContext();
            try
            {
                if (!object.ReferenceEquals(_attachedParent, grid)
                    || Math.Abs(_lastScreenW - sw) > 4f
                    || Math.Abs(_lastUnit - u) > 0.02f)
                {
                    DestroyUi();
                    BuildUi(grid, sw, u);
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
                        ? L.T("[F7] Allies/Wonders (ready!)", "[F7] Allies/Wonders (ready!)", "[F7] Verbündete/Wunder (bereit!)")
                        : (anyResearching
                            ? L.T($"[F7] Wonder research ({bestResearchPct}%)", $"[F7] Wonder research ({bestResearchPct}%)", $"[F7] Wunderforschung ({bestResearchPct}%)")
                            : L.T("[F7] Ally Trade & Wonders", "[F7] Ally Trade & Wonders", "[F7] Handel mit Verbündeten & Wunder"));
                    NativeHudButton.SetText(_badgeBtn, badgeText);
                    NativeHudButton.SetHue(_badgeBtn, anyReady || anyResearching ? -30 : 0);
                }

                for (int i = 0; i < _allPanelWidgets.Count; i++)
                    _allPanelWidgets[i].Visible = IsOpen;
                for (int i = 0; i < _marketWidgets.Count; i++)
                    _marketWidgets[i].Visible = IsOpen && ActiveTab == 0;
                for (int i = 0; i < _wonderWidgets.Count; i++)
                    _wonderWidgets[i].Visible = IsOpen && ActiveTab == 1;

                if (!IsOpen) return;

                byte localPid = CommandInterceptor.LocalPlayerId;
                Color myColor = FactionOwnershipTracker.GetPlayerColor(localPid);
                string energyTag = FactionContextManager.SharedEnergyGridActive
                    ? L.T($" | Shared grid {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}", $" | Shared grid {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}", $" | Gemeinsames Stromnetz {FactionContextManager.SharedEnergyNeeded}/{FactionContextManager.SharedEnergySupply}")
                    : "";
                SetDynamicText(_headerText,
                    L.T($"Separate Bases Co-op Panel (you: P{localPid}{energyTag})", $"Separate Bases Co-op Panel (you: P{localPid}{energyTag})", $"Kooperationsmenü für getrennte Basen (du: P{localPid}{energyTag})"),
                    myColor, null, null);

                NativeHudButton.SetText(_btnTabMarket, L.T("1. Ally Resource Transfer", "1. Ally Resource Transfer", "1. Ressourcen an Verbündete senden"));
                NativeHudButton.SetHue(_btnTabMarket, ActiveTab == 0 ? -30 : 0);
                NativeHudButton.SetText(_btnTabWonder, L.T("2. Wonder Crowdfunding", "2. Wonder Crowdfunding", "2. Wunder gemeinsam finanzieren"));
                NativeHudButton.SetHue(_btnTabWonder, ActiveTab == 1 ? -30 : 0);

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
            SetDynamicText(_marketStatusLabel,
                unlocked
                    ? L.T($"Market connected · {feePct}% fee · buttons show sent → received", $"Market connected · {feePct}% fee · buttons show sent → received", $"Markt verfügbar · {feePct}% Gebühr · Schaltflächen zeigen gesendeten → erhaltenen Betrag")
                    : L.T("Market locked: unlocks once any teammate builds a [Market]", "Market locked: unlocks once any teammate builds a [Market]", "Markt gesperrt: Ein Teammitglied muss einen Markt bauen, um den Ressourcentransfer freizuschalten"),
                unlocked ? (feePct == 0 ? Color.LightGreen : Color.Gold) : Color.OrangeRed,
                BorderDim, BgRow);

            for (int i = 0; i < _marketAmountButtons.Count; i++)
            {
                var button = _marketAmountButtons[i].Item1;
                int gross = _marketAmountButtons[i].Item2;
                int received = feePct == 0 ? gross : (gross * 80) / 100;
                NativeHudButton.SetText(button, received == gross ? $"+{gross}" : $"+{gross}→{received}");
            }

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
                NativeHudButton.SetText(btn,
                    exiled
                        ? L.T($"P{pid} (fallen)", $"P{pid} (fallen)", $"P{pid} (gefallen)")
                        : L.T($"Send to P{pid}", $"Send to P{pid}", $"An P{pid} senden"));
                NativeHudButton.SetHue(btn, exiled ? 140 : (sel ? -30 : 0));
            }

            var myLedger = FactionContextManager.GetLedger(localPid);
            var dstLedger = FactionContextManager.GetLedger(SelectedRecipientPlayer);
            ResourceTransferKind[] kinds =
            {
                ResourceTransferKind.Gold, ResourceTransferKind.Wood, ResourceTransferKind.Stone,
                ResourceTransferKind.Iron, ResourceTransferKind.Oil
            };
            string[] names =
            {
                L.T("Gold", "Gold", "Gold"),
                L.T("Wood", "Wood", "Holz"),
                L.T("Stone", "Stone", "Stein"),
                L.T("Iron", "Iron", "Eisen"),
                L.T("Oil", "Oil", "Öl")
            };
            for (int i = 0; i < 5; i++)
            {
                if (_resRowLabels[i] == null) continue;
                int mine = myLedger != null ? FactionContextManager.GetStockByResourceType(in myLedger.Economy, (int)kinds[i]) : 0;
                int theirs = dstLedger != null ? FactionContextManager.GetStockByResourceType(in dstLedger.Economy, (int)kinds[i]) : 0;
                SetDynamicText(_resRowLabels[i], L.T($"{names[i]}:  you {mine}  ->  P{SelectedRecipientPlayer} {theirs}", $"{names[i]}:  you {mine}  ->  P{SelectedRecipientPlayer} {theirs}", $"{names[i]}:  du {mine}  →  P{SelectedRecipientPlayer} {theirs}"),
                    Color.WhiteSmoke, BorderDim, BgRow);
            }
        }

        private static void RefreshWonderTab(byte localPid)
        {
            for (int i = 0; i < 3; i++)
            {
                var k = (FunctionalWonderType)i;
                var ws = WonderCrowdfundManager.GetState(k);
                string shortName = i == 0
                    ? L.T("1. Great Telescope", "1. Great Telescope", "1. Großes Teleskop")
                    : (i == 1
                        ? L.T("2. Academy of Immortals", "2. Academy of Immortals", "2. Akademie der Unsterblichen")
                        : L.T("3. Lightning Spire", "3. Lightning Spire", "3. Blitzspitze"));
                string tag = "";
                if (ws != null)
                {
                    if (ws.Phase == WonderPhase.ResearchFunding && !WonderCrowdfundManager.HasRequiredWorkshopBuilt(k)) tag = L.T(" [locked]", " [locked]", " [gesperrt]");
                    else if (ws.Phase == WonderPhase.Researching) tag = L.T(" [researching]", " [researching]", " [in Forschung]");
                    else if (ws.Phase == WonderPhase.ReadyVoucher) tag = L.T(" [ready]", " [ready]", " [bereit]");
                    else if (ws.Phase == WonderPhase.Completed) tag = L.T(" [done]", " [done]", " [fertig]");
                }
                NativeHudButton.SetText(_wonderSubTabs[i], shortName + tag);
                NativeHudButton.SetHue(_wonderSubTabs[i], SelectedWonder == k ? -30 : 0);
            }

            var st = WonderCrowdfundManager.GetState(SelectedWonder);
            if (st == null) return;

            bool hasReqWorkshop = WonderCrowdfundManager.HasRequiredWorkshopBuilt(SelectedWonder);
            string reqWsName = WonderCrowdfundManager.GetRequiredWorkshopDisplayNameZh(SelectedWonder);

            string phaseTxt;
            Color phaseColor = Color.Gold;
            switch (st.Phase)
            {
                case WonderPhase.ResearchFunding:
                    if (!hasReqWorkshop)
                    {
                        phaseTxt = L.T($"Locked: any teammate must build a [{reqWsName}] to start research crowdfunding", $"Locked: any teammate must build a [{reqWsName}] to start research crowdfunding", $"Gesperrt: Ein Teammitglied muss eine {reqWsName} bauen, bevor die gemeinsame Forschung finanziert werden kann.");
                        phaseColor = Color.OrangeRed;
                    }
                    else
                    {
                        phaseTxt = L.T($"Stage 1/2: joint research crowdfunding ([{reqWsName}] built, multiplier {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)", $"Stage 1/2: joint research crowdfunding ([{reqWsName}] built, multiplier {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)", $"Phase 1/2: Gemeinsame Forschungsfinanzierung ({reqWsName} gebaut, Multiplikator {(2 + WonderCrowdfundManager.PlayerCount - 1) * 0.5:0.0}x)");
                    }
                    break;
                case WonderPhase.Researching:
                    if (!hasReqWorkshop)
                    {
                        phaseTxt = L.T($"Research paused: team is missing a [{reqWsName}], continues after rebuilding ({(int)(st.ResearchProgress01 * 100f)}%)", $"Research paused: team is missing a [{reqWsName}], continues after rebuilding ({(int)(st.ResearchProgress01 * 100f)}%)", $"Forschung pausiert: Dem Team fehlt {reqWsName}. Nach dem Wiederaufbau geht es weiter ({(int)(st.ResearchProgress01 * 100f)}%).");
                        phaseColor = Color.OrangeRed;
                    }
                    else
                    {
                        phaseTxt = L.T($"Stage 1/2: joint research... {(int)(st.ResearchProgress01 * 100f)}% ({st.ResearchRemainingSeconds}s left, unlocks for the whole team)", $"Stage 1/2: joint research... {(int)(st.ResearchProgress01 * 100f)}% ({st.ResearchRemainingSeconds}s left, unlocks for the whole team)", $"Phase 1/2: Gemeinsame Forschung ... {(int)(st.ResearchProgress01 * 100f)}% (noch {st.ResearchRemainingSeconds} s, schaltet für das ganze Team frei)");
                        phaseColor = Color.DeepSkyBlue;
                    }
                    break;
                case WonderPhase.BuildFunding:
                    phaseTxt = SelectedWonder == FunctionalWonderType.Spire
                        ? L.T($"Stage 2/2: construction crowdfunding (power {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + shared global grid)", $"Stage 2/2: construction crowdfunding (power {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + shared global grid)", $"Phase 2/2: Gemeinsame Baufinanzierung (Energie {WonderCrowdfundManager.GetScaledSpireEnergy(800)} + gemeinsames Stromnetz)")
                        : L.T("Stage 2/2: construction crowdfunding (full refund of your share until funded)", "Stage 2/2: construction crowdfunding (full refund of your share until funded)", "Phase 2/2: Gemeinsame Baufinanzierung (dein Beitrag kann bis zur vollständigen Finanzierung zurückgezogen werden)");
                    break;
                case WonderPhase.ReadyVoucher:
                    phaseTxt = L.T("Construction funded! Any player can place this wonder for free (0-cost voucher)", "Construction funded! Any player can place this wonder for free (0-cost voucher)", "Baukosten vollständig finanziert! Jedes Teammitglied kann das Wunder kostenlos platzieren.");
                    phaseColor = Color.LimeGreen;
                    break;
                case WonderPhase.Building:
                    phaseTxt = L.T($"Under construction (by P{st.BuilderPlayerId}; cancel refunds by share)", $"Under construction (by P{st.BuilderPlayerId}; cancel refunds by share)", $"Im Bau (P{st.BuilderPlayerId} baut; bei Abbruch erfolgt die Erstattung anteilig)");
                    break;
                default:
                    phaseTxt = L.T("Completed! The whole team shares this wonder's bonus", "Completed! The whole team shares this wonder's bonus", "Abgeschlossen! Das gesamte Team profitiert von diesem Wunder.");
                    phaseColor = Color.LightGreen;
                    break;
            }
            SetDynamicText(_wonderPhaseLabel, phaseTxt, phaseColor, BorderDim, BgRow);

            ResourceTransferKind[] kinds =
            {
                ResourceTransferKind.Gold, ResourceTransferKind.Wood, ResourceTransferKind.Stone,
                ResourceTransferKind.Iron, ResourceTransferKind.Oil
            };
            string[] names =
            {
                L.T("Gold", "Gold", "Gold"),
                L.T("Wood", "Wood", "Holz"),
                L.T("Stone", "Stone", "Stein"),
                L.T("Iron", "Iron", "Eisen"),
                L.T("Oil", "Oil", "Öl")
            };
            var target = st.CurrentTarget;
            var contrib = st.CurrentContributed;
            var mine = st.CurrentPlayerContrib[localPid];
            for (int i = 0; i < 5; i++)
            {
                int tVal = target.Get(kinds[i]);
                int cVal = contrib.Get(kinds[i]);
                int mVal = mine.Get(kinds[i]);
                string txt = tVal > 0
                    ? L.T($"{names[i]}: {cVal} / {tVal}   (you: {mVal})", $"{names[i]}: {cVal} / {tVal}   (you: {mVal})", $"{names[i]}: {cVal} / {tVal}   (dein Beitrag: {mVal})")
                    : L.T($"{names[i]}: not needed (0)", $"{names[i]}: not needed (0)", $"{names[i]}: nicht benötigt (0)");
                Color fg = (tVal > 0 && cVal >= tVal) ? Color.LightGreen : Color.WhiteSmoke;
                SetDynamicText(_wonderResLabels[i], txt, fg, BorderDim, BgRow);
            }

            if (_btnWithdrawAll != null)
            {
                bool canW = IsOpen && ActiveTab == 1 && st.IsCurrentPhaseFunding;
                _btnWithdrawAll.Visible = canW;
                if (canW)
                {
                    NativeHudButton.SetText(_btnWithdrawAll,
                        st.Phase == WonderPhase.ResearchFunding
                            ? L.T("Withdraw my research contribution", "Withdraw my research contribution", "Meinen Forschungsbeitrag zurückziehen")
                            : L.T("Withdraw my construction contribution", "Withdraw my construction contribution", "Meinen Baubeitrag zurückziehen"));
                    NativeHudButton.SetHue(_btnWithdrawAll, -120);
                }
            }

            bool showProg = IsOpen && ActiveTab == 1 && st.Phase == WonderPhase.Researching;
            if (_wonderProgBg != null) _wonderProgBg.Visible = showProg;
            if (_wonderProgText != null) _wonderProgText.Visible = showProg;
            if (_wonderProgFill != null)
            {
                if (showProg)
                {
                    float pct01 = st.ResearchProgress01;
                    float fillW = _wonderProgFillFullRect.Width * pct01;
                    _wonderProgFill.Visible = fillW >= 2f;
                    if (fillW >= 2f)
                    {
                        _wonderProgFill.State.Area = new RectangleF(
                            _wonderProgFillFullRect.X,
                            _wonderProgFillFullRect.Y,
                            fillW,
                            _wonderProgFillFullRect.Height);
                    }
                    int pctInt = (int)(pct01 * 100f);
                    string progLabel = hasReqWorkshop
                        ? L.T($"Joint research: {pctInt}%   ({st.ResearchRemainingSeconds} s left)", $"Joint research: {pctInt}%   ({st.ResearchRemainingSeconds} s left)", $"Gemeinsame Forschung: {pctInt}%   (noch {st.ResearchRemainingSeconds} s)")
                        : L.T($"Joint research paused (rebuild [{reqWsName}]): {pctInt}%", $"Joint research paused (rebuild [{reqWsName}]): {pctInt}%", $"Forschung pausiert (baue {reqWsName} wieder auf): {pctInt}%");
                    SetDynamicText(_wonderProgText, progLabel, hasReqWorkshop ? Color.White : Color.Orange, null, null);
                }
                else
                {
                    _wonderProgFill.Visible = false;
                }
            }
        }

        private static void BuildUi(DXObject grid, float sw, float u)
        {
            _attachedParent = grid;
            _lastScreenW = sw;
            _lastUnit = u;

            float bx = (sw - 208f * u) * 0.5f;
            _badgeBtn = MakeClickableBox(bx, 10f * u, 208f * u, 28f * u,
                L.T("[F7] Ally Trade & Wonders", "[F7] Ally Trade & Wonders", "[F7] Handel mit Verbündeten & Wunder"), () => Toggle(), ZBase);
            grid.AddObject(_badgeBtn);

            float pw = 548f * u;
            float ph = 404f * u;
            float px = (sw - pw) * 0.5f;
            float py = 48f * u;

            _panelBg = AddPanelWidget(grid, _allPanelWidgets, MakeTextBox(px, py, pw, ph, 8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, BgDark, BorderGold, 2f, ZBase + 1));
            _panelBg.Text = " ";

            _headerText = AddPanelWidget(grid, _allPanelWidgets, MakeTextBox(px + 12f * u, py + 8f * u, pw - 56f * u, 26f * u, 11f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f, ZBase + 10));

            _btnClose = AddPanelWidget(grid, _allPanelWidgets, MakeClickableBox(px + pw - 36f * u, py + 6f * u, 28f * u, 24f * u,
                "X", () => SetOpen(false), ZBase + 10));

            _btnTabMarket = AddPanelWidget(grid, _allPanelWidgets, MakeClickableBox(px + 12f * u, py + 38f * u, 256f * u, 28f * u,
                L.T("1. Ally Resource Transfer (Market)", "1. Ally Resource Transfer (Market)", "1. Ressourcen an Verbündete senden (Markt)"), () => { ActiveTab = 0; RefreshNow(); }, ZBase + 10));

            _btnTabWonder = AddPanelWidget(grid, _allPanelWidgets, MakeClickableBox(px + 280f * u, py + 38f * u, 256f * u, 28f * u,
                L.T("2. Wonder Crowdfunding (Wonders)", "2. Wonder Crowdfunding (Wonders)", "2. Wunder gemeinsam finanzieren"), () => { ActiveTab = 1; RefreshNow(); }, ZBase + 10));

            // Tab 0 widgets
            float ty = py + 72f * u;
            _marketStatusLabel = AddPanelWidget(grid, _marketWidgets, MakeTextBox(px + 12f * u, ty + 2f * u, pw - 24f * u, 26f * u, 9.5f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, BgRow, BorderDim, 1f, ZBase + 15));

            for (int i = 0; i < 3; i++)
            {
                byte pid = (byte)(i + 1);
                _recipientButtons[i] = AddPanelWidget(grid, _marketWidgets, MakeClickableBox(
                    px + 12f * u + i * 118f * u, ty + 34f * u, 110f * u, 26f * u,
                    L.T($"Send to P{pid}", $"Send to P{pid}", $"An P{pid} senden"), () => { SelectedRecipientPlayer = pid; RefreshNow(); }, ZBase + 20));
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
                float ry = ty + 68f * u + row * 46f * u;
                _resRowLabels[row] = AddPanelWidget(grid, _marketWidgets, MakeTextBox(px + 12f * u, ry, 244f * u, 38f * u, 9.5f * u, FontStyle.Bold, Color.WhiteSmoke,
                    ContentAlignment.MiddleLeft, BgRow, BorderDim, 1f, ZBase + 15));

                for (int b = 0; b < rowSendAmounts.Length; b++)
                {
                    int amt = rowSendAmounts[b];
                    var amountButton = AddPanelWidget(grid, _marketWidgets, MakeClickableBox(
                        px + 262f * u + b * 69f * u, ry + 5f * u, 64f * u, 28f * u,
                        $"+{amt}", () => DispatchTransfer(rKind, amt), ZBase + 20));
                    _marketAmountButtons.Add(Tuple.Create(amountButton, amt));
                }
            }

            // Tab 1 widgets
            for (int i = 0; i < 3; i++)
            {
                var k = (FunctionalWonderType)i;
                _wonderSubTabs[i] = AddPanelWidget(grid, _wonderWidgets, MakeClickableBox(
                    px + 12f * u + i * 177f * u, ty + 2f * u, 170f * u, 26f * u,
                    k.ToString(), () => { SelectedWonder = k; RefreshNow(); }, ZBase + 20));
            }

            _wonderPhaseLabel = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(px + 12f * u, ty + 34f * u, pw - 24f * u, 28f * u, 9f * u, FontStyle.Bold, Color.Gold,
                ContentAlignment.MiddleLeft, BgRow, BorderDim, 1f, ZBase + 15));
            _wonderHelpLabel = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(
                px + 12f * u, ty + 64f * u, pw - 24f * u, 18f * u, 8.5f * u, FontStyle.Regular, Color.LightSteelBlue,
                ContentAlignment.MiddleLeft, Color.Transparent, Color.Transparent, 0f, ZBase + 15));
            _wonderHelpLabel.Text = L.T(
                "Fixed buttons add that amount; Max is capped by the remaining target and your stock.",
                "Fixed buttons add that amount; Max is capped by the remaining target and your stock.",
                "Die festen Schaltflächen zahlen den angegebenen Betrag ein. „Maximum“ ist durch den Restbedarf und deinen Vorrat begrenzt.");

            int[] goldAmounts = { 50, 200, 500 };
            int[] resourceAmounts = { 10, 50, 100 };
            for (int row = 0; row < 5; row++)
            {
                var rKind = rKinds[row];
                int[] rowAmounts = rKind == ResourceTransferKind.Gold ? goldAmounts : resourceAmounts;
                float ry = ty + 86f * u + row * 40f * u;
                _wonderResLabels[row] = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(px + 12f * u, ry, 244f * u, 34f * u, 9.5f * u, FontStyle.Bold, Color.WhiteSmoke,
                    ContentAlignment.MiddleLeft, BgRow, BorderDim, 1f, ZBase + 15));

                float btnX = px + 262f * u;
                for (int b = 0; b < rowAmounts.Length; b++)
                {
                    int amt = rowAmounts[b];
                    float btnW = 64f * u;
                    AddPanelWidget(grid, _wonderWidgets, MakeClickableBox(
                        btnX, ry + 3f * u, btnW, 28f * u,
                        L.T($"Add +{amt}", $"Add +{amt}", $"+{amt} einzahlen"), () => DispatchWonderContribute(rKind, amt), ZBase + 20));
                    btnX += btnW + 5f * u;
                }
                AddPanelWidget(grid, _wonderWidgets, MakeClickableBox(
                    btnX, ry + 3f * u, pw - (btnX - px) - 12f * u, 28f * u,
                    L.T("Max", "Max", "Maximum"), () => DispatchWonderContribute(rKind, 100000), ZBase + 20));
            }

            _btnWithdrawAll = AddPanelWidget(grid, _wonderWidgets, MakeClickableBox(
                px + 12f * u, ty + 286f * u, pw - 24f * u, 30f * u,
                L.T("Withdraw my contribution", "Withdraw my contribution", "Meinen Beitrag zurückziehen"), DispatchWonderWithdrawAll, ZBase + 20));

            float progX = px + 12f * u;
            float progW = pw - 24f * u;
            float textY = ty + 280f * u;
            float textH = 22f * u;
            float barY = ty + 306f * u;
            float barH = 14f * u;

            _wonderProgText = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(
                progX, textY, progW, textH, 9.5f * u, FontStyle.Bold, Color.White,
                ContentAlignment.MiddleCenter, BgRow, BorderDim, 1f, ZBase + 20));
            _wonderProgText.Text = L.T("Joint research: 0%   (45 s left)", "Joint research: 0%   (45 s left)", "Gemeinsame Forschung: 0%   (noch 45 s)");

            _wonderProgBg = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(
                progX, barY, progW, barH, 8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, Color.FromArgb(245, 14, 24, 34), Color.DeepSkyBlue, 1.5f, ZBase + 16));
            _wonderProgBg.Text = " ";

            _wonderProgFillFullRect = new RectangleF(progX + 2f * u, barY + 2f * u, progW - 4f * u, barH - 4f * u);
            _wonderProgFill = AddPanelWidget(grid, _wonderWidgets, MakeTextBox(
                _wonderProgFillFullRect.X, _wonderProgFillFullRect.Y, _wonderProgFillFullRect.Width, _wonderProgFillFullRect.Height,
                8f, FontStyle.Regular, Color.Transparent,
                ContentAlignment.MiddleCenter, Color.FromArgb(255, 42, 168, 224), Color.Transparent, 0f, ZBase + 18));
            _wonderProgFill.Text = " ";
        }

        private const int ZBase = 2147483580;

        private static T AddPanelWidget<T>(DXObject grid, List<DXObject> bucket, T w) where T : DXObject
        {
            w.Visible = false;
            bucket.Add(w);
            if (!ReferenceEquals(w.Parent, grid))
                grid.AddObject(w);
            return w;
        }

        private static DXTextObject MakeTextBox(float x, float y, float w, float h, float fontSize, FontStyle style,
            Color fg, ContentAlignment align, Color bg, Color border, float borderW, int z)
        {
            var t = new DXTextObject { Z = z, InheritImageAttributes = false };
            t.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            t.State.Area = new RectangleF(x, y, w, h);
            t.TextRenderer.Font = new Font("Microsoft YaHei", Math.Max(8f, fontSize), style);
            t.TextRenderer.ColorText = fg;
            t.TextRenderer.TextAlign = align;
            t.TextRenderer.ColorBackground = bg;
            t.TextRenderer.ColorAreaBorder = border;
            t.TextRenderer.AreaBorderWidth = borderW;
            t.TextRenderer.MakeTransparent = bg == Color.Transparent;
            return t;
        }

        private static DXButton MakeClickableBox(float x, float y, float w, float h, string text, Action onClick, int z)
        {
            return NativeHudButton.Create(null, new RectangleF(x, y, w, h), text, z, onClick);
        }

        private static void SetDynamicText(DXTextObject obj, string text, Color? textColor, Color? borderColor, Color? bgColor)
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
                if (obj.Image != null) { try { obj.Image.Dispose(); } catch { } obj.Image = null; }
                obj.Text = desired == " " ? "  " : desired + " ";
            }

            if (obj.Image != null) { try { obj.Image.Dispose(); } catch { } obj.Image = null; }
            obj.Text = desired;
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
                CommandExecutor.ShowBannerOutsideDet(L.T($"A teammate must build a [{wsName}] before funding this wonder's research", $"A teammate must build a [{wsName}] before funding this wonder's research", $"Ein Teammitglied muss zuerst {wsName} bauen, bevor die Forschung für dieses Wunder finanziert werden kann."), Color.OrangeRed, 2600);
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
            try { _badgeBtn?.RemoveFromParent(); } catch { }
            _badgeBtn = null;
            for (int i = 0; i < _allPanelWidgets.Count; i++)
            {
                try { _allPanelWidgets[i]?.RemoveFromParent(); } catch { }
            }
            for (int i = 0; i < _marketWidgets.Count; i++)
            {
                try { _marketWidgets[i]?.RemoveFromParent(); } catch { }
            }
            for (int i = 0; i < _wonderWidgets.Count; i++)
            {
                try { _wonderWidgets[i]?.RemoveFromParent(); } catch { }
            }
            _allPanelWidgets.Clear();
            _marketWidgets.Clear();
            _wonderWidgets.Clear();
            _marketAmountButtons.Clear();
            _attachedParent = null;
            _lastUnit = -1f;
        }
    }
}
