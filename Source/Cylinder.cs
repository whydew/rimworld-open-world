using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// Option C spike: makes one map a torus: both x and z wrap for pathing, regions, reachability and rooms.
    /// All enabled maps share their dimensions.
    /// </summary>
    public static class Cylinder
    {
        static Map[] maps = Array.Empty<Map>();
        public static int Width => maps.Length == 0 ? 0 : maps[0].Size.x;
        public static int Height => maps.Length == 0 ? 0 : maps[0].Size.z;

        public static bool On(Map map) => map != null && Array.IndexOf(maps, map) >= 0;
        static int Mod(int n, int size) => size > 0 ? (n % size + size) % size : n;
        public static IntVec3 Wrap(IntVec3 c) => new IntVec3(Mod(c.x, Width), c.y, Mod(c.z, Height));

        static int Delta(int a, int b, int size)
        {
            int d = b - a;
            if (size <= 0) return d;
            d %= size;
            if (d > size / 2) d -= size;
            else if (d < -size / 2) d += size;
            return d;
        }

        public static int DeltaX(int a, int b) => Delta(a, b, Width);
        public static int DeltaZ(int a, int b) => Delta(a, b, Height);
        public static IntVec3 Add(IntVec3 a, IntVec3 b) => Wrap(a + b);
        public static IntVec3 Sub(IntVec3 a, IntVec3 b) => new IntVec3(DeltaX(b.x, a.x), a.y - b.y, DeltaZ(b.z, a.z));

        // Execute has no Map reference. Its connectivity array identifies the enabled map, even when another
        // map has the same dimensions. The managed job can execute on a worker thread.
        [ThreadStatic] static bool torusPath;
        public static IntVec3 PathAdd(IntVec3 a, IntVec3 b) => torusPath ? Add(a, b) : a + b;
        public static IntVec3 PathSub(IntVec3 a, IntVec3 b) => torusPath ? Sub(a, b) : a - b;

        public static void Enable(Map map)
        {
            maps = maps.Where(m => Find.Maps.Contains(m)).ToArray();
            if (On(map)) return;
            if (maps.Any(m => m.Size != map.Size)) throw new InvalidOperationException("Torus maps must share dimensions");
            if (!On(map)) maps = maps.Concat(new[] { map }).ToArray();
            var connectivity = AccessTools.FieldRefAccess<PathFinderMapData, ConnectivitySource>("connectivity")(map.pathFinder.MapData);
            connectivity.ComputeAll(null);
            if (!WindowCreation.Constructing(map)) AccessTools.Method(typeof(RegionDirtyer), "SetAllDirty").Invoke(map.regionDirtyer, null);
            map.reachability.ClearCache();
            Log.Message($"[OpenWorld] map is now a torus (W={Width}, H={Height})");
        }

        /// <summary>Longest path segment drawn on a torus map since the last reset (self-test probe).</summary>
        public static float LongestPathLine;

        public static void Disable(Map map) => maps = maps.Where(m => m != map).ToArray();

        /// <summary>Loading or leaving a game drops every map without deiniting it; forget them so nothing reads a dead map.</summary>
        [HarmonyPatch(typeof(Verse.Profile.MemoryUtility), nameof(Verse.Profile.MemoryUtility.ClearAllMapsAndWorld))]
        static class Patch_ForgetMaps
        {
            static void Postfix() { Loading.Clear(); maps = Array.Empty<Map>(); }
        }

        static class Patches
        {
            static readonly AccessTools.FieldRef<PathFinderMapData, ConnectivitySource> pfConnectivity =
                AccessTools.FieldRefAccess<PathFinderMapData, ConnectivitySource>("connectivity");
            static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, Map> srcMap =
                AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, Map>("map");
            static readonly AccessTools.FieldRef<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>> srcData =
                AccessTools.FieldRefAccess<SimplePathFinderDataSource<CellConnection>, NativeArray<CellConnection>>("data");

            /// <summary>Same rule as vanilla ComputeCellConnectivity, with neighbours wrapped in both axes.</summary>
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

            /// <summary>Vanilla strips the outward connections of edge cells; restore both seams, including diagonal corner connections.</summary>
            [HarmonyPatch(typeof(ConnectivitySource), nameof(ConnectivitySource.ComputeAll))]
            static class Patch_ComputeAll
            {
                static void Postfix(ConnectivitySource __instance)
                {
                    var map = srcMap(__instance);
                    if (!On(map)) return;
                    for (int z = 0; z < Height; z++)
                    {
                        SetConnectivity(__instance, new IntVec3(0, 0, z));
                        SetConnectivity(__instance, new IntVec3(Width - 1, 0, z));
                    }
                    for (int x = 0; x < Width; x++)
                    {
                        SetConnectivity(__instance, new IntVec3(x, 0, 0));
                        SetConnectivity(__instance, new IntVec3(x, 0, Height - 1));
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
                        if (d.x > 0 && d.x < Width - 1 && d.z > 0 && d.z < Height - 1) continue;
                        for (int dx = -1; dx <= 1; dx++)
                            for (int dz = -1; dz <= 1; dz++)
                                SetConnectivity(__instance, Wrap(new IntVec3(d.x + dx, 0, d.z + dz)));
                    }
                }
            }

            /// <summary>The A* job steps to neighbours with IntVec3 + and estimates with IntVec3 -; wrap both.</summary>
            [HarmonyPatch(typeof(PathFinderJob), nameof(PathFinderJob.Execute))]
            static class Patch_PathFinderJob
            {
                static void Prefix(ref PathFinderJob __instance, out bool __state)
                {
                    __state = torusPath;
                    var connectivity = __instance.connectivity;
                    torusPath = false;
                    foreach (var m in maps)
                        if (connectivity.Equals(srcData(pfConnectivity(m.pathFinder.MapData)).AsReadOnly())) { torusPath = true; break; }
                    // Vanilla uses octile distance * 13 * strength. Cap its scale to the minimum movement
                    // cost, so weighted AI heuristics and very fast pawns cannot overestimate a torus path.
                    if (torusPath) __instance.heuristicStrength = Mathf.Min(__instance.heuristicStrength,
                        Mathf.Min(__instance.moveTicksCardinal / 13f, __instance.moveTicksDiagonal / (13f * 1.414214f)));
                }

                static void Finalizer(bool __state) => torusPath = __state;

                static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
                {
                    var add = AccessTools.Method(typeof(IntVec3), "op_Addition", new[] { typeof(IntVec3), typeof(IntVec3) });
                    var sub = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new[] { typeof(IntVec3), typeof(IntVec3) });
                    int n = 0;
                    foreach (var ins in code)
                    {
                        if (ins.Calls(add)) { ins.operand = AccessTools.Method(typeof(Cylinder), nameof(PathAdd)); n++; }
                        else if (ins.Calls(sub)) { ins.operand = AccessTools.Method(typeof(Cylinder), nameof(PathSub)); n++; }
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
            /// north; or root z = 0, running east), so RegionLinkDatabase shares one link, as at an interior border.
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
                    foreach (bool xSeam in new[] { true, false })
                    {
                        int size = xSeam ? Width : Height, alongSize = xSeam ? Height : Width;
                        int Across(IntVec3 c) => xSeam ? c.x : c.z;
                        int Along(IntVec3 c) => xSeam ? c.z : c.x;
                        IntVec3 Cell(int across, int along) => xSeam ? new IntVec3(across, 0, along) : new IntVec3(along, 0, across);
                        var seamCells = rmCells(__instance).Where(c => Across(c) == 0 || Across(c) == size - 1)
                            .OrderBy(Across).ThenBy(Along);
                        var done = new HashSet<IntVec3>();
                        foreach (var c in seamCells)
                        {
                            if (!done.Add(c)) continue;
                            int across = Across(c), other = across == 0 ? size - 1 : 0;
                            var type = Cell(other, Along(c)).GetExpectedRegionType(map);
                            if (type == RegionType.None) continue;
                            int lo = Along(c), hi = lo;
                            if (!type.IsOneCellRegion())
                            {
                                bool Fits(int n) => n >= 0 && n < alongSize
                                    && grid.GetRegionAt_NoRebuild_InvalidAllowed(Cell(across, n)) == reg
                                    && Cell(other, n).GetExpectedRegionType(map) == type;
                                while (Fits(hi + 1)) done.Add(Cell(across, ++hi));
                                while (Fits(lo - 1)) done.Add(Cell(across, --lo));
                            }
                            // Canonical roots: x=0 running north; z=0 running east.
                            var link = map.regionLinkDatabase.LinkFrom(new EdgeSpan(Cell(0, lo),
                                xSeam ? SpanDirection.North : SpanDirection.East, hi - lo + 1));
                            if (reg.links.Contains(link)) continue;
                            link.Register(reg);
                            reg.links.Add(link);
                        }
                    }
                }
            }

            /// <summary>A torus has no map edges.</summary>
            [HarmonyPatch(typeof(RegionMaker), nameof(RegionMaker.TryGenerateRegionFrom))]
            static class Patch_TouchesMapEdge
            {
                static void Postfix(RegionMaker __instance, Region __result)
                {
                    if (__result == null || !On(rmMap(__instance))) return;
                    __result.touchesMapEdge = false;
                }
            }

            static readonly MethodInfo setRegionDirty = AccessTools.Method(typeof(RegionDirtyer), "SetRegionDirty");
            static readonly AccessTools.FieldRef<RegionDirtyer, Map> rdMap = AccessTools.FieldRefAccess<RegionDirtyer, Map>("map");

            static void DirtyAcrossSeam(RegionDirtyer dirtyer, Map map, CellRect rect)
            {
                if (rect.minX > 0 && rect.maxX < Width - 1 && rect.minZ > 0 && rect.maxZ < Height - 1) return;
                foreach (var raw in rect.ExpandedBy(1))
                {
                    if (raw.InBounds(map)) continue; // vanilla already dirties these cells
                    var reg = map.regionGrid.GetRegionAt_NoRebuild_InvalidAllowed(Wrap(raw));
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
                    int dz = pawn.pather.nextCell.z - pawn.Position.z;
                    if (dz > 1 || dz < -1)
                        __result.z -= Mathf.Sign(dz) * Height * pawn.pather.MovePercentage;
                }
            }

            /// <summary>Vanilla joins path nodes with straight lines; a step across the seam would span the whole map.
            /// Unwrap the path so it runs on past the edge from the pawn, and draw a copy shifted back onto the map
            /// for the part beyond the seam.</summary>
            [HarmonyPatch(typeof(PawnPath), nameof(PawnPath.DrawPath))]
            static class Patch_DrawPathAcrossSeam
            {
                static readonly List<Vector3> points = new();

                static bool Prefix(PawnPath __instance, Pawn pathingPawn)
                {
                    if (!__instance.Found || __instance.NodesLeftCount <= 0 || !On(pathingPawn?.Map ?? Find.CurrentMap)) return true;
                    float y = AltitudeLayer.Item.AltitudeFor();
                    points.Clear();
                    if (pathingPawn != null) points.Add(pathingPawn.DrawPos);
                    for (int i = 0; i < __instance.NodesLeftCount; i++) points.Add(__instance.Peek(i).ToVector3Shifted());
                    float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                    for (int i = 0; i < points.Count; i++)
                    {
                        var p = points[i]; p.y = y;
                        if (i > 0) p = points[i - 1] + new Vector3(Shortest(p.x - points[i - 1].x, Width), 0, Shortest(p.z - points[i - 1].z, Height));
                        points[i] = p;
                        minX = Mathf.Min(minX, p.x); maxX = Mathf.Max(maxX, p.x); minZ = Mathf.Min(minZ, p.z); maxZ = Mathf.Max(maxZ, p.z);
                    }
                    int shiftX = minX < 0 ? Width : maxX > Width ? -Width : 0, shiftZ = minZ < 0 ? Height : maxZ > Height ? -Height : 0;
                    for (int i = 1; i < points.Count; i++)
                    {
                        var a = points[i - 1]; var b = points[i];
                        if ((b - a).sqrMagnitude <= .01f) continue;
                        LongestPathLine = Mathf.Max(LongestPathLine, (b - a).magnitude);
                        for (int sx = 0; sx <= 1; sx++)
                            for (int sz = 0; sz <= 1; sz++)
                            {
                                if ((sx == 1 && shiftX == 0) || (sz == 1 && shiftZ == 0)) continue;
                                var shift = new Vector3(sx * shiftX, 0, sz * shiftZ);
                                GenDraw.DrawLineBetween(a + shift, b + shift);
                            }
                    }
                    return false;
                }

                static float Shortest(float d, int size) => d > size / 2f ? d - size : d < -size / 2f ? d + size : d;
            }
        }
    }
}
