# Mech-only colony log

- 2026-12-21: Steam report: with Mechanoid Hivemind's scenario (Workshop 3850429741, mechs and no humans) the start map closed and the game ended on every load. Windows only counted humanlike pawns as anchors. Colony mechs now anchor windows while their faction has no living human (`Windows.MechOnly`, `Source/Windows.cs`).
- 2026-12-21: New `mechonly` self-test: passes 21/0 with the fix; without it the window closes (`windows=0 map=False`). `handoverdefeat`, `windows` and `loader` stay clean.
