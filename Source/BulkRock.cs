using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using RimWorld;
using Unity.Collections;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Batched spawn/despawn for pure single-cell natural rock Mineables (no comps, signals,
    /// factions, non-North rotation, styles, or quest tags). Keeps path, edifice, cover, link,
    /// glow, region, lister, and section state identical to GenSpawn.Spawn / Building.DeSpawn.
    /// </summary>
    public static class BulkRock
    {
        public static bool Enabled = true;

        static readonly AccessTools.FieldRef<Thing, sbyte> thingMapIndex = AccessTools.FieldRefAccess<Thing, sbyte>("mapIndexOrState");
        static readonly AccessTools.FieldRef<Thing, int> thingHitPointsInt = AccessTools.FieldRefAccess<Thing, int>("hitPointsInt");
        static readonly AccessTools.FieldRef<Building, ColorDef> buildingPaintColor = AccessTools.FieldRefAccess<Building, ColorDef>("paintColorDef");
        static readonly AccessTools.FieldRef<ThingGrid, List<Thing>[]> thingGridArr = AccessTools.FieldRefAccess<ThingGrid, List<Thing>[]>("thingGrid");
        static readonly AccessTools.FieldRef<CoverGrid, Thing[]> coverGridArr = AccessTools.FieldRefAccess<CoverGrid, Thing[]>("innerArray");
        static readonly AccessTools.FieldRef<LinkGrid, LinkFlags[]> linkGridArr = AccessTools.FieldRefAccess<LinkGrid, LinkFlags[]>("linkGrid");
        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> listsByDefRef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef");
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> listsByGroupRef = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        static readonly AccessTools.FieldRef<ListerThings, int[]> stateHashByGroupRef = AccessTools.FieldRefAccess<ListerThings, int[]>("stateHashByGroup");
        static readonly Action<RegionDirtyer, Thing> dirtyRegionForThing = AccessTools.MethodDelegate<Action<RegionDirtyer, Thing>>(AccessTools.Method(typeof(RegionDirtyer), "DirtyRegionForThing"));
        static readonly Dictionary<ThingDef, int[]> groupsByDef = new Dictionary<ThingDef, int[]>();

        internal static bool IsPureRockDef(ThingDef d) =>
            d != null && d.category == ThingCategory.Building && typeof(Mineable).IsAssignableFrom(d.thingClass) &&
            d.size == IntVec2.One && (d.comps == null || d.comps.Count == 0) && !d.receivesSignals &&
            d.tickerType == TickerType.Never && d.drawerType == DrawerType.MapMeshOnly && !d.Minifiable &&
            !d.AffectsFertility && !d.coversFloor && !d.HasSingleOrMultipleInteractionCells &&
            !d.EverTransmitsPower && !d.CanHaveFaction && !d.hasTooltip &&
            d.building != null && d.building.isNaturalRock && !d.building.isAttachment &&
            !d.building.hasFuelingPort && d.building.maxItemsInCell <= 1 &&
            d.building.spawnedConceptLearnOpportunity == null;

        internal static bool IsPureRock(Thing t) =>
            t is Mineable rock && IsPureRockDef(rock.def) &&
            (rock.AllComps == null || rock.AllComps.Count == 0) &&
            rock.Faction == null && rock.Rotation == Rot4.North &&
            rock.StyleDef == null && (rock.questTags == null || rock.questTags.Count == 0);

        static int[] GetGroupIndices(ThingDef def)
        {
            if (groupsByDef.TryGetValue(def, out var cached)) return cached;
            var allGroups = ThingListGroupHelper.AllGroups;
            var list = new List<int>(8);
            for (int i = 0; i < allGroups.Length; i++)
                if (allGroups[i].Includes(def)) list.Add(i);
            cached = list.ToArray();
            groupsByDef[def] = cached;
            return cached;
        }

        internal static IEnumerable<bool> DespawnBatchSteps(Map map, List<Thing> rocks, IList<ChunkSnapshot> snapshots)
        {
            if (rocks.Count == 0) yield break;
            var timer = Stopwatch.StartNew();
            var ci = map.cellIndices;
            var tgArr = thingGridArr(map.thingGrid);
            var egArr = map.edificeGrid.InnerArray;
            var cgArr = coverGridArr(map.coverGrid);
            var lgArr = linkGridArr(map.linkGrid);
            var glow = map.glowGrid;
            var rd = map.regionDirtyer;
            var sel = Find.Selector;
            int ticks = Find.TickManager.TicksGame;
            var events = map.events;

            HashSet<Thing> reserved = null;
            var resList = map.reservationManager.ReservationsReadOnly;
            if (resList != null && resList.Count > 0)
            {
                reserved = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
                for (int k = 0; k < resList.Count; k++)
                {
                    var target = resList[k].Target.Thing;
                    if (target != null) reserved.Add(target);
                }
            }

            if (sel.SelectedObjects.Count > 0)
                for (int i = 0; i < rocks.Count; i++)
                    if (sel.IsSelected(rocks[i])) sel.Deselect(rocks[i]);

            bool clearReachability = false;
            bool exitMapDirty = false;
            for (int i = 0; i < rocks.Count; i++)
            {
                var r = (Building)rocks[i];
                var pos = r.Position;
                if (reserved != null && reserved.Contains(r))
                    map.reservationManager.ReleaseAllForTarget(r);
                map.overlayDrawer.DisposeHandle(r);

                int mx = pos.x % GlobalGrid.ChunkSize;
                int mz = pos.z % GlobalGrid.ChunkSize;
                bool border = mx == 0 || mx == GlobalGrid.ChunkSize - 1 || mz == 0 || mz == GlobalGrid.ChunkSize - 1;
                if (border) RegionListersUpdater.DeregisterInRegions(r, map);

                int idx = ci.CellToIndex(pos);
                var cellList = tgArr[idx];
                cellList.Remove(r);

                if (egArr[idx] == r) egArr[idx] = null;

                if (r.def.Fillage != FillCategory.None && cgArr[idx] == r)
                {
                    Thing best = null;
                    float bestFill = 0.001f;
                    for (int k = 0; k < cellList.Count; k++)
                    {
                        var other = cellList[k];
                        if (!other.Destroyed && other.Spawned && other.def.fillPercent > bestFill)
                        {
                            best = other;
                            bestFill = other.def.fillPercent;
                        }
                    }
                    cgArr[idx] = best;
                }

                if (r.def.CanAffectLinker)
                {
                    LinkFlags flags = LinkFlags.None;
                    for (int k = 0; k < cellList.Count; k++)
                        if (cellList[k].def.graphicData != null) flags |= cellList[k].def.graphicData.linkFlags;
                    lgArr[idx] = flags;
                }

                if (r.def.blockLight) glow.LightBlockerRemoved(pos);
                if (border && r.def.AffectsRegions) dirtyRegionForThing(rd, r);
                if (r.def.AffectsReachability) clearReachability = true;
                if (!r.CanBeSeenOver()) exitMapDirty = true;

                thingMapIndex(r) = -1;
                r.holdingOwner = null;
                r.spawnedTick = -1;
                r.despawnedTick = ticks;
                events.Notify_ThingDespawned(r);
                events.Notify_BuildingDespawned(r);

                if (timer.Elapsed.TotalMilliseconds >= 6 && i + 1 < rocks.Count)
                {
                    FlushDespawnTail(map, ref clearReachability, ref exitMapDirty);
                    BatchRemoval.AddDespawnMs(timer.Elapsed.TotalMilliseconds);
                    yield return true;
                    timer.Restart();
                }
            }

            FlushDespawnTail(map, ref clearReachability, ref exitMapDirty);
            ulong dirtyFlags = (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Things |
                (ulong)MapMeshFlagDefOf.Roofs | (ulong)MapMeshFlagDefOf.Snow |
                (ModsConfig.OdysseyActive ? (ulong)MapMeshFlagDefOf.Sand : 0UL);
            for (int s = 0; s < snapshots.Count; s++)
            {
                var snap = snapshots[s];
                if (snap.Cells.Count == 0) continue;
                DirtyChunkRect(map, snap, dirtyFlags);
            }
            if (ModsConfig.BiotechActive) map.pollutionGrid.Drawer.SetDirty();
            map.terrainGrid.Drawer.SetDirty();
            BatchRemoval.AddDespawnMs(timer.Elapsed.TotalMilliseconds);
        }

        static void FlushDespawnTail(Map map, ref bool clearReachability, ref bool exitMapDirty)
        {
            if (clearReachability)
            {
                map.reachability.ClearCache();
                clearReachability = false;
            }
            if (exitMapDirty)
            {
                map.exitMapGrid.Notify_LOSBlockerDespawned();
                exitMapDirty = false;
            }
        }

        static void DirtyChunkRect(Map map, ChunkSnapshot snap, ulong flags)
        {
            if (snap.Cells.Count == 0) return;
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            if (snap.customCells == null)
            {
                minX = snap.OriginX;
                minZ = snap.OriginZ;
                maxX = minX + GlobalGrid.ChunkSize - 1;
                maxZ = minZ + GlobalGrid.ChunkSize - 1;
            }
            else
            {
                for (int n = 0; n < snap.Cells.Count; n++)
                {
                    var c = snap.Cells[n];
                    if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x;
                    if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
                }
            }
            maxX = Math.Min(maxX, map.Size.x - 1);
            maxZ = Math.Min(maxZ, map.Size.z - 1);
            static int Next(int cell, int last) => cell == last ? last + 1 : Math.Min(cell + Section.Size, last);
            for (int z = minZ; z <= maxZ; z = Next(z, maxZ))
                for (int x = minX; x <= maxX; x = Next(x, maxX))
                {
                    bool edge = x == minX || x == maxX || z == minZ || z == maxZ;
                    map.mapDrawer.MapMeshDirty(new IntVec3(x, 0, z), flags, regenAdjacentCells: edge, regenAdjacentSections: false);
                }
        }

        internal static IEnumerable<string> RestoreRocksSteps(Map map, ChunkSnapshot snap, ThingDef[] thingDefs, ColorDef[] colors)
        {
            var packed = snap.PackedRocks;
            if (packed == null || packed.Length == 0) yield break;

            int mapIdx = Find.Maps.IndexOf(map);
            var ci = map.cellIndices;
            var tgArr = thingGridArr(map.thingGrid);
            var egArr = map.edificeGrid.InnerArray;
            var cgArr = coverGridArr(map.coverGrid);
            var lgArr = linkGridArr(map.linkGrid);
            var glow = map.glowGrid;
            var sg = map.snowGrid;
            var sand = ModsConfig.OdysseyActive ? map.sandGrid : null;
            var rd = map.regionDirtyer;
            var pathing = map.pathing;
            var zm = map.zoneManager;
            var events = map.events;
            bool isHome = map.IsPlayerHome;

            var spawnedOwner = (ThingOwner<Thing>)map.spawnedThings;
            var spawnedList = spawnedOwner.InnerListForReading;
            var lt = map.listerThings;
            var byDef = listsByDefRef(lt);
            var byGroup = listsByGroupRef(lt);
            var hashes = stateHashByGroupRef(lt);
            bool[] dirtyGroups = new bool[hashes.Length];

            ThingDef cachedDef = null;
            List<Thing> cachedDefList = null;
            int[] cachedGroups = null;
            bool cachedPure = false;

            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue;
            int rockNext = 0;
            while (rockNext < packed.Length)
            {
                var timer = Stopwatch.StartNew();
                bool anyFull = false;
                bool anyReachability = false;
                bool anyLosBlocker = false;
                bool checkZones = zm.AllZones.Count > 0;
                bool checkSmooth = map.designationManager.AnySpawnedDesignationOfDef(DesignationDefOf.SmoothFloor);

                using (new SnapshotScope())
                do
                {
                    ref readonly var pr = ref packed[rockNext++];
                    var def = thingDefs[pr.DefIndex];
                    if (def == null) continue;
                    var pos = snap.CellAt(pr.CellIndex);
                    int idx = ci.CellToIndex(pos);

                    if (def != cachedDef)
                    {
                        cachedDef = def;
                        cachedPure = IsPureRockDef(def);
                        if (cachedPure)
                        {
                            if (!byDef.TryGetValue(def, out cachedDefList))
                            {
                                cachedDefList = new List<Thing>();
                                byDef.Add(def, cachedDefList);
                            }
                            cachedGroups = GetGroupIndices(def);
                        }
                    }

                    var cellList = tgArr[idx];
                    if (!cachedPure || cellList.Count > 0 || egArr[idx] != null)
                    {
                        Rand.PushState(0);
                        try
                        {
                            var fallback = (Building)ThingMaker.MakeThing(def);
                            if (pr.PaintColorIndex > 0) buildingPaintColor(fallback) = colors[pr.PaintColorIndex];
                            fallback.canChangeTerrainOnDestroyed = (pr.Flags & 1) != 0;
                            GenSpawn.Spawn(fallback, pos, map, Rot4.North, WipeMode.Vanish, respawningAfterLoad: true);
                        }
                        finally { Rand.PopState(); }
                        continue;
                    }

                    var rock = def.thingClass == typeof(Mineable)
                        ? new Mineable()
                        : (Mineable)Activator.CreateInstance(def.thingClass);
                    rock.def = def;
                    ThingIDMaker.GiveIDTo(rock);
                    if (def.useHitPoints) thingHitPointsInt(rock) = rock.MaxHitPoints;
                    if (pr.PaintColorIndex > 0) buildingPaintColor(rock) = colors[pr.PaintColorIndex];
                    rock.canChangeTerrainOnDestroyed = (pr.Flags & 1) != 0;
                    rock.Position = pos;
                    rock.Rotation = Rot4.North;

                    if (pos.x < minX) minX = pos.x; if (pos.x > maxX) maxX = pos.x;
                    if (pos.z < minZ) minZ = pos.z; if (pos.z > maxZ) maxZ = pos.z;

                    thingMapIndex(rock) = (sbyte)mapIdx;
                    rock.holdingOwner = spawnedOwner;
                    spawnedList.Add(rock);

                    cachedDefList.Add(rock);
                    for (int g = 0; g < cachedGroups.Length; g++)
                    {
                        int gi = cachedGroups[g];
                        var gl = byGroup[gi];
                        if (gl == null)
                        {
                            gl = new List<Thing>();
                            byGroup[gi] = gl;
                            hashes[gi] = 0;
                        }
                        gl.Add(rock);
                        dirtyGroups[gi] = true;
                    }

                    cellList.Add(rock);
                    egArr[idx] = rock;
                    if (def.Fillage == FillCategory.Full) anyFull = true;
                    if (def.fillPercent > 0.001f) cgArr[idx] = rock;
                    if (def.CanAffectLinker) lgArr[idx] |= def.graphicData.linkFlags;
                    if (def.blockLight) glow.LightBlockerAdded(pos);
                    if (isHome) rock.EverSeenByPlayer = true;

                    if (!SnowGrid.CanCoexistWithSnow(def) && sg.GetDepth(pos) != 0f) sg.SetDepth(pos, 0f);
                    if (sand != null && !SandGrid.CanCoexistWithSand(def) && sand.GetDepth(pos) != 0f) sand.SetDepth(pos, 0f);

                    int mx = pos.x % GlobalGrid.ChunkSize;
                    int mz = pos.z % GlobalGrid.ChunkSize;
                    bool border = mx == 0 || mx == GlobalGrid.ChunkSize - 1 || mz == 0 || mz == GlobalGrid.ChunkSize - 1;
                    if (border)
                        RegionListersUpdater.RegisterInRegions(rock, map);
                    if (def.AffectsRegions) dirtyRegionForThing(rd, rock);

                    if (checkZones && !def.CanOverlapZones)
                    {
                        var zone = zm.ZoneAt(pos);
                        if (zone != null)
                        {
                            zone.RemoveCell(pos);
                            zone.CheckContiguous();
                        }
                    }
                    if (def.pathCost != 0 || def.passability == Traversability.Impassable)
                        pathing.RecalculatePerceivedPathCostAt(pos);
                    if (def.AffectsReachability) anyReachability = true;
                    if (!rock.CanBeSeenOver()) anyLosBlocker = true;
                    if (checkSmooth) SmoothSurfaceDesignatorUtility.Notify_BuildingSpawned(rock);

                    events.Notify_ThingSpawned(rock);
                    events.Notify_BuildingSpawned(rock);
                }
                while (rockNext < packed.Length && timer.Elapsed.TotalMilliseconds < 6);

                for (int gi = 0; gi < dirtyGroups.Length; gi++)
                {
                    if (!dirtyGroups[gi]) continue;
                    hashes[gi]++;
                    dirtyGroups[gi] = false;
                }
                if (anyFull)
                {
                    map.terrainGrid.Drawer.SetDirty();
                    if (ModsConfig.BiotechActive) map.pollutionGrid.Drawer.SetDirty();
                }
                if (anyReachability) map.reachability.ClearCache();
                if (anyLosBlocker) map.exitMapGrid.Notify_LOSBlockerSpawned();
                yield return "things";
            }

            if (minX <= maxX)
            {
                var deltaRect = new CellRect(minX, minZ, maxX - minX + 1, maxZ - minZ + 1);
                map.pathFinder.MapData.Notify_CellDelta(deltaRect);
                map.mapTemperature.Drawer.SetDirty();
                DirtyChunkRect(map, snap, (ulong)MapMeshFlagDefOf.Buildings | (ulong)MapMeshFlagDefOf.Things);
            }
        }
    }
}
