using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld.Perf
{
    public static class QuickStart
    {
        public static int Size => GenCommandLine.TryGetCommandLineArg("openWorldSize", out var s) && int.TryParse(s, out int n) ? n : 750;
        public static string Seed => GenCommandLine.TryGetCommandLineArg("openWorldSeed", out var s) ? s : "openworld";
        public static string Biome => GenCommandLine.TryGetCommandLineArg("openWorldBiome", out var s) ? s : null;

        public static void Setup(System.Action selectStart = null)
        {
            Current.ProgramState = ProgramState.Entry;
            Game.ClearCaches();
            Current.Game = new Game();
            Current.Game.InitData = new GameInitData();
            Current.Game.Scenario = ScenarioDefOf.Crashlanded.scenario;
            Find.Scenario.PreConfigure();
            Current.Game.storyteller = new Storyteller(StorytellerDefOf.Cassandra, DifficultyDefOf.Rough);
            Current.Game.World = WorldGenerator.GenerateWorld(selectStart == null ? 0.3f : 1f, Seed, OverallRainfall.Normal,
                OverallTemperature.Normal, OverallPopulation.Normal, LandmarkDensity.Normal);
            Find.GameInitData.ChooseRandomStartingTile();
            Find.GameInitData.mapSize = Size;
            if (selectStart != null) selectStart();
            else if (Biome != null)
            {
                bool found = false;
                var grid = Find.WorldGrid;
                for (int i = 0; i < grid.TilesCount; i++)
                    if (grid[i].PrimaryBiome?.defName == Biome && TileFinder.IsValidTileForNewSettlement(i))
                    {
                        Find.GameInitData.startingTile = i;
                        Log.Message($"[OWTEST] INFO: start tile {i} forced to biome {Biome}");
                        found = true;
                        break;
                    }
                if (!found) Log.Message($"[OWTEST] INFO: no settleable {Biome} tile; keeping the random start");
            }
            // A real (non-quick) start: colonists arrive in falling drop pods instead of instantly.
            Find.GameInitData.startedFromEntry = GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out var mode) && mode == "droppods";
            Find.Scenario.PostIdeoChosen();
            Log.Message($"[OWTEST] INFO: quickstart seed={Seed} biome={Biome ?? "random"} tile={Find.GameInitData.startingTile} size={Size}");
        }
    }
}
