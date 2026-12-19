using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    /// <summary>World-screen list of discovered destinations, nearest travelling group first.</summary>
    static class Places
    {
        internal static List<FloatMenuOption> Options()
        {
            Destinations.Current.Ensure();
            var groups = Windows.All.Where(w => !w.Idle && w.Group.Count > 0).Select(w => w.Center).ToList();
            int Chunks(Destination d) => groups.Count == 0 ? 0 : groups.Min(c => Windows.Distance(c, d.Chunk));
            var markers = WorldMapUi.Current.places.Where(p => !p.Retired).Select(p => new Destination
            {
                Name = p.Name, Chunk = p.Chunk, Tile = p.TileId >= 0 ? p.TileId : GlobalGrid.Current.TileAtChunk(p.Chunk.x, p.Chunk.z)
            });
            var options = Destinations.Current.Entries.Where(d => d.Discovered).Concat(markers)
                .Select(d => (place: d, chunks: Chunks(d))).OrderBy(p => p.chunks).ThenBy(p => p.place.Name)
                .Select(p => new FloatMenuOption($"{p.place.Name}  ({p.chunks} {(p.chunks == 1 ? "chunk" : "chunks")} away)", () => Show(p.place)))
                .ToList();
            if (options.Count == 0) options.Add(new FloatMenuOption("No discovered places yet", null));
            return options;
        }

        static void Show(Destination d)
        {
            if (d.Settlement is { Destroyed: false } settlement) CameraJumper.TryJumpAndSelect(settlement);
            else CameraJumper.TryJump(new GlobalTargetInfo(new PlanetTile(d.Tile, Find.WorldGrid.Surface)));
        }

        [HarmonyPatch(typeof(PlaySettings), nameof(PlaySettings.DoPlaySettingsGlobalControls))]
        static class Button
        {
            static void Postfix(WidgetRow row, bool worldView)
            {
                if (worldView && Windows.All.Count > 0 && row.ButtonIcon(TexButton.ShowImportantLocations, "Discovered places, nearest first. Click one to look at it."))
                    Find.WindowStack.Add(new FloatMenu(Options()));
            }
        }
    }
}
