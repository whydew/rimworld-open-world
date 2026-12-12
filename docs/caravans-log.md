# Caravans on the map

Goal: bring caravans back as on-map auto-walk (vanilla Form Caravan UI, random caravan events on the live window), and make fast travel an opt-in setting.

- 2026-12-11: Added `OpenWorldCaravan` world object (auto-march, needs/night pauses, draft/threat pause, settlement trade/visit/attack on arrival), event patches in `CaravanEvents.cs`, caravan-aware split/merge in `WindowJobs.cs`, and the `Enable fast travel` setting (off by default). Self-test mode `caravan`.
- 2026-12-12: Fixed `Dialog_Trade.MassCapacity` NRE for on-map caravans. Fixed test fixtures (teleport drafts pawns, route planning leaves the world view open, stale refs after load, random demand give). `caravan`, `player`, `ui`, `travel` clean: `maintenance/2026-12-11/caravans/full`, `full2`.
- 2026-12-12: Recycle blocking narrowed from every player pawn to caravan members (tame animals at home were pinning chunks; broke `catchup`/`chunks`). All 15 modes clean except `away: both fixtures stored`, which fails identically on `main`. Logs: `maintenance/2026-12-11/caravans/rest`, `fix-recycle`.
