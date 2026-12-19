using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// A quest shuttle flying to a surface ancient complex (Ideology's relic mission) lands in the open world next to the
    /// site's chunks. Vanilla would generate a separate site map.
    /// A shuttle flying to a window (the return trip home) lands wherever that window's world object is now.
    /// </summary>
    [HarmonyPatch(typeof(TransportersArrivalAction_TransportShip), nameof(TransportersArrivalAction_TransportShip.Arrived))]
    static class ShuttleLanding
    {
        static bool Prefix(TransportersArrivalAction_TransportShip __instance, List<ActiveTransporterInfo> transporters, ref PlanetTile tile)
        {
            // A window's world object follows its group, so the tile picked at departure can be stale. Vanilla then
            // finds no map there and fails.
            if (__instance.mapParent is MapParent destination && destination.HasMap && Windows.IsWindow(destination.Map)) tile = destination.Tile;
            var ship = __instance.transportShip;
            // Only ancient complexes: other shuttle missions (Royalty's bandit camp) end on signals that need a site map.
            if (!(__instance.mapParent is Site site) || site.Destroyed || site.HasMap || tile.Layer != Find.WorldGrid.Surface ||
                ship == null || ship.Disposed || !site.parts.Any(p => p.def.Worker is SitePartWorker_AncientComplex)) return true;
            // The site's chunks must be built already or buildable on arrival.
            if (!ChunkStore.Current.Sites.Any(r => r.Id == site.ID) && Landmarks.Area(tile).Any(Landmarks.Generated)) return true;
            // The chunk south of the site centre: inside its 5x5 area, beside the complex rather than on it.
            var (window, spot) = Windows.PrepareLanding(Destinations.Address(tile) + IntVec3.South * 2);
            if (window == null) { Log.Warning($"[OpenWorld] no window for shuttle landing at site {site.ID}; landing on a vanilla map"); return true; }
            var map = window.map;
            if (!DropCellFinder.TryFindDropSpotNear(spot, map, out var cell, false, false, 20, false, ship.shipThing.def.size)) cell = spot;
            // Mirrors the rest of TransportersArrivalAction_TransportShip.Arrived with the window as the ship's map.
            transporters[0].innerContainer.Remove(ship.shipThing);
            ship.TransporterComp.innerContainer.TryAddRangeOrTransfer(transporters[0].innerContainer, canMergeWithExistingStacks: true, destroyLeftover: true);
            ship.ArriveAt(cell, map.Parent);
            if (ship.shipThing.TryGetComp<CompShuttle>()?.Props.shipDef?.playerShuttle == true)
            {
                var unload = (ShipJob_Unload)ShipJobMaker.MakeShipJob(ShipJobDefOf.Unload);
                unload.dropMode = TransportShipDropMode.PawnsOnly;
                ship.AddJob(unload);
            }
            Messages.Message("MessageShuttleArrived".Translate(), new LookTargets(cell, map), MessageTypeDefOf.TaskCompletion);
            return false;
        }
    }
}
