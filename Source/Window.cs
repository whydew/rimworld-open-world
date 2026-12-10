using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using LudeonTK;

namespace OpenWorld
{
    // The slot table is the authority for global positions; no pawn lap state is needed.
    public sealed class Window : MapComponent
    {
        public int OriginX, OriginZ;
        public bool Initialized;
        public List<bool> Owned = new List<bool>();
        public List<int> ChunkX = new List<int>(), ChunkZ = new List<int>();
        public ChunkGenerator Generator;
        public IntVec3 StartCell;
        public double GenerationMilliseconds;
        public ChunkSnapshot EdgeStash;
        public List<Thing> EdgeWalls = new List<Thing>();
        public int Recycles, SpreadMessages;
        int lastSpreadMessage = -100000;
        public static Action<Window, RecycleInfo> AfterRecycle;
        public bool AutoMove = true;
        byte[] savedSnow;
        public sealed class RecycleInfo
        {
            public int Dx, Dz, ThingsMoved, Leftovers;
            public double TotalMs, UnloadMs, LoadMs, GenerateMs, EdgeRemoveMs, CaptureMs, EdgePlaceMs, RegionsMs, FogMs, CatchUpMs;
            public List<CellRect> Slots = new List<CellRect>();
            public List<Thing> Unloaded = new List<Thing>();
        }
        public static bool PlayerPawn(Thing thing) => thing is Pawn p && ((p.RaceProps.Humanlike && p.Faction == Faction.OfPlayer) || p.IsPrisonerOfColony);
        public List<Pawn> Group => map.mapPawns.AllPawnsSpawned.Where(p => PlayerPawn(p)).ToList();
        public IntVec3 GlobalCell(IntVec3 cell)
        {
            int index = cell.z / 50 * 15 + cell.x / 50;
            return new IntVec3(ChunkX[index] * 50 + cell.x % 50, 0, ChunkZ[index] * 50 + cell.z % 50);
        }
        public IntVec3 LocalCell(IntVec3 global) => new IntVec3(GlobalGrid.Mod(global.x, 750), 0, GlobalGrid.Mod(global.z, 750));
        public bool InRange(int x, int z) => x >= OriginX && x < OriginX + 15 && z >= OriginZ && z < OriginZ + 15;
        public int SlotIndex(int x, int z) { var slot = GlobalGrid.SlotOf(x, z); return slot.z * 15 + slot.x; }
        public bool Owns(int x, int z) => InRange(x, z) && (Owned.Count == 0 || Owned[SlotIndex(x, z)]);
        public void SetOwned(int x, int z, bool value) { if (Owned.Count == 0) Owned = Enumerable.Repeat(true, 225).ToList(); Owned[SlotIndex(x, z)] = value; }
        public void MakeForeign(int x, int z)
        {
            SetOwned(x, z, false);
            var rect = GlobalGrid.SlotRect(x, z);
            foreach (var c in rect) { ChunkSnapshot.ClearCell(map, c); map.terrainGrid.SetTerrain(c, DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void")); }
            map.fogGrid.Refog(rect);
        }
        public override void MapComponentTick()
        {
            if (!Initialized) return;
            DriveWalk();
        }
        public void UpdateWindow()
        {
            // Loaders hold the window like colonists, so a chain of loaders linked to the group is never recycled away.
            var cells = Windows.Anchors(this).Select(p => GlobalCell(p.Position)).ToList();
            if (cells.Count == 0) return;
            int circumference = GlobalGrid.Current.CircumferenceChunks;
            var xs = cells.Select(c => GlobalGrid.Mod(GlobalGrid.FloorDiv(c.x, 50), circumference)).OrderBy(x => x).ToList();
            int start = xs[0], gap = -1;
            for (int i = 0; i < xs.Count; i++)
            {
                int next = i + 1 < xs.Count ? xs[i + 1] : xs[0] + circumference;
                if (next - xs[i] > gap) { gap = next - xs[i]; start = next % circumference; }
            }
            int width = circumference - gap + 1;
            int centerX = start + (width - 1) / 2;
            centerX += (int)Math.Round((OriginX + 7 - centerX) / (double)circumference) * circumference;
            int minZ = cells.Min(c => GlobalGrid.FloorDiv(c.z, 50)), maxZ = cells.Max(c => GlobalGrid.FloorDiv(c.z, 50));
            bool wide = width > 11, tall = maxZ - minZ + 1 > 11;
            if (wide || tall) WarnSpread();
            // Hysteresis: recentre only when the group is 2+ chunks off centre, so walking along a chunk border
            // doesn't recycle a whole row back and forth.
            int offX = centerX - 7 - OriginX, offZ = GlobalGrid.FloorDiv(minZ + maxZ, 2) - 7 - OriginZ;
            int dx = wide || Math.Abs(offX) < 2 ? 0 : Math.Sign(offX);
            int dz = tall || Math.Abs(offZ) < 2 ? 0 : Math.Sign(offZ);
            if (dx != 0) Recycle(dx, 0);
            if (dz != 0) Recycle(0, dz);
        }
        void WarnSpread()
        {
            if (Find.TickManager.TicksGame - lastSpreadMessage < 2500) return;
            lastSpreadMessage = Find.TickManager.TicksGame; SpreadMessages++;
            Messages.Message("Too far apart: the window can't stretch further", MessageTypeDefOf.RejectInput, false);
        }
        public RecycleInfo Recycle(int dx, int dz)
        {
            if (Math.Abs(dx) + Math.Abs(dz) != 1) throw new ArgumentException("Recycle needs one cardinal step");
            var leaving = new List<IntVec3>();
            for (int i = 0; i < 15; i++) leaving.Add(dx != 0
                ? new IntVec3(dx > 0 ? OriginX : OriginX + 14, 0, OriginZ + i)
                : new IntVec3(OriginX + i, 0, dz > 0 ? OriginZ : OriginZ + 14));
            var anchors = Windows.Anchors(this);
            if (anchors.Any(p => leaving.Any(c => GlobalGrid.SlotRect(c.x, c.z).Contains(p.Position)))) { WarnSpread(); return null; }
            int nextEast = GlobalGrid.Mod((OriginX + dx + 15) * 50 - 1, 750);
            int nextNorth = GlobalGrid.Mod((OriginZ + dz + 15) * 50 - 1, 750);
            if (Group.Any(p => p.Position.x == nextEast || p.Position.z == nextNorth)) { WarnSpread(); return null; }
            var timer = Stopwatch.StartNew(); var info = new RecycleInfo { Dx = dx, Dz = dz };
            RemoveWrapEdge();
            info.EdgeRemoveMs = timer.Elapsed.TotalMilliseconds;
            Generator ??= new ChunkGenerator(GlobalGrid.Current);
            var genBefore = (double[])Generator.PhaseMs.Clone();
            var unloadBefore = (double[])ChunkSnapshot.UnloadPhaseMs.Clone();
            // Capture and unload the whole leaving strip at once (one batched removal), then fill the freed slots.
            double t0 = timer.Elapsed.TotalMilliseconds;
            var leavingSnapshots = new List<ChunkSnapshot>();
            var restored = new List<(ChunkSnapshot snapshot, int elapsed)>();
            foreach (var other in Windows.All.Where(w => w != this))
                Handover.Move(this, other, leaving.Where(c => Owns(c.x, c.z) && other.InRange(c.x, c.z)).ToList());
            var captured = new List<IntVec3>();
            foreach (var address in leaving)
            {
                var rect = GlobalGrid.SlotRect(address.x, address.z); info.Slots.Add(rect);
                if (Owns(address.x, address.z)) { captured.Add(address); leavingSnapshots.Add(ChunkSnapshot.Capture(map, rect.Cells)); }
            }
            info.CaptureMs = timer.Elapsed.TotalMilliseconds - t0;
            ChunkSnapshot.UnloadMany(map, leavingSnapshots);
            for (int i = 0; i < captured.Count; i++)
            {
                var rect = GlobalGrid.SlotRect(captured[i].x, captured[i].z);
                info.Leftovers += rect.Cells.SelectMany(c => c.GetThingList(map)).Distinct().Count(t => rect.Contains(t.Position));
                ChunkStore.Current.Put(captured[i].x, captured[i].z, leavingSnapshots[i]);
                info.Unloaded.AddRange(leavingSnapshots[i].Things); info.ThingsMoved += leavingSnapshots[i].Things.Count;
            }
            info.UnloadMs = timer.Elapsed.TotalMilliseconds - t0;
            for (int i = 0; i < leaving.Count; i++)
            {
                int x = leaving[i].x, z = leaving[i].z; var rect = info.Slots[i];
                int nx = x + dx * 15, nz = z + dz * 15;
                double t = timer.Elapsed.TotalMilliseconds;
                bool foreign = Windows.All.Any(w => w != this && w.Owns(nx, nz));
                SetOwned(nx, nz, !foreign);
                if (foreign) { MakeForeign(nx, nz); var foreignSlot = SlotIndex(nx, nz); ChunkX[foreignSlot] = nx; ChunkZ[foreignSlot] = nz; continue; }
                var arriving = ChunkStore.Current.Take(nx, nz);
                if (arriving != null)
                {
                    restored.Add((arriving, Find.TickManager.TicksGame - arriving.UnloadTick));
                    arriving.Rebase(rect); arriving.Restore(map); Settlements.Defend(map, new IntVec3(nx, 0, nz)); info.ThingsMoved += arriving.Things.Count;
                    info.LoadMs += timer.Elapsed.TotalMilliseconds - t;
                }
                else
                {
                    map.fogGrid.Refog(rect); Generator.Generate(map, nx, nz, rect);
                    info.GenerateMs += timer.Elapsed.TotalMilliseconds - t;
                }
                var slot = GlobalGrid.SlotOf(nx, nz); int index = slot.z * 15 + slot.x;
                ChunkX[index] = nx; ChunkZ[index] = nz;
            }
            OriginX += dx; OriginZ += dz;
            double phase = timer.Elapsed.TotalMilliseconds;
            PlaceWrapEdge();
            info.EdgePlaceMs = timer.Elapsed.TotalMilliseconds - phase; phase = timer.Elapsed.TotalMilliseconds;
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            info.RegionsMs = timer.Elapsed.TotalMilliseconds - phase; phase = timer.Elapsed.TotalMilliseconds;
            foreach (var entry in restored) CatchUp.Apply(map, entry.snapshot, entry.elapsed);
            info.CatchUpMs = timer.Elapsed.TotalMilliseconds - phase; phase = timer.Elapsed.TotalMilliseconds;
            // Vanilla flood reveal, seeded only by already-visible open neighbours of the arriving strip.
            foreach (var rect in info.Slots)
                foreach (var c in rect.EdgeCells)
                    if (c.Walkable(map) && c.GetEdifice(map) == null && GenAdj.CardinalDirections.Select(d => c + d).Any(n => !map.fogGrid.IsFogged(Cylinder.Wrap(n)) && Cylinder.Wrap(n).Walkable(map)))
                        FloodFillerFog.FloodUnfog(c, map);
            info.FogMs = timer.Elapsed.TotalMilliseconds - phase;
            Recycles++; info.TotalMs = timer.Elapsed.TotalMilliseconds;
            Log.Message($"[OWTEST] perf recycle={Recycles} dx={dx} dz={dz} totalMs={info.TotalMs:F1} unloadMs={info.UnloadMs:F1} loadMs={info.LoadMs:F1} generateMs={info.GenerateMs:F1} thingsMoved={info.ThingsMoved} phases: edgeRemove={info.EdgeRemoveMs:F0} capture={info.CaptureMs:F0} edgePlace={info.EdgePlaceMs:F0} regions={info.RegionsMs:F0} fog={info.FogMs:F0} catchUp={info.CatchUpMs:F0}; generate: sample={Generator.PhaseMs[0] - genBefore[0]:F0} grids={Generator.PhaseMs[1] - genBefore[1]:F0} rock={Generator.PhaseMs[2] - genBefore[2]:F0} plants={Generator.PhaseMs[3] - genBefore[3]:F0} total={Generator.PhaseMs[4] - genBefore[4]:F0}; unload: meta={ChunkSnapshot.UnloadPhaseMs[0] - unloadBefore[0]:F0} jobs={ChunkSnapshot.UnloadPhaseMs[1] - unloadBefore[1]:F0} despawn={ChunkSnapshot.UnloadPhaseMs[2] - unloadBefore[2]:F0} clear={ChunkSnapshot.UnloadPhaseMs[3] - unloadBefore[3]:F0}");
            AfterRecycle?.Invoke(this, info); return info;
        }
        public string DumpOwnership() => $"origin=({OriginX},{OriginZ}) snapshots={ChunkStore.Current.Snapshots.Count} recycles={Recycles} " +
            string.Join(" ", Enumerable.Range(0, ChunkX.Count).Select(i => $"slot({i % 15},{i / 15})=({ChunkX[i]},{ChunkZ[i]}){(Owned.Count == 0 || Owned[i] ? "owned" : "foreign")}"));
        readonly Dictionary<Pawn, IntVec3> walkTargets = new Dictionary<Pawn, IntVec3>();
        public void WalkGroup(int dx, int dz, int chunks, IEnumerable<Pawn> walkers = null)
        {
            walkProgress.Clear();
            foreach (var p in (walkers ?? Group).Where(p => p.IsColonistPlayerControlled))
                walkTargets[p] = GlobalCell(p.Position) + new IntVec3(dx * chunks * 50, 0, dz * chunks * 50);
        }
        void DriveWalk()
        {
            foreach (var pair in walkTargets.ToList())
            {
                var pawn = pair.Key; if (!pawn.Spawned || pawn.Map != map) { walkTargets.Remove(pawn); continue; }
                var at = GlobalCell(pawn.Position); var target = pair.Value;
                int distance = Math.Abs(at.x - target.x) + Math.Abs(at.z - target.z);
                if (distance <= 3) { walkTargets.Remove(pawn); continue; }
                if (pawn.pather.Moving) continue;
                // The target can sit inside rock or water; stop once several orders in a row bring no progress.
                if (!walkProgress.TryGetValue(pawn, out var progress) || distance < progress.best) progress = (distance, 0);
                else progress.stalls++;
                walkProgress[pawn] = progress;
                if (progress.stalls > 6) { Log.Message($"[OpenWorld] walk: {pawn.LabelShort} stopped {distance} cells from its target (no progress)"); walkTargets.Remove(pawn); walkProgress.Remove(pawn); continue; }
                // Real terrain has mountains and water: aim for the farthest reachable cell ahead, sidestepping if needed.
                int sx = Math.Sign(target.x - at.x), sz = Math.Sign(target.z - at.z);
                IntVec3 dest = IntVec3.Invalid;
                foreach (int step in new[] { 35, 25, 15, 8 })
                {
                    foreach (int side in new[] { 0, 10, -10, 20, -20, 30, -30 })
                    {
                        var c = LocalCell(at + new IntVec3(sx * step + sz * side, 0, sz * step + sx * side));
                        if (c.Standable(map) && pawn.CanReach(c, PathEndMode.OnCell, Danger.Deadly)) { dest = c; break; }
                    }
                    if (dest.IsValid) break;
                }
                if (!dest.IsValid) { Log.Warning($"[OpenWorld] walk: {pawn.LabelShort} has no reachable cell ahead of {at}; stopping"); walkTargets.Remove(pawn); continue; }
                pawn.drafter.Drafted = true;
                pawn.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, dest));
            }
        }
        public bool Walking => walkTargets.Count > 0;
        readonly Dictionary<Pawn, (int best, int stalls)> walkProgress = new Dictionary<Pawn, (int, int)>();

