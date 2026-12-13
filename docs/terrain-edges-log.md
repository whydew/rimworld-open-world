# Terrain edges log

- 2026-12-13: Straight water/mud edges were world-tile Voronoi borders between biomes (e.g. TropicalSwamp patches vs TropicalRainforest), with only ±4-cell white dither. `ChunkGenerator.Warped` now picks the tile through a smooth 3-octave warp (±~78 cells max), and `GlobalGrid.CellsToBorder` fades terrain patches out over 30 cells towards a different-biome tile. The white dither was dropped because it checkered the two tiles' rock types (Marble/Sandstone).
- Evidence: `Tools/selftest.ps1 -Mode gen -Biome TropicalSwamp` passes 251/0/0; new `owtest_gen_biome_border.png` compared in `maintenance/2026-12-13/terrain-edges/{before,after3}/gen/`. mapGenS 6.89 → 7.13 s (+3.5%). Expedition benchmark not run (not a merge or perf task).
- Stored chunks keep their old terrain; only newly generated chunks use the new borders.
