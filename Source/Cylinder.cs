using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Option C spike: makes one map a cylinder in x, so x = W-1 is adjacent to x = 0 for pathing, regions,
    /// reachability and rooms. Spike limit: one cylindrical map at a time (static state).
    /// </summary>
    public static class Cylinder
    {
        public static Map Map;
        public static int Width;

        public static bool On(Map map) => map != null && map == Map;

        public static IntVec3 Wrap(IntVec3 c)
        {
            if (Width > 0)
            {
                if (c.x < 0) c.x += Width;
                else if (c.x >= Width) c.x -= Width;
            }
            return c;
        }

        /// <summary>Shortest x offset from a to b on the cylinder.</summary>
        public static int DeltaX(int a, int b)
        {
            int d = b - a;
            if (Width > 0)
            {
                if (d > Width / 2) d -= Width;
                else if (d < -Width / 2) d += Width;
            }
            return d;
        }

        // Called from the transpiled PathFinderJob.Execute in place of IntVec3 + and -.
        public static IntVec3 Add(IntVec3 a, IntVec3 b) => Wrap(new IntVec3(a.x + b.x, a.y + b.y, a.z + b.z));
        public static IntVec3 Sub(IntVec3 a, IntVec3 b) => new IntVec3(Width > 0 ? DeltaX(b.x, a.x) : a.x - b.x, a.y - b.y, a.z - b.z);

        public static void Enable(Map map)
        {
            Map = map;
            Width = map.Size.x;
            var connectivity = AccessTools.FieldRefAccess<PathFinderMapData, ConnectivitySource>("connectivity")(map.pathFinder.MapData);
            connectivity.ComputeAll(null);
            for (int z = 0; z < map.Size.z; z++)
                for (int x = 0; x < map.Size.x; x += map.Size.x - 1)
                    Patches.SetConnectivity(connectivity, new IntVec3(x, 0, z));
            AccessTools.Method(typeof(RegionDirtyer), "SetAllDirty").Invoke(map.regionDirtyer, null);
            map.reachability.ClearCache();
            Log.Message($"[OpenWorld] map is now a cylinder in x (W={Width})");
        }

        static class Patches
        {
            static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, Map> srcMap =
                AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, Map>("map");
            static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>> srcData =
                AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>>("data");

            /// <summary>Same rule as vanilla ComputeCellConnectivity, with neighbours wrapped in x.</summary>
            public static CellConnection Compute(Map map, IntVec3 cell)
            {
                var result = CellConnection.Self;
                for (int i = 0; i < 8; i++)
                {
                    var c = Wrap(cell + CellConnectionExtensions.OffsetFromBitIndex[i]);
                    if (!c.InBounds(map)) continue;
                    var b = map.edificeGrid.InnerArray[map.cellIndices.CellToIndex(c)];
                    if (b != null && b.def.passability == Traversability.Impassable)
                    {
                        if (!b.def.destroyable) continue;
                    }
                    else if (!c.WalkableByAny(map)) continue;
                    result |= CellConnectionExtensions.FlagFromBitIndex[i];
                }
                return result;
            }

            public static void SetConnectivity(ConnectivitySource src, IntVec3 c)
            {
                var map = srcMap(src);
                var data = srcData(src);
                data[map.cellIndices.CellToIndex(c)] = Compute(map, c);
            }

            [HarmonyPatch(typeof(ConnectivitySource), "ComputeCellConnectivity")]
            static class Patch_ComputeCellConnectivity
            {
                static bool Prefix(ConnectivitySource __instance, IntVec3 cell, ref CellConnection __result)
                {
                    var map = srcMap(__instance);
                    if (!On(map)) return true;
                    __result = Compute(map, cell);
                    return false;
                }
            }

            /// <summary>Vanilla strips the outward connections of edge cells; put the x-edge ones back.</summary>
            [HarmonyPatch(typeof(ConnectivitySource), nameof(ConnectivitySource.ComputeAll))]
            static class Patch_ComputeAll
            {
                static void Postfix(ConnectivitySource __instance)
                {
                    var map = srcMap(__instance);
                    if (!On(map)) return;
                    var data = srcData(__instance);
                    int w = map.Size.x, h = map.Size.z;
                    for (int z = 0; z < h; z++)
                    {
                        var mask = CellConnection.Self;
                        if (z == 0) mask |= CellConnection.SouthNeighbours;
                        if (z == h - 1) mask |= CellConnection.NorthNeighbours;
                        int west = map.cellIndices.CellToIndex(new IntVec3(0, 0, z));
                        int east = map.cellIndices.CellToIndex(new IntVec3(w - 1, 0, z));
                        data[west] = (data[west] | CellConnection.WestNeighbours) & ~mask;
                        data[east] = (data[east] | CellConnection.EastNeighbours) & ~mask;
                    }
                }
            }

            /// <summary>A change next to the seam also changes the connectivity of the cells across it.</summary>
            [HarmonyPatch(typeof(ConnectivitySource), nameof(ConnectivitySource.UpdateIncrementally))]
            static class Patch_UpdateIncrementally
            {
                static void Postfix(ConnectivitySource __instance, List<IntVec3> cellDeltas)
                {
                    var map = srcMap(__instance);
                    if (!On(map)) return;
                    foreach (var d in cellDeltas)
                    {
                        if (d.x > 0 && d.x < Width - 1) continue;
                        int across = d.x == 0 ? Width - 1 : 0;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            var c = new IntVec3(across, 0, d.z + dz);
                            if (c.InBounds(map)) SetConnectivity(__instance, c);
                        }
                    }
                }
            }

            /// <summary>The A* job steps to neighbours with IntVec3 + and estimates with IntVec3 -; wrap both.</summary>
            [HarmonyPatch(typeof(PathFinderJob), nameof(PathFinderJob.Execute))]
            static class Patch_PathFinderJob
            {
                static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
                {
                    var add = AccessTools.Method(typeof(IntVec3), "op_Addition", new[] { typeof(IntVec3), typeof(IntVec3) });
                    var sub = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new[] { typeof(IntVec3), typeof(IntVec3) });
                    int n = 0;
                    foreach (var ins in code)
                    {
                        if (ins.Calls(add)) { ins.operand = AccessTools.Method(typeof(Cylinder), nameof(Add)); n++; }
                        else if (ins.Calls(sub)) { ins.operand = AccessTools.Method(typeof(Cylinder), nameof(Sub)); n++; }
                        yield return ins;
                    }
                    if (n != 2) Log.Error($"[OpenWorld] PathFinderJob transpiler expected 2 IntVec3 ops, replaced {n}");
                }
            }

            // ---- regions

            static readonly AccessTools.FieldRef<RegionMaker, Map> rmMap = AccessTools.FieldRefAccess<RegionMaker, Map>("map");
            static readonly AccessTools.FieldRef<RegionMaker, Region> rmNewReg = AccessTools.FieldRefAccess<RegionMaker, Region>("newReg");
            static readonly AccessTools.FieldRef<RegionMaker, List<IntVec3>> rmCells = AccessTools.FieldRefAccess<RegionMaker, List<IntVec3>>("newRegCells");

            /// <summary>
            /// Links a new region to the regions across the seam. Both sides emit the same span (root x = 0, running
            /// north), so RegionLinkDatabase.LinkFrom returns one shared link, as it does for an interior border.
            /// Runs break where vanilla's would: where either side leaves its region or the other side's type changes.
            /// </summary>
            [HarmonyPatch(typeof(RegionMaker), "CreateLinks")]
            static class Patch_CreateLinks
            {
                static void Postfix(RegionMaker __instance)
                {
                    var map = rmMap(__instance);
                    if (!On(map)) return;
                    var reg = rmNewReg(__instance);
                    var grid = map.regionGrid;
                    var seamCells = rmCells(__instance).Where(c => c.x == 0 || c.x == Width - 1).OrderBy(c => c.x).ThenBy(c => c.z).ToList();
                    var done = new HashSet<IntVec3>();
                    foreach (var c in seamCells)
                    {
                        if (done.Contains(c)) continue;
                        var other = new IntVec3(c.x == 0 ? Width - 1 : 0, 0, c.z);
                        var type = other.GetExpectedRegionType(map);
                        if (type == RegionType.None) continue;
                        done.Add(c);
                        int lo = c.z, hi = c.z;
                        if (!type.IsOneCellRegion())
                        {
                            bool Fits(int z) =>
                                z >= 0 && z < map.Size.z && grid.GetRegionAt_NoRebuild_InvalidAllowed(new IntVec3(c.x, 0, z)) == reg
                                && new IntVec3(other.x, 0, z).GetExpectedRegionType(map) == type;
                            while (Fits(hi + 1)) done.Add(new IntVec3(c.x, 0, ++hi));
                            while (Fits(lo - 1)) done.Add(new IntVec3(c.x, 0, --lo));
                        }
                        var link = map.regionLinkDatabase.LinkFrom(new EdgeSpan(new IntVec3(0, 0, lo), SpanDirection.North, hi - lo + 1));
                        if (reg.links.Contains(link)) continue;
                        link.Register(reg);
                        reg.links.Add(link);
                    }
                }
            }

            /// <summary>Only the z edges are real map edges now.</summary>
            [HarmonyPatch(typeof(RegionMaker), nameof(RegionMaker.TryGenerateRegionFrom))]
            static class Patch_TouchesMapEdge
            {
                static void Postfix(RegionMaker __instance, Region __result)
                {
                    if (__result == null || !On(rmMap(__instance))) return;
                    int maxZ = __result.Map.Size.z - 1;
                    __result.touchesMapEdge = rmCells(__instance).Any(c => c.z == 0 || c.z == maxZ);
                }
            }

            static readonly MethodInfo setRegionDirty = AccessTools.Method(typeof(RegionDirtyer), "SetRegionDirty");
            static readonly AccessTools.FieldRef<RegionDirtyer, Map> rdMap = AccessTools.FieldRefAccess<RegionDirtyer, Map>("map");

            static void DirtyAcrossSeam(RegionDirtyer dirtyer, Map map, CellRect rect)
            {
                if (rect.minX > 0 && rect.maxX < Width - 1) return;
                int across = rect.minX <= 0 ? Width - 1 : 0;
                for (int z = rect.minZ - 1; z <= rect.maxZ + 1; z++)
                {
                    var c = new IntVec3(across, 0, z);
                    if (!c.InBounds(map)) continue;
                    var reg = map.regionGrid.GetRegionAt_NoRebuild_InvalidAllowed(c);
                    if (reg != null && reg.valid) setRegionDirty.Invoke(dirtyer, new object[] { reg, true });
                }
            }

            [HarmonyPatch(typeof(RegionDirtyer), "Notify_WalkabilityChanged")]
            static class Patch_DirtyWalkability
            {
                static void Postfix(RegionDirtyer __instance, IntVec3 c)
                {
                    var map = rdMap(__instance);
                    if (On(map)) DirtyAcrossSeam(__instance, map, CellRect.SingleCell(c));
                }
            }

            [HarmonyPatch(typeof(RegionDirtyer), "DirtyRegionForThing")]
            static class Patch_DirtyThing
            {
                static void Postfix(RegionDirtyer __instance, Thing b)
                {
                    var map = rdMap(__instance);
                    if (On(map)) DirtyAcrossSeam(__instance, map, b.OccupiedRect());
                }
            }

            // ---- drawing a pawn mid-step across the seam

            [HarmonyPatch(typeof(PawnTweener), "TweenedPosRoot")]
            static class Patch_TweenAcrossSeam
            {
                static readonly AccessTools.FieldRef<PawnTweener, Pawn> twPawn = AccessTools.FieldRefAccess<PawnTweener, Pawn>("pawn");

                static void Postfix(PawnTweener __instance, ref Vector3 __result)
                {
                    var pawn = twPawn(__instance);
                    if (!pawn.Spawned || !On(pawn.Map)) return;
                    int dx = pawn.pather.nextCell.x - pawn.Position.x;
                    if (dx > 1 || dx < -1)
                        __result.x -= Mathf.Sign(dx) * Width * pawn.pather.MovePercentage;
                }
            }
        }
    }
}
