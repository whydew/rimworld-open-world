# Mech-only colony log

- 2026-12-21: Steam report: with Mechanoid Hivemind's scenario (Workshop 3850429741, mechs and no humans) the start map closed and the game ended on every load. Windows only counted humanlike pawns as anchors. Colony mechs now anchor windows while their faction has no living human (`Windows.MechOnly`, `Source/Windows.cs`).
- 2026-12-21: New `mechonly` self-test: passes 21/0 with the fix; without it the window closes (`windows=0 map=False`). `handoverdefeat`, `windows` and `loader` stay clean.
- 2026-12-21: Held the 1.0.3 upload over `stored chunk contents survive save/load` failures. Cause was the check: it hashed the store before the summary's TPS sampling, and a recycle in that gap stores chunks (all 7 recorded failures had one, no clean run did). It now hashes right before saving (`PerfProbe.BeforeSave`). The save from the hung `bench-after2` run reloads cleanly in `autosave` mode (13/0).
- 2026-12-21: `MechOnly` now looks for spawned player mechs first, so games without mechs skip the search for humans.
- Expedition on ee2a8c8 against 09e299b: the first run looped (54 splits, one failed step-time check, no `DONE`) and is unusable. A caravan stretched past the link range counts as two groups, but `SplitSteps` moves every member, so the new window splits again; this dates from f16520bd. The rerun was clean: 511/0/0, 3 splits.
