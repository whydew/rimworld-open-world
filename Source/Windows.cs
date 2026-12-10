using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI.Group;

namespace OpenWorld
{
    public static class Handover
    {
        // Within a few cells of the edge, not just on it: the stash can hold a multi-cell thing anchored in the moved chunk.
        static bool Near(int edge, int min, int max) => GlobalGrid.Mod(edge - min + 5, GlobalGrid.WindowSize) <= max - min + 10;
        static bool Crosses(Window w, IEnumerable<IntVec3> chunks) => chunks.Any(c =>
            Near(w.EastEdge, GlobalGrid.SlotRect(c.x, c.z).minX, GlobalGrid.SlotRect(c.x, c.z).maxX) || Near(w.NorthEdge, GlobalGrid.SlotRect(c.x, c.z).minZ, GlobalGrid.SlotRect(c.x, c.z).maxZ));
        public static void Reveal(Window w, IEnumerable<IntVec3> chunks)
        {
            foreach (var address in chunks)
                foreach (var c in GlobalGrid.SlotRect(address.x, address.z).EdgeCells)
                    if (c.Walkable(w.map) && c.GetEdifice(w.map) == null && GenAdj.CardinalDirections.Select(d => Cylinder.Wrap(c + d)).Any(n => !w.map.fogGrid.IsFogged(n) && n.Walkable(w.map)))
                        FloodFillerFog.FloodUnfog(c, w.map);
        }
        public static void Move(Window from, Window to, List<IntVec3> chunks)
        {
            if (chunks.Count == 0) return;
            if (chunks.Any(c => !from.Owns(c.x, c.z) || !to.InRange(c.x, c.z) || to.Owns(c.x, c.z))) throw new InvalidOperationException("Invalid handover");
            if (from.Group.Any(p => chunks.Any(c => GlobalGrid.SlotRect(c.x, c.z).Contains(p.Position)))) throw new InvalidOperationException("Player pawn in handover");
            var timer = Stopwatch.StartNew();
            bool liftFrom = from.EdgeStash != null && Crosses(from, chunks), liftTo = to.EdgeStash != null && Crosses(to, chunks);
            if (liftFrom) from.RemoveWrapEdge(); if (liftTo) to.RemoveWrapEdge();
            var snapshots = chunks.Select(c => ChunkSnapshot.Capture(from.map, GlobalGrid.SlotRect(c.x, c.z).Cells)).ToList();
            ChunkSnapshot.UnloadMany(from.map, snapshots);
            for (int i = 0; i < chunks.Count; i++)
            {
                var c = chunks[i]; from.MakeForeign(c.x, c.z); snapshots[i].Restore(to.map); Settlements.Defend(to.map, c); to.SetOwned(c.x, c.z, true);
            }
            if (liftFrom) from.PlaceWrapEdge(); if (liftTo) to.PlaceWrapEdge();
            from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); to.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            Reveal(to, chunks); WorldOverlay.Invalidate();
            Log.Message($"[OWTEST] perf handover chunks={chunks.Count} ms={timer.Elapsed.TotalMilliseconds:F1}");
        }
    }

    public sealed class Windows : GameComponent
    {
        public static bool AutoSplit = true, AutoMerge = true;
        public const int LinkDistance = 5, MergeDistance = 3, Hysteresis = 2;
        public static IntVec3? SplitCenter;
        public Windows(Game game) { }
        public static List<Window> All => Find.Maps.Select(m => m.GetComponent<Window>()).Where(w => w.Initialized).OrderBy(w => w.map.uniqueID).ToList();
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
        public static List<Thing> Anchors(Window w) => w.Group.Cast<Thing>().Concat(Loaders(w)).ToList();
        public static int Near(Window w, IntVec3 c) => Anchors(w).Select(p => Distance(c, Chunk(w, p))).DefaultIfEmpty(int.MaxValue / 2).Min();
        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % 30 != 0) return;
            Destinations.Current.DiscoverNearby(); WorldOverlay.Refresh();
            foreach (var w in All) if (w.AutoMove) w.UpdateWindow();
            if (AutoSplit)
                foreach (var w in All)
                {
                    var clusters = Clusters(w);
                    if (clusters.Count > 1) { Split(w, clusters.OrderBy(c => c.Any(t => t is Pawn) ? 1 : 0).ThenBy(c => c.Count).ThenByDescending(c => Distance(Center(c.Select(p => Chunk(w, p))), new IntVec3(w.OriginX + 7, 0, w.OriginZ + 7))).First()); break; }
                }
            var windows = All;
            foreach (var w in windows.Skip(1)) if (Anchors(w).Count == 0) Merge(w, windows[0]);
            Rebalance();
            if (AutoMerge)
                foreach (var newer in All.AsEnumerable().Reverse())
                {
                    var older = All.FirstOrDefault(w => w.map.uniqueID < newer.map.uniqueID && CanMerge(newer, w));
                    if (older != null) { Merge(newer, older); break; }
                }
        }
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
        public static void Generate(Window w, IntVec3 center)
        {
            w.OriginX = center.x - 7; w.OriginZ = center.z - 7;
            w.ChunkX = Enumerable.Repeat(0, 225).ToList(); w.ChunkZ = Enumerable.Repeat(0, 225).ToList(); w.Owned = Enumerable.Repeat(true, 225).ToList();
            w.Generator = new ChunkGenerator(GlobalGrid.Current); var restored = new List<ChunkSnapshot>();
            for (int z = w.OriginZ; z < w.OriginZ + 15; z++)
                for (int x = w.OriginX; x < w.OriginX + 15; x++)
                {
                    int i = w.SlotIndex(x, z); w.ChunkX[i] = x; w.ChunkZ[i] = z;
                    if (All.Any(other => other != w && other.Owns(x, z))) { w.MakeForeign(x, z); continue; }
                    var snapshot = ChunkStore.Current.Take(x, z);
                    if (snapshot != null) { snapshot.Rebase(GlobalGrid.SlotRect(x, z)); snapshot.Restore(w.map); Settlements.Defend(w.map, new IntVec3(x, 0, z)); restored.Add(snapshot); }
                    else w.Generator.Generate(w.map, x, z, GlobalGrid.SlotRect(x, z));
                }
            w.StartCell = GlobalGrid.SlotRect(center.x, center.z).CenterCell; w.Initialized = true;
            Cylinder.Enable(w.map); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            foreach (var s in restored) CatchUp.Apply(w.map, s, Find.TickManager.TicksGame - s.UnloadTick);
            MapGenerator.PlayerStartSpot = w.StartCell;
        }
        static IntVec3 Center(IEnumerable<IntVec3> chunks)
        {
            var cells = chunks.ToList();
            return new IntVec3(GlobalGrid.FloorDiv(cells.Min(c => c.x) + cells.Max(c => c.x), 2), 0,
                GlobalGrid.FloorDiv(cells.Min(c => c.z) + cells.Max(c => c.z), 2));
        }
        public static Window Split(Window from, List<Pawn> group)
            => Split(from, group.Cast<Thing>().ToList());
        static Window Split(Window from, List<Thing> anchors)
        {
            var group = anchors.OfType<Pawn>().ToList();
            if (anchors.Count == 0 || anchors.Count == Anchors(from).Count) return null;
            // Stopping a rescue would drop the carried pawn on the old map; wait until it is put down.
            if (group.Any(p => p.carryTracker?.CarriedThing is Pawn)) return null;
            var timer = Stopwatch.StartNew(); var current = Find.CurrentMap;
            var chunks = anchors.Select(p => Chunk(from, p)).Distinct().ToList();
            if (group.Count > 0 && from.Group.Except(group).Any(p => chunks.Contains(Chunk(from, p))))
            { Log.Warning("[OpenWorld] Split needs player pawns in separate chunks"); return null; }
            var center = Center(chunks);
            int east = GlobalGrid.Mod((center.x + 8) * 50 - 1, 750), north = GlobalGrid.Mod((center.z + 8) * 50 - 1, 750);
            if (group.Any(p => p.Position.x == east || p.Position.z == north))
            { Log.Warning("[OpenWorld] Split would put a player pawn on the wrap edge"); return null; }
            var parent = (MapParent)WorldObjectMaker.MakeWorldObject(DefDatabase<WorldObjectDef>.GetNamed("OpenWorld_Window"));
            parent.Tile = FreeTile(GlobalGrid.Current.TileAtChunk(center.x, center.z)); parent.SetFaction(Faction.OfPlayer); Find.WorldObjects.Add(parent);
            Map map; SplitCenter = center;
            try { map = MapGenerator.GenerateMap(new IntVec3(750, 1, 750), parent, DefDatabase<MapGeneratorDef>.GetNamed("OpenWorld_Window")); }
            finally { SplitCenter = null; Current.Game.CurrentMap = current; }
            var to = map.GetComponent<Window>();
            var positions = group.Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            foreach (var p in group) Despawn(p);
            foreach (var owner in All.Where(w => w != to))
            {
                var points = Anchors(owner).Except(anchors).Select(a => Chunk(owner, a)).ToList();
                var moves = Addresses(owner).Where(c => owner.Owns(c.x, c.z) && to.InRange(c.x, c.z) &&
                    !owner.Group.Any(p => GlobalGrid.SlotRect(c.x, c.z).Contains(p.Position)) &&
                    (chunks.Contains(c) || chunks.Min(a => Distance(a, c)) + Hysteresis <=
                        points.Select(a => Distance(c, a)).DefaultIfEmpty(int.MaxValue / 2).Min())).ToList();
                Handover.Move(owner, to, moves);
            }
            Spawn(positions, to); to.PlaceWrapEdge(); map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Current.Game.CurrentMap = current;
            Log.Message($"[OWTEST] perf split ms={timer.Elapsed.TotalMilliseconds:F1}"); return to;
        }
        static PlanetTile FreeTile(PlanetTile wanted)
        {
            var queue = new Queue<PlanetTile>(); var seen = new HashSet<PlanetTile>();
            queue.Enqueue(wanted); seen.Add(wanted); var neighbours = new List<PlanetTile>();
            while (queue.Count > 0)
            {
                var tile = queue.Dequeue();
                if (Current.Game.FindMap(tile) == null && Find.WorldObjects.MapParentAt(tile) == null)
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
        static void Spawn(List<(Pawn pawn, IntVec3 cell, bool drafted, Area area)> pawns, Window to)
        {
            foreach (var p in pawns)
            {
                GenSpawn.Spawn(p.pawn, p.cell, to.map); if (p.pawn.drafter != null) p.pawn.drafter.Drafted = p.drafted;
                if (p.area != null && p.pawn.playerSettings != null) p.pawn.playerSettings.AreaRestrictionInPawnCurrentMap = ChunkSnapshot.Twin(p.area, to.map);
                FloodFillerFog.FloodUnfog(p.cell, to.map);
            }
        }
        public static void Rebalance()
        {
            var windows = All; if (windows.Count < 2) return;
            var points = windows.ToDictionary(w => w, w => Anchors(w).Select(p => Chunk(w, p)).ToList());
            int Nearest(Window w, IntVec3 c) => points[w].Select(p => Distance(p, c)).DefaultIfEmpty(int.MaxValue / 2).Min();
            var moves = new Dictionary<(Window from, Window to), List<IntVec3>>();
            foreach (var owner in windows)
                foreach (var c in Addresses(owner).Where(c => owner.Owns(c.x, c.z)))
                {
                    if (points[owner].Contains(c)) continue;
                    var target = windows.Where(w => w != owner && w.InRange(c.x, c.z)).OrderBy(w => Nearest(w, c)).FirstOrDefault();
                    if (target == null || Nearest(target, c) + Hysteresis > Nearest(owner, c)) continue;
                    var key = (owner, target); if (!moves.ContainsKey(key)) moves[key] = new List<IntVec3>(); moves[key].Add(c);
                }
            foreach (var pair in moves) Handover.Move(pair.Key.from, pair.Key.to, pair.Value);
        }
        static bool CanMerge(Window from, Window to) => Anchors(from).Count > 0 && Anchors(to).Count > 0 &&
            Anchors(from).All(p => { var c = Chunk(from, p); return c.x >= to.OriginX + 1 && c.x < to.OriginX + 14 && c.z >= to.OriginZ + 1 && c.z < to.OriginZ + 14; }) &&
            Anchors(from).Any(p => Anchors(to).Any(q => Distance(Chunk(from, p), Chunk(to, q)) <= MergeDistance));
        public static void Merge(Window from, Window to)
        {
            if (from.Group.Concat(to.Group).Any(p => p.carryTracker?.CarriedThing is Pawn)) return;
            var timer = Stopwatch.StartNew(); bool viewed = Current.Game.CurrentMap == from.map;
            var receivers = All.Where(w => w != from).OrderBy(w => w != to).ToList();
            foreach (var w in receivers.Prepend(from)) w.RemoveWrapEdge();
            var pawns = from.Group.Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            foreach (var p in pawns) Despawn(p.pawn);
            var addresses = Evacuate(from, receivers);
            ChunkSnapshot.RewriteStore(from.map, to.map); Spawn(pawns, to);
            foreach (var w in receivers) { w.PlaceWrapEdge(); w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Handover.Reveal(w, addresses.Where(c => w.InRange(c.x, c.z))); }
            var parent = from.map.Parent; if (viewed) Current.Game.CurrentMap = to.map;
            Cylinder.Disable(from.map); Current.Game.DeinitAndRemoveMap(from.map, false); if (!parent.Destroyed) parent.Destroy();
            if (viewed) { Current.Game.CurrentMap = to.map; if (pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut); }
            Log.Message($"[OWTEST] perf merge ms={timer.Elapsed.TotalMilliseconds:F1}");
        }
        // Call with travellers despawned and every receiver's wrap edge lifted.
        static List<IntVec3> Evacuate(Window from, List<Window> receivers)
        {
            var addresses = Addresses(from).Where(c => from.Owns(c.x, c.z)).ToList();
            var snapshots = addresses.Select(c => ChunkSnapshot.Capture(from.map, GlobalGrid.SlotRect(c.x, c.z).Cells)).ToList();
            ChunkSnapshot.UnloadMany(from.map, snapshots);
            for (int i = 0; i < addresses.Count; i++)
            {
                var c = addresses[i]; var s = snapshots[i]; from.SetOwned(c.x, c.z, false);
                // The survivor first; another window still covering the chunk keeps it owned.
                var receiver = receivers.FirstOrDefault(w => w.InRange(c.x, c.z));
                if (receiver != null) { s.Restore(receiver.map); Settlements.Defend(receiver.map, c); receiver.SetOwned(c.x, c.z, true); }
                else ChunkStore.Current.Put(c.x, c.z, s);
            }
            return addresses;
        }
        public static List<Pawn> Travellers(Window w) => w.map.mapPawns.AllPawnsSpawned.Where(p => p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony).ToList();
        public static void Relocate(Window w, IntVec3 arrivalChunk)
        {
            if (Travellers(w).Any(p => p.carryTracker?.CarriedThing is Pawn)) throw new InvalidOperationException("A traveller is carrying a pawn");
            var timer = Stopwatch.StartNew(); bool viewed = Find.CurrentMap == w.map;
            // Lift the wrap edge first: it can stash an animal of the group.
            w.RemoveWrapEdge(); var travellers = Travellers(w); var loaders = Loaders(w);
            // Even loaders beside travellers stay behind: evacuation will give their chunk to this new window.
            // The split can hand a traveller's animal to the loader window; it still travels.
            if (loaders.Count > 0 && Split(w, loaders) == null) throw new InvalidOperationException("Could not keep chunk loaders loaded");
            var receivers = All.Where(other => other != w).ToList();
            w.RemoveWrapEdge(); foreach (var other in receivers) other.RemoveWrapEdge();
            var pawns = travellers.Where(p => p.Spawned).Union(Travellers(w)).Select(p => (pawn: p, cell: p.Position, drafted: p.Drafted, area: p.playerSettings?.AreaRestrictionInPawnCurrentMap)).ToList();
            foreach (var p in pawns) Despawn(p.pawn);
            var laps = new List<string>(); void Lap(string name) => laps.Add($"{name}={timer.Elapsed.TotalMilliseconds:F0}");
            Lap("split");
            var addresses = Evacuate(w, receivers); Lap("evacuate");
            w.map.fogGrid.Refog(new CellRect(0, 0, 750, 750));
            Generate(w, arrivalChunk); Lap("generate");
            var owner = receivers.FirstOrDefault(other => other.Owns(arrivalChunk.x, arrivalChunk.z));
            if (owner != null && !Travellers(owner).Any(p => GlobalGrid.SlotRect(arrivalChunk.x, arrivalChunk.z).Contains(p.Position)))
                Handover.Move(owner, w, new List<IntVec3> { arrivalChunk });
            if (!Addresses(w).Any(c => w.Owns(c.x, c.z)))
            {
                // The arrival slot contains another group. Take its nearest empty neighbour and let the normal merge join them.
                var neighbour = receivers.SelectMany(other => Addresses(other).Where(c => other.Owns(c.x, c.z) && w.InRange(c.x, c.z) &&
                    !Travellers(other).Any(p => GlobalGrid.SlotRect(c.x, c.z).Contains(p.Position))).Select(c => (owner: other, chunk: c)))
                    .OrderBy(p => Distance(p.chunk, arrivalChunk)).First();
                Handover.Move(neighbour.owner, w, new List<IntVec3> { neighbour.chunk });
            }
            w.PlaceWrapEdge();
            foreach (var other in receivers) { other.PlaceWrapEdge(); other.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); Handover.Reveal(other, addresses.Where(c => other.InRange(c.x, c.z))); }
            w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            Lap("edges"); var center = GlobalGrid.SlotRect(arrivalChunk.x, arrivalChunk.z).CenterCell;
            // An occupied foreign arrival slot stays with its group until the normal merge; land on the nearest owned open ground,
            // all in one outdoor district (not a sealed pocket or a building), so the group can reach each other.
            // PsychologicallyOutdoors walks a roofed room's cells; judge each district once.
            var outdoors = new Dictionary<District, bool>();
            bool Open(District d) => d != null && (outdoors.TryGetValue(d, out bool ok) ? ok : outdoors[d] = d.CellCount >= 100 && d.Room.PsychologicallyOutdoors);
            var open = Addresses(w).Where(c => w.Owns(c.x, c.z)).SelectMany(c => GlobalGrid.SlotRect(c.x, c.z).Cells)
                .Where(c => c.Standable(w.map) && c.GetEdifice(w.map) == null && Open(c.GetDistrict(w.map)))
                .OrderBy(c => c.DistanceToSquared(center)).ToList();
            var district = open.FirstOrDefault().GetDistrict(w.map);
            var cells = open.Count == 0 ? new List<IntVec3>() : open.Where(c => c.GetDistrict(w.map) == district).Take(Math.Max(1, pawns.Count)).ToList();
            if (cells.Count == 0)
            {
                var owned = Addresses(w).Where(c => w.Owns(c.x, c.z)).OrderBy(c => Distance(c, arrivalChunk)).First();
                var cell = GlobalGrid.SlotRect(owned.x, owned.z).CenterCell;
                foreach (var c in CellRect.CenteredOn(cell, 3))
                {
                    foreach (var t in c.GetThingList(w.map).ToList()) t.Destroy(DestroyMode.Vanish);
                    w.map.roofGrid.SetRoof(c, null); w.map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                }
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); cells.Add(cell);
            }
            for (int i = 0; i < pawns.Count; i++) { var p = pawns[i]; pawns[i] = (p.pawn, cells[i % cells.Count], p.drafted, p.area); }
            Lap("arrival"); Spawn(pawns, w); Destinations.Current.DiscoverNearby(); WorldOverlay.Invalidate();
            if (viewed && pawns.Count > 0) CameraJumper.TryJump(pawns[0].pawn, CameraJumper.MovementMode.Cut);
            Log.Message($"[OWTEST] perf relocate ms={timer.Elapsed.TotalMilliseconds:F1} at: {string.Join(" ", laps)}");
        }
        public static string CheckOwnership()
        {
            var errors = new List<string>(); var windows = All;
            foreach (var c in windows.SelectMany(Addresses).Distinct())
            {
                int owners = windows.Count(w => w.Owns(c.x, c.z));
                if (owners != 1) errors.Add($"chunk {c}: {owners} owners");
                if (owners > 0 && ChunkStore.Current.Snapshots.Any(s => s.X == GlobalGrid.Mod(c.x, GlobalGrid.Current.CircumferenceChunks) && s.Z == c.z)) errors.Add($"chunk {c}: also stored");
            }
            foreach (var w in windows)
                foreach (var c in Addresses(w).Where(c => !w.Owns(c.x, c.z)))
                {
                    var bad = GlobalGrid.SlotRect(c.x, c.z).Cells.Where(cell => cell.Walkable(w.map) || cell.GetThingList(w.map).Any(t => !w.EdgeWalls.Contains(t))).DefaultIfEmpty(IntVec3.Invalid).First();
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

