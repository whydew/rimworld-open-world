using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
using Waylith.Rendering;
using NMatrix = System.Numerics.Matrix4x4;

namespace OpenWorld
{
    /// <summary>
    /// Option C stage 2: drawing across the map seam. When the camera looks past either axis, the map
    /// meshes and dynamic things on the other side are drawn a second time ("ghost pass"): vanilla culling runs
    /// with the view rect shifted by -offset, and every mesh queued meanwhile is moved by +offset. A corner view draws three extra copies; the camera wraps in both axes.
    /// </summary>
    public static class CylinderRender
    {
        static float drawOffsetX, drawOffsetZ;
        static readonly AccessTools.FieldRef<CellRect> lastViewRect = AccessTools.StaticFieldRefAccess<CellRect>(AccessTools.Field(typeof(CameraDriver), "lastViewRect"));
        static bool inGhost;
        public static int GhostDraws;
        public static int GhostPasses;

        static bool Wanted(Map map) => Cylinder.On(map) && map == Find.CurrentMap && !inGhost;

        static void Ghost(Action draw)
        {
            var view = Find.CameraDriver.CurrentViewRect;
            int w = Cylinder.Width, h = Cylinder.Height;
            int x = view.maxX >= w - 1 ? w : view.minX <= 0 ? -w : 0;
            int z = view.maxZ >= h - 1 ? h : view.minZ <= 0 ? -h : 0;
            if (x != 0) Pass(x, 0, draw);
            if (z != 0) Pass(0, z, draw);
            if (x != 0 && z != 0) Pass(x, z, draw);
        }

        static void Pass(int offsetX, int offsetZ, Action draw)
        {
            // Shift the camera's per-frame cached view rect, so vanilla culling picks the far side of the seam.
            // (Patching the CurrentViewRect getter does not work: the JIT inlines it.)
            var cam = Find.CameraDriver;
            var real = cam.CurrentViewRect;
            var shifted = real;
            shifted.minX -= offsetX;
            shifted.maxX -= offsetX;
            shifted.minZ -= offsetZ;
            shifted.maxZ -= offsetZ;
            inGhost = true;
            drawOffsetX = offsetX;
            drawOffsetZ = offsetZ;
            lastViewRect() = shifted;
            try { draw(); }
            finally
            {
                lastViewRect() = real;
                inGhost = false;
                drawOffsetX = drawOffsetZ = 0;
            }
        }

        static NMatrix Shift(NMatrix m)
        {
            m.M14 += drawOffsetX * m.M44;
            m.M34 += drawOffsetZ * m.M44;
            return m;
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
        static class Patch_GhostSections
        {
            static readonly AccessTools.FieldRef<MapDrawer, Map> map = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
            static void Postfix(MapDrawer __instance)
            {
                if (Wanted(map(__instance)))
                {
                    var view = Find.CameraDriver.CurrentViewRect;
                    int axes = (view.maxX >= Cylinder.Width - 1 || view.minX <= 0 ? 1 : 0)
                        + (view.maxZ >= Cylinder.Height - 1 || view.minZ <= 0 ? 1 : 0);
                    GhostPasses += axes == 2 ? 3 : axes;
                    Ghost(__instance.DrawMapMesh);
                }
            }
        }

        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DrawDynamicThings))]
        static class Patch_GhostThings
        {
            static readonly AccessTools.FieldRef<DynamicDrawManager, Map> map = AccessTools.FieldRefAccess<DynamicDrawManager, Map>("map");
            static void Postfix(DynamicDrawManager __instance)
            {
                if (Wanted(map(__instance))) Ghost(__instance.DrawDynamicThings);
            }
        }

        [HarmonyPatch(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.Enqueue), new[] { typeof(MeshDrawCommand) }, new[] { ArgumentType.Ref })]
        static class Patch_EnqueueShift
        {
            static void Prefix(ref MeshDrawCommand command)
            {
                if ((drawOffsetX == 0 && drawOffsetZ == 0) || command.Instancing != null) return;
                GhostDraws++;
                var c = command;
                command = new MeshDrawCommand(c.Mesh, c.Material, c.PropertyRange, Shift(c.Matrix), c.SubmeshIndex, c.PassId, c.Instancing, c.RenderQueueOverride, c.Layer, c.Storage);
            }
        }

        [HarmonyPatch(typeof(MeshDrawSubmission), nameof(MeshDrawSubmission.EnqueueInstanced))]
        static class Patch_EnqueueInstancedShift
        {
            static void Prefix(ref ReadOnlySpan<NMatrix> matrices)
            {
                if (drawOffsetX == 0 && drawOffsetZ == 0) return;
                GhostDraws++;
                var moved = new NMatrix[matrices.Length];
                for (int i = 0; i < moved.Length; i++) moved[i] = Shift(matrices[i]);
                matrices = moved;
            }
        }

        /// <summary>Vanilla clamps the camera to the map; on the torus both axes wrap instead.</summary>
        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        static class Patch_CameraWrap
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var clamp = AccessTools.Method(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Clamp), new[] { typeof(float), typeof(float), typeof(float) });
                var fieldX = AccessTools.Field(typeof(UnityEngine.Vector3), nameof(UnityEngine.Vector3.x));
                var fieldZ = AccessTools.Field(typeof(UnityEngine.Vector3), nameof(UnityEngine.Vector3.z));
                var list = new List<CodeInstruction>(code);
                int n = 0;
                for (int i = 0; i < list.Count - 1; i++)
                    if (list[i].Calls(clamp) && (list[i + 1].StoresField(fieldX) || list[i + 1].StoresField(fieldZ)))
                    {
                        list[i].operand = AccessTools.Method(typeof(CylinderRender), list[i + 1].StoresField(fieldX) ? nameof(ClampCameraX) : nameof(ClampCameraZ));
                        n++;
                    }
                if (n != 2) Log.Error($"[OpenWorld] CameraDriver.Update transpiler expected 2 axis clamps, replaced {n}");
                return list;
            }
        }

        public static float ClampCameraX(float x, float min, float max) => ClampCamera(x, min, max, Cylinder.Width);
        public static float ClampCameraZ(float z, float min, float max) => ClampCamera(z, min, max, Cylinder.Height);

        static float ClampCamera(float value, float min, float max, int size)
        {
            if (!Cylinder.On(Find.CurrentMap)) return UnityEngine.Mathf.Clamp(value, min, max);
            return (value % size + size) % size;
        }

        /// <summary>No edge clippers on a torus: all four edges have visible neighbours.</summary>
        [HarmonyPatch(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers))]
        static class Patch_DrawClippers
        {
            static bool Prefix(Map map) => !Cylinder.On(map);
        }

        /// <summary>Clicking on the drawn copy past the seam hits the real cell.</summary>
        [HarmonyPatch(typeof(UI), nameof(UI.MouseCell))]
        static class Patch_MouseCell
        {
            static void Postfix(ref IntVec3 __result)
            {
                if (Cylinder.On(Find.CurrentMap)) __result = Cylinder.Wrap(__result);
            }
        }
    }
}
