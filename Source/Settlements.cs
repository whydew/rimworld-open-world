using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.BaseGen;
using Verse;
using Verse.AI.Group;

namespace OpenWorld
{
    public static class Settlements
    {
        public static bool Generating;
        public static CellRect Chunk;
        static int seed, sequence;
        public static int NextSeed() => unchecked(seed + ++sequence * 176681);
        public static void Generate(Map map, int x, int z, CellRect chunk)
        {
            var destination = Destinations.Current.At(new IntVec3(x, 0, z)).FirstOrDefault(d => d.Settlement?.Faction != null && !d.Settlement.Destroyed);
            if (destination == null) return;
            Perf.PerfProbe.Hitch("settlement");
            var timer = Stopwatch.StartNew(); var faction = destination.Settlement.Faction;
            seed = unchecked(GlobalGrid.Current.Seed ^ GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks) * 73856093 ^ z * 19349663); sequence = 0;
            Rand.PushState(seed);
            var settings = BaseGen.globalSettings; var stack = BaseGen.symbolStack;
            var used = MapGenerator.GetVar<List<CellRect>>("UsedRects");
            try
            {
                using var scope = new SnapshotScope();
                Generating = true; Chunk = chunk;
                BaseGen.globalSettings = new GlobalSettings { map = map, minBuildings = 1, minBarracks = 1, minThroneRooms = faction == Faction.OfEmpire ? 1 : 0 };
                BaseGen.symbolStack = new SymbolStack(); MapGenerator.SetVar("UsedRects", new List<CellRect>());
                int width = Rand.RangeInclusive(34, 38), height = Rand.RangeInclusive(34, 38);
                var rect = new CellRect(chunk.CenterCell.x - width / 2, chunk.CenterCell.z - height / 2, width, height);
                foreach (var c in rect.ExpandedBy(4)) if (c.GetRoof(map)?.isNatural == true) map.roofGrid.SetRoof(c, null);
                // No real map edge exists in a window; never let BaseGen tunnel through neighbouring chunks to reach it.
                var rp = new ResolveParams { rect = rect, faction = faction, edgeThingMustReachMapEdge = false,
                    singlePawnSpawnCellExtraPredicate = c => chunk.Contains(c) && c.Standable(map),
                    settlementPawnGroupSeed = seed };
                BaseGen.symbolStack.Push("settlement", rp); BaseGen.Generate();
            }
            finally { MapGenerator.SetVar("UsedRects", used ?? new List<CellRect>()); BaseGen.globalSettings = settings; BaseGen.symbolStack = stack; Generating = false; Rand.PopState(); }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); map.powerNetManager.UpdatePowerNetsAndConnections_First();
            Defend(map, new IntVec3(x, 0, z));
            Log.Message($"[OWTEST] perf settlement ms={timer.Elapsed.TotalMilliseconds:F1} chunk=({x},{z}) faction={faction.Name}");
        }
        public static void Defend(Map map, IntVec3 chunk)
        {
            var rect = GlobalGrid.SlotRect(chunk.x, chunk.z);
            foreach (var d in Destinations.Current.At(chunk).Where(d => d.Settlement?.Faction != null))
            {
                var faction = d.Settlement.Faction;
                var pawns = map.mapPawns.AllPawnsSpawned.Where(p => rect.Contains(p.Position) && p.Faction == faction && p.RaceProps.Humanlike && p.GetLord() == null).ToList();
                if (pawns.Count > 0) LordMaker.MakeNewLord(faction, new LordJob_DefendBase(faction, rect.CenterCell, 25000), map, pawns);
            }
        }
    }
    [HarmonyPatch(typeof(Map), "get_NextGenSeed")]
    static class Patch_SettlementSeed
    {
        static bool Prefix(ref int __result) { if (!Settlements.Generating) return true; __result = Settlements.NextSeed(); return false; }
    }
    // Vanilla falls back to random cells across the whole map when the rooms are full; keep loot inside the chunk and drop the rest.
    [HarmonyPatch(typeof(MapGenUtility), nameof(MapGenUtility.GenerateLoot), typeof(Map), typeof(CellRect), typeof(IList<Thing>), typeof(bool))]
    static class Patch_SettlementLoot
    {
        static bool Prefix(Map map, CellRect rect, IList<Thing> things, bool requiresRoof)
        {
            if (!Settlements.Generating) return true;
            var cells = rect.Cells.Where(c => Settlements.Chunk.Contains(c) && c.GetFirstItem(map) == null && c.Standable(map) && (!requiresRoof || c.Roofed(map)) && !c.GetRoom(map).PsychologicallyOutdoors).ToList();
            while (cells.Count > 0 && things.Count > 0)
            {
                int i = Rand.Range(0, cells.Count); var cell = cells[i]; cells.RemoveAt(i);
                int j = Rand.Range(0, things.Count); var thing = things[j]; things.RemoveAt(j);
                GenSpawn.Spawn(thing, cell, map); thing.SetForbidden(true, false);
            }
            foreach (var thing in things) if (!thing.Destroyed) thing.Destroy();
            things.Clear(); return false;
        }
    }
    [HarmonyPatch(typeof(SymbolResolver_EnsureCanReachMapEdge), nameof(SymbolResolver_EnsureCanReachMapEdge.Resolve))]
    static class Patch_SettlementMapEdge { static bool Prefix() => !Settlements.Generating; }
    // Even minLandingPads=0 permits one Empire pad. Its departing shuttle is map-wide state, outside chunk snapshots.
    [HarmonyPatch(typeof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad), nameof(SymbolResolver_BasePart_Outdoors_Leaf_LandingPad.CanResolve))]
    static class Patch_SettlementLandingPad
    {
        static bool Prefix(ref bool __result) { if (!Settlements.Generating) return true; __result = false; return false; }
    }
}
