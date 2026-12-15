# Biomes! Caverns compatibility

Steam comment (2026-12-13): "doesnt work with biomes! caverns".

## Cause

Caverns' three biomes (fungal forest, crystal caverns, earthen depths) sit on impassable mountain tiles and are drawn by Geological Landforms map-gen graphs. Open World paints its own chunks from the biome def and ignores those graphs, so a cavern tile came out as solid mountain. The start window then fell back to clearing a 17x17 box: the colonists were sealed in rock (`maintenance/2026-12-14/biomes-caverns/run4-gen/gen/owtest_gen_overview.png`).

## Fix

- `ChunkGenerator.IsCavern` reads Caverns' `BiomesMap.isCavern` by reflection, so the mod stays optional.
- Cavern cells use `CavernElevation`: solid rock except chambers and crossing tunnels, from the same globally sampled noise as the rest of the terrain, so they are seamless and deterministic across chunks.
- Every cavern cell gets Caverns' own ceiling, `BMT_RockRoofStable`, which its drop pod, scanner and room patches recognise. Wild plants (including the biome's cave plants) and animals spawn under it.
- `Window` start: with no open sky in the centre chunk, land on the nearest standable cell instead of carving a sealed box.
- Ore lumps no longer leave rough-hewn floor when a chunk is regenerated live, so live regeneration now matches first generation. This also fixed the `gen` hash check on other starts.
- Test support: `selftest.ps1 -ExtraMods`, `-openWorldCoverage=<0..1>` (through `OW_EXTRA_ARGS`), forced-biome starts on cavern tiles, and a `FogFrontier` that ignores pairs across the invisible wrap edge, where unconnected caves meet.

## Evidence

Repro setup: Biomes! Framework, Core and Caverns from `biomes-team` on GitHub, plus Geological Landforms v1.8.1, linked into `RimWorld\Mods` as temporary `_owtest_*` junctions.

`$env:OW_EXTRA_ARGS='-openWorldCoverage=1'; Tools\selftest.ps1 -Mode <m> -NoPerf -Biome <BMT_...> -ExtraMods "BiomesTeam.CoreFramework,BiomesTeam.BiomesCore,m00nl1ght.GeologicalLandforms,BiomesTeam.BiomesCaverns"`

| Run | Result |
|---|---|
| `gen` fungal forest / crystal caverns / earthen depths | all checks pass except "no errors logged". The only errors are Caverns' own two startup `BMT_PackedSand` config errors. |
| `recycle` fungal forest | 177 passed; only the two Caverns config errors |
| `loader` fungal forest (save/load) | 82 passed; same two errors |
| `chunks` fungal forest | its straight 11-chunk walk stalls against cavern rock, so the marked-chunk fixture never unloads (fixture limit, as a mountain start would have). All recycle checks it reached passed. |
| vanilla `gen,chunks,recycle,loader,stream` | 147/503/178/83/33 passed, 0 failed, 0 errors |
| vanilla `seam`, `fidelity` | 32 / 137 passed, 0 failed, 0 errors |

Logs and screenshots: `maintenance/2026-12-14/biomes-caverns/run*`.

## Not fixed here (pre-existing, not Caverns-specific)

- A start window that builds a landmark (seen next to Ancient Ruins on tile 21380, `run1-gen`) creates sections on the map-gen thread. `SectionLayer_Gas` then loads its textures off the main thread: three red errors, and gas renders untextured for the session.
- The same run hit the known multi-cell gap: `Table2x4` restored out of bounds from a chunk snapshot.
- Caverns' own `BMT_PackedSand` config error is in Caverns.
- Earthen depths shows a one-cell red-tinted column with a lighting step, most likely magma glow at the invisible wrap edge (`run19-final-BMT_EarthenDepths/gen/owtest_gen_overview.png`). It's cosmetic and part of the known wrap-seam rendering gap.
- Debug runs (`run7`, `run12`, `run13`) and the cloned mods were deleted after use; the mod junctions in `RimWorld\Mods` were removed.
