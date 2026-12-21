using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    // GenerateMap/Map.FinalizeInit, restricted to the one-step OpenWorld_Window pipeline.
    // No generation globals, Rand scope or ProgramState change survives a yield.
    static class WindowCreation
    {
        static readonly HashSet<Map> constructing = new HashSet<Map>();
        static readonly AccessTools.FieldRef<RegionAndRoomUpdater, bool> regionsInitialized =
            AccessTools.FieldRefAccess<RegionAndRoomUpdater, bool>("initialized");
        static readonly Action<RegionDirtyer> cleanRegions = AccessTools.MethodDelegate<Action<RegionDirtyer>>(AccessTools.Method(typeof(RegionDirtyer), "SetAllClean"));
        static readonly AccessTools.FieldRef<Verse.AI.Pathing, Dictionary<PathGridDef, Verse.AI.PathingContext>> pathContexts =
            AccessTools.FieldRefAccess<Verse.AI.Pathing, Dictionary<PathGridDef, Verse.AI.PathingContext>>("contexts");
        static readonly AccessTools.FieldRef<Verse.AI.PathGrid, Unity.Collections.NativeBitArray> pathDirty =
            AccessTools.FieldRefAccess<Verse.AI.PathGrid, Unity.Collections.NativeBitArray>("dirty");
        static int[] voidPathFill;
        static void InitVoidPathCosts(Map map)
        {
            var voidDef = DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");
            if (map.listerThings.AllThings.Count > 0 || voidDef == null) { map.pathing.RecalculateAllPerceivedPathCosts(); return; }
            int cells = map.cellIndices.NumGridCells;
            if (voidPathFill == null || voidPathFill.Length != cells)
            {
                voidPathFill = new int[cells];
                Array.Fill(voidPathFill, Verse.AI.PathGrid.ImpassableCost);
            }
            foreach (var ctx in pathContexts(map.pathing).Values)
            {
                var pg = ctx.pathGrid;
                if (pg.def.flying && voidDef.forcePassableByFlyingPawns) { pg.RecalculateAllPerceivedPathCosts(); continue; }
                pg.Grid_Unsafe.CopyFrom(voidPathFill);
                ref var dirty = ref pathDirty(pg);
                if (dirty.IsCreated) dirty.Clear();
            }
        }
        public static bool Constructing(Map map) => map != null && constructing.Contains(map);
        public static bool Hidden(Map map) => map != null && (Constructing(map) || map.GetComponent<Window>() is Window w && (w.Building || w.Idle));
        public static bool Suspended(Map map) => Hidden(map) || map?.GetComponent<Window>()?.Transferring == true;
        public static void Clear() => constructing.Clear();
        public static int SuspendedDraws;
        // Thing.DoTick runs this for every ticking thing; Map.GetComponent scans the component list each time, which
        // doubled ms/tick. Suspension changes only in job steps between ticks, so cache the suspended set per tick/frame.
        static readonly HashSet<Map> suspendedNow = new HashSet<Map>();
        static int suspendedTick = -1, suspendedFrame = -1;
        static bool SuspendedCached(Map map)
        {
            if (suspendedTick != GenTicks.TicksGame || suspendedFrame != UnityEngine.Time.frameCount)
            {
                suspendedTick = GenTicks.TicksGame; suspendedFrame = UnityEngine.Time.frameCount;
                suspendedNow.Clear();
                foreach (var m in Find.Maps) if (Suspended(m)) suspendedNow.Add(m);
                foreach (var m in constructing) suspendedNow.Add(m);
            }
            return suspendedNow.Count > 0 && map != null && suspendedNow.Contains(map);
        }
        /// <summary>Loading changed which maps are suspended in the middle of a tick (multiplayer steps jobs in ticks).</summary>
        public static void InvalidateSuspended() => suspendedTick = -1;
        static bool AnySuspended(Thing thing) { SuspendedCached(null); return suspendedNow.Count > 0 && suspendedNow.Contains(thing.MapHeld); }

        public static IEnumerable<bool> Steps(MapParent parent, IntVec3 center, int slots, bool fixedWindow, Action<Window> created, bool landmarkScratch = false)
        {
            long nativeBefore = Perf.PerfProbe.TrackedNativeBytes();
            var map = new Map(); constructing.Add(map);
            map.uniqueID = Find.UniqueIDsManager.GetNextMapID(); map.generationTick = GenTicks.TicksGame;
            map.events = new MapEvents(map); map.info.Size = new IntVec3(slots * 50, 1, slots * 50); map.info.parent = parent;
            map.generatorDef = DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Window");
            map.info.disableSunShadows = map.generatorDef.disableShadows;
            int seed = Gen.HashCombineInt(Find.World.info.Seed, parent.Tile.GetHashCode());
            double total = 0, worst = 0; int count = 0;
            void Run(string phase, Action action)
            {
                var timer = Stopwatch.StartNew(); var state = Current.ProgramState; var generating = MapGenerator.mapBeingGenerated;
                Rand.PushState(seed);
                try { Current.ProgramState = ProgramState.MapInitializing; MapGenerator.mapBeingGenerated = map; action(); }
                finally { MapGenerator.mapBeingGenerated = generating; Current.ProgramState = state; Rand.PopState(); }
                double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                Perf.TestLog.Trace($"[OWTEST] perf windowInit phase={phase} ms={ms:F1}");
            }
            var frameTimer = Stopwatch.StartNew();
            // Keep the map outside Find.Maps until every grid and component exists.
            Run("components", map.ConstructComponents); yield return true; frameTimer.Restart();
            Current.Game.AddMap(map);
            Mp.SetupMap(map);
            foreach (var mutator in map.TileInfo.Mutators.Where(_ => !landmarkScratch))
            { Run("mutator:" + mutator.defName, () => mutator.Worker?.Init(map)); if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); } }
            Run("layout", () =>
            {
                if (map.areaManager.Home == null) map.areaManager.AddStartingAreas(); // Mp.SetupMap may have added them
                map.weatherDecider.StartInitialWeather();
                var w = map.GetComponent<Window>(); w.Slots = slots; w.Fixed = fixedWindow;
                Windows.Generate(w, center, !landmarkScratch);
            }); if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            if (!landmarkScratch) { Run("scenario", () => Find.Scenario.PostMapGenerate(map)); if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); } }
            Run("pathCosts", () => InitVoidPathCosts(map)); if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            Run("cylinder", () => { if (!fixedWindow) Cylinder.Enable(map); }); if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            Run("emptyRegions", () =>
            {
                // Our void rule suppresses vanilla's ImpassableFreeAirExchange regions. There have
                // never been any regions; fills dirty their own cells when void becomes real terrain.
                map.regionAndRoomUpdater.Enabled = true;
                if (map.listerThings.AllThings.Count == 0)
                { regionsInitialized(map.regionAndRoomUpdater) = true; cleanRegions(map.regionDirtyer); }
                else map.regionAndRoomUpdater.RebuildAllRegionsAndRooms(); // scenario/mod hook added contents
            });
            Run("power", map.powerNetManager.UpdatePowerNetsAndConnections_First);
            // A fresh map has no loaded temperature/vacuum region data.
            Run("avoid", map.avoidGrid.Regenerate);
            Run("pens", map.animalPenManager.RebuildAllPens);
            Run("plantGrowth", () => map.plantGrowthRateCalculator.BuildFor(map));
            Run("gas", map.gasGrid.RecalculateEverHadGas);
            if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            foreach (var thing in map.listerThings.AllThings.ToList())
            {
                Run("thing:" + thing.ThingID, () =>
                {
                    try { thing.PostMapInit(); } catch (Exception e) { Log.Error("Error in PostMapInit() for " + thing.ToStringSafe() + ": " + e); }
                });
                if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            }
            Run("filth", map.listerFilthInHomeArea.RebuildAll);
            if (ModsConfig.OdysseyActive) map.GetComponent<VacuumComponent>().SetDrawerDirty();
            // A landmark scratch map is never drawn. Its sections would also load textures, and a start window
            // builds landmarks on the map-generation thread, where loading textures fails (SectionLayer_Gas).
            if (!landmarkScratch) foreach (var step in Patch_LazyWindowMeshes.Steps(map)) yield return step;
            frameTimer.Restart();
            Run("resources", map.resourceCounter.UpdateResourceCounts);
            Run("wealth", () => map.wealthWatcher.ForceRecount(allowDuringInit: true));
            if (ModsConfig.OdysseyActive) Run("water", () => map.waterBodyTracker?.ConstructBodies());
            foreach (var component in map.components)
            {
                Run("finalize:" + component.GetType().Name, () =>
                {
                    try { component.FinalizeInit(); } catch (Exception e) { Log.Error(e.ToString()); }
                });
                if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            }
            foreach (var component in map.components)
            {
                Run("generated:" + component.GetType().Name, () =>
                {
                    try { component.MapGenerated(); } catch (Exception e) { Log.Error(e.ToString()); }
                });
                if (LoadBudget.Over(frameTimer, 4)) { yield return true; frameTimer.Restart(); }
            }
            Run("parent", parent.PostMapGenerate);
            // OpenWorld_Chunks inherits the no-op GenStep.PostMapInitialized; no other steps run here.
            Run("music", () => Find.MusicManagerPlay.CheckTransitions());
            if (!landmarkScratch) constructing.Remove(map); Find.ColonistBar.MarkColonistsDirty();
            created(map.GetComponent<Window>());
            if (SelfTest.Enabled) SelfTest.Check(IntVec3.Zero.GetExpectedRegionType(map) == RegionType.None,
                "loading: fresh void shell has no air-exchange regions");
            Perf.TestLog.Trace($"[OWTEST] perf windowCreate ms={total + Patch_LazyWindowMeshes.LastMilliseconds:F1} shell=0 steps={count + Patch_LazyWindowMeshes.LastSteps} worstStepMs={Math.Max(worst, Patch_LazyWindowMeshes.WorstMilliseconds):F1} id={map.uniqueID} nativeAddedMB={(Perf.PerfProbe.TrackedNativeBytes() - nativeBefore) / 1048576d:F1}");
            yield return true;
        }
        public static void Forget(Map map) => constructing.Remove(map);
        public static void Publish(Window w)
        {
            w.Building = false; Find.ColonistBar.MarkColonistsDirty(); WorldOverlay.Invalidate();
        }

        [HarmonyPatch(typeof(RegionTypeUtility), nameof(RegionTypeUtility.GetExpectedRegionType))]
        static class Patch_VoidRegions
        {
            static bool Prefix(IntVec3 c, Map map, ref RegionType __result)
            {
                if (!Windows.IsWindow(map) || !c.InBounds(map) || c.GetTerrain(map)?.defName != "OpenWorld_Void") return true;
                __result = RegionType.None; return false;
            }
        }

        [HarmonyPatch]
        static class Patch_MapWork
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Map), nameof(Map.MapPreTick));
                yield return AccessTools.Method(typeof(Map), nameof(Map.MapPostTick));
            }
            static bool Prefix(Map __instance) => !Suspended(__instance);
        }
        [HarmonyPatch(typeof(Map), nameof(Map.MapOnGUI))]
        static class Patch_MapGUI { static bool Prefix(Map __instance) => !Hidden(__instance); }
        [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
        static class Patch_MapUpdate
        {
            static bool Prefix(Map __instance)
            {
                // A staged restore must not run the automatic region rebuild, lord update or section
                // mesh regeneration between its terrain and thing batches.
                if (!Suspended(__instance)) return true;
                // Still draw the existing meshes: skipping the draw blanks the whole screen for every
                // frame a slot is loading.
                if (!Hidden(__instance) && WorldRendererUtility.DrawingMap && Find.CurrentMap == __instance)
                {
                    GlobalRendererUtility.UpdateGlobalShadersParams();
                    PlantFallColors.SetFallShaderGlobals(__instance);
                    __instance.waterInfo.SetTextures();
                    __instance.mapDrawer.DrawMapMesh();
                    __instance.dynamicDrawManager.DrawDynamicThings();
                    __instance.designationManager.DrawDesignations();
                    __instance.overlayDrawer.DrawAllOverlays();
                    __instance.flecks.FleckManagerDraw();
                    __instance.weatherManager.WeatherManagerUpdate();
                    SuspendedDraws++;
                }
                return false;
            }
        }
        [HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
        static class Patch_ThingWork { static bool Prefix(Thing __instance) => !AnySuspended(__instance); }

        // ColonistBar also creates an entry for maps without pawns; filter before it calculates its layout.
        [HarmonyPatch(typeof(ColonistBar), "CheckRecacheEntries")]
        static class Patch_ColonistMaps
        {
            static List<Map> ReadyMaps() => Find.Maps.Where(m => !Hidden(m)).ToList();
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var getter = AccessTools.PropertyGetter(typeof(Find), nameof(Find.Maps));
                foreach (var instruction in code)
                {
                    if (instruction.Calls(getter)) instruction.operand = AccessTools.Method(typeof(Patch_ColonistMaps), nameof(ReadyMaps));
                    yield return instruction;
                }
            }
        }
    }
}
