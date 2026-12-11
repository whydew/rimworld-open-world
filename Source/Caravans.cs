using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    // World controls also run while the window map is hidden by the world view.
    public static class Caravans
    {
        public static bool Off => Current.Game != null && Find.Maps.Any(Windows.IsWindow);

        public static bool IsFormCommand(Gizmo gizmo) => gizmo is Command command &&
            (command.tutorTag == "FormCaravan" || command.tutorTag == "ReformCaravan" ||
             command.icon == Settlement.FormCaravanCommand);

        [HarmonyPatch(typeof(WorldGizmoUtility), nameof(WorldGizmoUtility.TryGetCaravanGizmo))]
        static class WorldButton
        {
            static bool Prefix(ref Gizmo gizmo, ref bool __result)
            {
                if (!Off) return true;
                gizmo = null;
                __result = false;
                return false;
            }
        }

        // Includes the tutorial's Form Caravan button on foreign settlements.
        [HarmonyPatch(typeof(Settlement), nameof(Settlement.GetGizmos))]
        static class SettlementButtons
        {
            static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> values) => Off ? values.Where(g => !IsFormCommand(g)) : values;
        }

        [HarmonyPatch(typeof(FormCaravanComp), "get_CanFormOrReformCaravanNow")]
        static class CanReform
        {
            static bool Prefix(ref bool __result)
            {
                if (!Off) return true;
                __result = false;
                return false;
            }
        }

        [HarmonyPatch(typeof(FormCaravanComp), nameof(FormCaravanComp.GetGizmos))]
        static class ReformButtons
        {
            static bool Prefix(ref IEnumerable<Gizmo> __result)
            {
                if (!Off) return true;
                __result = Enumerable.Empty<Gizmo>();
                return false;
            }
        }

        [HarmonyPatch(typeof(CaravanFormingUtility), nameof(CaravanFormingUtility.GetGizmos))]
        static class PawnButtons
        {
            static bool Prefix(Pawn pawn, ref IEnumerable<Gizmo> __result)
            {
                if (!Windows.IsWindow(pawn.Map)) return true;
                __result = Enumerable.Empty<Gizmo>();
                return false;
            }
        }

        // Catch every vanilla dialog entry point, including hotkeys and reform confirmations.
        [HarmonyPatch(typeof(WindowStack), nameof(WindowStack.Add))]
        static class FormDialog
        {
            static bool Prefix(Verse.Window window) => !Off || !(window is Dialog_FormCaravan);
        }

        [HarmonyPatch(typeof(CaravanFormingUtility), nameof(CaravanFormingUtility.StartFormingCaravan))]
        static class StartForming
        {
            static bool Prefix(List<Pawn> pawns) => !pawns.Any(p => Windows.IsWindow(p.Map));
        }

        // Both public overloads converge here, before any despawn, tale or world-pawn changes.
        [HarmonyPatch(typeof(CaravanExitMapUtility), nameof(CaravanExitMapUtility.ExitMapAndCreateCaravan),
            typeof(IEnumerable<Pawn>), typeof(Faction), typeof(PlanetTile), typeof(PlanetTile), typeof(PlanetTile), typeof(bool))]
        static class CreateOnExit
        {
            static bool Prefix(IEnumerable<Pawn> pawns, ref Caravan __result)
            {
                if (!pawns.Any(p => Windows.IsWindow(p.Map))) return true;
                __result = null;
                return false;
            }
        }

        [HarmonyPatch(typeof(CaravanExitMapUtility), nameof(CaravanExitMapUtility.ExitMapAndJoinOrCreateCaravan))]
        static class JoinOnExit
        {
            static bool Prefix(Pawn pawn) => !Windows.IsWindow(pawn.Map);
        }

        [HarmonyPatch(typeof(ExitMapGrid), "get_MapUsesExitGrid")]
        static class ExitGrid
        {
            static bool Prefix(Map ___map, ref bool __result)
            {
                if (!Windows.IsWindow(___map)) return true;
                __result = false;
                return false;
            }
        }

        // ExitMapGrid disables drafted edge exits; this also catches AI exit jobs and stale jobs.
        [HarmonyPatch(typeof(Pawn), nameof(Pawn.ExitMap))]
        static class ExitPawn
        {
            static bool Prefix(Pawn __instance) => !Windows.IsWindow(__instance.Map);
        }

        [HarmonyPatch(typeof(FloatMenuOptionProvider_CarryPawnToExit), "GetSingleOptionFor", typeof(Pawn), typeof(FloatMenuContext))]
        static class CarryToExit
        {
            static bool Prefix(FloatMenuContext context, ref FloatMenuOption __result)
            {
                if (!Windows.IsWindow(context.map)) return true;
                __result = null;
                return false;
            }
        }

        [HarmonyPatch(typeof(FloatMenuOptionProvider_LoadCaravan), nameof(FloatMenuOptionProvider_LoadCaravan.GetOptionsFor), typeof(Thing), typeof(FloatMenuContext))]
        static class LoadCaravan
        {
            static bool Prefix(FloatMenuContext context, ref IEnumerable<FloatMenuOption> __result)
            {
                if (!Windows.IsWindow(context.map)) return true;
                __result = Enumerable.Empty<FloatMenuOption>();
                return false;
            }
        }

        // Suppress the right-click travel menu AND its fallback direct order.
        [HarmonyPatch(typeof(WorldSelector), "HandleWorldClicks")]
        static class WorldTravelClick
        {
            static bool Prefix(WorldSelector __instance)
            {
                if (!Off || Event.current.type != EventType.MouseDown || Event.current.button != 1 || !__instance.AnyCaravanSelected) return true;
                Event.current.Use();
                return false;
            }
        }

        [HarmonyPatch(typeof(Caravan_PathFollower), nameof(Caravan_PathFollower.StartPath))]
        static class WorldTravel
        {
            static bool Prefix(Caravan ___caravan, ref bool __result)
            {
                if (!Off || !___caravan.IsPlayerControlled) return true;
                __result = false;
                return false;
            }
        }
    }
}
