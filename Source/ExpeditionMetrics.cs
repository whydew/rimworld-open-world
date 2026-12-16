using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // Keep frame samples in memory. Disk logging is limited to camera changes and the final report.
    sealed class ExpeditionMetrics
    {
        static readonly AccessTools.FieldRef<CellRect> cameraLastViewRect =
            AccessTools.StaticFieldRefAccess<CellRect>(AccessTools.Field(typeof(CameraDriver), "lastViewRect"));
        static readonly AccessTools.FieldRef<int> cameraLastViewRectGetFrame =
            AccessTools.StaticFieldRefAccess<int>(AccessTools.Field(typeof(CameraDriver), "lastViewRectGetFrame"));
        static readonly AccessTools.FieldRef<DynamicDrawManager, Map> drawManagerMap =
            AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");
        static readonly AccessTools.FieldRef<SteadyEnvironmentEffects, Map> steadyEnvMap =
            AccessTools.FieldRefAccess<SteadyEnvironmentEffects, Map>("map");
        static readonly AccessTools.FieldRef<WildPlantSpawner, Map> wildPlantMap =
            AccessTools.FieldRefAccess<WildPlantSpawner, Map>("map");
        static readonly AccessTools.FieldRef<WildAnimalSpawner, Map> wildAnimalMap =
            AccessTools.FieldRefAccess<WildAnimalSpawner, Map>("map");
        static readonly AccessTools.FieldRef<PowerNetManager, Map> powerNetMap =
            AccessTools.FieldRefAccess<PowerNetManager, Map>("map");
        static readonly Func<WildAnimalSpawner, float> desiredAnimalWeight =
            AccessTools.MethodDelegate<Func<WildAnimalSpawner, float>>(AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "DesiredTotalAnimalWeight"));
        static readonly Func<WildAnimalSpawner, float> currentAnimalWeight =
            AccessTools.MethodDelegate<Func<WildAnimalSpawner, float>>(AccessTools.PropertyGetter(typeof(WildAnimalSpawner), "CurrentTotalAnimalWeight"));

        // Install only in the benchmark process. These timings include any GC pauses.
        public static void Install(Harmony harmony)
        {
            void Measure(Type target, string method, string end) =>
                harmony.Patch(AccessTools.DeclaredMethod(target, method),
                    prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(Begin)),
                    postfix: new HarmonyMethod(typeof(ExpeditionMetrics), end));
            Measure(typeof(TickManager), nameof(TickManager.TickManagerUpdate), nameof(EndSimulation));
            Measure(typeof(Map), nameof(Map.MapUpdate), nameof(EndMap));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Loading), nameof(Loading.GameComponentUpdate)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginLoading)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndLoading)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WorldRenderer), nameof(WorldRenderer.RegenerateLayersIfDirtyInLongEvent)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(PlanetQueued)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(DynamicDrawManager), "ComputeCulledThings"),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginCull)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndCull)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Thing), nameof(Thing.DynamicDrawPhase)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(CountDrawPhase)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(TickList), nameof(TickList.Tick)),
                transpiler: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(TickListTranspiler)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Map), nameof(Map.MapPreTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndMapPre)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Map), nameof(Map.MapPostTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndMapPost)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(SteadyEnvironmentEffects), nameof(SteadyEnvironmentEffects.SteadyEnvironmentEffectsTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndSteadyEnv)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WildPlantSpawner), nameof(WildPlantSpawner.WildPlantSpawnerTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndWildPlant)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndWildAnimal)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(PowerNetManager), nameof(PowerNetManager.PowerNetsTick)),
                prefix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(BeginMapSection)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(EndPowerNets)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.SpawnRandomWildAnimalAt)),
                postfix: new HarmonyMethod(typeof(ExpeditionMetrics), nameof(AfterWildAnimalSpawn)));
            Measure(typeof(World), nameof(World.WorldTick), nameof(EndWorldTick));
            Measure(typeof(World), nameof(World.WorldPostTick), nameof(EndWorldTick));
        }

        static void PlanetQueued(bool __result)
        {
            if (__result && Active != null)
            {
                Active.Mark("generatingPlanet");
                Active.QueuedPlanet = true;
            }
        }
        public bool QueuedPlanet { get; private set; }
        static void Begin(out Sample? __state) => __state = StartSample();
        static void EndSimulation(Sample? __state) => __state?.End("simulation", false);
        static void EndMap(Sample? __state) => __state?.End("mapUpdate", false);
        static void EndWorldTick(Sample? __state) => __state?.End("worldTick", false);

        static void BeginLoading(out Sample? __state)
        {
            if (Active is { } meter)
            {
                meter.loadingDepth++;
                if (meter.loadingDepth == 1)
                {
                    meter.excludedLoadingMs = 0;
                    meter.excludedLoadingBytes = 0;
                }
            }
            __state = StartSample();
        }

        static void EndLoading(Sample? __state)
        {
            if (Active is { } meter)
            {
                __state?.EndSubtract("loadingUpdate", false, meter.excludedLoadingMs, meter.excludedLoadingBytes);
                meter.loadingDepth = Math.Max(0, meter.loadingDepth - 1);
            }
        }

        static void BeginCull(out Sample? __state)
        {
            __state = CylinderRender.CapturingChunk ? StartSample() : null;
        }

        static void EndCull(DynamicDrawManager __instance, Sample? __state)
        {
            if (!CylinderRender.CapturingChunk || Active is not { } meter) return;
            if (__state is { } sample)
            {
                sample.End("frozenCullPrepare", false, out double elapsed, out long delta);
                if (meter.inFrozenDrawDynamic)
                {
                    meter.excludedFrozenDrawMs += elapsed;
                    meter.excludedFrozenDrawBytes += delta;
                }
            }
            if (meter.capturingCullDiag)
            {
                meter.cullDiagGetFrameAfter = cameraLastViewRectGetFrame();
                meter.cullDiagEffectiveView = cameraLastViewRect();
                var map = drawManagerMap(__instance);
                var cull = meter.cullDiagEffectiveView.ExpandedBy(1);
                cull.ClipInsideMap(map);
                meter.cullDiagEffectiveCull = cull;
            }
        }

        static void CountDrawPhase(DrawPhase phase)
        {
            if (countingCaptureDraws && phase == DrawPhase.Draw) captureDrawnCount++;
        }

        static IEnumerable<CodeInstruction> TickListTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var doTick = AccessTools.Method(typeof(Thing), nameof(Thing.DoTick));
            var profiled = AccessTools.Method(typeof(ExpeditionMetrics), nameof(ProfiledDoTick));
            foreach (var inst in instructions)
            {
                if ((inst.opcode == OpCodes.Callvirt || inst.opcode == OpCodes.Call) && Equals(inst.operand, doTick))
                    yield return new CodeInstruction(OpCodes.Call, profiled);
                else
                    yield return inst;
            }
        }

        static void ProfiledDoTick(Thing thing)
        {
            var meter = Active;
            if (meter == null) { thing.DoTick(); return; }
            int mapId = thing.Map?.uniqueID ?? -1;
            int cat = thing is Plant ? 0
                : thing is Pawn p ? (p.RaceProps.Animal ? 1 : (p.IsColonist || p.Faction == Faction.OfPlayer ? 3 : 4))
                : thing is Building ? 2
                : 4;
            long t0 = Stopwatch.GetTimestamp();
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            thing.DoTick();
            long dt = Stopwatch.GetTimestamp() - t0;
            long db = GC.GetAllocatedBytesForCurrentThread() - b0;
            var stats = meter.GetMapStats(mapId);
            switch (cat)
            {
                case 0: stats.PlantsTicks += dt; stats.PlantsBytes += db; break;
                case 1: stats.AnimalsTicks += dt; stats.AnimalsBytes += db; break;
                case 2: stats.BuildingsTicks += dt; stats.BuildingsBytes += db; break;
                case 3: stats.ColonistsTicks += dt; stats.ColonistsBytes += db; break;
                default: stats.OtherTicks += dt; stats.OtherBytes += db; break;
            }
        }

        readonly struct MapSectionSample
        {
            public readonly long Start, Bytes;
            public MapSectionSample(long start, long bytes) { Start = start; Bytes = bytes; }
        }

        static void BeginMapSection(out MapSectionSample __state)
        {
            __state = Active == null ? default : new MapSectionSample(Stopwatch.GetTimestamp(), GC.GetAllocatedBytesForCurrentThread());
        }

        static void EndMapPre(Map __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(__instance.uniqueID);
            s.Ticks++;
            s.MapPreTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.MapPreBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void EndMapPost(Map __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(__instance.uniqueID);
            s.EnvTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.EnvBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void EndSteadyEnv(SteadyEnvironmentEffects __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(steadyEnvMap(__instance).uniqueID);
            s.SteadyEnvTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.SteadyEnvBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void EndWildPlant(WildPlantSpawner __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(wildPlantMap(__instance).uniqueID);
            s.WildPlantTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.WildPlantBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void EndWildAnimal(WildAnimalSpawner __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(wildAnimalMap(__instance).uniqueID);
            s.WildAnimalTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.WildAnimalBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void EndPowerNets(PowerNetManager __instance, MapSectionSample __state)
        {
            if (Active is not { } meter || __state.Start == 0) return;
            var s = meter.GetMapStats(powerNetMap(__instance).uniqueID);
            s.PowerNetsTicks += Stopwatch.GetTimestamp() - __state.Start;
            s.PowerNetsBytes += GC.GetAllocatedBytesForCurrentThread() - __state.Bytes;
        }

        static void AfterWildAnimalSpawn(WildAnimalSpawner __instance, bool __result)
        {
            if (__result && Active is { } meter)
                meter.GetMapStats(wildAnimalMap(__instance).uniqueID).WildAnimalSpawns++;
        }

        sealed class MapSimStats
        {
            public readonly int MapId;
            public int Ticks, WildAnimalSpawns;
            public long PlantsTicks, AnimalsTicks, BuildingsTicks, ColonistsTicks, OtherTicks;
            public long PlantsBytes, AnimalsBytes, BuildingsBytes, ColonistsBytes, OtherBytes;
            public long MapPreTicks, EnvTicks, SteadyEnvTicks, WildPlantTicks, WildAnimalTicks, PowerNetsTicks;
            public long MapPreBytes, EnvBytes, SteadyEnvBytes, WildPlantBytes, WildAnimalBytes, PowerNetsBytes;
            public MapSimStats(int mapId) => MapId = mapId;
        }

        readonly Dictionary<int, MapSimStats> simByMap = new();
        int lastMapId = int.MinValue;
        MapSimStats lastMapStats;
        MapSimStats GetMapStats(int mapId)
        {
            if (mapId == lastMapId && lastMapStats != null) return lastMapStats;
            if (!simByMap.TryGetValue(mapId, out var stats))
            {
                stats = new MapSimStats(mapId);
                simByMap.Add(mapId, stats);
            }
            lastMapId = mapId;
            lastMapStats = stats;
            return stats;
        }

        sealed class Bucket
        {
            public readonly List<double> Frames = new();
            public int Ticks, Gen0, Gen1, Gen2;
            public double Allocated, Pause, Gen2Pause, Private, Working, Managed;
            public void Report(string scope)
            {
                if (Frames.Count == 0) return;
                Frames.Sort();
                double Percentile(double p) => Frames[(int)Math.Ceiling(Frames.Count * p) - 1];
                double seconds = Frames.Sum() / 1000;
                double excess = Frames.Sum(ms => Math.Max(0, ms - 300));
                SelfTest.Info(FormattableString.Invariant($"expedition smoothness scope={scope} excessMs={excess:F3} excessMsPer10kTicks={excess * 10000 / Math.Max(1, Ticks):F3} allocatedMBPer10kTicks={Allocated * 10000 / Math.Max(1, Ticks):F2}"));
                SelfTest.Info(FormattableString.Invariant($"expedition metrics scope={scope} seconds={seconds:F3} frames={Frames.Count} ticks={Ticks} fps={Frames.Count / seconds:F2} tps={Ticks / seconds:F2} wallMsPerTick={seconds * 1000 / Math.Max(1, Ticks):F3} p50Ms={Percentile(.5):F2} p95Ms={Percentile(.95):F2} p99Ms={Percentile(.99):F2} worstMs={Frames.Last():F2} over40={Frames.Count(f => f > 40)} over100={Frames.Count(f => f > 100)} over300={Frames.Count(f => f > 300)} gen0={Gen0} gen1={Gen1} gen2={Gen2} gcPauseMs={Pause:F2} gen2PauseMs={Gen2Pause:F2} allocatedMB={Allocated:F1} peakManagedMB={Managed:F1} peakPrivateMB={Private:F1} peakWorkingMB={Working:F1}"));
            }
        }

        // Marks accumulate until the next sample, even when a long event skips updates.
        public static ExpeditionMetrics Active { get; private set; }
        readonly HashSet<string> marks = new();
        readonly List<string> details = new(128);
        readonly List<double> stalls = new(32);
        int lastFrame = Time.frameCount;

        int loadingDepth;
        double excludedLoadingMs;
        long excludedLoadingBytes;
        bool inFrozenDrawDynamic;
        double excludedFrozenDrawMs;
        long excludedFrozenDrawBytes;

        static bool countingCaptureDraws;
        static int captureDrawnCount;
        bool loggedCullMatch, loggedCullMismatch, capturingCullDiag;
        CellRect cullDiagCaptureRect, cullDiagRealView, cullDiagEffectiveView, cullDiagEffectiveCull;
        int cullDiagFrame, cullDiagGetFrameBefore, cullDiagGetFrameAfter;

        readonly double startExternalMB, startThresholdMB;
        readonly bool highExternalLoad;
        double peakLoadMB;
        int highLoadGen2;

        int lastAnimalSampleTick = -10000;
        int peakStoredAnimals, peakLiveWildAnimals;
        double peakStoredAnimalsPerChunk;

        public ExpeditionMetrics()
        {
            Active = this;
            var memInfo = GC.GetGCMemoryInfo();
            using var proc = Process.GetCurrentProcess();
            double startPrivateMB = proc.PrivateMemorySize64 / 1048576d;
            double startLoadMB = memInfo.MemoryLoadBytes / 1048576d;
            startThresholdMB = memInfo.HighMemoryLoadThresholdBytes / 1048576d;
            startExternalMB = Math.Max(0, startLoadMB - startPrivateMB);
            double headroomMB = startThresholdMB - startLoadMB;
            peakLoadMB = startLoadMB;
            // Peak baseline private RAM is ~9-11 GB; external load leaving < 10 GB below threshold risks Gen2 pressure stalls.
            highExternalLoad = startThresholdMB > 0 && startExternalMB > Math.Max(0, startThresholdMB - 10240d);
            SelfTest.Info(FormattableString.Invariant($"expedition machineMemory loadMB={startLoadMB:F1} privateMB={startPrivateMB:F1} externalMB={startExternalMB:F1} thresholdMB={startThresholdMB:F1} headroomMB={headroomMB:F1} highExternalLoad={highExternalLoad}"));
        }

        public void Mark(string op) => marks.Add(op);
        int replaced, identical;
        public void ReplacingImage(byte[] previous, byte[] next)
        {
            replaced++;
            if (previous.AsSpan().SequenceEqual(next)) identical++;
        }

        internal bool ShouldLogFrozenCull(bool overrideActive, int drawThingsCount)
            => drawThingsCount > 0 && (overrideActive ? !loggedCullMatch : !loggedCullMismatch);

        internal void BeginFrozenCullDiagnostic(CellRect captureRect, CellRect realView, int frame, int getFrameBefore)
        {
            capturingCullDiag = true;
            countingCaptureDraws = true;
            captureDrawnCount = 0;
            cullDiagCaptureRect = captureRect;
            cullDiagRealView = realView;
            cullDiagEffectiveView = default;
            cullDiagEffectiveCull = default;
            cullDiagFrame = frame;
            cullDiagGetFrameBefore = getFrameBefore;
            cullDiagGetFrameAfter = -1;
        }

        internal void FinishFrozenCullDiagnostic(int drawThingsCount)
        {
            countingCaptureDraws = false;
            capturingCullDiag = false;
            bool overrideActive = cullDiagGetFrameBefore == cullDiagFrame;
            if (overrideActive) loggedCullMatch = true;
            else loggedCullMismatch = true;
            details.Add(FormattableString.Invariant($"expedition frozenCull overrideActive={overrideActive} frame={cullDiagFrame} getFrameBefore={cullDiagGetFrameBefore} getFrameAfter={cullDiagGetFrameAfter} captureRect={cullDiagCaptureRect} realView={cullDiagRealView} effectiveView={cullDiagEffectiveView} cullRect={cullDiagEffectiveCull} drawThings={drawThingsCount} drawn={captureDrawnCount}"));
        }

        sealed class Cost
        {
            public int Count;
            public long Bytes;
            public double Ms, IntervalMs;
        }
        readonly Dictionary<string, Cost> costs = new();
        internal readonly struct Sample
        {
            readonly long start, bytes;
            public Sample()
            {
                start = Stopwatch.GetTimestamp();
                bytes = GC.GetAllocatedBytesForCurrentThread();
            }
            public void End(string name, bool mark = true) => End(name, mark, out _, out _);
            public void End(string name, bool mark, out double elapsed, out long delta)
            {
                delta = GC.GetAllocatedBytesForCurrentThread() - bytes;
                elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Record(name, mark, elapsed, delta);
            }
            public void EndSubtract(string name, bool mark, double subtractMs, long subtractBytes)
            {
                long delta = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - bytes - subtractBytes);
                double elapsed = Math.Max(0, Stopwatch.GetElapsedTime(start).TotalMilliseconds - subtractMs);
                Record(name, mark, elapsed, delta);
            }
            public void EndCheckOwnership()
            {
                End("checkOwnership", true, out double elapsed, out long delta);
                var meter = Active;
                if (meter != null && meter.loadingDepth > 0)
                {
                    meter.excludedLoadingMs += elapsed;
                    meter.excludedLoadingBytes += delta;
                }
            }
            public void EndFrozenDrawDynamic()
            {
                var meter = Active;
                if (meter != null)
                {
                    meter.inFrozenDrawDynamic = false;
                    EndSubtract("frozenDrawDynamic", false, meter.excludedFrozenDrawMs, meter.excludedFrozenDrawBytes);
                }
            }
            static void Record(string name, bool mark, double elapsed, long delta)
            {
                var meter = Active;
                if (meter == null) return;
                if (mark) meter.Mark(name);
                if (name == "locationCount")
                    meter.details.Add(FormattableString.Invariant($"expedition location count tick={Find.TickManager.TicksGame} ms={elapsed:F3}"));
                if (!meter.costs.TryGetValue(name, out var cost)) meter.costs.Add(name, cost = new Cost());
                cost.Count++;
                cost.Bytes += delta;
                cost.Ms += elapsed;
                cost.IntervalMs += elapsed;
            }
        }
        internal static Sample? StartSample() => Active == null ? null : new Sample();
        internal static Sample? BeginFrozenDrawDynamic()
        {
            if (Active is not { } meter) return null;
            meter.inFrozenDrawDynamic = true;
            meter.excludedFrozenDrawMs = 0;
            meter.excludedFrozenDrawBytes = 0;
            return new Sample();
        }

        long blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
        long background = GC.GetGCMemoryInfo(GCKind.Background).Index;
        long gen2FbIndex = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
        long gen2BgIndex = GC.GetGCMemoryInfo(GCKind.Background).Index;
        void ObserveCollection(GCKind kind, ref long previous, string phase, int tick)
        {
            var info = GC.GetGCMemoryInfo(kind);
            if (info.Index == previous) return;
            previous = info.Index;
            double loadMB = info.MemoryLoadBytes / 1048576d;
            peakLoadMB = Math.Max(peakLoadMB, loadMB);
            if (info.Generation == 2 && info.HighMemoryLoadThresholdBytes > 0 && info.MemoryLoadBytes >= info.HighMemoryLoadThresholdBytes)
                highLoadGen2++;
            var store = ChunkStore.Current;
            details.Add(FormattableString.Invariant($"expedition collection kind={kind} index={previous} phase={phase} tick={tick} liveMB={(info.HeapSizeBytes - info.FragmentedBytes) / 1048576d:F1} fragmentedMB={info.FragmentedBytes / 1048576d:F1} loadMB={loadMB:F1} thresholdMB={info.HighMemoryLoadThresholdBytes / 1048576d:F1} windows={Windows.All.Count} snapshots={store.Snapshots.Count} frozen={store.FrozenTiles.Count} pendingMeshes={WindowMeshes.PendingMeshCount}"));
        }

        double SampleGen2PauseMs()
        {
            double gen2Ms = 0;
            var fb = GC.GetGCMemoryInfo(GCKind.FullBlocking);
            if (fb.Index > gen2FbIndex)
            {
                gen2FbIndex = fb.Index;
                if (fb.Generation == 2)
                    foreach (var d in fb.PauseDurations) gen2Ms += d.TotalMilliseconds;
            }
            var bg = GC.GetGCMemoryInfo(GCKind.Background);
            if (bg.Index > gen2BgIndex)
            {
                gen2BgIndex = bg.Index;
                if (bg.Generation == 2)
                    foreach (var d in bg.PauseDurations) gen2Ms += d.TotalMilliseconds;
            }
            return gen2Ms;
        }

        void SampleAnimals(string phase, int tick)
        {
            var store = ChunkStore.Current;
            int snapshots = store?.Snapshots.Count ?? 0;
            int storedAnimals = 0, storedWildAnimals = 0;
            if (store != null)
            {
                for (int i = 0; i < store.Snapshots.Count; i++)
                {
                    var things = store.Snapshots[i].Things;
                    for (int j = 0; j < things.Count; j++)
                    {
                        if (things[j] is Pawn p && p.RaceProps.Animal)
                        {
                            storedAnimals++;
                            if (p.Faction == null) storedWildAnimals++;
                        }
                    }
                }
            }
            double perChunk = snapshots > 0 ? (double)storedAnimals / snapshots : 0;
            double wildPerChunk = snapshots > 0 ? (double)storedWildAnimals / snapshots : 0;
            peakStoredAnimals = Math.Max(peakStoredAnimals, storedAnimals);
            peakStoredAnimalsPerChunk = Math.Max(peakStoredAnimalsPerChunk, perChunk);

            int liveWildAnimals = 0, liveChunks = 0;
            var winParts = new List<string>(Windows.All.Count);
            foreach (var w in Windows.All)
            {
                int wChunks = w.Owned.Count == 0 ? w.LiveSlots * w.LiveSlots : w.Owned.Count(b => b);
                liveChunks += wChunks;
                int wWild = 0;
                var pawns = w.map.mapPawns.AllPawnsSpawned;
                for (int i = 0; i < pawns.Count; i++)
                    if (pawns[i].Faction == null && pawns[i].RaceProps.Animal) wWild++;
                liveWildAnimals += wWild;
                float desiredW = desiredAnimalWeight(w.map.wildAnimalSpawner);
                float currentW = currentAnimalWeight(w.map.wildAnimalSpawner);
                winParts.Add(FormattableString.Invariant($"m{w.map.uniqueID}(area={w.map.Area},chunks={wChunks},wild={wWild},curW={currentW:F1},desW={desiredW:F1})"));
            }
            peakLiveWildAnimals = Math.Max(peakLiveWildAnimals, liveWildAnimals);
            details.Add(FormattableString.Invariant($"expedition animals phase={phase} tick={tick} snapshots={snapshots} storedAnimals={storedAnimals} storedWild={storedWildAnimals} perChunk={perChunk:F2} wildPerChunk={wildPerChunk:F2} liveChunks={liveChunks} liveWild={liveWildAnimals} maps=[{string.Join(" ", winParts)}]"));
        }

        readonly Dictionary<string, Bucket> stats = new();
        readonly Stopwatch timer = Stopwatch.StartNew();
        double last, lastMemory = -1, pause = GC.GetTotalPauseDuration().TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes();
        int ticks = Find.TickManager.TicksGame, g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        public double Seconds => timer.Elapsed.TotalSeconds;
        public void Frame(string phase, string view)
        {
            double now = Seconds, currentPause = GC.GetTotalPauseDuration().TotalMilliseconds;
            long allocated = GC.GetTotalAllocatedBytes();
            int tick = Find.TickManager.TicksGame, gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
            double ms = (now - last) * 1000;
            double framePauseMs = currentPause - pause;
            double frameGen2PauseMs = gen2 > g2 ? Math.Min(framePauseMs, SampleGen2PauseMs()) : 0;
            if (ms > 300)
            {
                stalls.Add(ms);
                string ops = marks.Count == 0 ? "unknown" : string.Join(",", marks);
                double Interval(string name) => costs.TryGetValue(name, out var cost) ? cost.IntervalMs : 0;
                details.Add(FormattableString.Invariant($"expedition stall from={lastFrame} to={Time.frameCount} ms={ms:F4} phase={phase} view={view} tick={tick} ticks={tick - ticks} windows={Windows.All.Count} ops={ops} allocatedBytes={allocated - bytes} gcPauseMs={framePauseMs:F2} gen2={gen2 - g2} simulationMs={Interval("simulation"):F2} mapMs={Interval("mapUpdate"):F2} loadingMs={Interval("loadingUpdate"):F2} gen2PauseMs={frameGen2PauseMs:F2}"));
            }
            foreach (var cost in costs.Values) cost.IntervalMs = 0;
            marks.Clear();
            lastFrame = Time.frameCount;
            double priv = 0, working = 0, managed = 0;
            if (now - lastMemory >= 1 || gen2 != g2)
            {
                ObserveCollection(GCKind.FullBlocking, ref blocking, phase, tick);
                ObserveCollection(GCKind.Background, ref background, phase, tick);
                using var proc = Process.GetCurrentProcess();
                priv = proc.PrivateMemorySize64 / 1048576d;
                working = proc.WorkingSet64 / 1048576d;
                managed = GC.GetTotalMemory(false) / 1048576d;
                lastMemory = now;
            }
            if (tick - lastAnimalSampleTick >= 2000)
            {
                SampleAnimals(phase, tick);
                lastAnimalSampleTick = tick;
            }
            void Record(string scope)
            {
                if (!stats.TryGetValue(scope, out var b)) stats.Add(scope, b = new Bucket());
                b.Frames.Add(ms);
                b.Ticks += tick - ticks;
                b.Gen0 += gen0 - g0; b.Gen1 += gen1 - g1; b.Gen2 += gen2 - g2;
                b.Pause += framePauseMs;
                b.Gen2Pause += frameGen2PauseMs;
                b.Allocated += (allocated - bytes) / 1048576d;
                b.Private = Math.Max(b.Private, priv);
                b.Working = Math.Max(b.Working, working);
                b.Managed = Math.Max(b.Managed, managed);
            }
            Record("all");
            Record(phase);
            Record(view);
            if (phase == "normal") Record("normal_" + view);
            last = now; ticks = tick; bytes = allocated; pause = currentPause;
            g0 = gen0; g1 = gen1; g2 = gen2;
        }

        static double TicksToMs(long swTicks) => swTicks * 1000d / Stopwatch.Frequency;
        static double BytesToMB(long bytes) => bytes / 1048576d;

        public void Report()
        {
            SampleAnimals("end", Find.TickManager.TicksGame);
            Active = null;
            foreach (var line in details) SelfTest.Info(line);
            SelfTest.Info($"expedition cost scope=frozenImages replaced={replaced} identical={identical}");
            foreach (var (name, cost) in costs)
                SelfTest.Info(FormattableString.Invariant($"expedition cost scope={name} calls={cost.Count} threadMB={cost.Bytes / 1048576d:F2} wallMs={cost.Ms:F2}"));

            var total = new MapSimStats(-1);
            foreach (var s in simByMap.Values.OrderBy(v => v.MapId))
            {
                total.Ticks += s.Ticks;
                total.WildAnimalSpawns += s.WildAnimalSpawns;
                total.PlantsTicks += s.PlantsTicks; total.PlantsBytes += s.PlantsBytes;
                total.AnimalsTicks += s.AnimalsTicks; total.AnimalsBytes += s.AnimalsBytes;
                total.BuildingsTicks += s.BuildingsTicks; total.BuildingsBytes += s.BuildingsBytes;
                total.ColonistsTicks += s.ColonistsTicks; total.ColonistsBytes += s.ColonistsBytes;
                total.OtherTicks += s.OtherTicks; total.OtherBytes += s.OtherBytes;
                total.MapPreTicks += s.MapPreTicks; total.MapPreBytes += s.MapPreBytes;
                total.EnvTicks += s.EnvTicks; total.EnvBytes += s.EnvBytes;
                total.SteadyEnvTicks += s.SteadyEnvTicks; total.SteadyEnvBytes += s.SteadyEnvBytes;
                total.WildPlantTicks += s.WildPlantTicks; total.WildPlantBytes += s.WildPlantBytes;
                total.WildAnimalTicks += s.WildAnimalTicks; total.WildAnimalBytes += s.WildAnimalBytes;
                total.PowerNetsTicks += s.PowerNetsTicks; total.PowerNetsBytes += s.PowerNetsBytes;
                SelfTest.Info(FormattableString.Invariant($"expedition simMap map={s.MapId} ticks={s.Ticks} plantsMs={TicksToMs(s.PlantsTicks):F2} plantsMB={BytesToMB(s.PlantsBytes):F2} animalsMs={TicksToMs(s.AnimalsTicks):F2} animalsMB={BytesToMB(s.AnimalsBytes):F2} buildingsMs={TicksToMs(s.BuildingsTicks):F2} buildingsMB={BytesToMB(s.BuildingsBytes):F2} colonistsMs={TicksToMs(s.ColonistsTicks):F2} colonistsMB={BytesToMB(s.ColonistsBytes):F2} otherMs={TicksToMs(s.OtherTicks):F2} otherMB={BytesToMB(s.OtherBytes):F2} mapPreMs={TicksToMs(s.MapPreTicks):F2} envMs={TicksToMs(s.EnvTicks):F2} envMB={BytesToMB(s.EnvBytes):F2} steadyEnvMs={TicksToMs(s.SteadyEnvTicks):F2} wildPlantMs={TicksToMs(s.WildPlantTicks):F2} wildAnimalMs={TicksToMs(s.WildAnimalTicks):F2} powerMs={TicksToMs(s.PowerNetsTicks):F2} animalSpawns={s.WildAnimalSpawns}"));
            }
            SelfTest.Info(FormattableString.Invariant($"expedition simTotal maps={simByMap.Count} mapTicks={total.Ticks} plantsMs={TicksToMs(total.PlantsTicks):F2} plantsMB={BytesToMB(total.PlantsBytes):F2} animalsMs={TicksToMs(total.AnimalsTicks):F2} animalsMB={BytesToMB(total.AnimalsBytes):F2} buildingsMs={TicksToMs(total.BuildingsTicks):F2} buildingsMB={BytesToMB(total.BuildingsBytes):F2} colonistsMs={TicksToMs(total.ColonistsTicks):F2} colonistsMB={BytesToMB(total.ColonistsBytes):F2} otherMs={TicksToMs(total.OtherTicks):F2} otherMB={BytesToMB(total.OtherBytes):F2} mapPreMs={TicksToMs(total.MapPreTicks):F2} mapPreMB={BytesToMB(total.MapPreBytes):F2} envMs={TicksToMs(total.EnvTicks):F2} envMB={BytesToMB(total.EnvBytes):F2} steadyEnvMs={TicksToMs(total.SteadyEnvTicks):F2} wildPlantMs={TicksToMs(total.WildPlantTicks):F2} wildAnimalMs={TicksToMs(total.WildAnimalTicks):F2} powerMs={TicksToMs(total.PowerNetsTicks):F2} animalSpawns={total.WildAnimalSpawns}"));
            SelfTest.Info(FormattableString.Invariant($"expedition animalSummary peakStored={peakStoredAnimals} peakPerChunk={peakStoredAnimalsPerChunk:F2} peakLiveWild={peakLiveWildAnimals} wildSpawns={total.WildAnimalSpawns}"));
            SelfTest.Info(FormattableString.Invariant($"expedition memoryGate clean={!highExternalLoad && highLoadGen2 == 0} externalMB={startExternalMB:F1} peakLoadMB={peakLoadMB:F1} thresholdMB={startThresholdMB:F1} highLoadGen2={highLoadGen2}"));

            var frames = stats["all"].Frames;
            SelfTest.Check(costs.ContainsKey("simulation") && costs.ContainsKey("mapUpdate") && costs.ContainsKey("loadingUpdate"),
                "expedition simulation, map and loading timings recorded");
            SelfTest.Check(stalls.Count == frames.Count(ms => ms > 300) &&
                (stalls.Count == 0 || stalls.Max() == frames.Max()), $"expedition stall coverage records={stalls.Count}");
            foreach (var pair in stats) pair.Value.Report(pair.Key);
        }
    }
}
