# Starting ore minimum

Vanilla scatters ore into natural rock anywhere on a 250x250 map. Open World's ore pass only replaces rock inside each 50x50 chunk, so a flat start often has none. `GenStep_StartingMineables` (`Source/StartingMineables.cs`, start map only, after `OpenWorld_Chunks`) tops up the 5x5 chunks around the start until each ore meets its minimum (see docs/assumptions-to-review.md).

- 2026-12-20: built. Seed `openworld`, TemperateForest: the start area had no ore of any kind; the step added 3 steel, 5 component, 2 jade and 1 each of silver, gold, uranium and plasteel lumps. `gen` 167/0, `features` 39/0, `ui` 114/0 (maintenance/2026-12-20/minimap-world-mineables/run1).