        public int EastEdge => GlobalGrid.Mod((OriginX + GlobalGrid.Slots) * GlobalGrid.ChunkSize - 1, GlobalGrid.WindowSize);
        public int NorthEdge => GlobalGrid.Mod((OriginZ + GlobalGrid.Slots) * GlobalGrid.ChunkSize - 1, GlobalGrid.WindowSize);
        public Window(Map map) : base(map) { }

        public void Generate()
        {
            var timer = Stopwatch.StartNew();
            var grid = GlobalGrid.Current;
            if (Windows.SplitCenter.HasValue) { Windows.Generate(this, Windows.SplitCenter.Value); return; }
            var center = grid.CellOfTile(map.Tile);
            int cx = (int)center.x / GlobalGrid.ChunkSize, cz = (int)center.y / GlobalGrid.ChunkSize;
            Destinations.Current.Landing(new IntVec3(cx, 0, cz), map.Tile.tileId);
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

        public void RemoveWrapEdge()
        {
            if (EdgeStash == null) return;
            using (new SnapshotScope())
                BatchRemoval.Run(map, EdgeWalls, () => { foreach (var wall in EdgeWalls) if (wall.Spawned) wall.DeSpawn(); });
            EdgeWalls.Clear(); EdgeStash.Restore(map); EdgeStash = null;
        }
        public void PlaceWrapEdge()
        {
            var cells = new List<IntVec3>();
            for (int i = 0; i < 750; i++)
            {
                cells.Add(new IntVec3(EastEdge, 0, i));
                if (i != EastEdge) cells.Add(new IntVec3(i, 0, NorthEdge));
            }
            EdgeStash = ChunkSnapshot.Capture(map, cells, intersecting: true);
            EdgeStash.Unload(map);
            using (new SnapshotScope())
                foreach (var c in cells)
                    EdgeWalls.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map));
        }
        public override void FinalizeInit()
        {
            if (Initialized)
            {
                Cylinder.Enable(map);
                if (savedSnow != null)
                {
                    DataSerializeUtility.LoadInt(savedSnow, map.Area, (i, bits) =>
                    {
                        var c = map.cellIndices.IndexToCell(i); float depth = BitConverter.Int32BitsToSingle(bits);
                        if (map.snowGrid.GetDepth(c) != depth) map.snowGrid.SetDepth(c, depth);
                    });
                    savedSnow = null;
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            }
        }
        public override void ExposeData()
        {
            Scribe_Values.Look(ref Initialized, "openWorldWindow");
            Scribe_Values.Look(ref AutoMove, "autoMove", true);
            if (Initialized)
            {
                if (Scribe.mode == LoadSaveMode.Saving) savedSnow = DataSerializeUtility.SerializeInt(map.Area, i => BitConverter.SingleToInt32Bits(map.snowGrid.GetDepth(map.cellIndices.IndexToCell(i))));
                DataExposeUtility.LookByteArray(ref savedSnow, "exactSnow");
            }
            Scribe_Values.Look(ref Recycles, "recycles");
            Scribe_Deep.Look(ref EdgeStash, "edgeStash");
            Scribe_Collections.Look(ref EdgeWalls, "edgeWalls", LookMode.Reference);
            Scribe_Values.Look(ref OriginX, "originX"); Scribe_Values.Look(ref OriginZ, "originZ");
            Scribe_Values.Look(ref StartCell, "startCell");
            Scribe_Collections.Look(ref Owned, "owned", LookMode.Value);
            Owned ??= new List<bool>();
            Scribe_Collections.Look(ref ChunkX, "chunkX", LookMode.Value);
            Scribe_Collections.Look(ref ChunkZ, "chunkZ", LookMode.Value);
        }
    }

