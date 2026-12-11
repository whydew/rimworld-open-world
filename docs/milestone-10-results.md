# Milestone 10: fuller catch-up and settings — results

## What changed

### Catch-up (`Source/CatchUp.cs`, `Source/CatchUpRules.cs`)

Catch-up still runs once per restored chunk, as one step of the restore job. All its random draws are now seeded by the chunk address and unload tick. Zero elapsed time is still an exact no-op.

| Rule | How it works |
|---|---|
| **Expected weather** | For each temperature sample (up to 24 over the gap), the chunk tile's biome weathers are weighted by commonality, keeping only those vanilla's `WeatherDecider` allows at that temperature and rainfall. That gives an expected rain rate and snow rate per sample. |
| **Deterioration** | Outdoor deterioration uses the mean expected rain multiplier, not the weather on screen. |
| **Snow** | Each unroofed cell that can hold snow is simulated across the samples from its saved depth. Snowfall and melt use vanilla's per-cell rates and noise, with the noise seeded per chunk. Roofed cells keep their depth. |
| **Wild plant regrowth** | Each empty cell gets one roll with the chance vanilla's `WildPlantSpawner` would have had of trying to spawn there over the gap. A cell that passes calls vanilla `CheckSpawnWildPlantAt`, which picks the plant by the window's biome. |
| **Power grids** | A power net wholly inside the chunk balances its mean production (solar from sun glow sampled hourly, fuelled generators while their fuel lasts, the rest at their saved output) against its consumers. A surplus charges batteries at vanilla efficiency. A deficit drains them, and then the consumers switch off. Every battery still loses 5 W. A battery on a net reaching into another chunk only self-discharges. |
| **Player animal hunger** | Player animals, in ID order, need the gap's base hunger. They eat food stacks in their district, then plants if they graze, until they are full. Any hunger left unmet adds vanilla malnutrition, which can kill. Wild animals and humanlikes are unchanged. |

### Away-raid settings (`Source/Window.cs`, `Source/AwayEvents.cs`)

The mod settings page "Open World" has five controls:

- **Raids on outposts while away:** on or off.
- **Raid chance per day:** 0–25%, default 4%.
- **Building hit chance:** default 50%.
- **Damage multiplier:** 0–2×, default 1×. It scales the 20–120% of max HP that a hit takes.
- **Item steal chance:** default 50%.

The defaults give the same draws and outcomes as before. Self-tests never write the settings file.

## Self-tests

**`catchup` (263/0)** adds these checks:
- Snow: unroofed cells match the recomputed depth, and the roofed cell is unchanged.
- Deterioration: matches the expected-rain rule.
- Regrowth: a cleared soil block regrew 4–7 plants against 27.5 expected checks passing, and every new plant stands on a legal cell.
- Power: a closed solar–battery–lamp net charged the battery from 0 to 600 Wd (mean sun 0.50, +824 W).
- Hunger: a penned cow ate all 148 hay and ended at the computed food level of 1.24. A cow with nothing to eat starved to death.

**`away` (250/0)** adds these checks:
- With the switch off, no raid happens.
- At 0× damage, a reported raid damages no building.
- At 0% steal chance, nothing is stolen.
- The defaults replay the old outcome.
- The settings page is captured as `owtest_away_settings.png`.

Catch-up on the fixture chunk takes about 110 ms against about 32 ms before. It is its own loading step, so it stays inside the frame budget.

## Results (TemperateForest, seed `openworld`, 750², 2026-12-11)

The suite ran every mode except `chunks`, which runs once in Milestone 12. Every mode passes with zero red errors and stays inside the hitch budget (vanilla's 351 ms). Evidence: `maintenance/2026-12-11/m10-final/`, `m9-today/` (git-ignored).

| Mode | Pass/fail | Hitch worst (ms) | Hitch op | TPS | ms/tick | Worst frame 1× (ms) | Private MB | Save MB | Save s | Load s |
|---|---|---|---|---|---|---|---|---|---|---|
| **baseline (file)** | — | **351 (run worst)** | — | **813** | **1.07** | **18** | **6718** | **113** | **1.8** | **64.3** |
| baseline (today) | 2/0 | 329 (run worst) | — | 735 | 1.19 | 28 | 6733 | 113 | 1.8 | 67.6 |
| M9 today (loader) | 105/0 | 213 | recycle | 837 | 0.92 | 64 | 14578 | 304 | 2.9 | 23.0 |
| M9 today (recycle) | 78/0 | 183 | recycle | 676 | 1.36 | 24 | 7085 | 148 | 2.3 | 14.6 |
| fidelity | 404/0 | 196 | relocate | 900 | 0.45 | 21 | 7715 | 295 | 3.0 | 18.3 |
| loader | 105/0 | 204 | recycle | 781 | 0.92 | 19 | 14892 | 304 | 3.0 | 23.5 |
| away | 250/0 | 199 | recycle | 550 | 1.71 | 46 | 7262 | 195 | 2.9 | 17.0 |
| travel | 756/0 | 223 | relocate | 529 | 1.69 | 22 | 10401 | 296 | 2.9 | 21.7 |
| windows | 100/0 | 237 | recycle | 533 | 1.76 | 19 | 11733 | 196 | 2.0 | 16.9 |
| recycle | 78/0 | 188 | recycle | 676 | 1.38 | 22 | 7216 | 148 | 2.5 | 14.6 |
| catchup | 263/0 | 197 | recycle | 565 | 1.60 | 103 | 7328 | 195 | 2.9 | 17.1 |
| seam | 31/0 | — | none | 620 | 1.33 | 32 | 6593 | 113 | 2.1 | 65.6 |
| gen | 249/0 | — | none | 676 | 1.30 | 20 | 7139 | 127 | 2.2 | 14.0 |
| player | 137/0 | 245 | recycle | 435 | 1.38 | 24 | 7148 | 152 | 2.4 | 15.0 |

The "M9 today" rows are the Milestone 9 build (`5edcda2`), rebuilt and run in the same session. Against them, Milestone 10 is within run-to-run noise: recycle runs at 676 TPS in both (1.38 vs 1.36 ms/tick), and loader at 781 vs 837 TPS with the same 0.92 ms/tick. Memory and save size are unchanged. The worst 1× frames over 40 ms (`away` 46 ms, `catchup` 103 ms) are in the end probe after those modes' fixture work. Their hitch measure, which covers loading frames, stays under 200 ms.

## Known gaps

- **Weather while away is an average.** There are no storms, no fires and no game conditions (for example a cold snap), and samples carry no daily temperature cycle.
- **Regrowth depends on the window.** Plants are picked by the window's biome, and the spawner's density figures are cached for the whole window. Two runs over the same chunk can regrow a different number of plants when the rest of the map differs.
- **Power nets that cross a chunk border.** A net reaching into another chunk gets only battery self-discharge. Consumers don't act on their effects (coolers and heaters still follow the room-temperature reset).
- **Hunger.** Only player animals get hungry. Stored colonists and other humanlikes, and wild animals, don't. Hunger ignores slowdowns from hunger category and hediffs.
- **Catch-up cost.** Catch-up costs about 110 ms per chunk with fixtures (inside the budget, but more than three times its old cost). It is not profiled per rule.
