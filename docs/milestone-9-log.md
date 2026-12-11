# Milestone 9: world fidelity — task log

Branch `t3/milestone-9`, stacked on `t3/milestone-8` (PR #11). Design: [open-world-design.md](open-world-design.md) item 9. Running unattended; open decisions go to [assumptions-to-review.md](assumptions-to-review.md).

## Progress

- 2026-12-11: Design. Climate: vanilla reads all climate from `map.Tile`, so each window's world object moves to the tile under the window centre (`TileAtChunk(Center)`, via `FreeTile`); fixed windows follow their loader cluster centre. Landmarks: a tile is 5 chunks wide, so a landmark's 5×5-chunk area (250², vanilla's map size) is built as a unit on a hidden scratch map when any of its chunks first generates: our generator plus the landmark's mutator hooks in vanilla order, then stored as snapshots. Brief: `maintenance/2026-12-11/m9/brief-A.md`.
