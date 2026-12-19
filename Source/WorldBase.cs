using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    sealed class WorldBase
    {
        internal enum SimulationState { Active, Stored, Loader }
        internal const string StoredWarning = "Your base is now stored. Time away is simulated when you return, including deterioration, animal hunger, food spoilage and possible raids. A chunk loader keeps nearby chunks ticking.";

        sealed class SiteChunk
        {
            public int Buildings;
            public Window Window;
            public ChunkSnapshot Snapshot;
            public float Wealth;
        }

        sealed class StoredBuildings
        {
            int count = -1;
            List<Thing> things;
            public int Buildings(ChunkSnapshot snapshot)
            {
                if (things != snapshot.Things || count != snapshot.Things.Count)
                {
                    things = snapshot.Things; count = things.Count;
                    buildings = things.Count(t => t is Building && t.Faction == Faction.OfPlayer && !t.Destroyed);
                }
                return buildings;
            }
            int buildings;
        }

        static readonly ConditionalWeakTable<ChunkSnapshot, StoredBuildings> stored = new();
        public string Name = "Player base";
        public Vector2 Center;
        public IntVec3 Arrival, ViewCell;
        public Window Loaded;
        public SimulationState State;
        public int StoredChunks;
        public bool NewlyStored;
        public int Chunks, Buildings, Colonists, LastSeen;
        public float Wealth;
        public string Details;
        public string StatusLabel => State switch
        {
            SimulationState.Stored => "Stored",
            SimulationState.Loader => "Loader active",
            _ => "Active"
        };
        public string SimulationDetails => State switch
        {
            SimulationState.Stored => "Time catches up on return. Food ages, animals eat, plants grow, fuel burns and buildings deteriorate. Stored outposts may be raided.",
            SimulationState.Loader => "A chunk loader keeps this base ticking while you are away.",
            _ when StoredChunks > 0 => $"{StoredChunks} stored chunks catch up on return. Loaded chunks tick in real time.",
            _ => "This base is ticking in real time."
        };

        internal static int BuildingCount(ChunkSnapshot snapshot) => stored.GetValue(snapshot, static _ => new StoredBuildings()).Buildings(snapshot);

        public static WorldBase FindBase(List<Window> windows, List<WorldMapUi.Colonist> colonists, HashSet<ChunkSnapshot> newlyStored = null, List<IntVec3> catalog = null)
        {
            var grid = GlobalGrid.Current;
            int circumference = grid.CircumferenceChunks;
            IntVec3 Key(IntVec3 c) => new IntVec3(GlobalGrid.Mod(c.x, circumference), 0, c.z);
            var sites = new Dictionary<IntVec3, SiteChunk>();
            foreach (var w in windows)
            {
                foreach (var b in w.map.listerBuildings.allBuildingsColonist)
                {
                    var address = Windows.Chunk(w, b);
                    if (!w.Owns(address.x, address.z)) continue;
                    var key = Key(address);
                    if (!sites.TryGetValue(key, out var site)) sites.Add(key, site = new SiteChunk { Window = w });
                    site.Buildings++; site.Wealth += b.MarketValue;
                }
            }
            foreach (var s in ChunkStore.Current.Snapshots)
            {
                int buildings = BuildingCount(s);
                if (buildings == 0) continue;
                sites.TryAdd(new IntVec3(s.X, 0, s.Z), new SiteChunk { Snapshot = s, Buildings = buildings });
            }
            if (sites.Count == 0) return null;

            // Keep an unwrapped address for the centroid even when the cluster spans the date line.
            var visited = new HashSet<IntVec3>();
            var best = new List<IntVec3>();
            var cluster = new List<IntVec3>();
            int bestBuildings = 0;
            bool selected = false;
            var ui = WorldMapUi.Current;
            foreach (var start in sites.Keys.OrderBy(c => c.z).ThenBy(c => c.x))
            {
                if (!visited.Add(start)) continue;
                cluster.Clear(); cluster.Add(start);
                int buildings = 0;
                for (int i = 0; i < cluster.Count; i++)
                {
                    buildings += sites[Key(cluster[i])].Buildings;
                    foreach (var d in GenAdj.CardinalDirections)
                    {
                        var next = cluster[i] + d; var key = Key(next);
                        if (sites.ContainsKey(key) && visited.Add(key)) cluster.Add(next);
                    }
                }
                var anchor = cluster.Select(Key).FirstOrDefault(ui.HasDesignation, start);
                catalog?.Add(anchor);
                if (ui.Abandoned(anchor) || selected) continue;
                selected = ui.Primary == anchor;
                if (selected || cluster.Count > best.Count || (cluster.Count == best.Count && buildings > bestBuildings))
                { (best, cluster) = (cluster, best); bestBuildings = buildings; }
            }
            if (best.Count == 0) return null;
            var center = new Vector2((float)best.Average(c => c.x * 50.0 + 25), (float)best.Average(c => c.z * 50.0 + 25));
            var result = new WorldBase { Center = center, Chunks = best.Count, Buildings = bestBuildings };
            var keys = best.Select(Key).ToHashSet();
            result.Name = ui.BaseName(keys);
            var loaderChunks = windows.SelectMany(w => Windows.Loaders(w).Select(t => Windows.Chunk(w, t))).ToList();
            bool allLoaderCovered = true;
            float nearest = float.MaxValue, nearestLoaded = float.MaxValue;
            foreach (var c in best)
            {
                var site = sites[Key(c)];
                float distance = (new Vector2(c.x * 50 + 25, c.z * 50 + 25) - center).sqrMagnitude;
                if (distance < nearest) { result.Arrival = Key(c); nearest = distance; }
                result.Wealth += site.Wealth;
                if (site.Snapshot != null)
                {
                    result.StoredChunks++;
                    result.NewlyStored |= newlyStored?.Contains(site.Snapshot) == true;
                    result.LastSeen = Math.Max(result.LastSeen, site.Snapshot.UnloadTick);
                    foreach (var t in site.Snapshot.Things)
                        if (!t.Destroyed && (t is Building ? t.Faction == Faction.OfPlayer : Item(t))) result.Wealth += t.MarketValue * t.stackCount;
                }
                else
                {
                    allLoaderCovered &= loaderChunks.Any(loader => Windows.Distance(loader, Key(c)) <= 1);
                    if (distance >= nearestLoaded) continue;
                    var w = site.Window;
                    int x = w.OriginX + GlobalGrid.Mod(c.x - w.OriginX, circumference);
                    result.Loaded = w; result.ViewCell = w.SlotRect(x, c.z).CenterCell; nearestLoaded = distance;
                }
            }
            foreach (var w in windows)
                foreach (var t in w.map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver))
                    if (Item(t) && keys.Contains(Key(Windows.Chunk(w, t)))) result.Wealth += t.MarketValue * t.stackCount;
            foreach (var marker in colonists)
            {
                var c = marker.Cell;
                if (keys.Contains(Key(new IntVec3(GlobalGrid.FloorDiv(c.x, 50), 0, GlobalGrid.FloorDiv(c.z, 50))))) result.Colonists++;
            }
            result.State = result.Loaded == null ? SimulationState.Stored
                : allLoaderCovered && result.StoredChunks == 0 ? SimulationState.Loader : SimulationState.Active;
            string status = result.Loaded == null
                ? "Stored, last seen " + GenDate.DateFullStringAt((long)Find.TickManager.gameStartAbsTick + result.LastSeen, grid.LongLatOfCell(center.x, center.y))
                : result.Loaded.map.weatherManager.CurWeatherPerceived.LabelCap + ", " + result.Loaded.map.mapTemperature.OutdoorTemp.ToStringTemperature();
            string chunks = result.Chunks == 1 ? "1 chunk" : $"{result.Chunks} chunks";
            string buildingCount = result.Buildings == 1 ? "1 building" : $"{result.Buildings} buildings";
            result.Details = $"{chunks}, {buildingCount}\nWealth  {result.Wealth:N0}\nColonists present  {result.Colonists}\n{status}";
            return result;
        }

        static bool Item(Thing t) => t.def.category == ThingCategory.Item && t.def.EverHaulable && t is not Corpse;
        public Destination Target() => new Destination { Name = this.Name, Chunk = Arrival, Discovered = true };
    }
}
