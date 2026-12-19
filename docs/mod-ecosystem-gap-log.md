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

Most of the list is per-mod compatibility (CE, Vehicle Framework, Dubs mods, Performance Fish), wrap-seam rendering, sound or line of sight, and new features. Each needs its own mod installed and a live repro. Candidates if players report them: #10 (designations hidden when only a wrap pass is visible), #15 (Performance Fish draw culling).

#13/#217 (false defeat during handover) is fixed. Only vanilla's `GameEnder.CheckOrUpdateGameOver` can end the game here. Vanilla never removes a window's map: window parents are plain `MapParent`s, and the start window's parent is a player home. `SettlementDefeatUtility` only handles NPC bases. The check runs on every non-load pawn spawn, `Pawn.Destroy`, `Pawn.SetFaction`, kidnap and abandon. With no free colonist on a map, in a caravan or in a transporter, it sets `gameEnding` and starts a 400-tick countdown to the "Game over" letter. A split, merge or relocate holds its pawns between `Windows.Despawn` and `Windows.Spawn` while the game keeps ticking. In the `handoverdefeat` test a split gap lasted about 250 ticks and a merge about 215; a one-colonist relocate gap lasts two loading steps. Respawning a colonist reruns the check and clears the countdown, so the letter needs a gap of at least 400 ticks, but any gap with a trigger in it sets `gameEnding`, which blocks threat incidents and fires `Trigger_GameEnding`. `Windows.Patch_NoGameOverInTransit` skips the check while a free colonist is in transit during a loading job. `-Mode handoverdefeat` forces the check after every loading step of a split, a merge and a relocate with one colonist: with the guard off it fails all three, with it on it passes. Killing the last colonist then starts the countdown and produces the game-over letter.

## New features (separate PRs)

The list has 14 new-feature items. 12 are now covered (86%): 6 built in new PRs, 6 already present. 2 were dropped with reasons.

| Item | Status |
|---|---|
| #218 hotkeys | Built, PR #35: `\` follow camera, `=` minimap, rebindable. No "next colonist" key, because vanilla's `,` and `.` already do that. |
| #119 caravan travel time | Built, PR #36: estimates in the destination picker and the inspect pane. Food, fuel and hazard warnings are left out. |
| #224 copy location | Built, PR #38: right-click the minimap, then **Copy location for bug report**. |
| #60 minimap threats | Built, PR #39: active threats pulse. Click-to-ping and resource layers are left out. |
| #118 find places | Built, PR #40: a **Discovered places** list on the world screen, nearest first. Landing-site filters are left out. |
| #221 settings presets | Built, PR #41: Light, Balanced and Large render distance buttons. |
| #128 halt caravan | Present: the caravan Pause gizmo. |
| #216 discovery feedback | Present: "Discovered ..." messages. |
| #135 travel to own places | Present: fast travel to the player base from its world marker. |
| #62 temperature overlay | Present: vanilla's temperature overlay; chunk loads refresh it. |
| #169 chunk dump | Present: the "Dump chunk ownership + snapshots" and "Check ownership invariant" debug actions. |
| #122 window edge | Present: `BorderFogDrawer` fogs undiscovered land and greys stored chunks past the window edge. |
| #68 smoother follow camera | Dropped: the camera already follows the pawn's interpolated draw position, and the `player` test checks it across seams. Smoothing would only add lag. |
| #150 prune stored chunks | Dropped: saves are already smaller than vanilla's, and regenerating a chunk could undo player changes. |

Also UI/UX: PR #37 moves the minimap aside when vanilla's alerts and letters reach it (#61).

Stacking: #37 is on #35, #38 on #37, #39 on #38, and #41 on #34. Merge each base first, then set the next PR's base to `main`. #36 and #40 are independent.
