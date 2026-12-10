using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Option C stage 3: systems that read neighbouring cells. Most compute <c>cell + direction</c> and then drop it
    /// with <c>InBounds</c>; in the listed methods that arithmetic wraps x instead, so the neighbour across the map
    /// seam is found. Spike limit: wrapping is global (<see cref="Cylinder.Width"/>), so with a cylinder enabled
    /// these methods would also wrap on any other map wider than it.
    /// </summary>
    public static class CylinderNeighbours
    {
        public static IntVec3 SubWrap(IntVec3 a, IntVec3 b) => Cylinder.Wrap(new IntVec3(a.x - b.x, a.y - b.y, a.z - b.z));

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
            }

            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code, MethodBase original)
            {
                var add = AccessTools.Method(typeof(IntVec3), "op_Addition", new[] { typeof(IntVec3), typeof(IntVec3) });
                var sub = AccessTools.Method(typeof(IntVec3), "op_Subtraction", new[] { typeof(IntVec3), typeof(IntVec3) });
                int n = 0;
                foreach (var ins in code)
                {
                    if (ins.Calls(add)) { ins.operand = AccessTools.Method(typeof(Cylinder), nameof(Cylinder.Add)); n++; }
                    else if (ins.Calls(sub)) { ins.operand = AccessTools.Method(typeof(CylinderNeighbours), nameof(SubWrap)); n++; }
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
                if (Cylinder.On(t.MapHeld)) __result = __result.Select(Cylinder.Wrap);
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
                if (parent.Spawned && Cylinder.On(parent.Map)) c = Cylinder.Wrap(c);
            }
        }

        /// <summary>
        /// Blight spreads through <c>GenRadial.ProcessEquidistantCells</c>, which drops out-of-bounds cells. On the
        /// cylinder the cells are wrapped instead; distance comes from the radial offset, not the wrapped cell.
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
                    var c = Cylinder.Wrap(center + offset);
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
