# Open World (RimWorld mod)

A standalone RimWorld 1.7 mod that makes the planet one continuous, walkable world split into square chunks. It is **not part of Rimlike** and must not depend on it. The design and milestones are in [docs/open-world-design.md](docs/open-world-design.md). Use its glossary terms (tile, chunk, window, snapshot, wrap edge).

## Game and build

- Target the local install: `C:\Program Files (x86)\Steam\steamapps\common\RimWorld`, 1.7.5005, Waylith engine (.NET 10 CoreCLR). `RimWorldWin64_Data\Managed` no longer exists; csprojs that reference it won't build.
- C# setup: `TargetFramework net10.0`, `ImplicitUsings disable`, `GenerateDependencyFile false`, `PackageReference Krafs.Rimworld.Ref 1.7.5005-unstable` with `ExcludeAssets="runtime"`.
- Harmony 1.7: `C:\Program Files (x86)\Steam\steamapps\workshop\content\294100\2009463077\1.7\Assemblies\0Harmony.dll`.
- The game folder and player-data folder (`%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios`) are read-only, unless the user asks for a change.

## Testing tools

Prove behavior in the running game. "It compiles" is not done.

| Tool | Use it for |
|---|---|
| **`ilspycmd`** (installed globally) | Reading vanilla C# before patching it: `ilspycmd -t Verse.Map "<RimWorld>\Assembly-CSharp.dll"`. Check every type, member and signature you patch. |
| **Self-test harness** (copy Rimlike's pattern) | The main regression check. `Tools/selftest.ps1 -Mode <mode>` launches RimWorld with `-quicktest -openWorldSelfTest=<mode>`; `Source/SelfTest.cs` drives the scenario and writes `[OWTEST]` lines to `Player.log` plus `owtest_*.png` screenshots. The script backs up `ModsConfig.xml`, enables Harmony + this mod, and restores the list afterwards. Close RimWorld first. Reference implementation: `Roguelike/Tools/selftest.ps1` and `Roguelike/Source/SelfTest.cs` on `main` of `whydew/rimlike` (`gh api repos/whydew/rimlike/contents/<path>`). |
| **`Player.log`** | `%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Player.log`. A run passes only with zero new red errors and every expected `[OWTEST]` line. |
| **RimWorld Mod Toolbox** (`C:\Users\15bla\.t3\projects\rimworld-mods\RimWorldModToolbox`) | `python kit.py --doctor` checks the setup. Its MCP servers aren't installed yet (no `mcp\` folder); see its `docs/install.md` before relying on them. |
| ↳ **RimWorldForge** MCP | `rw_doctor` (installed build), `rw_def_search` / `rw_def_inspect` (prove Def fields), `rw_validate` (XML; run `team\snapshot.ps1 -Mod <mod> -Forge <scratch>` first, since it can't read a mod folder directly), `rw_log_analyze` (parse `Player.log`). |
| ↳ **DecompilerServer** MCP | Searching the game's C# (`search_types`, `search_symbols`, `get_decompiled_source`) when `ilspycmd` on one type isn't enough. |
| ↳ **GABS + RimBridgeServer** MCP | Driving the live game: `games_start rimworld`, `games_call_tool`, `games_stop`. Only one agent drives the game at a time. |
| **Dev mode debug actions** | Add an **Open World** debug-action category for anything a self-test needs to trigger by hand: teleporting a group N chunks, forcing a slot recycle, forcing a window merge, dumping chunk ownership. |

### What every self-test mode must check

- Pathing, regions, rooms and fog stay consistent across the wrap edge and after a slot is recycled. Nothing should reference a stale cell.
- Snapshots round-trip: save → load → the same chunk contents.
- TPS and memory, logged as `[OWTEST] perf` lines, for any change to window size or chunk loading.

### Required expedition benchmark

Run the [expedition benchmark](docs/expedition-benchmark.md) for **every PR merge** and **every performance task**. For a merge, benchmark the target branch immediately before merging and the merged revision afterward. For performance work, benchmark the starting revision before editing and compare each candidate you evaluate against it.

Build each revision in Release and run `Tools/selftest.ps1 -Mode expedition` visibly, one run at a time, with identical settings. Use a fresh `-OutDir` per run and pass the baseline directory to `-CompareTo` on the changed build. Record both revisions, the CSV path, key deltas and any regressions in the task log. Only use clean, complete runs for comparisons. After merging PRs, render the expedition comparison inline with `html_preview` then `html_render` using the layout in [docs/expedition-benchmark.md](docs/expedition-benchmark.md#presenting-results).

## Rules

- Put scratch files and log dumps under `maintenance/<date>/<task>/` (git-ignored). When a T3 thread settles, `C:\Users\15bla\.t3\tools\open-world-cleanup.ps1` deletes self-test `data` folders older than 2 days and removes clean worktrees idle for 7 days (logs are zipped to `maintenance/archive/` in the main checkout). Copy any save worth keeping to `maintenance/evidence/<date>-<name>/` in the main checkout; replay fixtures are already there.
- The mod is published on the Steam Workshop (item `3855041091`, `About/PublishedFileId.txt`). After a change to the mod lands on `main` (merged PR or direct edit), push it to Steam from `main` with `Tools/WorkshopUpload` and a one-line change note; steps are in [docs/steam-workshop.md](docs/steam-workshop.md). If `docs/steam-workshop.bbcode` changed, the upload updates the page text too.
- Milestone 0 (the wrap-edge test) is throwaway. Don't build features on it until it passes.
