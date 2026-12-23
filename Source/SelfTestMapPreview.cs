using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Map Preview would draw the vanilla map of a selected surface tile, which Open World never generates.
        public static IEnumerable<Func<bool>> MapPreview()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            if (!SelfTest.Check(ModsConfig.IsActive("m00nl1ght.mappreview"), "mappreview: Map Preview active")) yield break;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Windows.All.Single();
            var neighbours = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(w.map.Tile, neighbours);
            PlanetLayer.Selected = Find.WorldGrid.Surface;
            Find.World.renderer.wantedMode = WorldRenderMode.Planet;
            Find.WorldCameraDriver.JumpTo(w.map.Tile);
            Find.WorldSelector.ClearSelection();
            // It opens on a selection made after the world map shows.
            yield return Frames(30);
            Find.WorldSelector.SelectedTile = neighbours[0];
            yield return Seconds(5);
            ScreenshotTaker.TakeNonSteamShot("owtest_mappreview_world");
            yield return Frames(20);
            var open = Find.WindowStack.Windows.Select(x => x.GetType().FullName).ToList();
            SelfTest.Check(open.Contains(MapPreviewCompat.Toolbar) && !open.Contains("MapPreview.MapPreviewWindow"),
                $"mappreview: a surface tile opens no vanilla map preview (windows {string.Join(",", open)})");
            Find.World.renderer.wantedMode = WorldRenderMode.None;
            yield return Frames(20);
        }
    }
}
