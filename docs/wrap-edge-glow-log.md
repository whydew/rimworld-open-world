# Light at the window's map edge and wrap edge

Pre-existing issue from the Biomes! Caverns work (`docs/biomes-caverns-log.md` on PR #50): earthen depths showed a one-cell red-tinted column with a lighting step, thought to be magma glow at the invisible wrap edge.

## Log

- 2026-12-14: The original screenshot (`run19-final-BMT_EarthenDepths/gen/owtest_gen_overview.png`, camera at local x 493) puts the column 57 cells east, at the torus's physical map edge (x 549 | 0). That window's wrap edge was at x 199, so the column is not at the wrap edge.
- Cause: vanilla `ComputeGlowGridsJob.Flood` floods light in local cells and stops at the map's bounds, and `CombineColorsJob` only reads lights whose rect contains the cell. In a torus window the bounds are a seam inside the visible world, so light from any vanilla source stops there. The same code ignores the wrap edge, so light bleeds from one chunk into the unrelated chunk across it. Both affect every vanilla light (lamps, fires, lava), not only Caverns magma.
- Repro on `main` (f930fd7) with vanilla Odyssey `LavaDeep` in new `gen` checks (`maintenance/2026-12-14/start-features/repro3-glow`). Across the map edge, glow red values `0 0 [171] 64 9`; across the wrap edge, `64 [171] | 64 9`.
- Fix (`Source/WrapGlow.cs`): the flood steps through `Cylinder.Neighbours`, so it wraps at the map edge and stops at the wrap edge. The combine reads a cell across the seam at the light's out-of-bounds offset. Registering, deregistering and light blockers near the seam also dirty the cells across it.
- After: `9 64 [171] 64 9` across the map edge, `64 [171] | 0 0` at the wrap edge, and removing the lava darkens the far side (`fix3-glow`). `gen,seam,recycle,chunks,windows`: 159/32/178/503/162 passed, 0 failed, 0 errors (`fix3-regress`).
- Not verified: the Caverns visual itself, because the Caverns mods are no longer installed. The `gen_glow_seam` screenshot taken after the test's relocation draws only the far side of the seam, on `main` and with the fix alike. That is a separate rendering or loading question, not looked into here.
