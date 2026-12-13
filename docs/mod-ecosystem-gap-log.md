# Mod ecosystem gap list: 80/20 pass

Source: `docs/research/mod-ecosystem-gap-analysis.md` (225 items, uncommitted on branch `t3/research-rimworld-mod-gaps`). Each claim was checked against `Source/` before acting; several don't hold.

## Done

- **#3 Modded `Zone` subclasses crashed handover** (`ChunkSnapshot.Twin` threw). Unknown zone types are now twinned through the vanilla `(ZoneManager)` constructor; if that fails, the zone is dropped with one warning instead of throwing. Settings of modded zones aren't copied.
- **#2 Changing render distance mid-game crashed the next split** (`Cylinder.Enable`: "Torus maps must share dimensions"). `Window.RingSlots` now uses the running game's torus size; the slider applies to new games, and the settings text says so. Self-tests set `SettingSlots` from `-openWorldSize` at startup instead of special-casing `RingSlots`.
- **#20 Stale chunk loader description** ("costs a whole window") now describes the Milestone 8 3x3 window.

Evidence: `windows` mode adds three checks (split keeps size after the setting changes; modded zone twin holds its cell; stockpile twin unchanged): 151/0/0. `loader`, `travel`, `chunks`, `gen`: 84, 96, 504, 147 passed, 0 failed, 0 errors. Logs are in `maintenance/2026-12-12/gap-80-20/`.

## Checked and rejected

- **#4** `WindowMeshes` null dereference: false. `Window` is a `MapComponent`, so every map has one.
- **#7** Edge-stash fields are still the load path for older saves (`Window.LiftEdge`, `WorldBase`). Removing them is a save-compat risk for no player benefit.

## Left for later (not 80/20)

Most of the list is per-mod compatibility (CE, Vehicle Framework, Dubs mods, Performance Fish), wrap-seam rendering, sound or line of sight, and new features. Each needs its own mod installed and a live repro. Candidates if players report them: #10 (designations hidden when only a wrap pass is visible), #13/#217 (false defeat during handover), #15 (Performance Fish draw culling).

## New features (separate PRs)

- **#218 Hotkeys** (PR #35): `\` toggles the follow camera, `=` toggles the minimap; rebindable in the vanilla camera category. No "next colonist" key: vanilla's `,` and `.` already cycle colonists.
- **#119 Caravan travel time** (PR #36): the destination picker and inspect pane show an estimate. It starts from walking speed and night rest, then uses the order's measured pace. Food, fuel and hazard warnings are left out.
- **#61 Minimap vs. alerts** (PR #37, stacked on #35): the minimap moves left of vanilla's alert column when alerts and letters reach its corner.

Already present: #128 (the caravan Pause gizmo), #216 ("Discovered …" messages), and most of #135 (fast travel to the player base). Skipped: #150 (chunk pruning; saves are already below vanilla's size, and regenerating a chunk could undo changes), and #60/#62/#118/#224 (low value for the cost).