    public class OpenWorldMod : Mod
    {
        public OpenWorldMod(ModContentPack content) : base(content) => new Harmony("matt.openworld").PatchAll(typeof(OpenWorldMod).Assembly);
    }
    public static class OpenWorldDebugActions
    {
        [DebugAction("Open World", "Walk group N chunks", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static List<DebugActionNode> Walk()
        {
            var nodes = new List<DebugActionNode>();
            foreach (var d in new[] { ("N", 0, 1), ("E", 1, 0), ("S", 0, -1), ("W", -1, 0) })
                foreach (int n in new[] { 1, 2, 5, 10 })
                    nodes.Add(new DebugActionNode($"{d.Item1} {n} chunks", DebugActionType.Action, () => Find.CurrentMap.GetComponent<Window>().WalkGroup(d.Item2, d.Item3, n)));
            return nodes;
        }
        [DebugAction("Open World", "Force recycle", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static List<DebugActionNode> Recycle()
        {
            var nodes = new List<DebugActionNode>();
            foreach (var d in new[] { ("N", 0, 1), ("E", 1, 0), ("S", 0, -1), ("W", -1, 0) })
                nodes.Add(new DebugActionNode(d.Item1, DebugActionType.Action, () => Find.CurrentMap.GetComponent<Window>().Recycle(d.Item2, d.Item3)));
            return nodes;
        }
        [DebugAction("Open World", "Dump chunk ownership + snapshots", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() => Log.Message("[OpenWorld] " + Find.CurrentMap.GetComponent<Window>().DumpOwnership());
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
            if (SelfTest.Enabled && SelfTest.Mode == "seam") return;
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
            if (map.generatorDef?.defName == "OpenWorld_Start" || map.generatorDef?.defName == "OpenWorld_Window")
                genStepDefs = map.generatorDef.genSteps.Select(d => new GenStepWithParams(d, default(GenStepParams)));
        }
    }

    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.MapGeneratorPostInit))]
    public static class Patch_OpenWorldPostGenSteps
    {
        public static void Prefix(ref IEnumerable<GenStepWithParams> genStepDefs, Map map) => Patch_OpenWorldGenSteps.Prefix(ref genStepDefs, map);
    }
}
