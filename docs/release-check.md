# Unattended 1.0 verification

Run from the repository root with RimWorld closed. The runner needs the local 1.7 install, Harmony, .NET 10, Python with Pillow and the installed compatibility mods. Supply a clean, visible expedition directory from the starting build and an archived previous-version expedition save with stored chunks and frozen images.

```powershell
Tools/release-check.ps1 -CompareTo $baseline -FixtureSave $oldSave
```

The runner builds the local Release mod and Vanilla Baseline, runs unit and report tests, then starts one isolated RimWorld process at a time. The default evidence directory is under `maintenance/<date>/release-<time>`. Each scenario retains its requested packages, game log, screenshots and evidence report. The runner updates `results.csv` after each check. Only `all PASS` in `status.txt` indicates a complete run. A missing fixture or comparison fails the full run.

Use `-Phase build`, `regression`, `dlc`, `mods`, `migration`, `expedition` or `year` for focused retries with a fresh output directory. A phase result covers only those checks.

- The regression suite exercises the UI with synthetic mouse events, real menu actions and dialog callbacks. It tests interrupted caravans, commitment saves, full-coverage Glowforest generation and a split party travelling around the planet. The lap uses relocations between waypoints and checks ownership, reunion and reload.
- The travel scenario runs with Core alone, each expansion separately and all five together. Smart Speed, Interaction Bubbles and Dubs Mint Minimap run individually and together with all expansions. Override the list with `-Mods` and comma-separated package IDs. This is a smoke test of those configurations.
- The year plays 3,600,000 ticks with the storyteller active and protected colonists. Each of 24 cycles exercises walking, a split and merge, a raid and a save/load comparison. The log records TPS, memory, save size and load time for each cycle.
- The evidence checker verifies the loaded package order, rejects incomplete runs, errors, exceptions and unexpected warnings, and decodes screenshots to catch missing, blank or undersized frames. It does not evaluate visual layout. Known warnings remain in the logs, including multi-cell ownership, weather fallback, scatterers, funeral precepts and engine shutdown allocations.
- Expedition uses the existing loading limit and requires clean machine memory for comparisons. Review the generated CSV for throughput and latency changes. Results apply to the tested hardware. AMD graphics coverage remains separate.

## After the current PRs merge and before the 1.0 Steam upload

- [ ] Add the optional no-build border removal requested by Aubergine Vicieuse. Distinguish the physical map edge from the moving wrap edge.
- [ ] Automate checks with the option on and off for construction, persistence through recycling and reload, raid and event arrivals, and compatibility with existing border-removal mods.
