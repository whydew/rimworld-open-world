using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    // Ownership only. Moving the window and snapshots belong to the next stage.
    public sealed class Window : MapComponent
    {
        public int OriginX, OriginZ;
        public bool Initialized;
        public List<int> ChunkX = new List<int>(), ChunkZ = new List<int>();
        public ChunkGenerator Generator;
        public IntVec3 StartCell;
        public double GenerationMilliseconds;
        public int EastEdge => GlobalGrid.Mod((OriginX + GlobalGrid.Slots) * GlobalGrid.ChunkSize - 1, GlobalGrid.WindowSize);
        public int NorthEdge => GlobalGrid.Mod((OriginZ + GlobalGrid.Slots) * GlobalGrid.ChunkSize - 1, GlobalGrid.WindowSize);
        public Window(Map map) : base(map) { }

        public void Generate()
        {
            var timer = Stopwatch.StartNew();
            var grid = GlobalGrid.Current;
            var center = grid.CellOfTile(map.Tile);
            int cx = (int)center.x / GlobalGrid.ChunkSize, cz = (int)center.y / GlobalGrid.ChunkSize;
            OriginX = cx - 7; OriginZ = cz - 7;
            ChunkX = Enumerable.Repeat(0, 225).ToList(); ChunkZ = Enumerable.Repeat(0, 225).ToList();
            Generator = new ChunkGenerator(grid);
            for (int z = OriginZ; z < OriginZ + 15; z++)
                for (int x = OriginX; x < OriginX + 15; x++)
                {
                    var slot = GlobalGrid.SlotOf(x, z); int index = slot.z * 15 + slot.x;
                    ChunkX[index] = x; ChunkZ[index] = z;
                    Generator.Generate(map, x, z, GlobalGrid.SlotRect(x, z));
                }
            StartCell = new IntVec3(GlobalGrid.Mod((int)center.x, 750), 0, GlobalGrid.Mod((int)center.y, 750));
            var centerRect = GlobalGrid.SlotRect(cx, cz).ContractedBy(12);
            var candidates = centerRect.Cells.Where(c => c.Standable(map) && !c.Roofed(map) && c.GetTerrain(map).affordances.Contains(TerrainAffordanceDefOf.Heavy)).OrderBy(c => c.DistanceToSquared(StartCell)).ToList();
            if (candidates.Count > 0) StartCell = candidates[0];
            else
            {
                // Even a coastal/mountain start must have space for the scenario's arrivals.
                StartCell = GlobalGrid.SlotRect(cx, cz).CenterCell;
                foreach (var cell in CellRect.CenteredOn(StartCell, 8))
                {
                    foreach (var thing in cell.GetThingList(map).ToList()) thing.Destroy(DestroyMode.Vanish);
                    map.terrainGrid.SetTerrain(cell, TerrainDefOf.Soil);
                    map.roofGrid.SetRoof(cell, null);
                }
            }
            PlaceWrapEdge();
            MapGenerator.PlayerStartSpot = StartCell;
            Initialized = true;
            // Enable before vanilla start/fog steps rebuild regions and reveal the arrival area.
            Cylinder.Enable(map);
            GenerationMilliseconds = timer.Elapsed.TotalMilliseconds;
            Log.Message($"[OWTEST] perf generation chunks=225 meanMs={Generator.TotalMilliseconds / 225:F2} maxMs={Generator.MaxMilliseconds:F2} totalMs={GenerationMilliseconds:F0} thingsPerChunk={Generator.GeneratedThings / 225f:F1}");
        }

        void PlaceWrapEdge()
        {
            for (int i = 0; i < GlobalGrid.WindowSize; i++)
            {
                Wall(new IntVec3(EastEdge, 0, i));
                if (i != EastEdge) Wall(new IntVec3(i, 0, NorthEdge));
            }
            void Wall(IntVec3 c)
            {
                foreach (var thing in c.GetThingList(map).ToList()) thing.Destroy(DestroyMode.Vanish);
                map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
            }
        }
        public override void FinalizeInit()
        {
            if (Initialized)
            {
                Cylinder.Enable(map);
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
        }
        public override void ExposeData()
        {
            Scribe_Values.Look(ref Initialized, "openWorldWindow");
            Scribe_Values.Look(ref OriginX, "originX"); Scribe_Values.Look(ref OriginZ, "originZ");
            Scribe_Values.Look(ref StartCell, "startCell");
            Scribe_Collections.Look(ref ChunkX, "chunkX", LookMode.Value);
            Scribe_Collections.Look(ref ChunkZ, "chunkZ", LookMode.Value);
        }
    }

    public sealed class GenStep_OpenWorld : GenStep
    {
        public override int SeedPart => 174934211;
        public override void Generate(Map map, GenStepParams parms) => map.GetComponent<Window>().Generate();
    }

    [HarmonyPatch(typeof(Game), nameof(Game.InitNewGame))]
    public static class Patch_OpenWorldStart
    {
        public static void Prefix()
        {
            // M0 tests deliberately create/recycle their own synthetic terrain and seam fixtures.
            if (SelfTest.Enabled && (SelfTest.Mode == "seam" || SelfTest.Mode == "walk" || SelfTest.Mode == "perf")) return;
            Find.GameInitData.mapSize = GlobalGrid.WindowSize;
            Find.GameInitData.mapGeneratorDef = DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Start");
        }
    }

    // GenerateMap appends tile-mutator, biome and parent steps even for a custom generator.
    // Keep both execution passes restricted to our explicit four-step pipeline.
    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateContentsIntoMap))]
    public static class Patch_OpenWorldGenSteps
    {
        public static void Prefix(ref IEnumerable<GenStepWithParams> genStepDefs, Map map)
        {
            if (map.generatorDef?.defName == "OpenWorld_Start")
                genStepDefs = map.generatorDef.genSteps.Select(d => new GenStepWithParams(d, default(GenStepParams)));
        }
    }

    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.MapGeneratorPostInit))]
    public static class Patch_OpenWorldPostGenSteps
    {
        public static void Prefix(ref IEnumerable<GenStepWithParams> genStepDefs, Map map) => Patch_OpenWorldGenSteps.Prefix(ref genStepDefs, map);
    }
}
