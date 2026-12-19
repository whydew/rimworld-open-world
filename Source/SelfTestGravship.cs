using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Odyssey's "The Gravship" scenario (Workshop reports, 2026-12-17): the game starts at the orbital relay, and a
    /// gravship landing on the surface enters the open world, also when it takes off from a window.
    /// </summary>
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Gravship()
        {
            yield return () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            foreach (var dialog in Find.WindowStack.Windows.Where(d => d.forcePause).ToList()) dialog.Close(false); // scenario intro
            yield return Frames(30);
            var relay = Find.CurrentMap;
            SelfTest.Check(!Windows.IsWindow(relay) && relay.Tile.Layer != Find.WorldGrid.Surface && Windows.All.Count == 0,
                $"gravship: start map is the vanilla orbital relay (layer={relay.Tile.Layer}, generator={relay.generatorDef?.defName}, windows={Windows.All.Count})");
            var panels = DefDatabase<ThingDef>.GetNamed("GravlitePanel");
            int scatteredPanels = relay.listerThings.ThingsOfDef(panels).Sum(thing => thing.stackCount);
            SelfTest.Check(scatteredPanels >= 400, $"gravship: orbital relay has the scenario's gravlite panels ({scatteredPanels})");
            var engine = relay.listerThings.AllThings.OfType<Building_GravEngine>().FirstOrDefault();
            if (!SelfTest.Check(engine != null, "gravship: the start map has a grav engine")) yield break;

            var first = TileFinder.RandomStartingTile();
            foreach (var w in Fly(engine, first, "orbit")) yield return w;
            var landed = engine.Map?.GetComponent<Window>();
            if (!SelfTest.Check(landed != null && Windows.IsWindow(landed.map), "gravship: the ship from orbit landed in an open-world window")) yield break;
            var firstChunk = Windows.Chunk(landed, engine);

            // A tile far enough away that its chunk lies outside the first window.
            var grid = Find.WorldGrid;
            var second = Enumerable.Range(0, grid.Surface.TilesCount).Select(i => new PlanetTile(i, grid.Surface))
                .Where(t => TileFinder.IsValidTileForNewSettlement(t) && Find.WorldGrid.ApproxDistanceInTiles(first, t) is float d && d > 8 && d < 15)
                .DefaultIfEmpty(PlanetTile.Invalid).First();
            if (!SelfTest.Check(second.Valid, "gravship: found a second surface tile 8-15 tiles away")) yield break;
            foreach (var w in Fly(engine, second, "window")) yield return w;
            var hop = engine.Map?.GetComponent<Window>();
            SelfTest.Check(hop != null && Windows.IsWindow(hop.map), "gravship: the ship from a window landed in an open-world window");
            yield return Seconds(3);
            SelfTest.Check(!Windows.All.Contains(landed) && ChunkStore.Current.HasSnapshot(firstChunk.x, firstChunk.z),
                $"gravship: the emptied departure window closed and stored chunk {firstChunk}");
            string errors = Windows.CheckOwnership();
            SelfTest.Check(errors.Length == 0, "gravship: ownership " + (errors.Length == 0 ? "OK" : errors));
            SelfTest.Check(SelfTest.Errors == 0, $"gravship: zero red errors ({SelfTest.Errors})");
        }

        // Board the crew, take off to the tile, confirm the landing at the first valid spot, wait until the ship stands.
        static IEnumerable<Func<bool>> Fly(Building_GravEngine engine, PlanetTile target, string from)
        {
            var map = engine.Map;
            var board = engine.ValidSubstructure.Where(c => c.Standable(map) && c.GetFirstPawn(map) == null).ToList();
            var crew = map.mapPawns.FreeColonistsSpawned.ToList();
            for (int i = 0; i < crew.Count; i++)
                if (!engine.OnValidSubstructure(crew[i])) { crew[i].DeSpawn(); GenSpawn.Spawn(crew[i], board[i], map); }
            // The launch ritual normally records this; landing reads it for the crash-outcome roll.
            engine.launchInfo = new LaunchInfo { pilot = crew[0], quality = 1f };
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            Find.GravshipController.InitiateTakeoff(engine, target);
            yield return () => !WorldComponent_GravshipController.CutsceneInProgress && Find.WorldObjects.AllWorldObjects.OfType<Gravship>().Any();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            var controller = Find.GravshipController;
            yield return () => controller.LandingAreaConfirmationInProgress;
            var landing = controller.landingMap;
            SelfTest.Check(Windows.IsWindow(landing) && Find.CurrentMap == landing,
                $"gravship: from {from}, landing confirmation opens on an open-world window (map={landing?.uniqueID})");
            yield return Frames(10);
            var designator = controller.MoveDesignator();
            var marker = Traverse.Create(controller).Field("landingMarker").GetValue<GravshipLandingMarker>();
            var root = Find.CameraDriver.MapPosition;
            var spot = GenRadial.RadialCellsAround(root, 40, true).Where(c => c.InBounds(landing) && designator.CanDesignateCell(c).Accepted).DefaultIfEmpty(IntVec3.Invalid).First();
            if (!SelfTest.Check(spot.IsValid,
                $"gravship: from {from}, a valid landing spot is visible near the camera ({spot})")) yield break;
            designator.DesignateSingleCell(spot);
            marker.BeginLanding(controller); // as the Confirm button does
            Traverse.Create(controller).Field("landingMarker").SetValue(null);
            yield return () => !WorldComponent_GravshipController.CutsceneInProgress && engine.Spawned;
            yield return Frames(30);
            var crewHere = engine.Map.mapPawns.FreeColonistsSpawned.Count;
            SelfTest.Check(engine.Map == landing && crewHere >= 3 && !landing.fogGrid.IsFogged(engine.Position),
                $"gravship: from {from}, ship and {crewHere} colonists stand in window map={landing.uniqueID}");
        }
    }
}
