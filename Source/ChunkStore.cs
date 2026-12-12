using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.AI.Group;
using Unity.Collections;

namespace OpenWorld
{
    public sealed class FrozenTile : IExposable
    {
        public int X, Z;
        public byte[] Jpg;
        public void ExposeData()
        {
            Scribe_Values.Look(ref X, "x");
            Scribe_Values.Look(ref Z, "z");
            DataExposeUtility.LookByteArray(ref Jpg, "jpg");
        }
    }

    // Only unloaded chunks live here. Loaded things are owned and saved by the map, exactly once.
    public sealed class ChunkStore : GameComponent
    {
        public HashSet<int> BuiltLandmarks = new HashSet<int>();
        public List<ChunkSnapshot> Snapshots = new List<ChunkSnapshot>();
        public List<FrozenTile> FrozenTiles = new List<FrozenTile>();
        Dictionary<(int x, int z), int> frozenLookup;
        public ChunkStore(Game game) { }
        public static ChunkStore Current => CurrentGame.GetComponent<ChunkStore>();
        static Game CurrentGame => Verse.Current.Game;
        int CanonicalX(int x) => GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks);
        void EnsureFrozenLookup()
        {
            if (frozenLookup != null) return;
            frozenLookup = new Dictionary<(int x, int z), int>(FrozenTiles.Count);
            for (int i = 0; i < FrozenTiles.Count; i++) frozenLookup[(FrozenTiles[i].X, FrozenTiles[i].Z)] = i;
        }
        public void PutFrozen(int x, int z, byte[] jpg)
        {
            if (jpg == null || jpg.Length == 0) return;
            int cx = CanonicalX(x);
            EnsureFrozenLookup();
            if (frozenLookup.TryGetValue((cx, z), out int idx))
                FrozenTiles[idx].Jpg = jpg;
            else
            {
                frozenLookup[(cx, z)] = FrozenTiles.Count;
                FrozenTiles.Add(new FrozenTile { X = cx, Z = z, Jpg = jpg });
            }
        }
        public bool TryGetFrozen(int x, int z, out byte[] jpg)
        {
            int cx = CanonicalX(x);
            EnsureFrozenLookup();
            if (frozenLookup.TryGetValue((cx, z), out int idx)) { jpg = FrozenTiles[idx].Jpg; return jpg != null && jpg.Length > 0; }
            jpg = null;
            return false;
        }
        public bool HasSnapshot(int x, int z)
        {
            int cx = CanonicalX(x);
            return Snapshots.Any(s => s.X == cx && s.Z == z);
        }
        public ChunkSnapshot Peek(int x, int z)
        {
            int cx = CanonicalX(x);
            return Snapshots.FirstOrDefault(s => s.X == cx && s.Z == z);
        }
        public ChunkSnapshot Take(int x, int z)
        {
            var snapshot = Snapshots.FirstOrDefault(s => s.X == CanonicalX(x) && s.Z == z);
            if (snapshot != null) Snapshots.Remove(snapshot);
            return snapshot;
        }
        public void Put(int x, int z, ChunkSnapshot snapshot)
        {
            if (Snapshots.Any(s => s.X == CanonicalX(x) && s.Z == z)) throw new InvalidOperationException("Duplicate chunk snapshot");
            snapshot.X = CanonicalX(x); snapshot.Z = z; Snapshots.Add(snapshot);
        }
        public override void ExposeData()
        {
            Scribe_Collections.Look(ref Snapshots, "openWorldChunks", LookMode.Deep);
            Scribe_Collections.Look(ref BuiltLandmarks, "builtLandmarks", LookMode.Value);
            Scribe_Collections.Look(ref FrozenTiles, "frozenTiles", LookMode.Deep);
            if (Scribe.mode == LoadSaveMode.PostLoadInit)
            {
                BuiltLandmarks ??= new HashSet<int>();
                FrozenTiles ??= new List<FrozenTile>();
                frozenLookup = null;
            }
        }
    }

    public sealed class CellMembership : IExposable
    {
        public int Id;
        public List<int> Cells = new List<int>();
        public void ExposeData()
        {
            Scribe_Values.Look(ref Id, "id");
            Scribe_Collections.Look(ref Cells, "cells", LookMode.Value);
        }
    }

    public sealed class ChunkSnapshot : IExposable
    {
        public int X, Z, UnloadTick;
        public List<IntVec3> Cells = new List<IntVec3>();
        public List<Thing> Things = new List<Thing>();
        public List<Designation> Designations = new List<Designation>();
        public List<CellMembership> Zones = new List<CellMembership>(), Areas = new List<CellMembership>(), Plans = new List<CellMembership>(), TerrainTimers = new List<CellMembership>();
        public List<string> Palette = new List<string>();
        // Eight int channels: top, under, foundation, temp, color, roof, exact snow float bits, fog.
        public byte[] Grids;
        static readonly AccessTools.FieldRef<TerrainGrid, TerrainDef[]> under = AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("underGrid");
        static readonly AccessTools.FieldRef<TerrainGrid, TerrainDef[]> temp = AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("tempGrid");
        static readonly AccessTools.FieldRef<TerrainGrid, HashSet<IntVec3>> water = AccessTools.FieldRefAccess<TerrainGrid, HashSet<IntVec3>>("waterCells");
        static readonly AccessTools.FieldRef<ZoneManager, Zone[]> zoneGrid = AccessTools.FieldRefAccess<ZoneManager, Zone[]>("zoneGrid");

        static readonly AccessTools.FieldRef<FogGrid, NativeBitArray> fog = AccessTools.FieldRefAccess<FogGrid, NativeBitArray>("fogGrid");
        static readonly Action<RegionDirtyer, IntVec3, bool> dirty = AccessTools.MethodDelegate<Action<RegionDirtyer, IntVec3, bool>>(AccessTools.Method(typeof(RegionDirtyer), "Notify_WalkabilityChanged"));

        static readonly AccessTools.FieldRef<PlanManager, Plan[]> planGrid = AccessTools.FieldRefAccess<PlanManager, Plan[]>("planGrid");
        static readonly AccessTools.FieldRef<Plan, int> planId = AccessTools.FieldRefAccess<Plan, int>("ID");
        static readonly AccessTools.FieldRef<Plan, List<IntVec3>> planCells = AccessTools.FieldRefAccess<Plan, List<IntVec3>>("cells");

        public void ExposeData()
        {
            Scribe_Values.Look(ref X, "x"); Scribe_Values.Look(ref Z, "z"); Scribe_Values.Look(ref UnloadTick, "unloadTick");
            int cellCount = Cells.Count;
            Scribe_Values.Look(ref cellCount, "cellCount");
            // Legacy snapshots have no stride field. Coordinates belong to the source map,
            // which can be wider than the window that eventually restores this snapshot.
            int stride = 750;
            if (Scribe.mode == LoadSaveMode.Saving && Cells.Any(c => c.x >= stride))
                stride = Cells.Max(c => c.x) + 1;
            Scribe_Values.Look(ref stride, "cellStride", 750);
            byte[] indices = Scribe.mode == LoadSaveMode.Saving ? DataSerializeUtility.SerializeInt(cellCount, i => Cells[i].z * stride + Cells[i].x) : null;
            DataExposeUtility.LookByteArray(ref indices, "cellIndices");
            if (Scribe.mode == LoadSaveMode.LoadingVars)
            {
                Cells = new List<IntVec3>(cellCount);
                DataSerializeUtility.LoadInt(indices, cellCount, (i, index) => Cells.Add(new IntVec3(index % stride, 0, index / stride)));
            }
            Scribe_Collections.Look(ref Palette, "palette", LookMode.Value);
            DataExposeUtility.LookByteArray(ref Grids, "grids");
            SnapshotSave.Look(ref Things, "things");
            SnapshotSave.Look(ref Designations, "designations");
            Scribe_Collections.Look(ref Zones, "zones", LookMode.Deep);
            Scribe_Collections.Look(ref Areas, "areas", LookMode.Deep);
            Scribe_Collections.Look(ref Plans, "plans", LookMode.Deep);
            Scribe_Collections.Look(ref TerrainTimers, "terrainTimers", LookMode.Deep);
        }

        public static ChunkSnapshot Capture(Map map, IEnumerable<IntVec3> cells, bool metadata = true, bool intersecting = false)
        {
            var s = new ChunkSnapshot { Cells = cells.ToList(), UnloadTick = Find.TickManager.TicksGame };
            var set = new HashSet<IntVec3>(s.Cells);
            var things = new HashSet<Thing>();
            foreach (var c in s.Cells)
                foreach (var t in c.GetThingList(map))
                    if ((intersecting || set.Contains(t.Position)) && !Window.PlayerPawn(t)) things.Add(t);
            s.Things = things.Where(t => !(t is Fire) && t.def.category != ThingCategory.Mote).ToList();
            if (metadata && !intersecting)
                foreach (var t in s.Things)
                    if (t.OccupiedRect().Cells.Any(c => !set.Contains(c)))
                        Log.Warning($"[OpenWorld] Known gap: multi-cell thing {t.ThingID} crosses a chunk boundary; ownership follows Position {t.Position}.");
            var palette = new Dictionary<string, int>();
            int DefIndex(Def d)
            {
                if (d == null) return 0;
                if (!palette.TryGetValue(d.defName, out int index)) { index = s.Palette.Count + 1; palette.Add(d.defName, index); s.Palette.Add(d.defName); }
                return index;
            }
            var values = new int[s.Cells.Count * 8];
            for (int n = 0; n < s.Cells.Count; n++)
            {
                var c = s.Cells[n]; int i = map.cellIndices.CellToIndex(c), p = n * 8; var tg = map.terrainGrid;
                values[p] = DefIndex(tg.topGrid[i]); values[p + 1] = DefIndex(under(tg)[i]);
                values[p + 2] = DefIndex(tg.foundationGrid[i]); values[p + 3] = DefIndex(temp(tg)[i]);
                values[p + 4] = DefIndex(tg.colorGrid[i]); values[p + 5] = DefIndex(map.roofGrid.RoofAt(c));
                values[p + 6] = BitConverter.SingleToInt32Bits(map.snowGrid.GetDepth(c)); values[p + 7] = map.fogGrid.IsFogged(c) ? 1 : 0;
            }
            s.Grids = DataSerializeUtility.SerializeInt(values);
            if (metadata)
            {
                s.Designations = map.designationManager.AllDesignations.Where(d => set.Contains(d.target.Cell)).ToList();
                foreach (var zone in map.zoneManager.AllZones)
                {
                    var m = new CellMembership { Id = zone.ID };
                    for (int i = 0; i < s.Cells.Count; i++) if (zone.ContainsCell(s.Cells[i])) m.Cells.Add(i);
                    if (m.Cells.Count > 0) s.Zones.Add(m);
                }
                foreach (var area in map.areaManager.AllAreas)
                {
                    var m = new CellMembership { Id = area.ID };
                    for (int i = 0; i < s.Cells.Count; i++) if (area[s.Cells[i]]) m.Cells.Add(i);
                    if (m.Cells.Count > 0) s.Areas.Add(m);
                }
            }
            foreach (var plan in map.planManager.AllPlans)
            {
                var m = new CellMembership { Id = planId(plan) };
                for (int i = 0; i < s.Cells.Count; i++) if (planCells(plan).Contains(s.Cells[i])) m.Cells.Add(i);
                if (m.Cells.Count > 0) s.Plans.Add(m);
            }
            // Timed temp terrain must not later remove terrain from a different chunk in this slot.
            foreach (var entry in PendingTerrain(map))
            {
                int index = s.Cells.IndexOf(entry.cell);
                if (index >= 0) s.TerrainTimers.Add(new CellMembership { Id = Math.Max(0, entry.tick - s.UnloadTick), Cells = new List<int> { index } });
            }
            return s;
        }

        /// <summary>Cumulative Unload phase times (ms): metadata, jobs+reservations, despawn, clear cells. For perf lines.</summary>
        public static readonly double[] UnloadPhaseMs = new double[4];

        public void Unload(Map map, bool metadata = true) => UnloadMany(map, new[] { this }, metadata);

        /// <summary>Unloads several snapshots with one batched removal: each BatchRemoval pass scans whole-map lists.</summary>
        public static void UnloadMany(Map map, IList<ChunkSnapshot> snapshots, bool metadata = true)
        {
            if (snapshots.Count == 0) return;
            var phase = System.Diagnostics.Stopwatch.StartNew();
            if (metadata) foreach (var s in snapshots) s.UnloadMetadata(map);
            foreach (var s in snapshots) s.UnloadPlans(map);
            UnloadPhaseMs[0] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            var set = new HashSet<Thing>(snapshots.SelectMany(s => s.Things));
            // Stop active jobs before releasing reservations; no pawn may keep a job on frozen things/cells.
            var cells = new HashSet<IntVec3>(snapshots.SelectMany(s => s.Cells));
            foreach (var pawn in map.mapPawns.AllPawnsSpawned.ToList())
            {
                var job = pawn.CurJob;
                if (job != null && (Target(job.targetA) || Target(job.targetB) || Target(job.targetC) ||
                    (job.targetQueueA?.Any(Target) ?? false) || (job.targetQueueB?.Any(Target) ?? false))) pawn.jobs.StopAll();
            }
            bool Target(LocalTargetInfo target) => target.HasThing ? set.Contains(target.Thing) : target.IsValid && cells.Contains(target.Cell);
            foreach (var r in map.reservationManager.ReservationsReadOnly.Where(r => Target(r.Target)).ToList())
                map.reservationManager.Release(r.Target, r.Claimant, r.Job);
            RemovePendingTerrain(map, cells);
            map.roofCollapseBuffer.CellsMarkedToCollapse.RemoveAll(cells.Contains);
            UnloadPhaseMs[1] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            var all = new HashSet<Thing>(set);
            foreach (var c in cells) foreach (var t in c.GetThingList(map))
                if (cells.Contains(t.Position) && !Window.PlayerPawn(t)) all.Add(t);
            // Stopping a job above can drop a carried thing into these cells; it belongs to that cell's snapshot.
            var owner = new Dictionary<IntVec3, ChunkSnapshot>();
            foreach (var s in snapshots) foreach (var c in s.Cells) owner[c] = s;
            foreach (var t in all.Where(t => !set.Contains(t) && !(t is Fire) && t.def.category != ThingCategory.Mote).ToList()) owner[t.Position].Things.Add(t);
            using (new SnapshotScope())
                BatchRemoval.Run(map, all, () =>
                {
                    foreach (var t in all.OrderBy(t => t is Building ? (t.def.building?.isAttachment == true ? 1 : 2) : 0))
                    {
                        if (!t.Spawned) continue;
                        map.reservationManager.ReleaseAllForTarget(t);
                        if (t is IAttackTarget attack) map.attackTargetReservationManager.ReleaseAllForTarget(attack);
                        if (t is Pawn p && Find.WorldPawns.Contains(p)) throw new InvalidOperationException("Snapshot pawn is also a world pawn: " + p);
                        // A lord is map state; a pawn leaving the window (to the store or another map) leaves it.
                        if (t is Pawn lordPawn) lordPawn.GetLord()?.Notify_PawnLost(lordPawn, PawnLostCondition.ExitedMap);
                        t.DeSpawn(DestroyMode.Vanish);
                    }
                });
            // A despawning pawn's job ends and can drop what it carried (a hauled corpse) into these cells after capture.
            var dropped = new HashSet<Thing>();
            foreach (var c in cells) foreach (var t in c.GetThingList(map))
                if (cells.Contains(t.Position) && !Window.PlayerPawn(t) && !(t is Fire) && t.def.category != ThingCategory.Mote && dropped.Add(t)) owner[t.Position].Things.Add(t);
            if (dropped.Count > 0)
                using (new SnapshotScope())
                    BatchRemoval.Run(map, dropped, () => { foreach (var t in dropped) if (t.Spawned) { map.reservationManager.ReleaseAllForTarget(t); t.DeSpawn(DestroyMode.Vanish); } });
            UnloadPhaseMs[2] += phase.Elapsed.TotalMilliseconds; phase.Restart();
            foreach (var c in cells) ClearCell(map, c);
            UnloadPhaseMs[3] += phase.Elapsed.TotalMilliseconds;
        }

        void UnloadMetadata(Map map)
        {
            foreach (var d in Designations) map.designationManager.RemoveDesignation(d);
            // Keep even empty zones registered: vanilla saves their identity and settings exactly once.
            foreach (var m in Zones)
            {
                var zone = map.zoneManager.AllZones.First(z => z.ID == m.Id);
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; zone.cells.Remove(c); zoneGrid(map.zoneManager)[map.cellIndices.CellToIndex(c)] = null;
                    if (zone is Zone_Stockpile stockpile) stockpile.slotGroup.Notify_LostCell(c);
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
                }
            }
            foreach (var m in Areas)
            {
                var area = map.areaManager.AllAreas.First(a => a.ID == m.Id);
                foreach (int n in m.Cells) area[Cells[n]] = false;
            }
        }

        void UnloadPlans(Map map)
        {
            foreach (var m in Plans)
            {
                var plan = map.planManager.AllPlans.First(p => planId(p) == m.Id);
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; planCells(plan).Remove(c); planGrid(map.planManager)[map.cellIndices.CellToIndex(c)] = null;
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Plan);
                }
            }
        }

        public static void ClearCell(Map map, IntVec3 c)
        {
            map.TemperatureVacuumCache.ResetCachedCellInfo(c);
            int i = map.cellIndices.CellToIndex(c); var tg = map.terrainGrid;
            under(tg)[i] = null; temp(tg)[i] = null; tg.foundationGrid[i] = null; tg.colorGrid[i] = null;
            tg.SetTerrain(c, TerrainDefOf.Soil);
            map.roofGrid.SetRoof(c, null); map.snowGrid.SetDepth(c, 0f); map.gasGrid.SetDirect(c, 0u);
        }

        public void Rebase(CellRect rect)
        {
            int oldX = Cells.Min(c => c.x), oldZ = Cells.Min(c => c.z);
            var delta = new IntVec3(rect.minX - oldX, 0, rect.minZ - oldZ);
            if (delta == IntVec3.Zero) return;
            foreach (var t in Things) t.Position += delta;
            foreach (var d in Designations) if (!d.target.HasThing) d.target = new LocalTargetInfo(d.target.Cell + delta);
            for (int n = 0; n < Cells.Count; n++) Cells[n] += delta;
        }

        public void Restore(Map map, bool metadata = true)
        {
            foreach (var step in RestoreSteps(map, metadata)) { }
        }

        // Caller must suspend the map until the last batch, catch-up and edge sealing finish.
        // Never retain SnapshotScope across a yield: its patches are process-wide.
        public IEnumerable<string> RestoreSteps(Map map, bool metadata = true)
        {
            using (new SnapshotScope()) { RemapMembership(map); RemapBills(map); }
            yield return "remap";
            var values = new int[Cells.Count * 8];
            DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            foreach (var step in RestoreGrids(map, values)) yield return "grids";
            bool fixedWindow = map.GetComponent<Window>()?.Fixed == true;
            var things = Things.OrderBy(t => t is Building ? 0 : t.def.category == ThingCategory.Item ? 2 : 1).ToList();
            int next = 0;
            while (next < things.Count)
            {
                var timer = System.Diagnostics.Stopwatch.StartNew(); int count = 0;
                using (new SnapshotScope())
                do
                {
                    var t = things[next++];
                    var rotation = t.Rotation; var position = t.Position;
                    if (fixedWindow)
                    {
                        var rect = t.OccupiedRect();
                        int dx = rect.minX < 0 ? -rect.minX : rect.maxX >= map.Size.x ? map.Size.x - 1 - rect.maxX : 0;
                        int dz = rect.minZ < 0 ? -rect.minZ : rect.maxZ >= map.Size.z ? map.Size.z - 1 - rect.maxZ : 0;
                        if (dx != 0 || dz != 0)
                        {
                            position += new IntVec3(dx, 0, dz);
                            Log.Message($"[OpenWorld] Shifted {t.ThingID} inward from {t.Position} to {position} to fit fixed window {map.uniqueID}.");
                        }
                    }
                    bool randomRotation = t.def.randomizeRotationOnSpawn;
                    try
                    {
                        t.def.randomizeRotationOnSpawn = false;
                        GenSpawn.Spawn(t, position, map, rotation, WipeMode.Vanish, respawningAfterLoad: true);
                        // DeSpawn discards the pather; load-style SpawnSetup deliberately does not reset it.
                        // This is a live transfer, so there is no saved path state for PostMapInit to resume.
                        if (t is Pawn pawn) pawn.pather.ResetToCurrentPosition();
                    }
                    finally { t.def.randomizeRotationOnSpawn = randomRotation; }
                }
                while (next < things.Count && ++count < 32 && timer.Elapsed.TotalMilliseconds < 4);
                yield return "things";
            }
            // SpawnSetup clears snow beneath edifices; restore the exact saved grid afterwards.
            foreach (var step in RestoreGrids(map, values)) yield return "gridsFinal";
            using (new SnapshotScope()) RestoreMetadata(map, metadata);
            yield return "metadata";
        }

        void RestoreMetadata(Map map, bool metadata)
        {
            if (metadata)
            {
                foreach (var d in Designations) map.designationManager.AddDesignation(d);
                foreach (var m in Zones)
                {
                    var zone = map.zoneManager.AllZones.FirstOrDefault(z => z.ID == m.Id);
                    if (zone == null) { Log.Warning("[OpenWorld] Deleted zone cannot be restored: " + m.Id); continue; }
                    foreach (int n in m.Cells)
                    {
                        var c = Cells[n]; if (!zone.cells.Contains(c)) zone.cells.Add(c);
                        zoneGrid(map.zoneManager)[map.cellIndices.CellToIndex(c)] = zone;
                        if (zone is Zone_Stockpile stockpile) stockpile.slotGroup.Notify_AddedCell(c);
                        map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Zone);
                    }
                }
                foreach (var m in Areas)
                {
                    var area = map.areaManager.AllAreas.FirstOrDefault(a => a.ID == m.Id);
                    if (area != null) foreach (int n in m.Cells) area[Cells[n]] = true;
                }
            }
            foreach (var m in Plans)
            {
                var plan = map.planManager.AllPlans.FirstOrDefault(p => planId(p) == m.Id);
                if (plan == null) continue;
                foreach (int n in m.Cells)
                {
                    var c = Cells[n]; if (!planCells(plan).Contains(c)) planCells(plan).Add(c);
                    planGrid(map.planManager)[map.cellIndices.CellToIndex(c)] = plan;
                    map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Plan);
                }
            }
            foreach (var m in TerrainTimers) map.tempTerrain.QueueRemoveTerrain(Cells[m.Cells[0]], Find.TickManager.TicksGame + m.Id);
        }

        public void RemapMembership(Map map)
        {
            foreach (var m in Zones)
            {
                if (map.zoneManager.AllZones.Any(z => z.ID == m.Id)) continue;
                var source = Find.Maps.SelectMany(m => m.zoneManager.AllZones).FirstOrDefault(z => z.ID == m.Id);
                if (source != null) m.Id = Twin(source, map).ID;
            }
            foreach (var m in Areas)
            {
                if (map.areaManager.AllAreas.Any(a => a.ID == m.Id)) continue;
                var source = Find.Maps.SelectMany(m => m.areaManager.AllAreas).FirstOrDefault(a => a.ID == m.Id);
                if (source != null) { var twin = Twin(source, map); if (twin != null) m.Id = twin.ID; }
            }
        }
        void RemapBills(Map map)
        {
            ISlotGroup Group(ISlotGroup group) => group is SlotGroup slot && slot.parent is Zone_Stockpile zone && zone.Map != map
                ? ((Zone_Stockpile)Twin(zone, map)).slotGroup : group;
            foreach (var giver in Things.OfType<IBillGiver>())
                foreach (var bill in giver.BillStack.Bills.OfType<Bill_Production>())
                {
                    var store = bill.GetSlotGroup(); var twin = Group(store);
                    if (store != twin) bill.SetStoreMode(bill.GetStoreMode(), twin);
                    bill.SetIncludeGroup(Group(bill.GetIncludeSlotGroup()));
                }
        }
        public static Zone Twin(Zone source, Map map)
        {
            var twin = map.zoneManager.AllZones.FirstOrDefault(z => z.GetType() == source.GetType() && z.RenamableLabel == source.RenamableLabel);
            if (twin != null) return twin;
            if (source is Zone_Stockpile stock)
            {
                var created = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
                created.settings.CopyFrom(stock.settings); twin = created;
            }
            else if (source is Zone_Growing growing)
            {
                var created = new Zone_Growing(map.zoneManager); created.SetPlantDefToGrow(growing.GetPlantDefToGrow()); created.allowSow = growing.allowSow; created.allowCut = growing.allowCut; twin = created;
            }
            else if (source is Zone_Fishing) twin = new Zone_Fishing(map.zoneManager);
            else throw new InvalidOperationException("Unsupported zone twin: " + source.GetType());
            twin.label = source.RenamableLabel; twin.color = source.color; map.zoneManager.RegisterZone(twin); return twin;
        }
        public static Area Twin(Area source, Map map)
        {
            var twin = map.areaManager.AllAreas.FirstOrDefault(a => a.GetType() == source.GetType() && (!(a is Area_Allowed) || a.Label == source.Label));
            if (twin == null && source is Area_Allowed && map.areaManager.TryMakeNewAllowed(out var allowed)) { allowed.SetLabel(source.Label); allowed.SetColor(source.Color); twin = allowed; }
            return twin;
        }
        public static void RewriteStore(Map from, Map to)
        {
            var zones = from.zoneManager.AllZones.ToDictionary(z => z.ID, z => Twin(z, to).ID);
            var areas = from.areaManager.AllAreas.Select(a => (source: a, twin: Twin(a, to))).Where(p => p.twin != null).ToDictionary(p => p.source.ID, p => p.twin.ID);
            foreach (var snapshot in ChunkStore.Current.Snapshots)
            {
                foreach (var m in snapshot.Zones) if (zones.TryGetValue(m.Id, out int id)) m.Id = id;
                foreach (var m in snapshot.Areas) if (areas.TryGetValue(m.Id, out int id)) m.Id = id;
                snapshot.RemapBills(to);
                snapshot.Plans.RemoveAll(m => !to.planManager.AllPlans.Any(p => planId(p) == m.Id));
            }
        }

        // TerrainRemoveTick is internal in 1.7, so box queue entries only while unloading a chunk.
        static readonly System.Reflection.FieldInfo terrainQueue = AccessTools.Field(typeof(TempTerrainManager), "terrainToRemove");
        static List<(IntVec3 cell, int tick)> PendingTerrain(Map map)
        {
            var result = new List<(IntVec3, int)>();
            var queue = terrainQueue.GetValue(map.tempTerrain);
            foreach (var pair in (System.Collections.IEnumerable)queue.GetType().GetProperty("UnorderedItems").GetValue(queue))
            {
                var entry = pair.GetType().GetField("Item1").GetValue(pair);
                result.Add(((IntVec3)entry.GetType().GetField("cell").GetValue(entry), (int)entry.GetType().GetField("tick").GetValue(entry)));
            }
            return result;
        }
        static void RemovePendingTerrain(Map map, HashSet<IntVec3> cells)
        {
            var entries = PendingTerrain(map);
            if (!entries.Any(e => cells.Contains(e.cell))) return;
            var queue = terrainQueue.GetValue(map.tempTerrain);
            queue.GetType().GetMethod("Clear").Invoke(queue, null);
            foreach (var e in entries) if (!cells.Contains(e.cell)) map.tempTerrain.QueueRemoveTerrain(e.cell, e.tick);
        }

        // An edge stash is captured before its slot is revealed; the wall standing on each cell has
        // tracked reveals since. Adopt the live fog so lifting the edge doesn't refog a revealed line.
        public void AdoptFog(Map map)
        {
            var values = new int[Cells.Count * 8]; DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            for (int n = 0; n < Cells.Count; n++) values[n * 8 + 7] = map.fogGrid.IsFogged(Cells[n]) ? 1 : 0;
            Grids = DataSerializeUtility.SerializeInt(values);
        }
        IEnumerable<bool> RestoreGrids(Map map, int[] values)
        {
            for (int start = 0; start < Cells.Count; start += Loading.CellsPerStep)
            {
                using (new SnapshotScope()) RestoreRange(map, values, start, Math.Min(start + Loading.CellsPerStep, Cells.Count));
                yield return true;
            }
            map.terrainGrid.Drawer.SetDirty(); map.fertilityGrid.Drawer.SetDirty(); map.roofGrid.Drawer.SetDirty(); map.mapTemperature.Drawer.SetDirty();
        }

        void RestoreRange(Map map, int[] values, int start, int end)
        {
            T DefAt<T>(int index) where T : Def => index == 0 ? null : DefDatabase<T>.GetNamed(Palette[index - 1]);
            for (int n = start; n < end; n++)
            {
                var c = Cells[n]; int i = map.cellIndices.CellToIndex(c), p = n * 8; var tg = map.terrainGrid;
                if (tg.topGrid[i]?.glowRadius > 0f) map.glowGrid.DeregisterTerrain(c);
                var oldTop = tg.topGrid[i];
                tg.topGrid[i] = DefAt<TerrainDef>(values[p]); under(tg)[i] = DefAt<TerrainDef>(values[p + 1]);
                // Direct grid writes bypass SetTerrain; keep Odyssey's water bodies in step (a stale body throws on a later SetTerrain).
                if (oldTop?.waterBodyType != tg.topGrid[i]?.waterBodyType) map.waterBodyTracker?.Notify_TerrainChanged(c, oldTop, tg.topGrid[i]);
                tg.foundationGrid[i] = DefAt<TerrainDef>(values[p + 2]); temp(tg)[i] = DefAt<TerrainDef>(values[p + 3]); tg.colorGrid[i] = DefAt<ColorDef>(values[p + 4]);
                if (tg.topGrid[i]?.IsWater == true) water(tg).Add(c); else water(tg).Remove(c);
                if (tg.topGrid[i]?.glowRadius > 0f) map.glowGrid.RegisterTerrain(c);
                map.roofGrid.SetRoof(c, DefAt<RoofDef>(values[p + 5])); map.snowGrid.SetDepth(c, BitConverter.Int32BitsToSingle(values[p + 6]));
                bool fogged = values[p + 7] != 0;
                if (fog(map.fogGrid).IsSet(i) != fogged)
                {
                    fog(map.fogGrid).Set(i, fogged);
                    map.events.Notify_CellFogChanged(c, fogged);
                    map.mapDrawer.MapMeshDirty(c, (ulong)MapMeshFlagDefOf.FogOfWar | (ulong)MapMeshFlagDefOf.Things);
                }
                map.pathing.RecalculatePerceivedPathCostAt(c);
                dirty(map.regionDirtyer, c, c.Walkable(map));
                map.mapDrawer.MapMeshDirty(c, MapMeshFlagDefOf.Terrain);
            }
        }

        public ulong ContentHash(Func<Thing, bool> normalizeId = null)
        {
            ulong h = 14695981039346656037;
            foreach (string line in ContentLines(normalizeId)) { foreach (char c in line) { h ^= c; h *= 1099511628211; } h ^= 255; h *= 1099511628211; }
            return h;
        }

        /// <summary>The content compared by <see cref="ContentHash"/>, one line per item, for diagnosing mismatches.</summary>
        public List<string> ContentLines(Func<Thing, bool> normalizeId = null)
        {
            var lines = new List<string>();
            var values = new int[Cells.Count * 8]; DataSerializeUtility.LoadInt(Grids, values.Length, (i, v) => values[i] = v);
            for (int n = 0; n < Cells.Count; n++)
                lines.Add($"cell {Cells[n]} " + string.Join(",", Enumerable.Range(0, 8).Select(k => k < 6 && values[n * 8 + k] != 0 ? Palette[values[n * 8 + k] - 1] : values[n * 8 + k].ToString())));
            var thingLines = Things.OrderBy(t => t.thingIDNumber).Select(t =>
                $"thing {(normalizeId?.Invoke(t) == true ? "compressed" : t.ThingID)}:{t.def.defName}:{t.Position}:{t.Rotation.AsInt}:{t.stackCount}:{t.HitPoints}:{(t is Plant plant ? plant.Growth : 0)}");
            // Vanilla regenerates IDs of unreferenced compressible map things on load.
            // Sort their records independently of those IDs only for loaded-map comparisons.
            lines.AddRange(normalizeId == null ? thingLines : thingLines.OrderBy(line => line, StringComparer.Ordinal));
            foreach (var d in Designations.OrderBy(d => d.def.defName).ThenBy(d => d.target.Cell.z).ThenBy(d => d.target.Cell.x)) lines.Add($"designation {d.def.defName}:{d.target.Cell}:{d.target.Thing?.ThingID}:{d.colorDef?.defName}");
            foreach (var m in Zones.OrderBy(m => m.Id)) lines.Add($"zone {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in Areas.OrderBy(m => m.Id)) lines.Add($"area {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in Plans.OrderBy(m => m.Id)) lines.Add($"plan {m.Id}: " + string.Join(",", m.Cells));
            foreach (var m in TerrainTimers.OrderBy(m => m.Cells[0])) lines.Add($"timer {m.Id}: " + string.Join(",", m.Cells));
            return lines;
        }
    }

    // All suppression is scoped to synchronous unload/restore; ordinary vanilla behavior is unchanged.
    public sealed class SnapshotScope : IDisposable
    {
        static int depth;
        public static bool Active => depth > 0;
        public SnapshotScope() { depth++; }
        public void Dispose() { depth--; }
    }
    [HarmonyPatch(typeof(GenConstruct), nameof(GenConstruct.GetAttachedBuildings))]
    static class Patch_SnapshotAttachments
    {
        static bool Prefix(ref List<Thing> __result)
        {
            if (!SnapshotScope.Active) return true;
            __result = new List<Thing>(); return false;
        }
    }
    [HarmonyPatch(typeof(CompWakeUpDormant), nameof(CompWakeUpDormant.Activate))]
    static class Patch_SnapshotMechWake { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(CompCanBeDormant), nameof(CompCanBeDormant.WakeUp))]
    static class Patch_SnapshotDormancy { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(FogGrid), nameof(FogGrid.Notify_FogBlockerRemoved))]
    static class Patch_SnapshotFog { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(RoofCollapseCellsFinder), nameof(RoofCollapseCellsFinder.Notify_RoofHolderDespawned))]
    static class Patch_SnapshotRoof { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(CompAssignableToPawn), nameof(CompAssignableToPawn.PostDeSpawn))]
    static class Patch_SnapshotOwners { static bool Prefix() => !SnapshotScope.Active; }
    [HarmonyPatch(typeof(Building_Bed), nameof(Building_Bed.DeSpawn))]
    static class Patch_SnapshotBed
    {
        static bool Prefix(Building_Bed __instance, DestroyMode mode)
        {
            if (!SnapshotScope.Active) return true;
            BaseDespawn(__instance, mode); return false;
        }
        [HarmonyReversePatch, HarmonyPatch(typeof(Building), nameof(Building.DeSpawn))]
        static void BaseDespawn(Building instance, DestroyMode mode) => throw new NotImplementedException("Harmony reverse patch");
    }

    // Vanilla RemoveCellFromExistingBody, two changes on window maps:
    // - A removed root moves to a neighbour in the same body. Vanilla scans bodiesByCell.Keys, which also walks every
    //   slot already freed, so clearing a large ocean chunk by chunk grew to ~0.8 s per chunk.
    // - Odyssey can keep a body whose cell count outlived its cells (a cell remapped to another body without
    //   decrementing the old one); a body with no cells left is dropped instead of throwing in First().
    [HarmonyLib.HarmonyPatch(typeof(RimWorld.WaterBodyTracker), "RemoveCellFromExistingBody")]
    static class Patch_StaleWaterBody
    {
        static bool Prefix(IntVec3 c, Map ___map, Dictionary<IntVec3, WaterBody> ___bodiesByCell, List<WaterBody> ___bodies)
        {
            if (!Windows.IsWindow(___map)) return true;
            if (c.GetZone(___map) is Zone_Fishing fishing) fishing.RemoveCell(c);
            if (c.GetWaterBodyType(___map) != WaterBodyType.None || !___bodiesByCell.TryGetValue(c, out var body)) return false;
            ___bodiesByCell.Remove(c); body.cells.Remove(c); body.CellCount--;
            if (body.CellCount <= 0 || body.cells.Count == 0)
            {
                if (body.CellCount > 0) Log.Message($"[OpenWorld] stale water body at {c} (count {body.CellCount + 1}); dropping it");
                ___bodies.Remove(body);
            }
            else if (body.rootCell == c)
            {
                var root = IntVec3.Invalid;
                foreach (var d in GenAdj.CardinalDirections) if (body.cells.Contains(c + d)) { root = c + d; break; }
                body.rootCell = root.IsValid ? root : body.cells.First();
            }
            return false;
        }
    }
}
