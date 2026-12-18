using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Unity.Collections;
using Verse;
using Verse.Glow;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla floods light in local cells and stops at the map's bounds. In a torus window the bounds are a seam
    /// inside the visible world, so light now crosses it, and it stops at the invisible wrap edge instead.
    /// The glow jobs run inside GlowGridUpdate_First, which sets the read-only context they use.
    /// </summary>
    static class WrapGlow
    {
        static bool active;
        static int width, height;
        static Cylinder.Neighbours neighbours;
        static readonly AccessTools.FieldRef<GlowGrid, Map> gridMap = AccessTools.FieldRefAccess<GlowGrid, Map>("map");
        static readonly AccessTools.FieldRef<GlowGrid, NativeList<GlowLight>> gridLights = AccessTools.FieldRefAccess<GlowGrid, NativeList<GlowLight>>("lights");
        static readonly Action<GlowGrid, IntVec3> dirtyLightsAround = AccessTools.MethodDelegate<Action<GlowGrid, IntVec3>>(AccessTools.Method(typeof(GlowGrid), "DirtyLightsAround"));

        // ComputeGlowGridsJob.Flood: position + delta is the lit cell, or Invalid (skipped as out of bounds) past the wrap edge.
        static IntVec3 FloodCell(IntVec3 position, IntVec3 delta) => active ? neighbours.Step(position, delta) : position + delta;

        // CombineColorsJob.Execute: a cell across the seam from a light is that light's out-of-bounds delta.
        internal static IntVec3 Unwrap(IntVec3 world, IntVec3 position, int width, int height)
        {
            if (world.x - position.x > width / 2) world.x -= width; else if (position.x - world.x > width / 2) world.x += width;
            if (world.z - position.z > height / 2) world.z -= height; else if (position.z - world.z > height / 2) world.z += height;
            return world;
        }
        static IntVec3 Unwrap(IntVec3 world, IntVec3 position) => Unwrap(world, position, width, height);
        static bool Contains(ref CellRect rect, IntVec3 world)
        {
            if (rect.Contains(world)) return true;
            return active && rect.Contains(Unwrap(world, rect.CenterCell));
        }
        static int LocalIndex(ref GlowLight light, in IntVec3 world) =>
            light.WorldToLocalIndex(active ? Unwrap(world, light.position) : world);

        // Vanilla dirties only a light's in-bounds cells; also dirty the part across the seam.
        static void DirtyAcross(GlowGrid grid, Map map, CellRect rect)
        {
            if (!Cylinder.On(map) || rect.minX >= 0 && rect.minZ >= 0 && rect.maxX < map.Size.x && rect.maxZ < map.Size.z) return;
            foreach (var c in rect)
                if (!c.InBounds(map)) grid.DirtyCell(Cylinder.Wrap(c));
        }
        static void DirtyAcross(GlowGrid grid, Func<GlowLight, bool> match)
        {
            var map = gridMap(grid); var lights = gridLights(grid);
            if (!Cylinder.On(map) || !lights.IsCreated) return;
            for (int i = 0; i < lights.Length; i++)
                if (match(lights[i])) { DirtyAcross(grid, map, lights[i].AffectedRect); return; }
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.GlowGridUpdate_First))]
        static class Patch_Context
        {
            static void Prefix(GlowGrid __instance)
            {
                var map = gridMap(__instance);
                active = Cylinder.On(map);
                if (!active) return;
                width = map.Size.x; height = map.Size.z; neighbours = new Cylinder.Neighbours(map);
                var lights = gridLights(__instance);
                if (!lights.IsCreated) return;
                for (int i = 0; i < lights.Length; i++)
                    if (lights[i].dirty) DirtyAcross(__instance, map, lights[i].AffectedRect);
            }
            static void Postfix() => active = false;
        }

        [HarmonyPatch]
        static class Patch_Flood
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(typeof(ComputeGlowGridsJob), "Flood"); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var add = AccessTools.Method(typeof(IntVec3), "op_Addition", new[] { typeof(IntVec3), typeof(IntVec3) });
                var position = AccessTools.Field(typeof(GlowLight), nameof(GlowLight.position));
                bool afterPosition = false; int patched = 0;
                foreach (var ins in code)
                {
                    if (afterPosition && ins.Calls(add)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(WrapGlow), nameof(FloodCell)); patched++; }
                    if (ins.LoadsField(position)) afterPosition = true;
                    else if (!ins.IsLdloc()) afterPosition = false;
                    yield return ins;
                }
                if (patched != 1) Log.Error($"[OpenWorld] WrapGlow: patched {patched} flood cells, expected 1");
            }
        }

        [HarmonyPatch]
        static class Patch_Combine
        {
            static IEnumerable<MethodBase> TargetMethods() { yield return AccessTools.Method(AccessTools.Inner(typeof(GlowGrid), "CombineColorsJob"), "Execute"); }
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var contains = AccessTools.Method(typeof(CellRect), nameof(CellRect.Contains), new[] { typeof(IntVec3) });
                var localIndex = AccessTools.Method(typeof(GlowLight), nameof(GlowLight.WorldToLocalIndex));
                int patched = 0;
                foreach (var ins in code)
                {
                    if (ins.Calls(contains)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(WrapGlow), nameof(Contains)); patched++; }
                    else if (ins.Calls(localIndex)) { ins.opcode = System.Reflection.Emit.OpCodes.Call; ins.operand = AccessTools.Method(typeof(WrapGlow), nameof(LocalIndex)); patched++; }
                    yield return ins;
                }
                if (patched != 2) Log.Error($"[OpenWorld] WrapGlow: patched {patched} combine calls, expected 2");
            }
        }

        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DeRegisterGlower))]
        static class Patch_DeregisterGlower
        {
            static void Prefix(GlowGrid __instance, CompGlower oldGlow) =>
                DirtyAcross(__instance, l => !l.isTerrain && !l.isCustom && l.id == oldGlow.parent.thingIDNumber);
        }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DeregisterTerrain))]
        static class Patch_DeregisterTerrain
        {
            static void Prefix(GlowGrid __instance, IntVec3 cell) => DirtyAcross(__instance, l => l.isTerrain && l.position == cell);
        }
        [HarmonyPatch(typeof(GlowGrid), nameof(GlowGrid.DeregisterCustomGlower))]
        static class Patch_DeregisterCustom
        {
            static void Prefix(GlowGrid __instance, int handle) => DirtyAcross(__instance, l => l.isCustom && l.id == handle);
        }

        // A light blocker near the seam also changes the lights across it.
        [HarmonyPatch(typeof(GlowGrid), "DirtyLightsAround")]
        static class Patch_DirtyLightsAround
        {
            static void Postfix(GlowGrid __instance, IntVec3 cell)
            {
                var map = gridMap(__instance);
                if (!Cylinder.On(map) || !cell.InBounds(map)) return; // the shifted calls below re-enter here
                const int reach = GlowGrid.MaxLightRadius + 1;
                int sx = cell.x < reach ? map.Size.x : cell.x >= map.Size.x - reach ? -map.Size.x : 0;
                int sz = cell.z < reach ? map.Size.z : cell.z >= map.Size.z - reach ? -map.Size.z : 0;
                if (sx != 0) dirtyLightsAround(__instance, cell + new IntVec3(sx, 0, 0));
                if (sz != 0) dirtyLightsAround(__instance, cell + new IntVec3(0, 0, sz));
                if (sx != 0 && sz != 0) dirtyLightsAround(__instance, cell + new IntVec3(sx, 0, sz));
            }
        }
    }
}
