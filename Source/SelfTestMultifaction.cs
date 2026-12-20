using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        const int MfRecycles = 2;

        /// <summary>This peer's own colony window: in multifaction, Faction.OfPlayer is the local player's faction outside ticks.</summary>
        static Window OwnWindow() => Windows.All.FirstOrDefault(w => w.Faction == Faction.OfPlayer && w.Group.Count > 0);
        static Window RivalWindow() => Windows.All.FirstOrDefault(w => w.Faction != Faction.OfPlayer && w.Group.Count > 0);
        static int Factions() => Windows.All.Where(w => w.Group.Count > 0).Select(w => w.Faction).Distinct().Count();

        /// <summary>Walks this peer's own colonists east with synced orders until their window has recycled <paramref name="recycles"/> times.</summary>
        static IEnumerable<Func<bool>> MfWalk(string who, int recycles, float seconds)
        {
            float started = Time.realtimeSinceStartup, lastLeg = -999f, lastStatus = 0f;
            while (!MpQa.Desynced && !Disconnected() && Current.ProgramState == ProgramState.Playing && Time.realtimeSinceStartup - started < seconds)
            {
                var w = OwnWindow();
                if (w != null && w.Recycles >= recycles) yield break;
                if (w != null && !Loading.Busy)
                {
                    var group = w.Group.Where(p => p.IsColonistPlayerControlled).ToList();
                    foreach (var p in group.Where(p => !p.Drafted)) p.drafter.Drafted = true; // synced by Multiplayer
                    if (group.Count > 0 && group.All(p => p.Drafted) && (Time.realtimeSinceStartup - lastLeg > 20f || group.All(p => !p.pather.Moving)))
                    {
                        lastLeg = Time.realtimeSinceStartup;
                        MpSync.Walk(w.map, group, w.GlobalCell(group[0].Position) + new IntVec3(150, 0, 0));
                    }
                }
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MfStatus(who); }
                yield return Frames(10);
            }
        }

        static void MfStatus(string who)
        {
            SelfTest.Info($"mf {who} status desynced={MpQa.Desynced} ticks={Find.TickManager?.TicksGame} me={Faction.OfPlayer?.Name} windows=" +
                string.Join(" ", Windows.All.Select(w => $"{w.map.uniqueID}:{w.Faction?.Name}:slots={w.Slots}:recycles={w.Recycles}:group={w.Group.Count}")));
        }

        /// <summary>
        /// Multifaction: hosts, waits for <c>mfclient</c> to start a rival colony far away, then both walk their own
        /// colonists through recycles at once. The windows must stay separate, each with its own faction.
        /// </summary>
        public static IEnumerable<Func<bool>> MfHost()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mf: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in WaitForGame()) yield return w;
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var host = MpQa.Call("Host", ("username", "OwHost"), ("multifaction", true));
            if (!SelfTest.Check(host.ok, $"mf: multifaction host started ({host.code}: {host.message})")) yield break;
            yield return RealUntil(() => MpQa.Condition("host_ready").met, 180);
            yield return RealUntil(() => AllPlaying() || MpQa.Desynced, 600);
            if (!SelfTest.Check(AllPlaying(), "mf: rival player joined")) yield break;
            yield return RealUntil(() => Factions() >= 2 && !Loading.Busy || MpQa.Desynced, 600);
            MfStatus("host rival started");
            if (!SelfTest.Check(Factions() >= 2, "mf: rival colony started with its own window")) yield break;
            var speed = MpQa.Action("set_speed", ("speed", "Superfast"));
            SelfTest.Check(speed.ok, $"mf: synced speed change ({speed.code}: {speed.message})");

            foreach (var w in MfWalk("host", MfRecycles, 900)) yield return w;
            yield return RealUntil(() => RivalWindow()?.Recycles >= MfRecycles || MpQa.Desynced, 600);
            MfStatus("host end");
            SelfTest.Check(!MpQa.Desynced, "mf: host never desynced");
            SelfTest.Check(OwnWindow()?.Recycles >= MfRecycles, $"mf: host colony walked through recycles ({OwnWindow()?.Recycles})");
            SelfTest.Check(RivalWindow()?.Recycles >= MfRecycles, $"mf: rival colony walked through recycles ({RivalWindow()?.Recycles})");
            SelfTest.Check(Factions() == 2 && Windows.All.Count(w => w.Group.Count > 0) == 2, "mf: the two colonies kept separate windows");
            MpQa.Action("set_speed", ("speed", "Paused"));
            yield return Seconds(20);
            SelfTest.Check(SelfTest.Errors == 0, $"mf: host zero red errors ({SelfTest.Errors})");
        }

        /// <summary>Joins <c>mfhost</c>, starts a rival faction 40 chunks east through Multiplayer's own faction pages, and walks it.</summary>
        public static IEnumerable<Func<bool>> MfClient()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mf: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in MpJoin("OwRival")) yield return w;
            if (!SelfTest.Check(mpJoined, "mf: rival joined the host's game")) yield break;
            yield return Seconds(5);
            var home = Windows.All.First();
            var tile = PlanetTile.Invalid;
            for (int dx = 40; dx < 120 && !tile.Valid; dx += 3)
            {
                var t = new PlanetTile(GlobalGrid.Current.TileAtChunk(home.Center.x + dx, home.Center.z), Find.WorldGrid.Surface);
                if (TileFinder.IsValidTileForNewSettlement(t)) tile = t;
            }
            if (!SelfTest.Check(tile.Valid, "mf: found a start tile far from the host")) yield break;
            var sidebar = AccessTools.TypeByName("Multiplayer.Client.Factions.FactionSidebar");
            AccessTools.Field(sidebar, "factionNameTextField").SetValue(null, "Rivals");
            Find.WorldInterface.SelectedTile = tile;
            AccessTools.Method(sidebar, "OpenConfigurationPages").Invoke(null, null);
            float started = Time.realtimeSinceStartup;
            while (OwnWindow() == null && Time.realtimeSinceStartup - started < 300)
            {
                // Step through Multiplayer's faction pages as a player would, accepting their confirmations.
                var box = Find.WindowStack.Windows.OfType<Dialog_MessageBox>().FirstOrDefault();
                if (box != null) { box.buttonAAction?.Invoke(); box.Close(false); }
                else if (Find.WindowStack.Windows.OfType<Page>().LastOrDefault() is Page page) AccessTools.Method(page.GetType(), "DoNext").Invoke(page, null);
                yield return Frames(30);
                yield return () => !LongEventHandler.AnyEventNowOrWaiting;
            }
            var own = OwnWindow();
            MfStatus("rival started");
            if (!SelfTest.Check(own != null && own.Faction != home.Faction, "mf: rival faction started a colony window")) yield break;
            SelfTest.Check(own.Slots == Window.RingSlots && own.map.generatorDef?.defName == "OpenWorld_Start", $"mf: rival colony is an Open World start window ({own.Slots} slots, {own.map.generatorDef?.defName})");
            // Wait for the host's speed change.
            yield return RealUntil(() => Find.TickManager.CurTimeSpeed != TimeSpeed.Paused, 120);
            foreach (var w in MfWalk("rival", MfRecycles, 900)) yield return w;
            bool desynced = MpQa.Desynced;
            MfStatus("rival walked");
            SelfTest.Check(OwnWindow()?.Recycles >= MfRecycles, $"mf: rival colony walked through recycles ({OwnWindow()?.Recycles})");
            if (!desynced) foreach (var w in MpWatchUntilHostLeaves(Time.realtimeSinceStartup + 900, d => desynced = d)) yield return w;
            SelfTest.Check(!desynced, "mf: rival never desynced");
            SelfTest.Info($"mf rival red errors seen={SelfTest.Errors}");
        }
    }
}
