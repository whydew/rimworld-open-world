using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        static Window WindowOf(Pawn p) => Windows.All.FirstOrDefault(w => w.map == p.MapHeld);
        static void SetMapSpeed(Window w, string speed)
        {
            var r = MpQa.Action("set_speed", ("speed", speed), ("mapId", w.map.uniqueID));
            if (!r.ok) SelfTest.Info($"mp async set_speed {speed} map={w.map.uniqueID} failed: {r.code} {r.message}");
        }
        /// <summary>Chronological minus biological age: both advance one per tick, so lining up clocks must keep it.</summary>
        static long AgeDrift(Pawn p, Window w) => Mp.Clock(w.map).abs - p.ageTracker.BirthAbsTicks - p.ageTracker.AgeBiologicalTicks;

        /// <summary>Walks <paramref name="p"/> toward a global cell until <paramref name="done"/>, re-ordering every 20 s.</summary>
        static IEnumerable<Func<bool>> AsyncWalk(Pawn p, Func<IntVec3> target, Func<bool> done, float seconds, string what)
        {
            float started = Time.realtimeSinceStartup, lastLeg = -999f;
            while (!done() && !MpQa.Desynced && Time.realtimeSinceStartup - started < seconds)
            {
                var w = WindowOf(p);
                if (w != null && !Loading.Busy && Time.realtimeSinceStartup - lastLeg > 20f)
                {
                    lastLeg = Time.realtimeSinceStartup;
                    if (!p.Drafted) p.drafter.Drafted = true; // synced by Multiplayer
                    var t = target();
                    SelfTest.Info($"mp async {what} leg map={w.map.uniqueID} at={w.GlobalCell(p.Position)} target={t} drafted={p.Drafted} local={p.Position} localTarget={w.LocalCell(t)} job={p.CurJobDef?.defName}->{p.CurJob?.targetA.Cell} dest={p.pather.Destination.Cell} phase={w.PhaseX},{w.PhaseZ} origin={w.OriginX},{w.OriginZ}");
                    MpSync.Walk(w.map, new List<Pawn> { p }, t);
                }
                yield return Frames(30);
            }
            SelfTest.Info($"mp async {what} done={done()} windows={Windows.All.Count} clocks={string.Join("/", Windows.All.Select(w => w.map.uniqueID + ":" + Mp.Clock(w.map).ticks))}");
        }

        /// <summary>
        /// Async time: hosts with each window on its own clock, walks one colonist off into a window of its own, runs the
        /// two windows at different speeds, and walks it back. Once the traveller is ahead (it steps back on the merge) and
        /// once behind (it skips forward). The home window's clock must not move, and the traveller's ages must stay consistent.
        /// The <c>mpwatch</c> instance joins and checks it stays in sync.
        /// </summary>
        public static IEnumerable<Func<bool>> MpAsync()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mp: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in WaitForGame()) yield return w;
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            FastTravel.Enabled = true; // the watcher sets the same: settings must match
            var host = MpQa.Call("Host", ("username", "OwHost"), ("asyncTime", true));
            if (!SelfTest.Check(host.ok, $"mp: async host started ({host.code}: {host.message})")) yield break;
            yield return RealUntil(() => MpQa.Condition("host_ready").met, 180);
            yield return RealUntil(() => MpQa.Condition("players_playing", ("minPlayers", 2)).met || MpQa.Desynced, 600);
            if (!SelfTest.Check(MpQa.Condition("players_playing", ("minPlayers", 2)).met, "mp: watcher joined")) yield break;
            MpQa.Action("set_speed", ("speed", "Superfast"));
            var home = Windows.All.First();
            SetMapSpeed(home, "Superfast");
            yield return Seconds(3);
            var colonists = home.Group.Where(p => p.IsColonistPlayerControlled).OrderBy(p => p.thingIDNumber).ToList();
            if (!SelfTest.Check(colonists.Count >= 2, $"mp async: two colonists to split ({colonists.Count})")) yield break;
            Pawn traveller = colonists[0], stayer = colonists[1];

            foreach (bool travellerAhead in new[] { true, false })
            {
                string label = travellerAhead ? "ahead" : "behind";
                // Split: walk the traveller east until it has a window of its own.
                foreach (var s in AsyncWalk(traveller, () => WindowOf(traveller).GlobalCell(traveller.Position) + new IntVec3(200, 0, 0),
                    () => !Loading.Busy && WindowOf(traveller) is { } a && WindowOf(stayer) is { } b && a != b &&
                        Windows.Distance(Windows.Chunk(a, traveller), Windows.Chunk(b, stayer)) >= 10, 300, $"{label} split")) yield return s;
                // Well clear of the home window, so the windows can't merge while the gap opens.
                Window tw = WindowOf(traveller), hw = WindowOf(stayer);
                if (!SelfTest.Check(tw != null && hw != null && tw != hw, $"mp async {label}: the traveller split into its own window")) yield break;
                SelfTest.Check(Math.Abs(Mp.Clock(tw.map).ticks - Mp.Clock(hw.map).ticks) < 2500,
                    $"mp async {label}: the new window started on its parent's clock ({Mp.Clock(tw.map).ticks} vs {Mp.Clock(hw.map).ticks})");
                // Both stay drafted (synced by Multiplayer) so neither wanders over and merges the windows early.
                if (!stayer.Drafted) stayer.drafter.Drafted = true;
                // Open a gap of at least 15000 ticks.
                SetMapSpeed(travellerAhead ? hw : tw, "Paused"); SetMapSpeed(travellerAhead ? tw : hw, "Superfast");
                yield return RealUntil(() => (travellerAhead ? 1 : -1) * (Mp.Clock(tw.map).ticks - Mp.Clock(hw.map).ticks) >= 15000 || MpQa.Desynced, 180);
                if (travellerAhead)
                {
                    // Phase 6: the host pings where its traveller stands; every player sees it, and each lists the other as a teammate.
                    MinimapPings.PingLocal(tw, traveller.Position, PingKind.Player);
                    yield return RealUntil(() => { SendCursor(); return MinimapPings.Active.Any(x => x.Sender == "OwHost") && Mp.Teammates().Count > 0; }, 30);
                    SelfTest.Check(MinimapPings.Active.Any(x => x.Sender == "OwHost" && x.Global == tw.GlobalCell(traveller.Position)), "mp: the host's ping came back through Multiplayer");
                    SelfTest.Check(Mp.Teammates().Any(t => t.name == "OwWatch"), $"mp: the watcher is listed as a teammate ({CursorState()})");
                }
                if (!SelfTest.Check(WindowOf(traveller) == tw && WindowOf(stayer) == hw && Windows.All.Contains(tw),
                    $"mp async {label}: the windows stayed apart while the gap opened ({Mp.Clock(tw.map).ticks - Mp.Clock(hw.map).ticks})")) yield break;
                // Freeze home and walk the traveller back.
                SetMapSpeed(hw, "Paused"); SetMapSpeed(tw, "Superfast");
                yield return Seconds(3);
                int homeClock = Mp.Clock(hw.map).ticks; long drift = AgeDrift(traveller, tw);
                SelfTest.Info($"mp async {label} gap before walking back={Mp.Clock(tw.map).ticks - homeClock} drift={drift}");
                Windows.LastTimelineJoin = (0, 0);
                // The traveller's clock keeps running while it walks back, so the jump is measured from its last reading.
                int lastTravellerClock = Mp.Clock(tw.map).ticks; long lastDrift = drift;
                foreach (var s in AsyncWalk(traveller, () => hw.GlobalCell(stayer.Position), () =>
                    {
                        if (WindowOf(traveller) is { } now && now != hw) { lastTravellerClock = Mp.Clock(now.map).ticks; lastDrift = AgeDrift(traveller, now); }
                        return !Loading.Busy && WindowOf(traveller) == hw;
                    }, 400, $"{label} merge")) yield return s;
                if (!SelfTest.Check(WindowOf(traveller) == hw, $"mp async {label}: the traveller merged back into the home window")) yield break;
                var join = Windows.LastTimelineJoin;
                int expected = homeClock - lastTravellerClock;
                SelfTest.Check((travellerAhead ? join.ticks < 0 : join.ticks > 0) && Math.Abs(join.ticks - expected) < 2500,
                    $"mp async {label}: the traveller's clock moved {join.ticks} ticks to join home (expected about {expected})");
                SelfTest.Check(Mp.Clock(hw.map).ticks == homeClock, $"mp async {label}: the home window's clock didn't move ({homeClock} -> {Mp.Clock(hw.map).ticks})");
                long after = AgeDrift(traveller, hw);
                // Measured across the merge only; the walk back is logged.
                SelfTest.Info($"mp async {label} drift over the walk back {lastDrift - drift}");
                SelfTest.Check(Math.Abs(after - lastDrift) < 1500, $"mp async {label}: the traveller's chronological and biological ages stayed in step across the merge (drift {lastDrift} -> {after})");
                SelfTest.Check(!MpQa.Desynced, $"mp async {label}: no desync");
                if (traveller.Drafted) traveller.drafter.Drafted = false;
                if (stayer.Drafted) stayer.drafter.Drafted = false;
                SetMapSpeed(hw, "Superfast");
                yield return Seconds(5);
            }
            SetMapSpeed(Windows.All.First(), "Paused");
            MpQa.Action("set_speed", ("speed", "Paused"));
            yield return Seconds(20);
            SelfTest.Check(!MpQa.Desynced, "mp: host never desynced");
            SelfTest.Check(SelfTest.Errors == 0, $"mp: host zero red errors ({SelfTest.Errors})");
        }

        /// <summary>Joins the host and watches for desyncs until it leaves.</summary>
        public static IEnumerable<Func<bool>> MpWatch()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mp: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in MpJoin("OwWatch")) yield return w;
            if (!SelfTest.Check(mpJoined, "mp: watcher joined the host's game")) yield break;
            bool pinged = false;
            yield return RealUntil(() =>
            {
                SendCursor();
                pinged |= MinimapPings.Active.Any(x => x.Sender == "OwHost");
                return pinged && Mp.Teammates().Count > 0 || MpQa.Desynced || Disconnected();
            }, 900);
            SelfTest.Check(pinged, "mp: the watcher sees the host's ping");
            SelfTest.Check(Mp.Teammates().Any(t => t.name == "OwHost"), $"mp: the host is listed as a teammate ({CursorState()})");
            bool desynced = false;
            foreach (var w in MpWatchUntilHostLeaves(Time.realtimeSinceStartup + 1700, d => desynced = d)) yield return w;
            SelfTest.Check(!desynced, "mp: watcher never desynced");
            SelfTest.Info($"mp watcher red errors seen={SelfTest.Errors}");
        }
    }
}
