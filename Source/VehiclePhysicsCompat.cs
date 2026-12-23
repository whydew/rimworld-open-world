using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    // Vehicle Physics drives vehicles itself, with its own order targeter and routes, and knows nothing of either edge: a
    // pose past the map edge doesn't fit, the step over it looks like an order to the far side, and its routes cross the
    // wrap edge. In a window, Vehicle Framework's targeter and follower take orders and drive, as without it.
    static class VehiclePhysicsCompat
    {
        static AccessTools.FieldRef<bool> freePose, multiPose;

        internal static void Install(Harmony harmony)
        {
            if (!ModsConfig.IsActive("ch4acko3.vehiclephysics")) return;
            var engine = AccessTools.TypeByName("CH4AcKO3.VehicleTurretStabilizer.VehiclePhysicsEngine");
            var ui = AccessTools.TypeByName("CH4AcKO3.VehicleTurretStabilizer.VehicleOrderUI");
            var controller = AccessTools.TypeByName("Vehicles.VehicleOrientationController");
            var defer = AccessTools.Method(engine, "ShouldDeferToVanillaVf");
            var init = AccessTools.Method(controller, "Init");
            if (defer == null || init == null || AccessTools.Field(ui, "freePoseActive") == null || AccessTools.Field(ui, "multiPoseActive") == null)
            {
                Log.Warning("[OpenWorld] Unrecognized Vehicle Physics. Vehicles can't cross the map edge.");
                return;
            }
            freePose = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(ui, "freePoseActive"));
            multiPose = AccessTools.StaticFieldRefAccess<bool>(AccessTools.Field(ui, "multiPoseActive"));
            harmony.Patch(defer, postfix: new HarmonyMethod(typeof(VehiclePhysicsCompat), nameof(Drive)));
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(VehiclePhysicsCompat), nameof(Target)) { priority = Priority.Last });
        }

        static bool InWindow(Pawn vehicle) => CylinderRender.ActiveWindow(vehicle?.Map) is { Fixed: false };

        static void Drive(Pawn vehicle, ref bool __result) => __result |= InWindow(vehicle);

        static void Target(IEnumerable<Pawn> vehicles)
        {
            if (vehicles.Any(InWindow)) freePose() = multiPose() = false;
        }
    }
}
