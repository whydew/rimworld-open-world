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
            => FogReveal.Steps(w.map, FogReveal.BoundaryRoots(w.map, chunks.SelectMany(a => w.SlotRect(a.x, a.z).EdgeCells)));
        public static void Enqueue(Window from, Window to, List<IntVec3> chunks)
            => Loading.Enqueue("handover", from, Steps(from, to, chunks));
        static IEnumerable<bool> Steps(Window from, Window to, List<IntVec3> chunks)
        {
            var batch = chunks.Where(c =>
            {
                var tc = to.ResolveChunk(c);
                return Find.Maps.Contains(from.map) && Find.Maps.Contains(to.map) && !from.Idle && !to.Idle &&
                    from.Owns(c.x, c.z) && to.InRange(tc.x, tc.z) && !to.Owns(tc.x, tc.z) &&
                    !Windows.Travellers(from).Any(p => from.SlotRect(c.x, c.z).Contains(p.Position));
            }).ToList();
            if (batch.Count == 0) yield break;
            foreach (var step in MoveBatchSteps(from, to, batch)) yield return step;
        }
        public static void Move(Window from, Window to, List<IntVec3> chunks)
        { foreach (var step in MoveSteps(from, to, chunks)) { } }

        // Edges and each map's region rebuild are independent expensive operations. The contents and
        // ownership still switch together; neither map can tick through the briefly lifted edge.
        public static IEnumerable<bool> MoveSteps(Window from, Window to, List<IntVec3> chunks,
            Action<IntVec3> beforeSwap = null, Action<IntVec3> afterSwap = null)
        {
            if (chunks.Count == 0) yield break;
            if (beforeSwap == null && afterSwap == null)
            {
                foreach (var step in MoveBatchSteps(from, to, chunks)) yield return step;
                yield break;
            }
            foreach (var step in MoveBatchSteps(from, to, chunks,
                beforeSwap: () => { foreach (var c in chunks) beforeSwap(c); },
                afterSwap: () => { foreach (var c in chunks) afterSwap(c); }))
                yield return step;
        }

        public static IEnumerable<bool> MoveBatchSteps(Window from, Window to, List<IntVec3> chunks,
            bool closingFrom = false, List<IntVec3> extraStoreOnClose = null,
            Action beforeSwap = null, Action afterSwap = null)
        {
            if (!Find.Maps.Contains(from.map) || !Find.Maps.Contains(to.map) || from.Idle || to.Idle) yield break;
            var moveChunks = new List<(IntVec3 fromChunk, IntVec3 toChunk)>(chunks.Count);
            foreach (var c in chunks)
            {
                var tc = to.ResolveChunk(c);
                if (!from.Owns(c.x, c.z) || !to.InRange(tc.x, tc.z) || to.Owns(tc.x, tc.z)) continue;
                if (beforeSwap == null && from.Group.Any(p => from.SlotRect(c.x, c.z).Contains(p.Position)))
                    throw new InvalidOperationException("Player pawn in handover");
                moveChunks.Add((c, tc));
            }
            var storeChunks = extraStoreOnClose?.Where(c => from.Owns(c.x, c.z)).ToList() ?? new List<IntVec3>();
            if (moveChunks.Count == 0 && storeChunks.Count == 0) yield break;

            bool oldFrom = from.Transferring, oldTo = to.Transferring;
            from.Transferring = to.Transferring = true;
            if (closingFrom) from.Building = true;
            double total = 0, worst = 0; int count = 0;
            double capMs = 0, unloadMs = 0, fromRegMs = 0, restoreMs = 0, pathMs = 0, toRegMs = 0, fogMs = 0;
            var batchTimer = Stopwatch.StartNew();
            void RecordStep(ref double bucket)
            {
                double ms = batchTimer.Elapsed.TotalMilliseconds; total += ms; bucket += ms; worst = Math.Max(worst, ms); count++;
            }
            try
            {
                Perf.PerfProbe.Hitch("handover");
                beforeSwap?.Invoke();
                var handoverSnapshots = new List<(IntVec3 fromChunk, IntVec3 toChunk, ChunkSnapshot snap)>(moveChunks.Count);
                var storeSnapshots = new List<(IntVec3 chunk, ChunkSnapshot snap)>(storeChunks.Count);
                var allSnapshots = new List<ChunkSnapshot>(moveChunks.Count + storeChunks.Count);

                foreach (var (fc, tc) in moveChunks)
                {
                    var snap = ChunkSnapshot.Capture(from.map, from.SlotRect(fc.x, fc.z));
                    handoverSnapshots.Add((fc, tc, snap)); allSnapshots.Add(snap);
                    if (LoadBudget.Over(batchTimer, 6)) { RecordStep(ref capMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart(); }
                }
                foreach (var c in storeChunks)
                {
                    var rect = from.SlotRect(c.x, c.z);
                    if (ChunkSnapshot.HasUnfoggedCell(from.map, rect)) FrozenChunks.Capture(from, c.x, c.z, rect);
                    var snap = ChunkSnapshot.Capture(from.map, rect);
                    storeSnapshots.Add((c, snap)); allSnapshots.Add(snap);
                    if (LoadBudget.Over(batchTimer, 6)) { RecordStep(ref capMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart(); }
                }
                RecordStep(ref capMs); batchTimer.Restart();

                using (var unload = ChunkSnapshot.UnloadManySteps(from.map, allSnapshots, metadata: !closingFrom, clearToVoid: !closingFrom, closingMap: closingFrom).GetEnumerator())
                    while (unload.MoveNext())
                    {
                        RecordStep(ref unloadMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart();
                    }
                RecordStep(ref unloadMs); batchTimer.Restart();

                foreach (var (c, snap) in storeSnapshots)
                {
                    ChunkStore.Current.Put(c.x, c.z, snap);
                    from.SetOwned(c.x, c.z, false);
                }
                foreach (var (fc, tc, snap) in handoverSnapshots)
                {
                    from.SetOwned(fc.x, fc.z, false);
                    snap.Rebase(to.SlotRect(tc.x, tc.z));
                    to.Pending.Add(to.SlotIndex(tc.x, tc.z));
                }
                if (!closingFrom)
                {
                    from.Transferring = oldFrom;
                    from.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                    RecordStep(ref fromRegMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart();
                }

                if (handoverSnapshots.Count > 0)
                {
                    to.map.pathing.DisableIncrementalDirtying();
                    try
                    {
                        foreach (var (_, tc, snap) in handoverSnapshots)
                        {
                            using (var restore = snap.RestoreSteps(to.map).GetEnumerator())
                                while (restore.MoveNext())
                                    if (LoadBudget.Over(batchTimer, 6)) { RecordStep(ref restoreMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart(); }
                            Settlements.Defend(to.map, tc);
                            to.SetOwned(tc.x, tc.z, true);
                            to.SetSlotRestoredClean(tc.x, tc.z, true);
                            to.Pending.Remove(to.SlotIndex(tc.x, tc.z));
                            if (LoadBudget.Over(batchTimer, 6)) { RecordStep(ref restoreMs); yield return true; Perf.PerfProbe.Hitch("handover"); batchTimer.Restart(); }
                        }
                        RecordStep(ref restoreMs); batchTimer.Restart();
                    }
                    finally { to.map.pathing.ReEnableIncrementalDirtying(); }
                    RecordStep(ref pathMs); yield return true; batchTimer.Restart();
                }

                afterSwap?.Invoke();
                to.Transferring = oldTo;
                to.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                RecordStep(ref toRegMs); yield return true; batchTimer.Restart();

                if (moveChunks.Count > 0)
                {
                    var toChunks = moveChunks.Select(m => m.toChunk).ToList();
                    var pawnRoots = to.Group.Where(p => toChunks.Any(c => to.SlotRect(c.x, c.z).Contains(p.Position))).Select(p => p.Position).ToList();
                    if (pawnRoots.Count > 0)
                        using (var r = FogReveal.Steps(to.map, pawnRoots).GetEnumerator())
                            while (r.MoveNext()) { RecordStep(ref fogMs); yield return r.Current; batchTimer.Restart(); }
                    using (var r = RevealSteps(to, toChunks).GetEnumerator())
                        while (r.MoveNext()) { RecordStep(ref fogMs); yield return r.Current; batchTimer.Restart(); }
                    RecordStep(ref fogMs);
                }
                WorldOverlay.Invalidate();
                Perf.TestLog.Trace($"[OWTEST] perf handover chunks={moveChunks.Count} stored={storeSnapshots.Count} ms={total:F1} steps={count} worstStepMs={worst:F1} phases: cap={capMs:F1} unload={unloadMs:F1} fromReg={fromRegMs:F1} restore={restoreMs:F1} path={pathMs:F1} toReg={toRegMs:F1} fog={fogMs:F1}");
            }
            finally
            {
                if (!closingFrom) from.Transferring = oldFrom;
                to.Transferring = oldTo;
            }
        }

    }

    public sealed partial class Windows : GameComponent
    {
        static readonly ConditionalWeakTable<Map, Window> components = new ConditionalWeakTable<Map, Window>();
        internal static void Register(Window w) { components.Remove(w.map); components.Add(w.map, w); }
        public static bool IsWindow(Map map) => map != null && components.TryGetValue(map, out var w) && w.Initialized;
        internal static bool TryGetInitialized(Map map, out Window w)
        {
            if (map != null && components.TryGetValue(map, out w) && w.Initialized) return true;
            w = null;
            return false;
        }
        internal static bool HasCompactWindow()
        {
            foreach (var map in Find.Maps)
                if (components.TryGetValue(map, out var w) && w.Margin > 0 && !w.Idle) return true;
            return false;
        }
        public static bool AutoSplit = true, AutoMerge = true;
        // Scaled from the ring size; a 15-chunk window gives the original 5 / 3 / 11.
        // A loader merges at distance two. Keep it linked after the merge even on the smallest window.
        static int LinkRange(int slots) => Math.Max(2, (slots - 5) / 2);
        public static int LinkDistance => LinkRange(Window.RingSlots);
        public static int MergeDistance => LinkDistance;
        public const int Hysteresis = 2;
        const int SplitCellHysteresis = 25;
        public static IntVec3? SplitCenter;
        public Windows(Game game) { inTransit.Clear(); mpSteps = 0; }
        /// <summary>
        /// Multiplayer only: how many times <see cref="ManagerTick"/> has been called. With async time no map's clock
        /// counts every call, so the manager keeps its own, saved so a peer that joins counts the same.
        /// </summary>
        static int mpSteps;
        public override void ExposeData() { Scribe_Values.Look(ref mpSteps, "mpSteps"); }
        static List<Window> cachedAll = new List<Window>();
        static int cachedAllKey;
        static int cachedAllCount = -1;
        internal static void ClearAllCache() { cachedAll = new List<Window>(); cachedAllCount = -1; }
        public static List<Window> All
        {
            get
            {
                var maps = Find.Maps;
                int key = 17;
                int liveCount = 0;
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (WindowCreation.Constructing(m)) continue;
                    Window w = components.TryGetValue(m, out var cw) ? cw : m.GetComponent<Window>();
                    if (w != null && w.Initialized && !w.Idle)
                    {
                        key = unchecked(key * 31 + m.uniqueID);
                        liveCount++;
                    }
                }
                if (liveCount == cachedAllCount && key == cachedAllKey) return cachedAll;
                var list = new List<Window>(liveCount);
                for (int i = 0; i < maps.Count; i++)
                {
                    var m = maps[i];
                    if (WindowCreation.Constructing(m)) continue;
                    Window w = components.TryGetValue(m, out var cw) ? cw : m.GetComponent<Window>();
                    if (w != null && w.Initialized && !w.Idle) list.Add(w);
                }
                if (list.Count > 1) list.Sort((a, b) => a.map.uniqueID.CompareTo(b.map.uniqueID));
                cachedAll = list;
                cachedAllKey = key;
                cachedAllCount = liveCount;
                return cachedAll;
            }
        }
        public static List<IntVec3> Addresses(Window w) => Enumerable.Range(0, w.ChunkX.Count).Select(i => new IntVec3(w.ChunkX[i], 0, w.ChunkZ[i])).ToList();
        public static IntVec3 Chunk(Window w, Thing p) { var c = w.GlobalCell(p.Position); return new IntVec3(GlobalGrid.FloorDiv(c.x, 50), 0, GlobalGrid.FloorDiv(c.z, 50)); }
        public static int Distance(IntVec3 a, IntVec3 b)
        {
            int circumference = GlobalGrid.Current.CircumferenceChunks, dx = GlobalGrid.Mod(a.x - b.x, circumference);
            return Math.Max(Math.Min(dx, circumference - dx), Math.Abs(a.z - b.z));
        }
        public static List<Thing> Loaders(Window w) => w.map.listerThings.ThingsOfDef(DefDatabase<ThingDef>.GetNamed("OpenWorld_ChunkLoader"))
            .Where(t => t.Spawned && t.Faction is { IsPlayer: true } && Owns(w, t)).ToList();
        static bool Owns(Window w, Thing t) { var c = Chunk(w, t); return w.Owns(c.x, c.z); }
        // Colonists still inside an incoming drop pod (non-quick starts) aren't spawned yet;
        // the pod holding them anchors the window so it isn't closed as empty.
        // An entrance to an occupied pocket map holds the window too: the group below must have a surface to return to.
        public static List<Thing> Anchors(Window w) => w.Group.Cast<Thing>().Concat(ColonyMechs(w)).Concat(Loaders(w))
            .Concat(w.map.mapPawns.AllPawnsUnspawned.Where(Window.PlayerPawn).Select(p => p.SpawnedParentOrMe).Where(t => t != null))
            .Concat(PocketMaps.Entrances(w)).Distinct().ToList();
        // A colony of mechanoids alone (a mech-only scenario, or every human gone) has no humanlike pawn to hold a
        // window, so its mechs do. With any human colonist alive, mechs stay out of anchoring as before.
        static IEnumerable<Thing> ColonyMechs(Window w)
        {
            if (!ModsConfig.BiotechActive || !MechOnly(w.Faction)) return Enumerable.Empty<Thing>();
            return w.map.mapPawns.SpawnedPawnsInFaction(w.Faction).Where(p => p.RaceProps.IsMechanoid && !p.Dead);
        }
        static readonly Dictionary<Faction, bool> mechOnly = new Dictionary<Faction, bool>();
        static int mechOnlyTick = -1;
        internal static bool MechOnly(Faction faction)
        {
            int tick = Find.TickManager.TicksGame;
            if (tick != mechOnlyTick) { mechOnly.Clear(); mechOnlyTick = tick; }
            if (mechOnly.TryGetValue(faction, out bool cached)) return cached;
            // Cheapest first: most games have no player mechs, and most mech colonies have a spawned human.
            // Only then search unspawned pawns, which walks every container on the map.
            bool Human(Pawn p) => p.RaceProps.Humanlike && !p.Dead && p.Faction == faction;
            bool result = Find.Maps.Any(m => m.mapPawns.SpawnedPawnsInFaction(faction).Any(p => p.RaceProps.IsMechanoid && !p.Dead))
                && !Find.Maps.Any(m => m.mapPawns.SpawnedPawnsInFaction(faction).Any(Human))
                && !inTransit.Any(Human)
                && !Find.WorldObjects.Caravans.Any(c => c.Faction == faction && c.PawnsListForReading.Any(Human))
                && !Find.WorldObjects.TravellingTransporters.Any(t => t.Faction == faction && t.Pawns.Any(Human))
                && !Find.Maps.Any(m => m.mapPawns.AllPawnsUnspawned.Any(Human));
            mechOnly[faction] = result;
            return result;
        }
        // Nothing holds the window: no anchor, and no occupied pocket map without a surface entrance returns to it.
        internal static bool Empty(Window w) => Anchors(w).Count == 0 && !PocketMaps.Holds(w);
        // A window held only by a pocket map keeps its chunks around its centre, where the pawns below will return.
        public static int Near(Window w, IntVec3 c)
        {
            var anchors = Anchors(w);
            if (anchors.Count == 0) return PocketMaps.Holds(w) ? Distance(c, w.Center) : int.MaxValue / 2;
            return anchors.Select(p => Distance(c, Chunk(w, p))).Min();
        }
        public override void GameComponentTick() { if (!Mp.Active) ManagerTick(); }
        /// <summary>Splits, merges, recycles and closes windows. Alone it runs on the game tick; in multiplayer from <see cref="Mp.MapsTicked"/>.</summary>
        internal static void ManagerTick()
        {
            if ((Mp.Active ? ++mpSteps : Find.TickManager.TicksGame) % 30 != 0) return;
            Destinations.Current.DiscoverNearby(); WorldOverlay.Refresh();
            if (Loading.Busy || GravshipLanding.InProgress) return;
            SiteRecord.Update();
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
            var windows = All.Where(w => !w.Building).ToList();
            foreach (var w in windows) if (Empty(w)) { Close(w); return; }
            if (AutoMerge)
                foreach (var from in All.AsEnumerable().Reverse())
                {
                    var to = All.FirstOrDefault(w => w != from && !w.Fixed && (from.Fixed || w.map.uniqueID < from.map.uniqueID) && CanMerge(from, w));
                    if (to != null) { Merge(from, to, true); return; }
                }
            foreach (var w in All) if (!w.Fixed && !w.Building && w.AutoMove) w.UpdateWindow();
            if (Loading.Busy) return;
            if (AutoSplit)
                foreach (var w in All.Where(w => !w.Fixed && !w.Building))
                {
                    var clusters = Clusters(w);
                    // Another colony's group leaves first, so a window stays with the colony that owns it.
                    if (clusters.Count > 1) { Split(w, clusters.OrderBy(c => c.Any(t => t is Pawn) ? 1 : 0).ThenBy(c => c.Any(t => t is Pawn p && p.Faction == w.Faction) ? 1 : 0).ThenBy(c => c.Count).ThenByDescending(c => Distance(Center(c.Select(p => Chunk(w, p))), w.Center)).First()); break; }
                }
            Rebalance();
        }
        static bool LoaderOnly(Window w) => w.Group.Count == 0 && Travellers(w).Count == 0 && Loaders(w).Count > 0;
        static int CellDistance(Window a, Thing pa, Window b, Thing pb)
        {
            int circ = GlobalGrid.Current.CircumferenceCells;
            var ca = a.GlobalCell(pa.Position); var cb = b.GlobalCell(pb.Position);
            int dx = GlobalGrid.Mod(ca.x - cb.x, circ);
            return Math.Max(Math.Min(dx, circ - dx), Math.Abs(ca.z - cb.z));
        }
        static List<List<Thing>> Clusters(Window w)
        {
            var remaining = Anchors(w); var result = new List<List<Thing>>();
            int range = LinkRange(w.LiveSlots), maxCellDist = range * 50 + SplitCellHysteresis;
            while (remaining.Count > 0)
            {
                var cluster = new List<Thing> { remaining[0] }; remaining.RemoveAt(0);
                for (int i = 0; i < cluster.Count; i++)
                    foreach (var p in remaining.Where(p => Distance(Chunk(w, p), Chunk(w, cluster[i])) <= range || CellDistance(w, p, w, cluster[i]) <= maxCellDist).ToList())
                    { cluster.Add(p); remaining.Remove(p); }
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
        // Vanilla calls this once, at the end of Game.InitNewGame; a loaded game gets LoadedGame instead.
        public override void StartedNewGame() => Find.LetterStack.ReceiveLetter("OpenWorld_FirstGameLetterLabel".Translate(),
            "OpenWorld_FirstGameLetterText".Translate(Window.RingSlots * GlobalGrid.ChunkSize, LinkDistance + 1), LetterDefOf.PositiveEvent);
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
            Perf.TestLog.Trace($"[OWTEST] climate map={w.map.uniqueID} tile={old}->{tile} biome={w.map.Biome.defName} outdoorTemp={w.map.mapTemperature.OutdoorTemp:F1}");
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
        // Between Despawn and Spawn a split, merge or relocate holds pawns on no map, caravan or transporter.
        // Vanilla's game-over check runs on any pawn spawn, death or faction change and would then see no colonist.
        static readonly HashSet<Pawn> inTransit = new HashSet<Pawn>();
        internal static bool ColonistInTransit => Loading.Busy && inTransit.Any(p => !p.Spawned && !p.Dead && p.IsFreeColonist);
        static void Despawn(Pawn pawn)
        {
            pawn.jobs.StopAll(); pawn.mindState?.priorityWork?.ClearPrioritizedWorkAndJobQueue();
            pawn.GetLord()?.Notify_PawnLost(pawn, PawnLostCondition.ExitedMap); pawn.DeSpawn(); inTransit.Add(pawn);
        }
        [HarmonyPatch(typeof(GameEnder), nameof(GameEnder.CheckOrUpdateGameOver))]
        static class Patch_NoGameOverInTransit
        {
            static bool Prefix(GameEnder __instance)
            {
                if (!ColonistInTransit) return true;
                __instance.gameEnding = false; return false;
            }
        }
        static void Spawn(List<(Pawn pawn, IntVec3 cell, bool drafted, Area area)> pawns, Window to, Window from = null)
        {
            foreach (var p in pawns)
            {
                var cell = p.cell;
                int chunkShiftX = 0;
                if (from != null)
                {
                    var gc = from.GlobalCell(p.cell);
                    int gcx = GlobalGrid.FloorDiv(gc.x, 50), gcz = GlobalGrid.FloorDiv(gc.z, 50);
                    var tc = to.ResolveChunk(gcx, gcz);
                    chunkShiftX = tc.x - gcx;
                    var toGlobal = new IntVec3(tc.x * 50 + GlobalGrid.Mod(gc.x, 50), 0, gc.z);
                    if (to.Owns(tc.x, tc.z)) cell = to.LocalCell(toGlobal);
                    else
                    {
                        var anchor = pawns.Select(x => x.pawn).FirstOrDefault(x => x != p.pawn && x.Spawned && x.Map == to.map);
                        cell = anchor != null ? CellFinder.RandomClosewalkCellNear(anchor.Position, to.map, 4) : to.LocalCell(toGlobal);
                    }
                }
                inTransit.Remove(p.pawn); GenSpawn.Spawn(p.pawn, cell, to.map); if (p.pawn.drafter != null) p.pawn.drafter.Drafted = p.drafted;
                if (from != null && from != to && from.TryTakeWalkOrder(p.pawn, out var walkTarget, out bool reqDrafted))
                    to.SetWalkOrder(p.pawn, walkTarget + new IntVec3(chunkShiftX * 50, 0, 0), reqDrafted);
                if (p.area != null && p.pawn.playerSettings != null) p.pawn.playerSettings.AreaRestrictionInPawnCurrentMap = ChunkSnapshot.Twin(p.area, to.map);
                // Handover/relocate reveal fog in yielded steps. A vanilla flood here can traverse
                // the whole connected window again for every pawn in this same swap step.
            }
        }
        static bool Interior(Window w, IntVec3 c)
        {
            var rc = w.ResolveChunk(c);
            return rc.x >= w.LiveX + 1 && rc.x < w.LiveX + w.LiveSlots - 1 &&
                rc.z >= w.LiveZ + 1 && rc.z < w.LiveZ + w.LiveSlots - 1;
        }
        internal static bool CombinedFit(Window from, Window to, out IntVec3 combinedOrigin)
        {
            var circ = GlobalGrid.Current.CircumferenceChunks;
            var chunks = Anchors(to).Select(a => Chunk(to, a)).Concat(Anchors(from).Select(a => Chunk(from, a))).ToList();
            int refX = to.Center.x;
            int minX = int.MaxValue, maxX = int.MinValue, minZ = int.MaxValue, maxZ = int.MinValue;
            foreach (var c in chunks)
            {
                int ux = refX + GlobalGrid.Mod(c.x - refX + circ / 2, circ) - circ / 2;
                if (ux < minX) minX = ux; if (ux > maxX) maxX = ux;
                if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
            }
            combinedOrigin = new IntVec3(
                GlobalGrid.FloorDiv(minX + maxX - (to.Slots - 1), 2),
                0,
                GlobalGrid.FloorDiv(minZ + maxZ - (to.Slots - 1), 2));
            return maxX - minX + 1 <= to.LiveSlots - 1 && maxZ - minZ + 1 <= to.LiveSlots - 1;
        }
        static bool AnchorNear(Window from, Thing p, Window to, Thing q, int range)
        {
            if (Distance(Chunk(from, p), Chunk(to, q)) <= range) return true;
            return CellDistance(from, p, to, q) <= range * GlobalGrid.ChunkSize + SplitCellHysteresis;
        }
        static bool CanMerge(Window from, Window to)
        {
            if (to.Fixed || from.Building || to.Building) return false;
            var af = Anchors(from); var at = Anchors(to);
            if (af.Count == 0 || at.Count == 0) return false;
            int range = MergeRange(from, to);
            if (!af.Any(p => at.Any(q => AnchorNear(from, p, to, q, range)))) return false;
            return CombinedFit(from, to, out _);
        }
        static int MergeRange(Window from, Window to)
        {
            // The surviving window decides whether the merged group stays linked.
            return Math.Max(from.Fixed ? 2 : 1, LinkRange(to.LiveSlots));
        }
        public static List<Pawn> Travellers(Window w)
        {
            return w.map.mapPawns.AllPawnsSpawned.Where(p => p.Faction is { IsPlayer: true } || p.IsPrisoner && p.HostFaction is { IsPlayer: true }).ToList();
        }
        public static string CheckOwnership()
        {
            var errors = new List<string>(); var windows = All;
            int circ = GlobalGrid.Current.CircumferenceChunks;
            foreach (var c in windows.SelectMany(w => Addresses(w).Where(c => w.InRange(c.x, c.z)))
                .Select(c => new IntVec3(GlobalGrid.Mod(c.x, circ), 0, c.z)).Distinct())
            {
                int owners = windows.Count(w => w.Owns(w.ResolveChunk(c).x, c.z));
                bool pending = windows.Any(w => { var rc = w.ResolveChunk(c); return w.InRange(rc.x, rc.z) && w.Pending.Contains(w.SlotIndex(rc.x, rc.z)); });
                if (owners != 1 && !(owners == 0 && (pending || ChunkStore.Current.HasSnapshot(c.x, c.z)))) errors.Add($"chunk {c}: {owners} owners");
                if (owners > 0 && ChunkStore.Current.HasSnapshot(c.x, c.z)) errors.Add($"chunk {c}: also stored");
            }
            foreach (var w in windows)
                foreach (var c in Addresses(w).Where(c => !w.Owns(c.x, c.z)))
                {
                    // Staged fills own nothing yet, but may contain restored grids/things while
                    // the entire map is suspended. Ordinary pending foreign slots must stay void.
                    if (w.Transferring && w.Pending.Contains(w.SlotIndex(c.x, c.z))) continue;
                    var bad = w.SlotRect(c.x, c.z).Cells.Where(cell => cell.Walkable(w.map) || cell.GetThingList(w.map).Any(t => !ChunkSnapshot.MapScoped(t) &&
                        (!t.Position.InBounds(w.map) || !w.Owns(w.ChunkX[t.Position.z / 50 * w.Slots + t.Position.x / 50], w.ChunkZ[t.Position.z / 50 * w.Slots + t.Position.x / 50])))).DefaultIfEmpty(IntVec3.Invalid).First();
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
        public static void DebugMerge() { var from = Find.CurrentMap.GetComponent<Window>(); var to = All.First(); if (from != to && from.Group.All(p => { var rc = to.ResolveChunk(Chunk(from, p)); return to.InRange(rc.x, rc.z); })) Merge(from, to); }
    }
}

