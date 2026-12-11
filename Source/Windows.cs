using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace OpenWorld
{
    public static class Handover
    {
        public static void Reveal(Window w, IEnumerable<IntVec3> chunks)
        {
            foreach (var step in RevealSteps(w, chunks)) { }
        }
        public static IEnumerable<bool> RevealSteps(Window w, IEnumerable<IntVec3> chunks)
            => FogReveal.Steps(w.map, chunks.SelectMany(a => w.SlotRect(a.x, a.z).EdgeCells)
                .Where(c => c.Walkable(w.map) && c.GetEdifice(w.map) == null &&
                    GenAdj.CardinalDirections.Select(d => Cylinder.On(w.map) ? Cylinder.Wrap(c + d) : c + d).Any(n => n.InBounds(w.map) && !w.map.fogGrid.IsFogged(n) && n.Walkable(w.map))));
        public static void Enqueue(Window from, Window to, List<IntVec3> chunks)
            => Loading.Enqueue("handover", from, Steps(from, to, chunks));
        static IEnumerable<bool> Steps(Window from, Window to, List<IntVec3> chunks)
        {
            foreach (var c in chunks)
            {
                if (!Find.Maps.Contains(from.map) || !Find.Maps.Contains(to.map) || from.Idle || to.Idle) yield break;
                if (!from.Owns(c.x, c.z) || !to.InRange(c.x, c.z) || to.Owns(c.x, c.z) ||
                    Windows.Travellers(from).Any(p => from.SlotRect(c.x, c.z).Contains(p.Position))) continue;
                foreach (var step in MoveSteps(from, to, new List<IntVec3> { c })) yield return step;
            }
        }
        public static void Move(Window from, Window to, List<IntVec3> chunks)
        { foreach (var step in MoveSteps(from, to, chunks)) { } }

        // Edges and each map's region rebuild are independent expensive operations. The contents and
        // ownership still switch together; neither map can tick through the briefly lifted edge.
        public static IEnumerable<bool> MoveSteps(Window from, Window to, List<IntVec3> chunks,
            Action<IntVec3> beforeSwap = null, Action<IntVec3> afterSwap = null)
        {
            foreach (var c in chunks)
            {
                if (!Find.Maps.Contains(from.map) || !Find.Maps.Contains(to.map) || from.Idle || to.Idle) yield break;
                if (!from.Owns(c.x, c.z) || !to.InRange(c.x, c.z) || to.Owns(c.x, c.z)) throw new InvalidOperationException("Invalid handover");
                var rect = from.SlotRect(c.x, c.z);
                if (beforeSwap == null && from.Group.Any(p => rect.Contains(p.Position))) throw new InvalidOperationException("Player pawn in handover");
                bool oldFrom = from.Transferring, oldTo = to.Transferring;
                from.Transferring = to.Transferring = true;
                double total = 0, worst = 0; int count = 0;
                void Run(string phase, Action action)
                {
                    Perf.PerfProbe.Hitch("handover"); var timer = Stopwatch.StartNew(); action();
                    double ms = timer.Elapsed.TotalMilliseconds; total += ms; worst = Math.Max(worst, ms); count++;
                    if (ms > 75) Log.Message($"[OWTEST] perf handoverPhase phase={phase} chunk={c} ms={ms:F1}");
                }
                try
                {
                    List<int> liftFrom = null, liftTo = null;
                    Run("liftFrom", () => liftFrom = from.LiftEdge(new[] { from.SlotIndex(c.x, c.z) })); yield return true;
                    Run("liftTo", () => liftTo = to.LiftEdge(new[] { to.SlotIndex(c.x, c.z) })); yield return true;
                    ChunkSnapshot snapshot = null;
                    Run("capture", () => { beforeSwap?.Invoke(c); snapshot = ChunkSnapshot.Capture(from.map, rect.Cells); }); yield return true;
                    Run("unload", () => ChunkSnapshot.UnloadMany(from.map, new[] { snapshot })); yield return true;
                    Run("rebase", () =>
                    {
                        from.MakeForeign(c.x, c.z);
                        snapshot.Rebase(to.SlotRect(c.x, c.z));
                        liftTo.AddRange(to.LiftEdgeForRestore(snapshot));
                    }); yield return true;
                    using (var restore = snapshot.RestoreSteps(to.map).GetEnumerator())
                        while (true)
                        {
                            bool more = false;
                            Run("restore", () => more = restore.MoveNext());
                            if (!more) break;
                            yield return true;
                        }
                    Run("ownership", () =>
                    {
                        Settlements.Defend(to.map, c);
                        to.SetOwned(c.x, c.z, true); to.Pending.Remove(to.SlotIndex(c.x, c.z));
                        afterSwap?.Invoke(c);
                    }); yield return true;
                    Run("sealFrom", () => from.SealEdge(liftFrom)); from.Transferring = oldFrom; yield return true;
                    Run("sealTo", () => to.SealEdge(liftTo)); to.Transferring = oldTo; yield return true;
                    Run("regionsFrom", from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms); yield return true;
                    Run("regionsTo", to.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms); yield return true;
                    foreach (var step in FogReveal.Steps(to.map, to.Group.Where(p => to.SlotRect(c.x, c.z).Contains(p.Position)).Select(p => p.Position))) yield return step;
                    // Each map resumes as soon as its edge is sealed; fog work needs no simulation pause.
                    using (var reveal = RevealSteps(to, new[] { c }).GetEnumerator())
                        while (true)
                        {
                            var timer = Stopwatch.StartNew(); bool more = reveal.MoveNext();
                            double ms = timer.Elapsed.TotalMilliseconds;
                            total += ms; worst = Math.Max(worst, ms); count++;
                            if (ms > 75) Log.Message($"[OWTEST] perf handoverPhase phase=fog chunk={c} ms={ms:F1}");
                            if (!more) break;
                            yield return reveal.Current;
                        }
                    WorldOverlay.Invalidate();
                    Log.Message($"[OWTEST] perf handover chunks=1 ms={total:F1} steps={count} worstStepMs={worst:F1}");
                }
                finally
                {
                    from.Transferring = oldFrom; to.Transferring = oldTo;
                }
            }
        }

    }

    public sealed partial class Windows : GameComponent
    {
        static readonly ConditionalWeakTable<Map, Window> components = new ConditionalWeakTable<Map, Window>();
        internal static void Register(Window w) { components.Remove(w.map); components.Add(w.map, w); }
        public static bool IsWindow(Map map) => map != null && components.TryGetValue(map, out var w) && w.Initialized;
        public static bool AutoSplit = true, AutoMerge = true;
        // Scaled from the ring size; a 15-chunk window gives the original 5 / 3 / 11.
        public static int LinkDistance => (Window.RingSlots - 5) / 2;
        public static int MergeDistance => Math.Max(1, LinkDistance - 2);
        public static int SpreadLimit => Window.RingSlots - 4;
        public const int Hysteresis = 2;
        public static IntVec3? SplitCenter;
        public Windows(Game game) { }
        public static List<Window> All => Find.Maps.Where(m => !WindowCreation.Constructing(m)).Select(m => m.GetComponent<Window>()).Where(w => w.Initialized && !w.Idle).OrderBy(w => w.map.uniqueID).ToList();
        public static List<IntVec3> Addresses(Window w) => Enumerable.Range(0, w.ChunkX.Count).Select(i => new IntVec3(w.ChunkX[i], 0, w.ChunkZ[i])).ToList();
        public static IntVec3 Chunk(Window w, Thing p) { var c = w.GlobalCell(p.Position); return new IntVec3(GlobalGrid.FloorDiv(c.x, 50), 0, GlobalGrid.FloorDiv(c.z, 50)); }
        public static int Distance(IntVec3 a, IntVec3 b)
        {
            int circumference = GlobalGrid.Current.CircumferenceChunks, dx = GlobalGrid.Mod(a.x - b.x, circumference);
            return Math.Max(Math.Min(dx, circumference - dx), Math.Abs(a.z - b.z));
        }
        public static List<Thing> Loaders(Window w) => w.map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamed("OpenWorld_ChunkLoader"))
            .Where(t => t.Spawned && t.Faction == Faction.OfPlayer && Owns(w, t)).ToList();
        static bool Owns(Window w, Thing t) { var c = Chunk(w, t); return w.Owns(c.x, c.z); }
        // Colonists still inside an incoming drop pod (non-quick starts) aren't spawned yet;
        // the pod holding them anchors the window so it isn't closed as empty.
        public static List<Thing> Anchors(Window w) => w.Group.Cast<Thing>().Concat(Loaders(w))
            .Concat(w.map.mapPawns.AllPawnsUnspawned.Where(Window.PlayerPawn).Select(p => p.SpawnedParentOrMe).Where(t => t != null).Distinct()).ToList();
        public static int Near(Window w, IntVec3 c) => Anchors(w).Select(p => Distance(c, Chunk(w, p))).DefaultIfEmpty(int.MaxValue / 2).Min();
        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % 30 != 0) return;
            Destinations.Current.DiscoverNearby(); WorldOverlay.Refresh();
            if (Loading.Busy) return;
            // Older saves can still contain the former idle start shell. Retire it through the
            // same bounded close steps before scheduling any new window work.
            var idle = Find.Maps.Select(m => m.GetComponent<Window>()).FirstOrDefault(w => w.Initialized && w.Idle);
            if (idle != null) { idle.Idle = false; idle.Building = false; Close(idle); return; }
            // A colonist never stands in fog in vanilla. Older saves (and any missed reveal) heal here.
            foreach (var w in All.Where(w => !w.Building && !w.Transferring))
            {
                var roots = w.Group.Select(p => p.Position).Where(c => w.map.fogGrid.IsFogged(c)).ToList();
                if (roots.Count > 0) { Queue("reveal", w, FogReveal.Steps(w.map, roots)); return; }
            }
            // A departed group can leave every remaining anchor behind. Shrink those clusters
            // before considering recycles, since the old ring no longer needs to follow them.
            foreach (var w in All.Where(w => !w.Fixed && !w.Building && LoaderOnly(w)))
            {
                Split(w, Clusters(w).First(), true); return;
            }
            foreach (var w in All) if (!w.Fixed && !w.Building && w.AutoMove) w.UpdateWindow();
            if (Loading.Busy) return;
            if (AutoSplit)
                foreach (var w in All.Where(w => !w.Fixed && !w.Building))
                {
                    var clusters = Clusters(w);
                    if (clusters.Count > 1) { Split(w, clusters.OrderBy(c => c.Any(t => t is Pawn) ? 1 : 0).ThenBy(c => c.Count).ThenByDescending(c => Distance(Center(c.Select(p => Chunk(w, p))), w.Center)).First()); break; }
                }
            if (Loading.Busy) return;
            var windows = All.Where(w => !w.Building).ToList();
            foreach (var w in windows) if (Anchors(w).Count == 0) { Close(w); return; }
            if (AutoMerge)
                foreach (var from in All.AsEnumerable().Reverse())
                {
                    var to = All.FirstOrDefault(w => w != from && !w.Fixed && (from.Fixed || w.map.uniqueID < from.map.uniqueID) && CanMerge(from, w));
                    if (to != null) { Merge(from, to, true); break; }
                }
            Rebalance();
        }
        static bool LoaderOnly(Window w) => w.Group.Count == 0 && Travellers(w).Count == 0 && Loaders(w).Count > 0;
        static List<List<Thing>> Clusters(Window w)
        {
            var remaining = Anchors(w); var result = new List<List<Thing>>();
            while (remaining.Count > 0)
            {
                var cluster = new List<Thing> { remaining[0] }; remaining.RemoveAt(0);
                for (int i = 0; i < cluster.Count; i++)
                    foreach (var p in remaining.Where(p => Distance(Chunk(w, p), Chunk(w, cluster[i])) <= LinkDistance).ToList()) { cluster.Add(p); remaining.Remove(p); }
                result.Add(cluster);
            }
            return result;
        }
        public static void Generate(Window w, IntVec3 center, bool followTile = true)
        {
            var timer = Stopwatch.StartNew();
            w.LazyMeshes = !w.Idle;
            w.OriginX = center.x - w.Slots / 2; w.OriginZ = center.z - w.Slots / 2;
            w.ChunkX = Enumerable.Repeat(0, w.Slots * w.Slots).ToList(); w.ChunkZ = Enumerable.Repeat(0, w.Slots * w.Slots).ToList(); w.Owned = Enumerable.Repeat(false, w.Slots * w.Slots).ToList();
            w.Generator = new ChunkGenerator(GlobalGrid.Current); w.Pending.Clear(); w.Idle = false; w.Building = true;
            var terrain = w.map.terrainGrid.topGrid;
            var empty = DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");
            for (int i = 0; i < terrain.Length; i++) terrain[i] = empty;
            for (int z = w.OriginZ; z < w.OriginZ + w.Slots; z++)
                for (int x = w.OriginX; x < w.OriginX + w.Slots; x++)
                {
                    int i = w.SlotIndex(x, z); w.ChunkX[i] = x; w.ChunkZ[i] = z; w.Pending.Add(i);
                }
            w.StartCell = w.SlotRect(center.x, center.z).CenterCell; w.Initialized = true;
            w.map.fogGrid.Refog(new CellRect(0, 0, w.Size, w.Size));
            if (!WindowCreation.Constructing(w.map)) { if (!w.Fixed) Cylinder.Enable(w.map); MapGenerator.PlayerStartSpot = w.StartCell; }
            if (followTile) FollowTile(w);
            w.GenerationMilliseconds = timer.Elapsed.TotalMilliseconds;
        }
        public override void LoadedGame()
        {
            foreach (var w in Find.Maps.Select(m => m.GetComponent<Window>()).Where(w => w.Initialized)) FollowTile(w);
        }
        static readonly AccessTools.FieldRef<MapPlantGrowthRateCalculator, bool> growthDirty =
            AccessTools.FieldRefAccess<MapPlantGrowthRateCalculator, bool>("dirty");
        public static void FollowTile(Window w)
        {
            var wanted = GlobalGrid.Current.TileAtChunk(w.Center.x, w.Center.z);
            if (w.ClimateWanted == wanted) return;
            w.ClimateWanted = wanted;
            var old = w.map.Tile;
            if (old == wanted) return;
            var tile = FreeTile(wanted, w.map.Parent);
            if (old == tile) return;
            var biome = w.map.Biome;
            w.map.info.parent.Tile = tile;
            // BuildFor changes the tile but only recomputes cached seasons when dirty (vanilla 1.7).
            growthDirty(w.map.plantGrowthRateCalculator) = true;
            w.map.plantGrowthRateCalculator.BuildFor(w.map);
            if (w.map.MixedBiomeComp != null) w.map.MixedBiomeComp.biomeGrid = null;
            if (biome != w.map.Biome) w.map.weatherDecider.StartNextWeather();
            WorldOverlay.Invalidate();
            Log.Message($"[OWTEST] climate map={w.map.uniqueID} tile={old}->{tile} biome={w.map.Biome.defName} outdoorTemp={w.map.mapTemperature.OutdoorTemp:F1}");
        }
        static IntVec3 Center(IEnumerable<IntVec3> chunks)
        {
            var cells = chunks.ToList();
            return new IntVec3(GlobalGrid.FloorDiv(cells.Min(c => c.x) + cells.Max(c => c.x), 2), 0,
                GlobalGrid.FloorDiv(cells.Min(c => c.z) + cells.Max(c => c.z), 2));
        }
        public static PlanetTile FreeTile(PlanetTile wanted, MapParent owner = null)
        {
            var queue = new Queue<PlanetTile>(); var seen = new HashSet<PlanetTile>();
            queue.Enqueue(wanted); seen.Add(wanted); var neighbours = new List<PlanetTile>();
            while (queue.Count > 0)
            {
                var tile = queue.Dequeue();
                if ((Current.Game.FindMap(tile) == null || Current.Game.FindMap(tile).Parent == owner) &&
                    (Find.WorldObjects.MapParentAt(tile) == null || Find.WorldObjects.MapParentAt(tile) == owner))
                {
                    if (tile != wanted) Log.Message($"[OpenWorld] window parent tile {wanted} occupied; using {tile}");
                    return tile;
                }
                Find.WorldGrid.GetTileNeighbors(tile, neighbours);
                foreach (var next in neighbours) if (seen.Add(next)) queue.Enqueue(next);
            }
            throw new InvalidOperationException("No unoccupied tile for window parent");
        }
        static void Despawn(Pawn pawn)
        {
            pawn.jobs.StopAll(); pawn.mindState?.priorityWork?.ClearPrioritizedWorkAndJobQueue();
            pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap); pawn.DeSpawn();
        }
        static void Spawn(List<(Pawn pawn, IntVec3 cell, bool drafted, Area area)> pawns, Window to, Window from = null)
        {
            foreach (var p in pawns)
            {
                GenSpawn.Spawn(p.pawn, from == null ? p.cell : to.LocalCell(from.GlobalCell(p.cell)), to.map); if (p.pawn.drafter != null) p.pawn.drafter.Drafted = p.drafted;
                if (p.area != null && p.pawn.playerSettings != null) p.pawn.playerSettings.AreaRestrictionInPawnCurrentMap = ChunkSnapshot.Twin(p.area, to.map);
                // Handover/relocate reveal fog in yielded steps. A vanilla flood here can traverse
                // the whole connected window again for every pawn in this same swap step.
            }
        }
        static bool Interior(Window w, IntVec3 c) => c.x >= w.OriginX + 1 && c.x < w.OriginX + w.Slots - 1 &&
            c.z >= w.OriginZ + 1 && c.z < w.OriginZ + w.Slots - 1;
        static bool CanMerge(Window from, Window to) => !to.Fixed && !from.Building && !to.Building && Anchors(from).Count > 0 && Anchors(to).Count > 0 &&
            Anchors(from).All(p => Interior(to, Chunk(from, p))) &&
            Anchors(from).Any(p => Anchors(to).Any(q => Distance(Chunk(from, p), Chunk(to, q)) <= MergeRange(from)));
        // Fixed windows can own the one-chunk margin around their loaders. A colonist
        // approaching over owned ground must be able to trigger a merge from outside it.
        static int MergeRange(Window from) => from.Fixed ? Math.Max(2, MergeDistance) : MergeDistance;
        public static List<Pawn> Travellers(Window w) => w.map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony).ToList();
        public static string CheckOwnership()
        {
            var errors = new List<string>(); var windows = All;
            foreach (var c in windows.SelectMany(Addresses).Distinct())
            {
                int owners = windows.Count(w => w.Owns(c.x, c.z));
                bool pending = windows.Any(w => w.InRange(c.x, c.z) && w.Pending.Contains(w.SlotIndex(c.x, c.z)));
                if (owners != 1 && !(owners == 0 && (pending || ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == c.z)))) errors.Add($"chunk {c}: {owners} owners");
                if (owners > 0 && ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == c.z)) errors.Add($"chunk {c}: also stored");
            }
            foreach (var w in windows)
                foreach (var c in Addresses(w).Where(c => !w.Owns(c.x, c.z)))
                {
                    // Staged fills own nothing yet, but may contain restored grids/things while
                    // the entire map is suspended. Ordinary pending foreign slots must stay void.
                    if (w.Transferring && w.Pending.Contains(w.SlotIndex(c.x, c.z))) continue;
                    var bad = w.SlotRect(c.x, c.z).Cells.Where(cell => cell.Walkable(w.map) || cell.GetThingList(w.map).Any(t => !w.EdgeWalls.Contains(t))).DefaultIfEmpty(IntVec3.Invalid).First();
                    if (bad.IsValid)
                        errors.Add($"map {w.map.uniqueID} foreign {c}: cell {bad} {bad.GetTerrain(w.map).defName} holds [{string.Join(",", bad.GetThingList(w.map).Select(t => $"{t.ThingID}@{t.Position}"))}]");
                }
            return string.Join("; ", errors);
        }
        [DebugAction("Open World", "Check ownership invariant", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Check() { string errors = CheckOwnership(); Log.Message("[OpenWorld] ownership " + (errors.Length == 0 ? "OK" : errors)); }
        [DebugAction("Open World", "Dump all window ownership", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() { foreach (var w in All) Log.Message($"[OpenWorld] map={w.map.uniqueID} {w.DumpOwnership()}"); }
        [DebugAction("Open World", "Split selected pawns", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DebugSplit() => Split(Find.CurrentMap.GetComponent<Window>(), Find.Selector.SelectedObjects.OfType<Pawn>().Where(p => p.Map == Find.CurrentMap && Window.PlayerPawn(p)).ToList());
        [DebugAction("Open World", "Merge into oldest window", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DebugMerge() { var from = Find.CurrentMap.GetComponent<Window>(); var to = All.First(); if (from != to && from.Group.All(p => to.InRange(Chunk(from, p).x, Chunk(from, p).z))) Merge(from, to); }
    }
}

