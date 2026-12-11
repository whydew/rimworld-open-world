# World map UI

- Read the project glossary and traced vanilla world targeting, selection, map UI and camera methods against RimWorld 1.7.5005.
- Added world travel commands, cached colonist and base markers, and a minimap in window coordinates. The Release compile-only build passed, and the ui game run is queued behind the shared lock.
- Inspected both run1 screenshots. Enlarged the base readout and minimap pawn dots, improved terrain contrast, and updated the world capture to show the selected group fast-travel command.
- The first ui run passed all 266 checks with zero errors, including the snapshot save/load and world-targeted return trip. Its 150×150 minimap built in 6.77 ms, and the harness hitch budget passed.
- The revised ui run passed all 266 checks with zero errors and met the harness hitch budget. The inspected screenshots and full logs are in maintenance/2026-12-11/ui/run2, with the minimap build measured at 6.24 ms.
- The travel regression passed 759 checks with zero errors, including the settlement round-trip and window merge.
- The player regression passed 137 checks with zero errors, including both follow-camera seam walks. All three final harness runs met the hitch budget.
