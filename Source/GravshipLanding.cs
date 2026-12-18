using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Odyssey gravships on the planet surface land in the open world: in the window that already holds the target
    /// tile, or in a new one built there. Vanilla would make a separate tile map. Other layers (orbit) stay vanilla.
    /// </summary>
    static class GravshipLanding
    {
        static bool OnSurface(Gravship gravship) => gravship.destinationTile.Valid && gravship.destinationTile.Layer == Find.WorldGrid.Surface;

        // Mirrors GravshipUtility.ArriveExistingMap with the open-world map and landing cell. False: let vanilla land it.
        static bool Arrive(Gravship gravship)
        {
            var cell = OpenWorldCaravan.CellOfTile(gravship.destinationTile);
            var chunk = new IntVec3(GlobalGrid.FloorDiv(cell.x, GlobalGrid.ChunkSize), 0, GlobalGrid.FloorDiv(cell.z, GlobalGrid.ChunkSize));
            var (window, spot) = Windows.PrepareLanding(chunk);
            if (window == null) { Log.Warning($"[OpenWorld] no window for gravship landing at chunk {chunk}; landing on a vanilla map"); return false; }
            Log.Message($"[OpenWorld] gravship {gravship.Label} lands at chunk {chunk} in window map={window.map.uniqueID} cell={spot}");
            var map = window.map;
            Find.GravshipController.landingMap = map;
            var marker = (GravshipLandingMarker)ThingMaker.MakeThing(ThingDefOf.GravshipLandingMarker);
            marker.gravship = gravship;
            marker.CacheCells();
            Find.GravshipController.Notify_LandingAreaConfirmationStarted(marker);
            if (gravship.Spawned) Find.WorldObjects.Remove(gravship);
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                if (Prefs.PauseOnLoad) Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                Current.Game.CurrentMap = map;
                CameraJumper.TryJump(spot, map, CameraJumper.MovementMode.Cut);
                Find.DesignatorManager.Select(Find.GravshipController.MoveDesignator());
            });
            return true;
        }

        [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.ArriveNewMap))]
        static class Patch_ArriveNewMap
        {
            static bool Prefix(Gravship gravship)
            {
                if (!ModsConfig.OdysseyActive || !OnSurface(gravship)) return true;
                return !Arrive(gravship);
            }
        }

        // The tile's map parent can be a window (its tile follows the window centre) or the start settlement.
        [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.ArriveExistingMap))]
        static class Patch_ArriveExistingMap
        {
            static bool Prefix(Gravship gravship)
            {
                if (!ModsConfig.OdysseyActive || !OnSurface(gravship) || !Windows.IsWindow(Find.WorldObjects.MapParentAt(gravship.destinationTile)?.Map)) return true;
                return !Arrive(gravship);
            }
        }

        // Vanilla abandons the map a gravship left without a grav anchor. A window instead keeps whoever stayed behind,
        // and once nobody is left it stores its chunks and closes like any empty window.
        [HarmonyPatch(typeof(GravshipUtility), nameof(GravshipUtility.AbandonMap))]
        static class Patch_AbandonMap
        {
            static bool Prefix(Map map) => !Windows.IsWindow(map);
        }

        /// <summary>A takeoff or landing is drawing on, or will place a ship in, a window: don't close, merge or move windows.</summary>
        public static bool InProgress => ModsConfig.OdysseyActive &&
            (WorldComponent_GravshipController.CutsceneInProgress || Windows.IsWindow(Find.GravshipController?.landingMap));
    }
}
