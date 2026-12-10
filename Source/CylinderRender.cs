using System;
using System.Collections.Generic;
using HarmonyLib;
using Verse;
using Waylith.Rendering;
using NMatrix = System.Numerics.Matrix4x4;

namespace OpenWorld
{
    /// <summary>
    /// Option C stage 2: drawing across the map seam. When the camera looks past x = W-1 (or before x = 0), the map
    /// meshes and dynamic things on the other side are drawn a second time ("ghost pass"): vanilla culling runs
    /// with the view rect shifted by -offset, and every mesh queued meanwhile is moved by +offset. The camera may
    /// leave the map in x and wraps back into [0, W) once it is past the edge.
    /// </summary>
    public static class CylinderRender
    {
        static float drawOffsetX;
        static readonly AccessTools.FieldRef<CellRect> lastViewRect = AccessTools.StaticFieldRefAccess<CellRect>(AccessTools.Field(typeof(CameraDriver), "lastViewRect"));
        static bool inGhost;
        public static int GhostDraws;

        static bool Wanted(Map map) => Cylinder.On(map) && map == Find.CurrentMap && !inGhost;

        static void Ghost(Action draw)
        {
            var view = Find.CameraDriver.CurrentViewRect;
            int w = Cylinder.Width;
            if (view.maxX >= w - 1) Pass(w, draw);
            if (view.minX <= 0) Pass(-w, draw);
        }

        static void Pass(int offset, Action draw)
        {
            // Shift the camera's per-frame cached view rect, so vanilla culling picks the far side of the seam.
            // (Patching the CurrentViewRect getter does not work: the JIT inlines it.)
            var cam = Find.CameraDriver;
            var real = cam.CurrentViewRect;
            var shifted = real;
            shifted.minX -= offset;
            shifted.maxX -= offset;
            inGhost = true;
            drawOffsetX = offset;
            lastViewRect() = shifted;
            try { draw(); }
            finally
            {
                lastViewRect() = real;
                inGhost = false;
                drawOffsetX = 0;
            }
        }

        static NMatrix Shift(NMatrix m)
        {
            m.M14 += drawOffsetX * m.M44;
            return m;
        }

        [HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
        static class Patch_GhostSections
        {
            static readonly AccessTools.FieldRef<MapDrawer, Map> map = AccessTools.FieldRefAccess<MapDrawer, Map>("map");
            static void Postfix(MapDrawer __instance)
            {
                if (Wanted(map(__instance))) Ghost(__instance.DrawMapMesh);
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
                if (drawOffsetX == 0 || command.Instancing != null) return;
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
                if (drawOffsetX == 0) return;
                GhostDraws++;
                var moved = new NMatrix[matrices.Length];
                for (int i = 0; i < moved.Length; i++) moved[i] = Shift(matrices[i]);
                matrices = moved;
            }
        }

        /// <summary>Vanilla clamps the camera to the map in x; on the cylinder it wraps instead.</summary>
        [HarmonyPatch(typeof(CameraDriver), nameof(CameraDriver.Update))]
        static class Patch_CameraWrap
        {
            static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
            {
                var clamp = AccessTools.Method(typeof(UnityEngine.Mathf), nameof(UnityEngine.Mathf.Clamp), new[] { typeof(float), typeof(float), typeof(float) });
                var fieldX = AccessTools.Field(typeof(UnityEngine.Vector3), nameof(UnityEngine.Vector3.x));
                var list = new List<CodeInstruction>(code);
                int n = 0;
                for (int i = 0; i < list.Count - 1; i++)
                    if (list[i].Calls(clamp) && list[i + 1].StoresField(fieldX))
                    {
                        list[i].operand = AccessTools.Method(typeof(CylinderRender), nameof(ClampCameraX));
                        n++;
                    }
                if (n != 1) Log.Error($"[OpenWorld] CameraDriver.Update transpiler expected 1 x clamp, replaced {n}");
                return list;
            }
        }

        public static float ClampCameraX(float x, float min, float max)
        {
            if (!Cylinder.On(Find.CurrentMap)) return UnityEngine.Mathf.Clamp(x, min, max);
            int w = Cylinder.Width;
            if (x < 0f) x += w;
            else if (x >= w) x -= w;
            return x;
        }

        /// <summary>
        /// Vanilla covers x &lt; 0 and x &gt; W with opaque quads at WorldClipper altitude, which would hide the ghost
        /// strip. On a cylinder only the north and south clippers are drawn, widened to cover the wrapped camera.
        /// </summary>
        [HarmonyPatch(typeof(MapEdgeClipDrawer), nameof(MapEdgeClipDrawer.DrawClippers))]
        static class Patch_DrawClippers
        {
            static readonly UnityEngine.MaterialPropertyBlock block = new UnityEngine.MaterialPropertyBlock();

            static bool Prefix(Map map)
            {
                if (!Cylinder.On(map) || !map.DrawMapClippers) return true;
                var size = map.Size;
                float alt = AltitudeLayer.WorldClipper.AltitudeFor();
                var scale = new UnityEngine.Vector3(size.x + 1000f, 1f, 500f);
                foreach (float z in new[] { size.z + 250f, -250f })
                {
                    var pos = new UnityEngine.Vector3(size.x / 2f, 0f, z);
                    block.SetVector(ShaderPropertyIDs.MainTextureScale, scale);
                    block.SetVector(ShaderPropertyIDs.MainTextureOffset, pos);
                    var m = UnityEngine.Matrix4x4.TRS(pos.WithYOffset(alt), UnityEngine.Quaternion.identity, scale);
                    UnityEngine.Graphics.DrawMesh(MeshPool.plane10, m, map.MapEdgeMaterial, 0, null, 0, block);
                }
                return false;
            }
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
