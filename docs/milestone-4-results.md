# Milestone 4 results: settlements and fast travel

Evidence: `maintenance/2026-12-10/m4-final/<mode>/` (git-ignored), with `Player-<mode>-750.log` and `owtest_*.png` screenshots in each folder. Every run uses a 750² window and `-Biome TemperateForest`. `travel/owtest_travel_town.png` shows a settlement built into its chunk; `travel/owtest_travel_world.png` shows the world overlay.

## Acceptance runs (2026-12-10, final build)

| Mode | Result | Red errors | What it proves |
|---|---|---|---|
| `travel` | 44/0 | 0 | New. Every non-player settlement and landmark is a destination, and the Landing site is discovered from the start. Only discovered destinations are offered. Moving the window 3 chunks south of a town builds the town into its chunk (faction buildings, pawns with a defend lord), still undiscovered. A colonist next to it discovers it. Fast travel home brings the whole group (including a player animal, drafted state kept) back: one window, the marked home chunk and stockpile identical, the town chunk stored. Fast travel back lands one chunk south of the town; its buildings and terrain are identical and its pawns get a defend lord again. Save/load keeps destinations, discovery and every chunk hash. A split-off colonist fast travels home and merges into the start map. The overlay reports explored tiles, windows and discovered places. Passed on four different worlds. |
| `windows` | 29/0 | 0 | Milestone 3 split/handover/merge unchanged. |
| `recycle` | 10/0 | 0 | Recycle budget unchanged. |
| `catchup` | 44/0 | 0 | Catch-up math unchanged. |
| `chunks` | 244/0 | 0 | Storage checks unchanged; mean recycle 421 ms. |
| `seam` | 31/0 | 0 | Torus pathing, rooms, fog and drawing unchanged. |
| `gen` | 249/0 | 0 | Generation and determinism unchanged; 535 TPS idle. |
| `player` | 130/0 | 0 | Caravans off and follow-cam unchanged. |

## How it works

- **Destinations** (`Source/Destinations.cs`): every non-player surface settlement and every landmark, keyed by the global chunk holding its tile centre, plus the Landing site. A destination is discovered when a colonist comes within 1 chunk. The list reconciles with the world every in-game hour (destroyed or new settlements, removed landmarks) and keeps discovery.
- **Settlements** (`Source/Settlements.cs`): when a settlement's chunk first generates, vanilla BaseGen builds the base (34–38 cells, its faction, pawns, defend lord) inside that chunk on the live map. Generation is seeded from the chunk, can't tunnel to a map edge, keeps loot inside the chunk, and skips Empire landing pads. When the chunk is restored later, lordless faction pawns get a new defend lord.
- **Fast travel** (`Source/FastTravel.cs`, `Windows.Relocate`): a colonist gizmo lists discovered destinations. Travel moves the whole group of a window. It stores or hands over all the window's chunks, regenerates the window around the arrival chunk, and spawns the group in one open outdoor area there. It is instant and free. It is refused while an active hostile is within 100 cells, a traveller carries a pawn, or a colonist is inside a building. The normal rebalance and merge sort out any overlap with another window; the start map always survives.
- **World overlay** (`Source/WorldOverlay.cs`): one draw layer on the surface planet layer tints explored tiles, each window's range, a marker per group and a ring per discovered destination.

## Fixes along the way

- The overlay first drew nothing: it used a texture material without vertex colours. It now uses vanilla's vertex-colour material, like the pollution layer.
- Codex review (4 findings, all fixed): contained colonists and edge-stashed animals were left behind; arrival cells could be in separate pockets; destinations went stale after world changes; settlement loot could fall back to random cells across the whole map.
- After the review fixes, a relocate took 428 s: the arrival search asked `Room.PsychologicallyOutdoors` per cell, which walks a whole roofed room. It is now asked once per district.
- A hostile base anywhere in the window blocked fast travel (vanilla's map-wide threat check); now only threats near the group do.
- Odyssey's `WaterBodyTracker` threw once in `windows` (a body whose count outlived its cells). A guard drops such a body; the root cause isn't found (see assumptions).

## Perf (dense forest)

- Fast travel: 1.7–3.4 s to explored land, 8–13 s into unexplored land (the same cost as a split).
- Building one settlement: 0.5–7.7 s in one frame, varying with the faction and world.
- After travel: 440–600 TPS, ~8–9 GB private memory.

## Known gaps

- Fast travel and settlement generation each run in one frame.
- Landmark contents (tile mutators) aren't generated; landmarks are only destinations.
- The settlement world object doesn't react to its base being destroyed in the chunk.
- A relocated window keeps its parent tile, so its climate is still the old tile's.
- Each fast travel spams ideology role activated/deactivated messages (vanilla reacts to the despawn/spawn).
- All Milestone 1–3 gaps still stand.
