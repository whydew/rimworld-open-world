using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld.Perf
{
    public static class QuickStart
    {
        public static int Size => GenCommandLine.TryGetCommandLineArg("openWorldSize", out var s) && int.TryParse(s, out int n) ? n : 750;
        public static string Seed => GenCommandLine.TryGetCommandLineArg("openWorldSeed", out var s) ? s : "openworld";
        // Planet coverage for quick starts; rarer biomes (modded caverns) may need a larger world than the default 30%.
        static float Coverage(float fallback) => GenCommandLine.TryGetCommandLineArg("openWorldCoverage", out var s) && float.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : fallback;
        public static string Biome => GenCommandLine.TryGetCommandLineArg("openWorldBiome", out var s) ? s : null;

        public static void Setup(System.Action selectStart = null)
        {
            Current.ProgramState = ProgramState.Entry;
            Game.ClearCaches();
            Current.Game = new Game();
            Current.Game.InitData = new GameInitData();
            // Odyssey's gravship start: its scenario parts add the orbit layer and force the start tile there.
            bool gravship = GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out var startMode) && startMode == "gravship";
            Current.Game.Scenario = gravship ? DefDatabase<ScenarioDef>.GetNamed("TheGravship").scenario : ScenarioDefOf.Crashlanded.scenario;
            Find.Scenario.PreConfigure();
            Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
            Current.Game.World = WorldGenerator.GenerateWorld(Coverage(selectStart == null ? 0.3f : 1f), Seed, OverallRainfall.Normal,
                OverallTemperature.Normal, OverallPopulation.Normal, LandmarkDensity.Normal);
            if (!gravship) Find.GameInitData.ChooseRandomStartingTile();
            Find.GameInitData.mapSize = Size;
            if (selectStart != null) selectStart();
            else if (Biome != null && !gravship)
            {
                bool found = false;
                var grid = Find.WorldGrid;
                for (int i = 0; i < grid.TilesCount; i++)
                    if (grid[i].PrimaryBiome?.defName == Biome && TileFinder.IsValidTileForNewSettlement(i))
                    {
                        Find.GameInitData.startingTile = i;
                        TestLog.Trace($"[OWTEST] INFO: start tile {i} forced to biome {Biome}");
                        found = true;
                        break;
                    }
                // Geological Landforms allows settling modded cavern biomes (impassable tiles) only from the player's tile picker.
                for (int i = 0; i < grid.TilesCount && !found; i++)
                    if (grid[i].PrimaryBiome?.defName == Biome && !Find.WorldObjects.AnyWorldObjectAt(i))
                    {
                        Find.GameInitData.startingTile = i;
                        TestLog.Trace($"[OWTEST] INFO: start tile {i} forced to biome {Biome} (not settleable from code; hilliness {grid[i].hilliness})");
                        found = true;
                    }
                if (!found) TestLog.Trace($"[OWTEST] INFO: no {Biome} tile; keeping the random start");
            }
            // Start on a landmark of this def, so the start window builds it (repro for landmark-start bugs). Overrides -openWorldBiome.
            if (selectStart == null && GenCommandLine.TryGetCommandLineArg("openWorldStartLandmark", out var landmarkDef))
            {
                var tile = Find.World.landmarks?.landmarks.Where(p => p.Value.def.defName == landmarkDef && p.Key.Layer == Find.WorldGrid.Surface &&
                    TileFinder.IsValidTileForNewSettlement(p.Key)).Select(p => p.Key.tileId).OrderBy(t => t).DefaultIfEmpty(-1).First() ?? -1;
                if (tile >= 0) Find.GameInitData.startingTile = tile;
                TestLog.Trace($"[OWTEST] INFO: start landmark {landmarkDef} tile={tile}");
            }
            // A real (non-quick) start: colonists arrive in falling drop pods instead of instantly.
            Find.GameInitData.startedFromEntry = GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out var mode) && mode == "droppods";
            Find.Scenario.PostIdeoChosen();
            TestLog.Trace($"[OWTEST] INFO: quickstart seed={Seed} biome={Biome ?? "random"} tile={Find.GameInitData.startingTile} size={Size}");
        }
    }
}
