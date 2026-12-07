using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TABCoopMod.Core;
using TABCoopMod.Networking;
using TABCoopMod.Patches;
using TABCoopMod.Sync;
using TABCoopMod.Testing;
using Xunit;

namespace TABCoopMod.Tests
{
    public sealed class SessionStateResetAuditTests
    {
        [Fact]
        public void CoopSessionManager_StopSession_ClearsDirtySessionStateAndSubsystems()
        {
            TestRuntimeBootstrap.EnsureVanillaGameBridgeInitialized();

            const BindingFlags StaticAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // Inject dirty entries into session-scoped collections & flags across CoopSessionManager,
            // FactionOwnershipTracker, and WorldSpawnScheduler, then verify StopSession() wipes all of them.
            var roster = (IList)typeof(CoopSessionManager).GetField("_lobbyRoster", StaticAll).GetValue(null);
            roster.Add(new PeerInfo { PlayerId = 2, PlayerName = "GhostPeer", FactionSlot = 2, IsReady = true });

            CoopSessionManager.AllyStates[2] = new CoopSessionManager.AllyVisualState { PlayerId = 2 };

            var versionKeys = (ICollection<string>)typeof(CoopSessionManager).GetField("_versionMismatchAlertedKeys", StaticAll).GetValue(null);
            versionKeys.Add("stale-mismatch-key");

            var ackPeers = (ICollection<byte>)typeof(CoopSessionManager).GetField("_clientSnapshotAckPeers", StaticAll).GetValue(null);
            ackPeers.Add(2);

            var rttMap = (IDictionary)typeof(CoopSessionManager).GetField("_peerSmoothedRttMs", StaticAll).GetValue(null);
            rttMap[(byte)2] = 88.5;

            var incomingChunks = (IDictionary)typeof(CoopSessionManager).GetField("_incomingChunks", StaticAll).GetValue(null);
            incomingChunks[0] = new byte[] { 1, 2, 3 };

            FactionOwnershipTracker.SetOwner(999123UL, 2);
            var bursts = (ICollection<ulong>)typeof(WorldSpawnScheduler).GetField("_scheduledBuildingBursts", StaticAll).GetValue(null);
            bursts.Add(777888UL);

            CoopSessionManager.SetHostLaunchIntent(HostLaunchKind.NewSurvival);

            // Execute unified session stop/reset
            CoopSessionManager.StopSession();

            Assert.False(CoopSessionManager.IsSessionActive);
            Assert.False(CoopSessionManager.IsInSyncedLevel);
            Assert.Equal(LobbyRoomPhase.Idle, CoopSessionManager.RoomPhase);
            Assert.Equal(HostLaunchKind.None, CoopSessionManager.HostLaunchIntent);
            Assert.Equal(CoopBalancePreset.Balanced, CoopSessionManager.BalancePreset);
            Assert.Equal(CoopGameMode.Archon, CoopSessionManager.GameMode);
            Assert.Empty(roster);
            Assert.Empty(CoopSessionManager.AllyStates);
            Assert.Empty(versionKeys);
            Assert.Empty(ackPeers);
            Assert.Empty(rttMap);
            Assert.Empty(incomingChunks);
            Assert.Equal((byte)0, FactionOwnershipTracker.GetOwner(999123UL));
            Assert.Empty(bursts);
        }

        [Fact]
        public void ModLoaderSubModAuditor_DistinguishesClientSafeFolderFromDataTableSubMod()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "TABCoopMod_AuditorTests_" + Guid.NewGuid().ToString("N"));
            string safeDir = Path.Combine(tempRoot, "PureUiHelperMod");
            string dataDir = Path.Combine(tempRoot, "CustomUnitsBalanceMod");
            Directory.CreateDirectory(safeDir);
            Directory.CreateDirectory(dataDir);

            try
            {
                File.WriteAllText(Path.Combine(safeDir, "ModInfo.json"), "{ \"name\": \"UI Helper\" }");
                SubModAuditRecord safeRec = ModLoaderSubModAuditor.AuditMod(
                    id: "test.ui.helper",
                    displayName: "UI Helper",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: safeDir,
                    primaryModAssembly: null);

                Assert.Equal(SubModSyncSafety.ClientSafe, safeRec.Safety);

                // Drop a simulation data table file (.dat / .dxprj) into dataDir
                File.WriteAllBytes(Path.Combine(dataDir, "ZXRules.dat"), new byte[] { 0x50, 0x4B, 0x03, 0x04 });
                SubModAuditRecord dataRec = ModLoaderSubModAuditor.AuditMod(
                    id: "test.balance.rules",
                    displayName: "Balance Rules",
                    version: "1.0.0",
                    isCampaign: false,
                    modPath: dataDir,
                    primaryModAssembly: null);

                Assert.Equal(SubModSyncSafety.SyncAffecting, dataRec.Safety);
            }
            finally
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ReplayTimeline_JsonRoundTrip_AndComponentDivergencePinpointing()
        {
            var run1 = new List<ReplayTickRecord>();
            var run2 = new List<ReplayTickRecord>();

            for (int t = 100; t < 120; t++)
            {
                var rec = new ReplayTickRecord
                {
                    Run = 1,
                    Tick = t,
                    Hash = 0xCAFEBABE00000000UL | (uint)t,
                    Gold = 450 + t,
                    Wood = 30,
                    Stone = 20,
                    Iron = 10,
                    Oil = 5,
                    EntityCount = 2053,
                    PosChecksum = -9876543210123L + t,
                    LifeChecksum = 123456789L,
                    ProjectileChecksum = 0L,
                    ProductionChecksum = 42L,
                    ReservationChecksum = -77L
                };

                string json = rec.ToJson();
                ReplayTickRecord parsed = ReplayTickRecord.FromJson(json);
                Assert.Equal(rec.Tick, parsed.Tick);
                Assert.Equal(rec.Hash, parsed.Hash);
                Assert.Equal(rec.Gold, parsed.Gold);
                Assert.Equal(rec.PosChecksum, parsed.PosChecksum);
                Assert.Equal(rec.ReservationChecksum, parsed.ReservationChecksum);

                run1.Add(parsed);
                if (t >= 102) // Slight start-tick offset (18 overlapping ticks >= 10 minimum)
                {
                    var copy = parsed;
                    copy.Run = 2;
                    run2.Add(copy);
                }
            }

            ReplayComparisonResult pass = ReplayTimeline.Compare(run1, run2);
            Assert.True(pass.Pass, pass.Detail);

            // Introduce a Position + Gold divergence at tick 112
            int idx = run2.FindIndex(r => r.Tick == 112);
            ReplayTickRecord mutated = run2[idx];
            mutated.Hash ^= 0x1UL;
            mutated.Gold += 10;
            mutated.PosChecksum += 99;
            run2[idx] = mutated;

            ReplayComparisonResult fail = ReplayTimeline.Compare(run1, run2);
            Assert.False(fail.Pass);
            Assert.Equal(112, fail.Run1TickAtDivergence);
            Assert.Contains("res(", fail.Detail);
            Assert.Contains("pos", fail.Detail);
        }
    }
}
