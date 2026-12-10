using System.Linq;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static class FollowCam
    {
        public static bool Enabled;

        [DebugAction("Open World", "Toggle follow camera", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void Toggle() => Enabled = !Enabled;

        [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
        static class ToggleButton
        {
            static void Postfix(WidgetRow row, bool worldView)
            {
                if (!worldView && Cylinder.On(Find.CurrentMap))
                    row.ToggleableIcon(ref Enabled, TexButton.CenterOnPointsTex, "Follow selected pawn");
            }
        }

        // Runs after CameraDriver.Update's wrapping and panner, before the transform/view rect update.
        // Copy the tweened draw position, then wrap it: no interpolation over the full map at a seam.
        [HarmonyPatch(typeof(CameraDriver), "ApplyPositionToGameObject")]
        static class Follow
        {
            static void Prefix(ref Vector3 ___rootPos, ref Vector3 ___velocity)
            {
                if (!Enabled || !Cylinder.On(Find.CurrentMap)) return;
                var pawn = Find.Selector.SelectedObjects.OfType<Pawn>().FirstOrDefault();
                if (pawn == null || !pawn.Spawned || pawn.Map != Find.CurrentMap) return;
                var pos = pawn.DrawPos;
                ___rootPos.x = CylinderRender.ClampCameraX(pos.x, 0, 0);
                ___rootPos.z = CylinderRender.ClampCameraZ(pos.z, 0, 0);
                ___velocity = Vector3.zero;
            }
        }
    }
}
