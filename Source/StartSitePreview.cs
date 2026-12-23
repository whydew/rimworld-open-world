using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    [HarmonyPatch(typeof(Page_SelectStartingSite), nameof(Page_SelectStartingSite.ExtraOnGUI))]
    internal static class StartSitePreview
    {
        static readonly ConditionalWeakTable<Page_SelectStartingSite, Selection> selections = new();

        sealed class Selection
        {
            public WorldGrid Grid;
            public PlanetTile Tile = PlanetTile.Invalid;
            public string Details = "Select a surface tile to preview nearby travel.";
        }

        static void Postfix(Page_SelectStartingSite __instance)
        {
            if (Event.current.type != EventType.Repaint || Find.World?.grid?.Surface == null) return;
            var selection = selections.GetValue(__instance, _ => new Selection());
            var tile = Find.WorldInterface.SelectedTile;
            if (!tile.Valid && Find.WorldSelector.FirstSelectedObject is WorldObject selected)
                tile = selected.Tile;

            var (columns, rows) = GlobalGrid.ChunkDimensions(Find.WorldGrid.TilesCount);
            int size = GlobalGrid.ChunkSize;
            int circumference = columns * size, latitude = rows * size;
            int nonPolarRows = GlobalGrid.NorthPoleRowFor(rows) - GlobalGrid.SouthPoleRowFor(rows) + 1;
            if (selection.Grid != Find.WorldGrid || selection.Tile != tile)
            {
                selection.Grid = Find.WorldGrid;
                selection.Tile = tile;
                selection.Details = DescribeTile(tile, circumference, latitude);
            }

            int slots = Window.SettingSlots, width = slots * size;
            string body = $"World coverage {Find.World.info.planetCoverage:P0} · {Find.WorldGrid.TilesCount:N0} vanilla tiles\n"
                + $"Open World spans {circumference:N0} cells around and {nonPolarRows * size:N0} between polar limits.\n"
                + $"One vanilla tile spans about {GlobalGrid.CellsPerTile} cells (\u2248{GlobalGrid.CellsPerTile / size} chunks) at the equator. "
                + "Higher coverage increases the world span. Render distance controls the area loaded at once.\n\n"
                + selection.Details + "\n\n"
                + $"Start window {width} × {width} cells · {slots * slots} chunk slots\n"
                + PerformanceUi.MemoryLabel(slots);
            using var text = new TextBlock(GameFont.Small);
            float panelWidth = Mathf.Min(386, UI.screenWidth - 24);
            float height = Text.CalcHeight(body, panelWidth - 24);
            // Below Map Preview's toolbar, which stays open in the same corner.
            float top = 44;
            foreach (var window in Find.WindowStack.Windows)
                if (window.GetType().FullName == MapPreviewCompat.Toolbar) top = Mathf.Max(top, window.windowRect.yMax + 8);
            var panel = new Rect(UI.screenWidth - panelWidth - 12, top, panelWidth, 46 + height);
            Widgets.DrawWindowBackground(panel);
            Widgets.Label(new Rect(panel.x + 12, panel.y + 9, panel.width - 24, 24), "Open World start preview");
            Widgets.Label(new Rect(panel.x + 12, panel.y + 34, panel.width - 24, height), body);
        }

        internal static string DescribeTile(PlanetTile tile, int circumference, int latitude)
        {
            if (!tile.Valid) return "Select a surface tile to preview nearby travel.";
            if (tile.Layer != Find.WorldGrid.Surface) return "Open World starts on the planet surface.";
            if (Find.World.Impassable(tile)) return "Select a passable tile to preview nearby travel.";

            Vector2 Cell(PlanetTile t)
            {
                var ll = Find.WorldGrid.LongLatOf(t);
                return GlobalGrid.CellOfLongLat(ll.x, ll.y, circumference, latitude);
            }

            var origin = Cell(tile);
            int size = GlobalGrid.ChunkSize;
            int south = GlobalGrid.SouthPoleRowFor(latitude / size);
            int north = GlobalGrid.NorthPoleRowFor(latitude / size);
            bool WithinPolarLimits(Vector2 cell) => cell.y >= south * size && cell.y < (north + 1) * size;
            if (!WithinPolarLimits(origin)) return "This tile is beyond the Open World polar limits.";

            var neighbors = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(tile, neighbors);
            float min = float.PositiveInfinity, max = 0;
            foreach (var neighbor in neighbors)
            {
                if (Find.World.Impassable(neighbor)) continue;
                Vector2 next = Cell(neighbor);
                if (!WithinPolarLimits(next)) continue;
                float distance = WrappedDistance(origin, next, circumference);
                min = Math.Min(min, distance);
                max = Math.Max(max, distance);
            }
            string nearby = max > 0
                ? $"Adjacent land tiles are {min:N0}–{max:N0} cells away (centre to centre)."
                : "No adjacent passable tiles within the polar limits.";

            Settlement nearest = null;
            float nearestDistance = float.PositiveInfinity;
            var destination = Vector2.zero;
            foreach (var settlement in Find.WorldObjects.Settlements)
            {
                if (settlement.Destroyed || settlement.Faction == null || settlement.Faction == Faction.OfPlayer
                    || !settlement.Tile.Valid || settlement.Tile.Layer != tile.Layer) continue;
                Vector2 center = Cell(settlement.Tile);
                if (!WithinPolarLimits(center)) continue;
                float distance = WrappedDistance(origin, center, circumference);
                if (distance >= nearestDistance || !Find.WorldReachability.CanReach(tile, settlement.Tile)) continue;
                nearest = settlement;
                nearestDistance = distance;
                int row = Mathf.FloorToInt(center.y / size);
                int arrivalRow = row == south ? row + 1 : row - 1;
                destination = new Vector2((Mathf.FloorToInt(center.x / size) + .5f) * size, (arrivalRow + .5f) * size);
            }
            if (nearest == null) return nearby + "\nNo reachable settlements.";

            string summary = nearby + $"\nNearest reachable settlement: {nearest.Label} ({nearestDistance:N0} cells direct).";
            using var path = tile.Layer.Pather.FindPath(tile, nearest.Tile, null);
            if (!path.Found) return summary + "\nNo overland route found.";

            float routeCells = 0;
            Vector2 previous = origin;
            for (int i = 0; i < path.NodesLeftCount; i++)
            {
                Vector2 next = Cell(path.Peek(i));
                next.y = Mathf.Clamp(next.y, south * size + 10, (north + 1) * size - 10);
                routeCells += WrappedDistance(previous, next, circumference);
                previous = next;
            }
            routeCells = OpenWorldCaravan.RemainingArrivalCells(
                routeCells + WrappedDistance(previous, destination, circumference), settlement: true);
            int ticks = TypicalTravelTicks(routeCells);
            return summary + $"\nOn foot: ~{routeCells:N0} route cells, about {ticks.ToStringTicksToPeriod()} for a baseline human with night rest.";
        }

        internal static float WrappedDistance(Vector2 from, Vector2 to, int circumference)
        {
            float half = circumference / 2f;
            float dx = Mathf.Repeat(to.x - from.x + half, circumference) - half;
            float dz = to.y - from.y;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }

        internal static int TypicalTravelTicks(float cells)
        {
            const float humanCellsPerSecond = 4.6f;
            const float detourMultiplier = 1.3f; // Same allowance as the caravan's initial ETA.
            float awake = (CaravanNightRestUtility.RestStartHour - CaravanNightRestUtility.WakeUpHour) / 24f;
            return Mathf.RoundToInt(cells * (60f / humanCellsPerSecond) * detourMultiplier / awake);
        }
    }
}
