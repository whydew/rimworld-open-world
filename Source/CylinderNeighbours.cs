using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>Neighbour arithmetic wraps both axes, scoped to each method's map.</summary>
    public static class CylinderNeighbours
    {
        public static IntVec3 AddWrap(IntVec3 a, IntVec3 b, Map map)
        {
            if (!Cylinder.On(map)) return a + b;
            if (a.InBounds(map) && Math.Abs(b.x) < map.Size.x / 2 && Math.Abs(b.z) < map.Size.z / 2)
                return Cylinder.Step(a, b, map);
            if (b.InBounds(map) && Math.Abs(a.x) < map.Size.x / 2 && Math.Abs(a.z) < map.Size.z / 2)
                return Cylinder.Step(b, a, map);
            return Cylinder.Wrap(a + b);
        }
        public static IntVec3 SubWrap(IntVec3 a, IntVec3 b, Map map)
        {
            if (!Cylinder.On(map)) return a - b;
            if (a.InBounds(map) && Math.Abs(b.x) < map.Size.x / 2 && Math.Abs(b.z) < map.Size.z / 2)
                return Cylinder.Step(a, -b, map);
            return Cylinder.Wrap(a - b);
        }

        [HarmonyPatch]
        static class Patch_WrapCellArithmetic
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(GasGrid), "TryDiffuseGases");
                yield return AccessTools.Method(typeof(Fire), "TrySpread");
                yield return AccessTools.Method(typeof(MapDrawer), nameof(MapDrawer.MapMeshDirty), new[] { typeof(IntVec3), typeof(ulong), typeof(bool), typeof(bool) });
                yield return AccessTools.Method(typeof(RoomTempTracker), "RegenerateEqualizeCells");
                yield return AccessTools.Method(typeof(RoomTempTracker), nameof(RoomTempTracker.EqualizeTemperature));
                yield return AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.PushHeat), new[] { typeof(IntVec3), typeof(Map), typeof(float) });
                yield return AccessTools.Method(typeof(GenTemperature), nameof(GenTemperature.EqualizeTemperaturesThroughBuilding));
                // Flood fills (fog reveal, gas overflow, room/zone fills): the core overload and FloodUnfog's fog border.
                yield return AccessTools.Method(typeof(FloodFiller), nameof(FloodFiller.FloodFill), new[] { typeof(IntVec3), typeof(Predicate<IntVec3>), typeof(Func<IntVec3, int, bool>), typeof(int), typeof(bool), typeof(IEnumerable<IntVec3>) });
                yield return AccessTools.Method(typeof(FloodFillerFog), nameof(FloodFillerFog.FloodUnfog));
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                var add = AccessTools.Method(typeof(IntVec3), "op_Addition", new[] { typeof(IntVec3), typeof(IntVec3) });
                var sub = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new[] { typeof(IntVec3), typeof(IntVec3) });
                int n = 0;
                foreach (var ins in code)
                {
                    if (ins.Calls(add) || ins.Calls(sub))
                    {
                        // Append the owning map as the third wrapper argument. Preserve branch targets.
                        bool plus = ins.Calls(add);
                        CodeInstruction load;
                        var type = original.DeclaringType;
                        if (type == typeof(GenTemperature) && original.Name == nameof(GenTemperature.PushHeat))
                            load = new CodeInstruction(OpCodes.Ldarg_1);
                        else if (type == typeof(RoomTempTracker) && original.Name == "RegenerateEqualizeCells")
                            load = new CodeInstruction(OpCodes.Ldarg_1);
                        else if (type == typeof(FloodFillerFog))
                            load = new CodeInstruction(OpCodes.Ldarg_1);
                        else load = new CodeInstruction(OpCodes.Ldarg_0);
                        load.MoveLabelsFrom(ins).MoveBlocksFrom(ins);
                        yield return load;
                        if (type == typeof(GasGrid) || type == typeof(MapDrawer) || type == typeof(FloodFiller))
                            yield return new CodeInstruction(OpCodes.Ldfld, AccessTools.Field(type, "map"));
                        else if (type == typeof(Fire) || (type == typeof(GenTemperature) && original.Name != nameof(GenTemperature.PushHeat)))
                            yield return new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(Thing), nameof(Thing.Map)));
                        else if (type == typeof(RoomTempTracker) && original.Name != "RegenerateEqualizeCells")
                            yield return new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(RoomTempTracker), "Map"));
                        ins.operand = AccessTools.Method(typeof(CylinderNeighbours), plus ? nameof(AddWrap) : nameof(SubWrap));
                        n++;
                    }
                    yield return ins;
                }
                if (n == 0) Log.Error($"[OpenWorld] no IntVec3 arithmetic found to wrap in {original.DeclaringType.Name}.{original.Name}");
            }
        }

        /// <summary>Power nets: conduits find their neighbours through <c>GenAdj.CellsAdjacentCardinal(Thing)</c>.</summary>
        [HarmonyPatch(typeof(GenAdj), nameof(GenAdj.CellsAdjacentCardinal), new[] { typeof(Thing) })]
        static class Patch_CellsAdjacentCardinal
        {
            static void Postfix(Thing t, ref IEnumerable<IntVec3> __result)
            {
                if (Cylinder.On(t.MapHeld)) __result = __result.Select(c => Cylinder.Step(t.Position, c - t.Position, t.MapHeld));
            }
        }

        /// <summary>Linked graphics (walls, conduits, fences) look at the wrapped neighbour, not the map edge.</summary>
        [HarmonyPatch]
        static class Patch_ShouldLinkWith
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(Graphic_Linked), nameof(Graphic_Linked.ShouldLinkWith));
                yield return AccessTools.Method(typeof(Graphic_LinkedAsymmetric), nameof(Graphic_LinkedAsymmetric.ShouldLinkWith));
            }

            static void Prefix(ref IntVec3 c, Thing parent)
            {
                if (parent.Spawned && Cylinder.On(parent.Map)) c = Cylinder.Step(parent.Position, c - parent.Position, parent.Map);
            }
        }

        /// <summary>
        /// Blight spreads through <c>GenRadial.ProcessEquidistantCells</c>, which drops out-of-bounds cells. On the
        /// torus the cells are wrapped instead; distance comes from the radial offset, not the wrapped cell.
        /// </summary>
        [HarmonyPatch(typeof(GenRadial), nameof(GenRadial.ProcessEquidistantCells))]
        static class Patch_ProcessEquidistantCells
        {
            static readonly List<IntVec3> ring = new List<IntVec3>();

            static bool Prefix(IntVec3 center, float radius, Func<List<IntVec3>, bool> processor, Map map)
            {
                if (!Cylinder.On(map)) return true;
                ring.Clear();
                float dist = -1f;
                int count = GenRadial.NumCellsInRadius(radius);
                for (int i = 0; i < count; i++)
                {
                    var offset = GenRadial.RadialPattern[i];
                    var c = Cylinder.Step(center, offset, map);
                    if (!c.InBounds(map)) continue;
                    float d = offset.LengthHorizontalSquared;
                    if (Math.Abs(d - dist) > 0.0001f)
                    {
                        if (ring.Count > 0 && processor(new List<IntVec3>(ring))) return false;
                        dist = d;
                        ring.Clear();
                    }
                    ring.Add(c);
                }
                if (ring.Count > 0) processor(new List<IntVec3>(ring));
                return false;
            }
        }
    }
}

