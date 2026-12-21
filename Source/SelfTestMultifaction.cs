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
        /// <summary>This peer's own colony window: in multifaction, Faction.OfPlayer is the local player's faction outside ticks.</summary>
        static Window OwnWindow() => Windows.All.FirstOrDefault(w => w.Faction == Faction.OfPlayer && w.Group.Count > 0);
        static Window RivalWindow() => Windows.All.FirstOrDefault(w => w.Faction != Faction.OfPlayer && w.Group.Count > 0);
        static int Factions() => Windows.All.Where(w => w.Group.Count > 0).Select(w => w.Faction).Distinct().Count();

        /// <summary>Walks this peer's own colonists to a global cell with synced orders until <paramref name="done"/>.</summary>
        static IEnumerable<Func<bool>> MfWalkTo(string who, Func<IntVec3> target, Func<bool> done, float seconds)
        {
            float started = Time.realtimeSinceStartup, lastLeg = -999f, lastStatus = 0f;
            var me = Faction.OfPlayer;
            while (!done() && !MpQa.Desynced && !Disconnected() && Current.ProgramState == ProgramState.Playing && Time.realtimeSinceStartup - started < seconds)
            {
                var w = Windows.All.FirstOrDefault(x => x.Group.Any(p => p.Faction == me));
                if (w != null && !Loading.Busy)
                {
                    var group = w.Group.Where(p => p.Faction == me && p.IsColonistPlayerControlled).ToList();
                    foreach (var p in group.Where(p => !p.Drafted)) p.drafter.Drafted = true; // synced by Multiplayer
                    var t = target();
                    if (t.IsValid && group.Count > 0 && group.All(p => p.Drafted) && (Time.realtimeSinceStartup - lastLeg > 20f || group.All(p => !p.pather.Moving)))
                    {
                        lastLeg = Time.realtimeSinceStartup;
                        SelfTest.Info($"mf {who} leg map={w.map.uniqueID} at={w.GlobalCell(group[0].Position)} target={t}");
                        MpSync.Walk(w.map, group, t);
                    }
                }
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MfStatus(who); }
                yield return Frames(10);
            }
        }

        static void MfStatus(string who)
        {
            SelfTest.Info($"mf {who} status desynced={MpQa.Desynced} ticks={Find.TickManager?.TicksGame} me={Faction.OfPlayer?.Name} windows=" +
                string.Join(" ", Windows.All.Select(w => $"{w.map.uniqueID}:{w.Faction?.Name}:slots={w.Slots}:recycles={w.Recycles}:group={w.Group.Count}")) +
                " pawns=" + string.Join(" ", Find.Maps.SelectMany(m => m.mapPawns.AllPawns).Where(p => p.RaceProps.Humanlike && p.Faction is { IsPlayer: true })
                    .Select(p => $"{p.LabelShort}/{p.Faction.Name.Substring(0, 3)}/m{p.MapHeld?.uniqueID}/{(p.Spawned ? "s" : p.ParentHolder?.GetType().Name)}/{(p.Drafted ? "d" : "-")}/{p.CurJobDef?.defName}{(p.Downed ? "/down:" + string.Join(",", p.health.hediffSet.hediffs.OrderByDescending(h => h.Severity).Take(2).Select(h => h.def.defName)) : "")}")));
        }

        /// <summary>Each counted colonist is in a window or died there: raids on the unattended home can kill one.</summary>
        static void NobodyVanished(List<Pawn> counted, string when)
        {
            var here = Windows.All.SelectMany(w => w.Group).ToHashSet();
            var dead = counted.Where(p => p.Dead).ToList();
            if (dead.Count > 0) SelfTest.Info($"mf: died {when}: {string.Join(", ", dead.Select(p => $"{p.LabelShort} ({p.Faction?.Name})"))}");
            var gone = counted.Where(p => !p.Dead && !here.Contains(p)).ToList();
            SelfTest.Check(gone.Count == 0, $"mf: nobody vanished {when} ({string.Join(", ", gone.Select(p => p.LabelShort))})");
        }
        static List<Pawn> Colonists(Faction f) => Windows.All.SelectMany(w => w.Group).Where(p => p.Faction == f && p.RaceProps.Humanlike).ToList();
        /// <summary>Windows holding colonists of both colonies.</summary>
        static List<Window> SharedWindows() => Windows.All.Where(w => w.Group.Select(p => p.Faction).Distinct().Count() > 1).ToList();
        /// <summary>Every window's owner matches the colonists in it.</summary>
        static bool OwnersMatch() => Windows.All.Where(w => w.Group.Count > 0).All(w => w.Group.All(p => p.Faction == w.Faction));

        /// <summary>
        /// Multifaction: hosts and waits for <c>mfclient</c> to start a rival colony 40+ chunks east. The rival walks over: the colonies share one window while they meet, then the rival walks
        /// away and gets a window of its own again. No pawn may be lost and neither peer may desync.
        /// </summary>
        public static IEnumerable<Func<bool>> MfHost()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mf: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in WaitForGame()) yield return w;
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var host = MpQa.Call("Host", ("username", "OwHost"), ("multifaction", true), ("desyncTraces", true));
            if (!SelfTest.Check(host.ok, $"mf: multifaction host started ({host.code}: {host.message})")) yield break;
            yield return RealUntil(() => MpQa.Condition("host_ready").met, 180);
            yield return RealUntil(() => AllPlaying() || MpQa.Desynced, 600);
            if (!SelfTest.Check(AllPlaying(), "mf: rival player joined")) yield break;
            // The rival's colonists arrive in drop pods, which land only while the game runs.
            var speed = MpQa.Action("set_speed", ("speed", "Superfast"));
            SelfTest.Check(speed.ok, $"mf: synced speed change ({speed.code}: {speed.message})");
            yield return RealUntil(() => Factions() >= 2 && !Loading.Busy || MpQa.Desynced, 600);
            MfStatus("host rival started");
            if (!SelfTest.Check(Factions() >= 2, "mf: rival colony started with its own window")) yield break;
            var me = Faction.OfPlayer; var rival = RivalWindow().Faction;
            // The rival's colonists land in drop pods one by one.
            yield return RealUntil(() => Colonists(rival).Count >= 3 || MpQa.Desynced, 120);
            var counted = Colonists(me).Concat(Colonists(rival)).ToList();
            MfStatus("host counted");
            // The host's colonists go about their lives at home (drafted all day, they would collapse) while the rival visits.

            float lastStatus = 0;
            yield return RealUntil(() =>
            {
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MfStatus("host waiting"); }
                return SharedWindows().Count > 0 && !Loading.Busy || MpQa.Desynced;
            }, 900);
            MfStatus("host met");
            if (!SelfTest.Check(SharedWindows().Count == 1, "mf: the rival colony walked over and both share one window")) yield break;
            NobodyVanished(counted, "in the meeting");
            yield return RealUntil(() =>
            {
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MfStatus("host parting"); }
                return SharedWindows().Count == 0 && Factions() >= 2 && !Loading.Busy || MpQa.Desynced;
            }, 900);
            if (MpQa.Desynced) foreach (var w in SaveDesync()) yield return w;
            MfStatus("host end");
            SelfTest.Check(SharedWindows().Count == 0 && Factions() == 2, "mf: the rival walked off into a window of its own");
            SelfTest.Check(OwnersMatch(), "mf: each window belongs to the colony in it");
            NobodyVanished(counted, "after parting");
            SelfTest.Check(!MpQa.Desynced, "mf: host never desynced");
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
            // The installed build and the fork's current source put the sidebar in different namespaces.
            var sidebar = AccessTools.TypeByName("Multiplayer.Client.FactionSidebar") ?? AccessTools.TypeByName("Multiplayer.Client.Factions.FactionSidebar");
            if (!SelfTest.Check(sidebar != null, "mf: found Multiplayer's faction sidebar")) yield break;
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
            var me = Faction.OfPlayer;
            Window Mine() => Windows.All.FirstOrDefault(w => w.Group.Any(p => p.Faction == me));
            // Walk over to the host's colonists, then 15 chunks back east.
            foreach (var w in MfWalkTo("rival meet", () => home.Group.FirstOrDefault(p => p.Faction != me) is { } h ? home.GlobalCell(h.Position) : IntVec3.Invalid,
                () => SharedWindows().Count > 0 && !Loading.Busy, 900)) yield return w;
            SelfTest.Check(SharedWindows().Count > 0, "mf: rival walked over to the host's colony");
            IntVec3 away = Mine() is { } m && m.Group.FirstOrDefault(p => p.Faction == me) is { } q ? m.GlobalCell(q.Position) + new IntVec3(750, 0, 0) : IntVec3.Invalid;
            foreach (var w in MfWalkTo("rival part", () => away, () => SharedWindows().Count == 0 && Mine() is { } x && x.Faction == me && !Loading.Busy, 900)) yield return w;
            bool desynced = MpQa.Desynced;
            if (desynced) foreach (var w in SaveDesync()) yield return w;
            MfStatus("rival walked");
            SelfTest.Check(Mine() is { } own2 && own2.Faction == me && SharedWindows().Count == 0, "mf: rival walked off into its own window");
            if (!desynced) foreach (var w in MpWatchUntilHostLeaves(Time.realtimeSinceStartup + 900, d => desynced = d)) yield return w;
            SelfTest.Check(!desynced, "mf: rival never desynced");
            SelfTest.Info($"mf rival red errors seen={SelfTest.Errors}");
        }
    }
}
