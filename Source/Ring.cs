using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    public class OpenWorldMod : Mod
    {
        public OpenWorldMod(ModContentPack content) : base(content) => new Harmony("matt.openworld").PatchAll();
    }

    /// <summary>
    /// Milestone 0 spike: one map used as a ring buffer along x. Local x = global x mod W.
    /// The window holds global chunk columns [westCol, westCol + Slots). The wrap edge is a column of
    /// walls on the east column of the eastmost chunk, so it sits on the far side of the window from the group.
    /// The fixed map seam (local x = W-1 | 0) is crossed by teleporting pawns ("hop"), because vanilla
    /// pathing cannot path across it.
    /// </summary>
    public class RingWindow
    {
        public const int ChunkSize = 50;
        public static RingWindow Active;
        /// <summary>Called after every recycle, for the self-test.</summary>
        public static Action<RecycleInfo> AfterRecycle;

        public readonly Map map;
        public readonly List<Pawn> group;
        public readonly Dictionary<Pawn, int> laps = new Dictionary<Pawn, int>();
        public int westCol;
        public int recycles;
        public int hops;
        public int walkTargetGlobalX = int.MinValue;
        public readonly int laneZ;

        public int W => map.Size.x;
        public int Slots => W / ChunkSize;
        public int SeamX => Mod(westCol * ChunkSize - 1, W);
        public int GlobalX(Pawn p) => p.Position.x + W * laps[p];
        public int GroupGlobalX => (int)group.Average(GlobalX);
        public int SlotX(int globalCol) => Mod(globalCol, Slots) * ChunkSize;
        public CellRect SlotRect(int globalCol) => new CellRect(SlotX(globalCol), 0, ChunkSize, map.Size.z);

        public static int Mod(int a, int m) => ((a % m) + m) % m;
        public static int FloorDiv(int a, int b) => (a - Mod(a, b)) / b;

        public class RecycleInfo
        {
            public int globalCol, slotX, oldSeamX, newSeamX;
            public double ms;
            public int thingsRemoved, colonistsInSlot, playerPawnsRemoved, unhandledLayers;
            public string destroyBreakdown;
            public double destroyMs, cellsMs, fogMs, seamMs, unfogMs, regionsMs;
            public int foggedAfterRegen, cellsInSlot;
        }

        public RingWindow(Map map, List<Pawn> group, int laneZ)
        {
            if (map.Size.x % ChunkSize != 0) throw new ArgumentException($"map width {map.Size.x} is not a multiple of {ChunkSize}");
            this.map = map;
            this.group = group;
            this.laneZ = laneZ;
            foreach (var p in group) laps[p] = 0;
            westCol = FloorDiv(GroupGlobalX, ChunkSize) - Slots / 2;
            PlaceSeam(SeamX);
        }

        public static void Tick()
        {
            var w = Active;
            if (w == null || w.map.Disposed) return;
            int t = Find.TickManager.TicksGame;
            foreach (var p in w.group)
            {
                if (!p.Spawned) continue;
                if (p.Position.x == w.W - 1) w.Hop(p);
            }
            if (t % 30 != 0) return;
            w.UpdateWindow();
            if (w.walkTargetGlobalX != int.MinValue) w.DriveWalk();
        }

        public void UpdateWindow()
        {
            int groupCol = FloorDiv(GroupGlobalX, ChunkSize);
            while (groupCol - Slots / 2 > westCol) Recycle();
        }

        /// <summary>Reuses the westmost slot for the next chunk east, then moves the wrap edge onto it.</summary>
        public RecycleInfo Recycle()
        {
            var sw = Stopwatch.StartNew();
            var info = new RecycleInfo { globalCol = westCol + Slots, slotX = SlotX(westCol), oldSeamX = SeamX };
            var rect = SlotRect(westCol);
            Regenerate(map, rect, info, group);
            info.cellsInSlot = rect.Area;
            info.foggedAfterRegen = rect.Cells.Count(c => map.fogGrid.IsFogged(c));
            westCol++;
            info.newSeamX = SeamX;
            double t = sw.Elapsed.TotalMilliseconds;
            RemoveSeam(info.oldSeamX);
            PlaceSeam(info.newSeamX);
            info.seamMs = sw.Elapsed.TotalMilliseconds - t;
            t = sw.Elapsed.TotalMilliseconds;
            // A freshly generated open chunk is visible from its open neighbour, as at vanilla map start.
            FloodFillerFog.FloodUnfog(new IntVec3(info.slotX, 0, laneZ), map);
            info.unfogMs = sw.Elapsed.TotalMilliseconds - t;
            t = sw.Elapsed.TotalMilliseconds;
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            info.regionsMs = sw.Elapsed.TotalMilliseconds - t;
            info.ms = sw.Elapsed.TotalMilliseconds;
            recycles++;
            Log.Message($"[OpenWorld] recycle #{recycles}: slot x={info.slotX} -> global col {info.globalCol}, wrap edge x {info.oldSeamX} -> {info.newSeamX}, {info.ms:F1} ms, removed {info.thingsRemoved} things; phases ms: destroy={info.destroyMs:F0} cells={info.cellsMs:F0} fog={info.fogMs:F0} seam={info.seamMs:F0} unfog={info.unfogMs:F0} regions={info.regionsMs:F0}; destroy by kind: {info.destroyBreakdown}");
            AfterRecycle?.Invoke(info);
            return info;
        }

        /// <summary>Plain-terrain "generation": clears every layer we know of and fogs the rect.</summary>
        public static void Regenerate(Map map, CellRect rect, RecycleInfo info = null, List<Pawn> keep = null)
        {
            var sw = Stopwatch.StartNew();
            // Fog and unroof first: destroying a fog-blocking rock next to an unfogged cell triggers a flood unfog,
            // and destroying a roof holder triggers roof-collapse checks.
            map.fogGrid.Refog(rect);
            foreach (var c in rect) map.roofGrid.SetRoof(c, null);
            double pre = sw.Elapsed.TotalMilliseconds;
            var byKind = new Dictionary<string, (int n, double ms)>();
            var things = new HashSet<Thing>();
            foreach (var c in rect)
                foreach (var t in map.thingGrid.ThingsListAtFast(c)) things.Add(t);
            int kept = things.RemoveWhere(t => t is Pawn pawn && (keep?.Contains(pawn) ?? pawn.Faction == Faction.OfPlayer));
            if (info != null) info.colonistsInSlot = kept;
            BatchRemoval.Run(map, things, () =>
            {
                foreach (var t in things)
                {
                    if (t.Destroyed || !t.Spawned) continue;
                    // Player pawns left behind outside the window would be snapshotted in milestone 1; the spike drops them.
                    if (t is Pawn left && left.Faction == Faction.OfPlayer && info != null) info.playerPawnsRemoved++;
                    double t0 = sw.Elapsed.TotalMilliseconds;
                    if (t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                    else t.DeSpawn();
                    string kind = t.def.building?.isNaturalRock == true ? "rock" : t.def.category.ToString();
                    byKind.TryGetValue(kind, out var k);
                    byKind[kind] = (k.n + 1, k.ms + sw.Elapsed.TotalMilliseconds - t0);
                    if (info != null) info.thingsRemoved++;
                }
            });
            if (info != null)
            {
                info.destroyMs = sw.Elapsed.TotalMilliseconds;
                info.destroyBreakdown = $"prefog+unroof={pre:F0}ms " + string.Join(" ", byKind.OrderByDescending(kv => kv.Value.ms).Select(kv => $"{kv.Key}:{kv.Value.n}/{kv.Value.ms:F0}ms"));
            }
            var areas = map.areaManager.AllAreas;
            foreach (var c in rect)
            {
                var tg = map.terrainGrid;
                if (info != null && (tg.FoundationAt(c) != null || tg.TempTerrainAt(c) != null)) info.unhandledLayers++;
                tg.SetTerrain(c, TerrainDefOf.Soil);
                map.roofGrid.SetRoof(c, null);
                map.snowGrid.SetDepth(c, 0f);
                map.zoneManager.ZoneAt(c)?.RemoveCell(c);
                foreach (var a in areas) if (a[c]) a[c] = false;
                foreach (var d in map.designationManager.AllDesignationsAt(c).ToList()) map.designationManager.RemoveDesignation(d);
            }
            if (info != null) info.cellsMs = sw.Elapsed.TotalMilliseconds - info.destroyMs;
            map.fogGrid.Refog(rect);
            if (info != null) info.fogMs = sw.Elapsed.TotalMilliseconds - info.destroyMs - info.cellsMs;
        }

        public void PlaceSeam(int x)
        {
            var col = new CellRect(x, 0, 1, map.Size.z);
            Regenerate(map, col);
            foreach (var c in col)
            {
                var wall = ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite);
                GenSpawn.Spawn(wall, c, map);
            }
        }

        public void RemoveSeam(int x)
        {
            var walls = new CellRect(x, 0, 1, map.Size.z).Cells.Select(c => (Thing)c.GetEdifice(map)).Where(t => t != null).ToList();
            BatchRemoval.Run(map, walls, () => walls.ForEach(t => t.Destroy(DestroyMode.Vanish)));
        }

        /// <summary>Crossing the fixed map seam: teleport from local W-1 to local 0, which is one cell further east globally.</summary>
        public void Hop(Pawn p)
        {
            var dest = new IntVec3(0, 0, p.Position.z);
            p.Position = dest;
            p.Notify_Teleported(endCurrentJob: true, resetTweenedPos: true);
            laps[p]++;
            hops++;
            Log.Message($"[OpenWorld] hop: {p.LabelShort} crossed the map seam to x=0 (global {GlobalX(p)})");
        }

        void DriveWalk()
        {
            for (int i = 0; i < group.Count; i++)
            {
                var p = group[i];
                if (!p.Spawned || p.pather.Moving) continue;
                if (GlobalX(p) >= walkTargetGlobalX) continue;
                int x = Math.Min(p.Position.x + 40, W - 1);
                x = Math.Min(x, p.Position.x + (walkTargetGlobalX - GlobalX(p)));
                var dest = CellFinder.StandableCellNear(new IntVec3(x, 0, laneZ + i * 2 - 1), map, 3f, c => c.x == x || x == W - 1 && c.x == W - 1);
                if (!dest.IsValid) dest = new IntVec3(x, 0, laneZ + i * 2 - 1);
                if (p.drafter != null && !p.drafter.Drafted) p.drafter.Drafted = true;
                p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.Goto, dest));
            }
        }

        public string DumpOwnership()
        {
            var parts = new List<string>();
            for (int s = 0; s < Slots; s++)
            {
                int col = westCol + Mod(s - Mod(westCol, Slots), Slots);
                parts.Add($"slot{s}(x={s * ChunkSize})=col{col}");
            }
            return $"W={W} westCol={westCol} wrapEdgeX={SeamX} groupGlobalX={GroupGlobalX} recycles={recycles} hops={hops} | " + string.Join(" ", parts);
        }

        /// <summary>Clears a walking lane along the whole map so terrain doesn't block the walk.</summary>
        public static void ClearLane(Map map, int laneZ)
        {
            Regenerate(map, new CellRect(0, laneZ - 8, map.Size.x, 17));
        }
    }

    [HarmonyPatch(typeof(TickManager), nameof(TickManager.DoSingleTick))]
    public static class Patch_TickManager_DoSingleTick
    {
        public static void Postfix() => RingWindow.Tick();
    }

    public static class OpenWorldDebugActions
    {
        [DebugAction("Open World", "Start ring window (2 colonists)", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void StartWindow()
        {
            var map = Find.CurrentMap;
            var pawns = map.mapPawns.FreeColonistsSpawned.Take(2).ToList();
            int lane = pawns[0].Position.z;
            RingWindow.ClearLane(map, lane);
            RingWindow.Active = new RingWindow(map, pawns, lane);
            FloodFillerFog.FloodUnfog(pawns[0].Position, map);
            Log.Message("[OpenWorld] " + RingWindow.Active.DumpOwnership());
        }

        [DebugAction("Open World", "Walk group east 5 chunks", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void WalkEast()
        {
            var w = RingWindow.Active;
            if (w == null) { Messages.Message("Start the ring window first.", MessageTypeDefOf.RejectInput, false); return; }
            w.walkTargetGlobalX = w.GroupGlobalX + 5 * RingWindow.ChunkSize;
        }

        [DebugAction("Open World", "Force slot recycle", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void ForceRecycle() => RingWindow.Active?.Recycle();

        [DebugAction("Open World", "Dump chunk ownership", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Dump() => Log.Message("[OpenWorld] " + (RingWindow.Active?.DumpOwnership() ?? "no ring window"));
    }
}
