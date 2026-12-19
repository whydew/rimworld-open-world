using System;
using System.Collections.Generic;
using System.Linq;
using OpenWorld.Perf;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorldBaseline
{
    [StaticConstructorOnStartup]
    public static class Startup
    {
        public static bool Enabled => GenCommandLine.CommandLineArgPassed("openWorldBaseline");

        static Startup()
        {
            if (!Enabled) return;
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(() =>
            {
                QuickStart.Setup();
                Find.GameInitData.PrepForMapGen();
                Find.Scenario.PreMapGenerate();
            }, "Play", "GeneratingMap", true, GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap));
        }
    }

    public sealed class BaselineComponent : GameComponent
    {
        public BaselineComponent(Game game) { }
        public override void GameComponentUpdate()
        {
            if (Startup.Enabled) Runner.Update();
        }
        public override void StartedNewGame() => DisableIncidents();
        public override void LoadedGame()
        {
            if (Startup.Enabled) Log.Message("[OWTEST] INFO: baseline LoadedGame (load finished, before first frame)");
            DisableIncidents();
        }
        static void DisableIncidents()
        {
            if (!Startup.Enabled) return;
            Find.Storyteller.storytellerComps.Clear();
            Find.Storyteller.incidentQueue.Clear();
        }
    }

    // Static state survives the GameComponent being replaced during the measured reload.
    public static class Runner
    {
        static IEnumerator<Func<bool>> script;
        static Func<bool> waiting;
        static float waitStart;
        static bool finished;
        static int passed, failed;

        public static void Update()
        {
            if (finished) return;
            try
            {
                if (script == null)
                {
                    var map = Find.CurrentMap;
                    if (map == null) return;
                    PlantCensus.Log(map, "vanilla", new (CellRect, Func<IntVec3, int>)[] { (map.BoundsRect(), _ => map.Tile.tileId) });
                    script = PerfProbe.Summary("baseline").GetEnumerator();
                }
                PerfProbe.OnFrame();
                if (waiting != null)
                {
                    if (Time.realtimeSinceStartup - waitStart > 2400f)
                    {
                        Check(false, "step timed out");
                        Finish();
                        return;
                    }
                    if (LongEventHandler.ShouldWaitForEvent || !waiting()) return;
                    waiting = null;
                }
                if (!script.MoveNext())
                {
                    Check(Find.CurrentMap.Size.x == QuickStart.Size && Find.CurrentMap.Size.z == QuickStart.Size,
                        "baseline: requested map size");
                    if (QuickStart.Biome != null)
                        Check(Find.CurrentMap.Biome.defName == QuickStart.Biome, "baseline: requested biome");
                    Finish();
                    return;
                }
                waiting = script.Current;
                waitStart = Time.realtimeSinceStartup;
            }
            catch (Exception ex)
            {
                Check(false, "exception: " + ex);
                Finish();
            }
        }

        static void Check(bool ok, string what)
        {
            if (ok) passed++; else failed++;
            Log.Message($"[OWTEST] {(ok ? "PASS" : "FAIL")}: {what}");
        }

        static void Finish()
        {
            finished = true;
            int errors = Log.Messages.Count(m => m.type == LogMessageType.Error);
            Log.Message($"[OWTEST] DONE mode=baseline size={QuickStart.Size} passed={passed} failed={failed} errors={errors}");
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(Root.Shutdown, "Shutdown", false, null));
        }
    }
}

namespace OpenWorld
{
    // PerfProbe (shared source) marks expedition hitches; the vanilla baseline has no expedition.
    sealed class ExpeditionMetrics
    {
        public static ExpeditionMetrics Active => null;
        public void Mark(string op) { }
    }
}
