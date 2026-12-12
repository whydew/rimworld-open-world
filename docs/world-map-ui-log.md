# World map UI

- Read the project glossary and traced vanilla world targeting, selection, map UI and camera methods against RimWorld 1.7.5005.
- Added world travel commands, cached colonist and base markers, and a minimap in window coordinates. The Release compile-only build passed, and the ui game run is queued behind the shared lock.
- Inspected both run1 screenshots. Enlarged the base readout and minimap pawn dots, improved terrain contrast, and updated the world capture to show the selected group fast-travel command.
- The first ui run passed all 266 checks with zero errors, including the snapshot save/load and world-targeted return trip. Its 150×150 minimap built in 6.77 ms, and the harness hitch budget passed.
- The revised ui run passed all 266 checks with zero errors and met the harness hitch budget. The inspected screenshots and full logs are in maintenance/2026-12-11/ui/run2, with the minimap build measured at 6.24 ms.
- The travel regression passed 759 checks with zero errors, including the settlement round-trip and window merge.
- The player regression passed 137 checks with zero errors, including both follow-camera seam walks. All three final harness runs met the hitch budget.
- Matched common terrain colors to the map, stamped walls and furniture into sampled pixels, and added outlined pawn markers. The ui fixture now spans several pixels and checks wall, furniture and floor contrast after rebuilding the texture.
- Inspected the final capture in maintenance/2026-12-11/ui/run3. All 267 checks passed with zero errors, the minimap rebuilt in 3.91 ms, and the hitch budget passed. Earlier captures are preserved in run3-first-pass and run3-cached-fixture.
- Minimap follow-up. Panning into stored chunks can invert the camera rectangle. Preparing an isolated game copy under maintenance/2026-12-11/minimap for UI checks while the player session stays open.
- Added camera clipping, off-map direction marker and Next/Follow/Expand toolbar in Source/Minimap.cs. Release build passed and the isolated ui run started with five new checks in Source/SelfTestUi.cs.
- The 550-cell UI run passed 169 checks with zero errors. Inspected the compact toolbar and added a 750-cell follow-up capture over a stored chunk for the expanded view.
- Inspected final/ui/data/Screenshots/owtest_ui_minimap_away.png. The expanded view shows the west edge marker with no overflow. The 750 run passed 271 checks with zero errors but missed three loading timing checks. Replayed the baseline comparison separately after the isolated script lost its script root.
- Final default-size run passed 170/170 with zero errors. Kept the tested OpenWorld.zip, logs, captures and self-test saves in maintenance/2026-12-11/minimap and removed the isolated game copy and caches.
