# Milestone 9: world fidelity — results

## What changed

### Climate follows the window

Vanilla reads all of a map's climate from `map.Tile`: outdoor and seasonal temperature, biome, weather odds, growing season, day length, and tile-mutator weather and ticks. Each window's world object now sits on the tile under the window centre.

| When | What happens |
|---|---|
| A window is built (split, fast travel, a reused idle start shell) | The parent moves to `TileAtChunk(Center)`, or the nearest free tile if another map holds it. |
| A walking group recentres its window (every 2+ chunks) | Same. |
| A save loads | Same, once per window, so older saves catch up. |
| The tile changes | The plant-growth calculator is rebuilt and the mixed-biome grid is dropped. If the primary biome changed, the weather restarts. |

A fixed loader window follows its loader cluster's tile, which never moves. Milestone 4's gap, where a relocated window kept its old climate, is closed.

### Landmark mutators

A tile is about 5 chunks wide, the size of a vanilla 250² map. A landmark's **area** is the 5×5 chunks centred on the chunk that holds its tile centre (`Source/Landmarks.cs`).

The first time any chunk of the area would generate, the area is built as a unit, in sliced loading steps:
1. Build a hidden 250² scratch map whose parent is on the landmark tile.
2. Fill the vanilla elevation and fertility grids from our generator.
3. Run the landmark def's own mutators in `genOrder` through the vanilla hooks. The order is: `Init`, `PostElevationFertility`, our **terrain pass**, `PostTerrain`, our **things pass**, `CriticalStructures`, `NonCriticalStructures`, `PostFog`.
4. Store each fresh chunk as a snapshot. Dispose of the scratch map.

The window then restores those chunks like any stored chunk. Chunks already generated, polar chunks and settlement chunks are left out. The start map builds nearby landmarks before its first generation. `ChunkStore` saves the set of built landmarks. Normal chunk generation is unchanged and byte-identical (`gen` passes).

### Vanilla cost found on the way

When an ocean window closed, Odyssey's `WaterBodyTracker.RemoveCellFromExistingBody` looked for a body's new root cell by scanning every key of its dictionary. That scan also walks slots that earlier removals freed, so each stored chunk was slower than the last: 172 ms rising to 833 ms. On window maps the patch now moves the root to a neighbouring cell of the same body. That relocate fell from 19.5 s (worst step 821 ms) to 6.7 s (worst step 47 ms).

## The `fidelity` self-test

1. **Start.** The parent follows the centre tile, outdoor temperature matches the tile, and the growth calculator uses the tile.
2. **Walk.** The group walks east from the temperate start. Over 5 recentres the tile changed 4 times and the outdoor temperature rose from 4.5 to 11.2 °C.
3. **Fast travel to the most different climate.** The destination was Croilébi Frozen Hills, 44.6 °C colder.
   - The landmark was built: IceDunes, AncientUplink and AnimalLife_Decreased; 20 fresh chunks.
   - The window took that tile's climate, its growth calculator and a valid weather.
4. **Fast travel to the nearest fresh lake landmark.** The destination was Vexavas Lake (Lake plus Stockpile).
   - 25 chunks were built in 230 steps; the worst step was 30 ms.
   - The area holds 15,555 water cells.
   - Screenshot: `owtest_fidelity_landmark.png`.
5. **Save and reload.** The landmark stays built, parent tiles are unchanged, and a refilled landmark chunk is not rebuilt.
6. **Invariants.** Ownership, wrap edge, regions and fog, and job targets are checked after every phase.

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11)

The suite ran every mode except `chunks`. `chunks` runs once in Milestone 12, as decided on 2026-12-11. Every mode passes with zero red errors and stays inside the hitch budget (vanilla's 351 ms).

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s |
|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (file)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** |
| baseline (today) | 2/0 | 357 (run worst) | — | 686 | 1.45 | 64 | 6693 | 113 | 2.4 | 63.5 |
| M8 today (loader) | 105/0 | 186 | recycle | 757 | 0.95 | 18 | 15006 | 304 | 3.0 | 23.8 |
| M8 today (recycle) | 78/0 | 180 | recycle | 670 | 1.33 | 23 | 7192 | 148 | 2.5 | 14.8 |
| fidelity (new) | 404/0 | 180 | relocate | 900 | 0.47 | 18 | 7512 | 293 | 3.1 | 18.7 |
| loader | 105/0 | 209 | recycle | 726 | 1.05 | 18 | 14920 | 304 | 2.9 | 23.8 |
| away | 247/0 | 185 | recycle | 558 | 1.61 | 25 | 7330 | 194 | 2.9 | 17.0 |
| travel | 756/0 | 206 | relocate | 508 | 2.00 | 21 | 10379 | 296 | 2.9 | 22.0 |
| windows | 97/0 | 248 | recycle | 510 | 1.80 | 21 | 11801 | 195 | 2.0 | 17.2 |
| recycle | 78/0 | 179 | recycle | 664 | 1.29 | 47 | 7140 | 148 | 2.4 | 14.8 |
| catchup | 254/0 | 204 | recycle | 653 | 1.53 | 23 | 7325 | 195 | 2.9 | 17.2 |
| seam | 31/0 | — | none | 606 | 1.38 | 30 | 6654 | 112 | 2.2 | 65.7 |
| gen | 249/0 | — | none | 692 | 1.30 | 29 | 7207 | 127 | 2.2 | 14.3 |
| player | 137/0 | 271 | recycle | 419 | 1.44 | 22 | 7204 | 151 | 2.4 | 14.8 |

The "M8 today" rows are the Milestone 8 build (`2afcc8c`), rebuilt and run in the same session. Against them, Milestone 9 is within run-to-run noise: recycle 664 vs 670 TPS (1.29 vs 1.33 ms/tick), loader 726 vs 757 (1.05 vs 0.95). Memory and save size are unchanged. Today's vanilla baseline ran slower than the stored file (686 vs 813 TPS), which shows the machine's session drift. `fidelity`'s 0.47 ms/tick is measured at its last stop: a lake landmark in tundra, with fewer things to tick than a temperate forest.

## Known gaps

- **Climate granularity.** The tile follows the window centre, so it changes up to 2 chunks after the group crosses a tile border. A pawn far from its group shares the group's climate.
- **What a tile change leaves behind.** Snow, room temperatures and plants already on the map stay as they are. Milestone 10's catch-up covers snow and weather.
- **Landmark scope.**
  - Only the landmark def's mutators run.
  - Ordinary tiles' mutators (rivers, coasts, mixed biomes, caves) are still our generator's approximation.
  - Mutator `extraGenSteps` (mining charges, scarland junk) are skipped.
  - Landmarks next to a chunk generated before Milestone 9 keep that chunk as it was, so a lake can stop at a straight chunk border.
- **Mesh redraw.** The landmark screenshot shows a straight shading line across one lake on a section edge. It is probably a section still waiting under Milestone 7's 6 ms-per-frame mesh budget; not confirmed.
- **Scratch-map pawns.** Lords made by structure mutators (for example a stockpile's defenders) are dropped when their chunk is stored, as for any stored pawn.
