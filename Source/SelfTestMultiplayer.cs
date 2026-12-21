using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Multiplayer.API;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>Drives the Multiplayer fork's QA harness by reflection, so Open World has no compile-time dependency on it.</summary>
    static class MpQa
    {
        static readonly Type Harness = AccessTools.TypeByName("Multiplayer.Client.MpQaHarness");
        public static bool Loaded => Harness != null;

        public static (bool ok, string code, string message) Call(string method, params (string name, object value)[] args)
        {
            var m = AccessTools.Method(Harness, method);
            var given = args.ToDictionary(a => a.name, a => a.value);
            var values = m.GetParameters().Select(p => given.TryGetValue(p.Name, out var v) ? v : p.DefaultValue).ToArray();
            var r = m.Invoke(null, values);
            var t = r.GetType();
            return ((bool)t.GetProperty("Ok").GetValue(r), (string)t.GetProperty("Code").GetValue(r), (string)t.GetProperty("Message").GetValue(r));
        }

        public static (bool ok, string code, string message) Action(string action, params (string name, object value)[] args)
            => Call("RunAction", ("action", action), ("args", args.ToDictionary(a => a.name, a => a.value, StringComparer.OrdinalIgnoreCase)));

        public static (bool met, string detail) Condition(string condition, params (string name, object value)[] args)
        {
            var r = AccessTools.Method(Harness, "EvaluateCondition").Invoke(null, new object[] { condition, args.ToDictionary(a => a.name, a => a.value, StringComparer.OrdinalIgnoreCase) });
            var t = r.GetType();
            return ((bool)t.GetField("Item1").GetValue(r), (string)t.GetField("Item2").GetValue(r));
        }

        public static bool Desynced => Loaded && Condition("desynced").met;
    }


    /// <summary>
    /// Per-tick determinism trace for the multiplayer self-tests: one line per map tick (after <see cref="Mp.MapsTicked"/>) and per loading step, written to
    /// <c>mptrace.txt</c> beside the self-test log. Diff the host's and client's files to find the first diverging tick.
    /// </summary>
    static class MpTrace
    {
        static readonly FieldInfo seed = AccessTools.Field(typeof(Rand), "seed"), iterations = AccessTools.Field(typeof(Rand), "iterations");
        static StreamWriter writer;
        public static void Install(Harmony harmony)
        {
            if (!GenCommandLine.TryGetCommandLineArg("openWorldLog", out string log)) return;
            writer = new StreamWriter(Path.Combine(Path.GetDirectoryName(log), "mptrace.txt")) { AutoFlush = false };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { writer?.Flush(); writer?.Dispose(); writer = null; };
            harmony.Patch(AccessTools.Method(typeof(Mp), nameof(Mp.MapsTicked)), postfix: new HarmonyMethod(typeof(MpTrace), nameof(Tick)));
            Loading.StepDone += Step;
            harmony.Patch(AccessTools.Method(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.TryTakeOrderedJob)), postfix: new HarmonyMethod(typeof(MpTrace), nameof(Ordered)));
            if (postContext != null) harmony.Patch(postContext, postfix: new HarmonyMethod(typeof(MpTrace), nameof(Context)));
            // -openWorldTraceDraws: also log every random draw in loading steps (slow enough to change frame timing).
            if (!GenCommandLine.CommandLineArgPassed("openWorldTraceDraws")) return;
            var draw = new HarmonyMethod(typeof(MpTrace), nameof(Draw));
            harmony.Patch(AccessTools.PropertyGetter(typeof(Rand), nameof(Rand.Value)), prefix: draw);
            harmony.Patch(AccessTools.PropertyGetter(typeof(Rand), nameof(Rand.Int)), prefix: draw);
        }
        // Every random draw inside a loading step, with its callers: the first draw only one peer makes is the desync.
        static void Draw()
        {
            if (writer == null || !Loading.InMpStep) return;
            var frames = new System.Diagnostics.StackTrace(2, false).GetFrames();
            writer.WriteLine($"    rand {iterations.GetValue(null)} " + string.Join(" < ", frames.Take(7).Select(f => f.GetMethod() is { } m ? m.DeclaringType?.Name + "." + m.Name : "?")));
        }
        // Every ordered job of a colonist, with its callers.
        static void Ordered(Pawn ___pawn, Job job, bool __result)
        {
            if (writer == null || ___pawn.Faction is not { IsPlayer: true } || !___pawn.RaceProps.Humanlike) return;
            var w = ___pawn.Map?.GetComponent<Window>();
            var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
            writer.WriteLine($"  order {___pawn.LabelShort} map={___pawn.Map?.uniqueID} at={___pawn.Position} {job?.def?.defName}->{job?.targetA.Cell} ok={__result} " +
                string.Join(" < ", frames.Take(9).Select(f => f.GetMethod() is { } m ? m.DeclaringType?.Name + "." + m.Name : "?")));
        }
        static readonly MethodInfo postContext = AccessTools.Method("Multiplayer.Client.AsyncTimeComp:PostContext");
        static readonly FieldInfo compMap = Mp.MpField("Multiplayer.Client.AsyncTimeComp:map"), compRand = Mp.MpField("Multiplayer.Client.AsyncTimeComp:randState");
        static readonly MethodInfo asyncTimeOf = AccessTools.Method("Multiplayer.Client.Extensions:AsyncTime");
        static string MapRand(Map m) => asyncTimeOf?.Invoke(null, new object[] { m }) is { } c ? $"{(ulong)compRand.GetValue(c) >> 32}" : "?";
        // Every map context that closes (map ticks, commands, Open World's window work), with the map's random state after it.
        static void Context(object __instance)
        {
            if (writer == null) return;
            var frames = new System.Diagnostics.StackTrace(2, false).GetFrames();
            writer.WriteLine($"  ctx map={(compMap.GetValue(__instance) as Map)?.uniqueID} rand={(ulong)compRand.GetValue(__instance) >> 32} " +
                string.Join(" < ", frames.Take(4).Select(f => f.GetMethod() is { } m ? m.DeclaringType?.Name + "." + m.Name : "?")));
        }
        static string RandState() => $"{seed.GetValue(null)}:{iterations.GetValue(null)}";
        static int PawnHash(Map map)
        {
            int h = 0;
            foreach (var p in map.mapPawns.AllPawnsSpawned)
                h = Gen.HashCombineInt(h, Gen.HashCombineInt(p.thingIDNumber, Gen.HashCombineInt(p.Position.GetHashCode(), p.CurJobDef?.shortHash ?? 0)));
            return h;
        }
        static int ticks;
        static void Tick()
        {
            if (writer == null || !Mp.Active) return;
            writer.WriteLine($"t={Mp.Clock(Find.Maps[0]).ticks} busy={Loading.Busy} units={LoadBudget.Units} maps=" +
                string.Join(";", Find.Maps.Select(m => $"{m.uniqueID}:{m.listerThings.AllThings.Count}:{PawnHash(m)}:{MapRand(m)}:{(WindowCreation.Suspended(m) ? "S" : "-")}")));
            if (++ticks % 60 == 0) writer.Flush();
        }
        static void Step()
        {
            if (writer == null || !Mp.Active) return;
            writer.WriteLine($"  step t={Find.TickManager.TicksGame} units={LoadBudget.Units} rand={RandState()}");
        }
    }

    public static partial class SelfTestScripts
    {
        static Func<bool> RealUntil(Func<bool> done, float seconds)
        {
            float until = Time.realtimeSinceStartup + seconds;
            return () => done() || Time.realtimeSinceStartup >= until;
        }

        static void MpStatus(string who)
        {
            var windows = Windows.All;
            SelfTest.Info($"mp {who} status desynced={MpQa.Desynced} ticks={Find.TickManager?.TicksGame} windows={windows.Count} recycles={string.Join("/", windows.Select(w => w.Recycles))} " +
                $"pawns={string.Join(" ", windows.SelectMany(w => w.Group).Select(p => $"{p.thingIDNumber}@{p.Position.x},{p.Position.z}"))}");
        }

        static Window MpGroupWindow() => Windows.All.FirstOrDefault(w => w.Group.Count > 0);
        static Destination Landing() => Destinations.Current.Entries.FirstOrDefault(d => d.Landing);
        static bool GroupHome()
        {
            var w = MpGroupWindow(); var home = Landing();
            return w != null && home != null && !Loading.Busy && w.Group.Any(p => Windows.Distance(Windows.Chunk(w, p), home.Arrival) <= 1);
        }
        /// <summary>Recycles the client walks the group through: <c>-openWorldMpRecycles</c>, default 3.</summary>
        static int MpRecycles => GenCommandLine.TryGetCommandLineArg("openWorldMpRecycles", out var s) && int.TryParse(s, out int n) ? n : 3;
        /// <summary>Players in the run, host included: <c>-openWorldMpPlayers</c>, which <c>selftest.ps1</c> sets from the mp modes.</summary>
        static int MpPlayers => GenCommandLine.TryGetCommandLineArg("openWorldMpPlayers", out var s) && int.TryParse(s, out int n) ? n : 2;
        static bool AllPlaying() => MpQa.Condition("players_playing", ("minPlayers", MpPlayers)).met;
        static int MaxRecycles() => Windows.All.Select(w => w.Recycles).DefaultIfEmpty(0).Max();
        static readonly object[] none = new object[0];
        /// <summary>Multiplayer sends a player's cursor and map only while the game window has focus; test instances don't.</summary>
        static void SendCursor()
        {
            var session = AccessTools.Field(AccessTools.TypeByName("Multiplayer.Client.Multiplayer"), "session")?.GetValue(null);
            var cursors = session == null ? null : AccessTools.Field(session.GetType(), "playerCursors")?.GetValue(session);
            if (cursors == null) return;
            // The cursor carries a map only from a map view.
            if (WorldRendererUtility.WorldSelected) CameraJumper.TryHideWorld();
            if (Find.CurrentMap == null && Find.Maps.Count > 0) Current.Game.CurrentMap = Find.Maps[0];
            AccessTools.Method(cursors.GetType(), "SendVisuals")?.Invoke(cursors, none);
        }
        /// <summary>What each player's cursor says, for a failed teammate check.</summary>
        static string CursorState() => $"me map={Find.CurrentMap?.Index} world={WorldRendererUtility.WorldSelected}; " +
            string.Join(", ", MP.GetPlayers().Select(p => $"{p.Username} map={AccessTools.Field(p.GetType(), "map")?.GetValue(p)}"));
        /// <summary>Saves Multiplayer's desync report (random-draw traces around the difference) to its Desyncs folder.</summary>
        static IEnumerable<Func<bool>> SaveDesync()
        {
            var window = Find.WindowStack.Windows.FirstOrDefault(w => w.GetType().Name == "DesyncedWindow");
            var info = window == null ? null : AccessTools.Field(window.GetType(), "desyncInfo")?.GetValue(window);
            if (info == null) yield break;
            yield return RealUntil(() => (bool)AccessTools.PropertyGetter(info.GetType(), "ReadyToSave").Invoke(info, none), 60);
            AccessTools.Method(info.GetType(), "Save").Invoke(info, new object[] { null });
            SelfTest.Info("mp desync report saved to Multiplayer's Desyncs folder");
        }
        static bool Disconnected() => Find.WindowStack.Windows.Any(w => w.GetType().Name == "DisconnectedWindow");
        static bool mpJoined;

        /// <summary>Joins the host over loopback, retrying until it accepts.</summary>
        static IEnumerable<Func<bool>> MpJoin(string username)
        {
            mpJoined = false;
            yield return () => Current.ProgramState == ProgramState.Entry && !LongEventHandler.AnyEventNowOrWaiting;
            yield return Frames(60);
            float started = Time.realtimeSinceStartup;
            while (!mpJoined && Time.realtimeSinceStartup - started < 900)
            {
                if (MpQa.Condition("main_menu").met)
                {
                    var join = MpQa.Call("Join", ("username", username));
                    SelfTest.Info($"mp {username} join attempt: {join.code} {join.message}");
                }
                yield return RealUntil(() => MpQa.Condition("playing_map").met || Disconnected(), 30);
                mpJoined = MpQa.Condition("playing_map").met;
                if (!mpJoined)
                {
                    foreach (var w in Find.WindowStack.Windows.Where(w => w.GetType().Name is "DisconnectedWindow" or "ConnectingWindow").ToList()) w.Close(false);
                    MpQa.Call("Leave");
                    yield return Seconds(10);
                    yield return () => Current.ProgramState == ProgramState.Entry && !LongEventHandler.AnyEventNowOrWaiting;
                }
            }
            if (mpJoined) FastTravel.Enabled = true; // as the host set it: settings must match
        }

        /// <summary>Watches until the host leaves. Returns whether this peer desynced.</summary>
        static IEnumerable<Func<bool>> MpWatchUntilHostLeaves(float until, Action<bool> desynced)
        {
            bool seen = false;
            while (!seen && Current.ProgramState == ProgramState.Playing && Time.realtimeSinceStartup < until && !Disconnected())
            {
                seen |= MpQa.Desynced;
                yield return Frames(30);
            }
            desynced(seen);
        }

        /// <summary>
        /// Hosts over loopback and waits for the <c>mpclient</c> instance, which drives the group: it walks it east through
        /// recycles with Open World's synced walk order, then fast travels it home. The host only watches.
        /// </summary>
        public static IEnumerable<Func<bool>> MpHost()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mp: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in WaitForGame()) yield return w;
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            FastTravel.Enabled = true; // the client sets the same: settings must match
            var host = MpQa.Call("Host", ("username", "OwHost"));
            if (!SelfTest.Check(host.ok, $"mp: host started ({host.code}: {host.message})")) yield break;
            yield return RealUntil(() => MpQa.Condition("host_ready").met, 180);
            if (!SelfTest.Check(MpQa.Condition("host_ready").met, "mp: host ready")) yield break;
            yield return RealUntil(() => MpQa.Condition("players_playing", ("minPlayers", 2)).met || MpQa.Desynced, 600);
            if (!SelfTest.Check(MpQa.Condition("players_playing", ("minPlayers", 2)).met, "mp: client joined and is playing " + MpQa.Condition("players_playing", ("minPlayers", 2)).detail)) yield break;
            MpStatus("host joined");
            var speed = MpQa.Action("set_speed", ("speed", "Superfast"));
            SelfTest.Check(speed.ok, $"mp: synced speed change ({speed.code}: {speed.message})");

            int maxRecycles = 0; bool walked = false, home = false, everyone = false;
            float started = Time.realtimeSinceStartup, lastStatus = 0f, resumed = 0f;
            while (!MpQa.Desynced && Time.realtimeSinceStartup - started < 1500)
            {
                maxRecycles = Math.Max(maxRecycles, MaxRecycles());
                walked |= maxRecycles >= MpRecycles;
                if (walked && GroupHome() && AllPlaying()) { home = true; break; }
                // A peer that desyncs or quits ends the run.
                bool all = AllPlaying(); everyone |= all;
                if (everyone && !all) { MpStatus("host lost a peer"); break; }
                // Multiplayer pauses everything while a player joins, until someone unpauses.
                if (all && Find.TickManager.Paused && Time.realtimeSinceStartup - resumed > 10f)
                {
                    resumed = Time.realtimeSinceStartup;
                    SelfTest.Info($"mp host resumes after a join: {MpQa.Action("set_speed", ("speed", "Superfast")).code}");
                }
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MpStatus("host"); }
                yield return Frames(30);
            }
            MpStatus("host end");
            SelfTest.Check(!MpQa.Desynced, "mp: host never desynced");
            SelfTest.Check(walked, $"mp: client's synced walk took the group through {maxRecycles}/{MpRecycles} recycles");
            SelfTest.Check(home, "mp: client's synced fast travel brought the group home");
            SelfTest.Check(AllPlaying(), $"mp: all {MpPlayers} players still playing");
            // Give the client time to see the same and report.
            MpQa.Action("set_speed", ("speed", "Paused"));
            yield return Seconds(20);
            SelfTest.Check(SelfTest.Errors == 0, $"mp: host zero red errors ({SelfTest.Errors})");
        }

        /// <summary>Joins the <c>mphost</c> instance over loopback, walks the group east through recycles, fast travels it home, and watches for desyncs.</summary>
        public static IEnumerable<Func<bool>> MpClient()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mp: Multiplayer QA harness is loaded")) yield break;
            foreach (var w in MpJoin("OwClient")) yield return w;
            if (!SelfTest.Check(mpJoined, "mp: client joined the host's game")) yield break;
            MpStatus("client joined");
            // Wait for the host's speed change, so orders go to a running game.
            yield return RealUntil(() => Find.TickManager.CurTimeSpeed != TimeSpeed.Paused, 60);

            int maxRecycles = 0, travels = 0, target = MpRecycles; bool desynced = false, home = false, held = false;
            float lastStatus = 0f, lastLeg = -999f, travelAt = 0f, started = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - started < 1500)
            {
                if (Current.ProgramState != ProgramState.Playing) break; // the host left
                if (Disconnected()) break;
                desynced |= MpQa.Desynced;
                if (desynced) { MpStatus("client desync"); break; }
                maxRecycles = Math.Max(maxRecycles, MaxRecycles());
                var window = MpGroupWindow();
                // With a late joiner in the run, hold after the first recycle until it is in, so it joins mid-expedition.
                bool hold = maxRecycles >= 1 && !AllPlaying() && Time.realtimeSinceStartup - started < 900;
                // Once it is in, walk two more recycles so it sees some.
                if (hold) held = true;
                else if (held) { held = false; target = Math.Max(target, maxRecycles + 2); }
                if (window != null && !Loading.Busy && !hold)
                {
                    var group = window.Group.Where(p => p.IsColonistPlayerControlled).ToList();
                    if (maxRecycles < target)
                    {
                        foreach (var p in group.Where(p => !p.Drafted)) p.drafter.Drafted = true; // synced by Multiplayer
                        if (group.All(p => p.Drafted) && (Time.realtimeSinceStartup - lastLeg > 20f || group.All(p => !p.pather.Moving)))
                        {
                            lastLeg = Time.realtimeSinceStartup;
                            MpSync.Walk(window.map, group, window.GlobalCell(group[0].Position) + new IntVec3(150, 0, 0));
                        }
                    }
                    else if (group.Any(p => p.Drafted))
                    {
                        // Stop the walk first: a recycle it starts would refuse the fast travel.
                        foreach (var p in group.Where(p => p.Drafted)) p.drafter.Drafted = false; // synced by Multiplayer
                    }
                    else if (!home && GroupHome()) { home = true; MpStatus("client home"); }
                    else if (!home && (travelAt == 0f || Time.realtimeSinceStartup - travelAt > 30f) && travels < 5)
                    {
                        travelAt = Time.realtimeSinceStartup; travels++;
                        string refusal = FastTravel.Refusal(window, Landing());
                        SelfTest.Info($"mp client fast travel home attempt={travels} refusal={refusal ?? "none"}");
                        if (refusal == null) MpSync.FastTravel(window.map, Destinations.Current.Entries.IndexOf(Landing()));
                    }
                    else if (!home && travels >= 5 && Time.realtimeSinceStartup - travelAt > 300) break;
                }
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MpStatus("client"); }
                yield return Frames(10);
            }
            // Keep watching until the host leaves, in case a desync shows up late.
            if (!desynced) foreach (var w in MpWatchUntilHostLeaves(started + 1700, d => desynced = d)) yield return w;
            SelfTest.Check(!desynced, "mp: client never desynced");
            SelfTest.Check(maxRecycles >= MpRecycles, $"mp: client's synced walk went through recycles ({maxRecycles})");
            SelfTest.Check(home, "mp: client's synced fast travel brought the group home");
            SelfTest.Info($"mp client red errors seen={SelfTest.Errors}");
        }

        /// <summary>
        /// Joins mid-expedition, after <c>mpclient</c> has walked the group through a recycle; <c>mpclient</c> holds the walk
        /// until this peer is in. Then watches the rest of the walk and the fast travel home for desyncs.
        /// </summary>
        public static IEnumerable<Func<bool>> MpLate()
        {
            if (!SelfTest.Check(MpQa.Loaded, "mp: Multiplayer QA harness is loaded")) yield break;
            yield return Seconds(150);
            foreach (var w in MpJoin("OwLate")) yield return w;
            if (!SelfTest.Check(mpJoined, "mp: late joiner joined the host's game")) yield break;
            MpStatus("late joined");
            int atJoin = MaxRecycles();
            SelfTest.Check(atJoin >= 1, $"mp: late joiner joined mid-expedition (recycles at join {atJoin})");
            bool desynced = false; int maxRecycles = atJoin; float started = Time.realtimeSinceStartup, lastStatus = 0f;
            while (!desynced && Current.ProgramState == ProgramState.Playing && !Disconnected() && Time.realtimeSinceStartup - started < 1500)
            {
                desynced |= MpQa.Desynced;
                maxRecycles = Math.Max(maxRecycles, MaxRecycles());
                if (Time.realtimeSinceStartup - lastStatus > 15f) { lastStatus = Time.realtimeSinceStartup; MpStatus("late"); }
                yield return Frames(30);
            }
            if (desynced) MpStatus("late desync");
            SelfTest.Check(!desynced, "mp: late joiner never desynced");
            SelfTest.Check(maxRecycles > atJoin, $"mp: late joiner stayed in sync through a recycle ({atJoin} -> {maxRecycles})");
            SelfTest.Info($"mp late red errors seen={SelfTest.Errors}");
        }
    }
}
