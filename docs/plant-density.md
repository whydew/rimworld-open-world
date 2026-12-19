# Wild plant density by biome

Measured 2026-12-18, seed `openworld`, 550² maps. The aim was to see whether Open World's chunk generator places as many wild plants as vanilla map generation in every main biome, not only in TemperateForest where `VanillaSaturation = 0.763` was calibrated (Milestone 11).

## Method

- With `-openWorldPlantCensus`, `Source/Perf/PlantCensus.cs` logs one `[OWTEST] INFO: plants census=…` line per biome right after map generation, from both the `baseline` mode (vanilla map, `OpenWorldBaseline` mod) and the `gen` mode (our start window). It is off by default, so it never runs inside a baseline perf measurement.
- It counts **clear cells only**: fertile, unroofed and with no edifice. That excludes rock, water, caves and buildings, whose share differs between the two generators. Our settlement chunks are skipped, since their base area gets no wild plants.
- **Cover** is plants per clear cell. **Ratio** is plants divided by vanilla's desired count, `Σ min(fertility² × biome.plantDensity × tile.PlantDensityFactor, 1)`. A vanilla map is one tile, while our window spans 7–57 tiles with different density factors, so the ratio is the fair comparison. Cover is shown for reference.
- Our cells are grouped by the tile the generator used for each cell, warped near tile borders. Grouping by chunk tile instead put border cells in the wrong biome.
- Runs: `OW_EXTRA_ARGS=-openWorldPlantCensus` and `Tools/selftest.ps1 -Modes baseline,gen -Biome <B> -Size 550`. All biomes except TemperateForest also added `-openWorldCoverage=1`, so that every Odyssey biome has a start tile. Both modes of a biome always use the same world. Logs are kept under the git-ignored `maintenance/2026-12-18/plant-density/`.

## Results

"Off" is our ratio against vanilla's. The 1.0 plan's rule was: add a per-biome factor only where a biome is off by more than ±15%.

| Biome | Vanilla cover | Vanilla ratio | Ours cover | Ours ratio | Off | Action |
|---|---|---|---|---|---|---|
| TemperateForest | 0.497 | 0.775 | 0.486 | 0.766 | −1% | — |
| BorealForest | 0.309 | 0.780 | 0.286 | 0.762 | −2% | — |
| Tundra | 0.158 | 0.839 | 0.140 | 0.764 | −9% | — |
| AridShrubland | 0.131 | 0.891 | 0.117 | 0.766 | −14% | — |
| Desert | 0.0066 | 0.979 | 0.0031 | 0.765 | −22% | factor 0.976 → ours 0.0040 / **0.978 (−0.1%)** |
| TropicalRainforest | 0.652 | 0.752 | 0.657 | 0.761 | +1% | — |
| Grasslands (Odyssey) | 0.721 | 0.748 | 0.730 | 0.771 | +3% | — |
| GlacialPlain (Odyssey) | 0.307 | 0.880 | 0.199 | 0.764 | −13% | — (ours: only 3,461 clear cells) |
| Glowforest (Odyssey) | 0.802 | 0.921 | 0.843 | 0.928 | +1% | — |
| LavaField (Odyssey) | 0.386 | 0.841 | 0.328 | 0.753 | −10% | — |
| Scarlands (Odyssey) | 0.078 | 0.945 | 0.049 | 0.760 | −20% | factor 0.949 → ours 0.061 / **0.951 (+0.6%)** |

Every listed run finished with zero errors. The only failures were three lava-light checks in Glowforest's `gen` run, which are a test-fixture issue (#90) unrelated to plants.

## Why the ratios differ

- Ours is about 0.763 everywhere by construction: per cell, `fertility² × density × factor × 0.763`. Glowforest is higher because rich soil there reaches the per-cell cap of 1.
- Vanilla (`GenStep_Plants` → `WildPlantSpawner.CheckSpawnWildPlantAt`) places a plant on each visited cell until the area within radius 20 is saturated. That weights a cell by its own fertility times its neighbourhood's, not by its own fertility². So sparse biomes and low-fertility ground (gravel, sand, Scarlands megastructure) end up relatively fuller than in our fertility²-weighted chunks, and vanilla's ratio rises from about 0.75 in dense forests to about 0.9 in sparse biomes.
- Desert (and ExtremeDesert) set `wildPlantsCareAboutLocalFertility = false`, so vanilla saturates on the whole map (ratio about 0.98).

## Known differences that remain

- The match is against vanilla's fertility-based target. Visible cover, plants per clear cell, is still lower where our terrain mix is less fertile than vanilla's map: Desert 0.0040 vs 0.0066, Scarlands 0.061 vs 0.078, GlacialPlain 0.199 vs 0.307 and LavaField 0.328 vs 0.386. Our Desert window, for example, is 3% soil against vanilla's 8%.
- Each factor comes from one vanilla map, one seed and one tile. Vanilla's ratio depends on how mixed the terrain is, so a factor holds for a mix like the one measured.
- The split by terrain does not match: in Desert, vanilla spreads its few plants over sand while ours put them mostly on soil and gravel. Scarlands megastructure ground gets about a fifth of vanilla's plants, with the difference made up on soil and gravel.
- Not measured: TemperateSwamp, TropicalSwamp, ColdBog, ExtremeDesert, IceSheet and SeaIce (no plants), and modded biomes. They use 0.763. ExtremeDesert saturates on the whole map like Desert, so it is likely about 20% sparse, though at its density of 0.002 that is a handful of plants.