namespace OpenWorld
{
    /// <summary>A room on the seam has border cells past the map edge; wrap them (vanilla callers index grids with them).</summary>
    [HarmonyLib.HarmonyPatch]
    static class Patch_WrapRoomBorderCells
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return HarmonyLib.AccessTools.PropertyGetter(typeof(Verse.Room), nameof(Verse.Room.BorderCells));
            yield return HarmonyLib.AccessTools.PropertyGetter(typeof(Verse.Room), nameof(Verse.Room.BorderCellsCardinal));
        }
        static void Postfix(Verse.Room __instance, ref IEnumerable<Verse.IntVec3> __result)
        {
            var map = __instance.Map;
            if (map != null && Cylinder.On(map)) __result = Wrapped(__result, __instance, map);
        }
        internal static Verse.IntVec3 WrapBorderCell(Verse.IntVec3 c, int sizeX, int sizeZ, Func<Verse.IntVec3, Verse.IntVec3, Verse.IntVec3> step)
        {
            var origin = new Verse.IntVec3(UnityEngine.Mathf.Clamp(c.x, 0, sizeX - 1), 0, UnityEngine.Mathf.Clamp(c.z, 0, sizeZ - 1));
            return step(origin, c - origin);
        }
        static IEnumerable<Verse.IntVec3> Wrapped(IEnumerable<Verse.IntVec3> cells, Verse.Room room, Verse.Map map)
        {
            foreach (var c in cells)
            {
                if (c.InBounds(map)) { yield return c; continue; }
                var w = WrapBorderCell(c, map.Size.x, map.Size.z, (o, d) => Cylinder.Step(o, d, map));
                if (w.InBounds(map) && Verse.GridsUtility.GetRegion(w, map)?.Room != room) yield return w;
            }
        }
    }
}
