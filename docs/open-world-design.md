# Open World Mod — Design Doc

Status: brainstorm locked (2026-12-09), pre-prototype. Working title TBD. Standalone mod; not part of Rimlike.

A RimWorld 1.7 mod that turns the planet into one continuous, walkable world, like Minecraft. The planet is split into small square chunks. Your pawns walk anywhere, build anywhere (including across chunk borders), and the world only runs where your pawns are.

## Pillars

1. **The walk is the game.** You can see the horizon and walk to it. Caravans walk the map too; there are no world-map hops.
2. **Build without seams.** Walls, rooms, power and fights cross chunk borders like they aren't there.
3. **The world keeps its shape.** Places you leave are saved as you left them. When you come back, time has passed.

## Dependencies

- **Requires:** RimWorld 1.7 and Harmony.
- **Optional:** none planned for v1.
- **Disabled:** vanilla world-map caravan travel between tiles (caravans walk on the map instead).

## Glossary

| Term | Meaning |
|---|---|
| **Tile** | A vanilla world tile (hex). Still the source of biome, elevation, rivers, roads and settlements. |
| **Chunk** | A 50×50-cell square on the global grid. The unit for generating, loading and saving the world. |
| **Global grid** | Integer chunk coordinates covering the whole planet. Defined at world creation. |
| **Window** | A real RimWorld `Map` that holds the loaded chunks around one pawn group. |
| **Snapshot** | The saved state of a chunk outside every window. |
| **Wrap edge** | The single place inside a window where local coordinates wrap from the end back to 0. |

## World model

### Topology

- The planet uses 100% coverage.
- Underneath, the global grid is a **cylinder**: east–west wraps around, north and south end at impassable polar ice.
- The world screen still shows the vanilla **globe**. Window and pawn positions project back onto it.
- A cube-sphere was rejected because it brings back seams at the cube's edges.

### Chunks

- Chunks are 50×50 cells (tunable).
- Every chunk has a permanent global address from world creation, but its **content is generated the first time it enters a window**.
- Generation samples the vanilla tile under each part of the chunk (biome, elevation, rivers, roads, hilliness). Chunks that straddle two tiles blend them.
- The save file stores only chunks that have been generated. An unexplored planet costs nothing.

### Settlements and landmarks

- Vanilla settlements and landmarks are placed into the chunks that cover their tile, when those chunks first generate.
- Discovering a town, city or landmark unlocks it as a fast-travel destination.

## Simulation model

### Windows (ring buffer)

- Each pawn group has one window: a fixed-size `Map` (start at 750×750 and tune from the test results).
- Addressing is a ring buffer: **local cell = global cell mod window size**.
- When the group moves a chunk east, the column of chunks that leaves range in the west is saved as a snapshot, and its slot is reused for the new chunk in the east. **Nothing else is re-indexed**, so there's no hitch and no fade.
- The wrap edge always sits on the side of the window farthest from the group. Pathing, regions, rooms, fog and rendering treat it as an impassable, invisible boundary.
- Raids and visitors that arrive "from the map edge" arrive at the wrap edge.

### Snapshots and catch-up

- A chunk outside every window doesn't tick.
- When a chunk is loaded again, elapsed time is applied in two phases:
  1. **v1, catch-up math:** plant growth, rot, deterioration, battery drain, temperature reset.
  2. **Later, summarized events:** for example "while you were away, raiders hit the east mine", resolved on paper, so leaving an outpost carries risk.

### Multiple groups and merging

- Each chunk belongs to **exactly one window** at any time.
- Distant groups each get their own window.
- When two windows get close enough to overlap, the trailing window is absorbed: its chunks hand over to the other window, its pawns transfer across (despawn/spawn), and its `Map` is deleted.
- The handover happens a few chunks before the groups can see each other, so to the player they just walk up to each other.
- A group that splits off spawns a new window once it gets far enough from the main group.

### What you can see vs. what runs

- **Render distance:** the area inside the window that's drawn. It must stay under half the window size, so the wrap edge is never on screen.
- **Simulation distance:** the whole window.
- **Parked:** chunk loaders, which are buildings that keep a far-off chunk running at a performance cost.

## Player-facing features (v1)

- **Walking only.** Pawns cross chunk borders with no transition. Caravans formed with vanilla's Form Caravan dialog stay on the map and auto-walk to their destination, pausing to eat, rest and for caravan events (ambush, demand, meeting), which play out on the live window (2026-12-11).
- **Follow-cam:** a toggle that keeps the camera on a chosen pawn while travelling.
- **Fast travel** to discovered settlements and landmarks. Opt-in mod setting, off by default (2026-12-11).
- **World screen:** the globe, showing explored area, windows, groups and discovered locations.

## Risks

| Risk | Why it matters | How we find out |
|---|---|---|
| **Pathing, regions, fog or rendering can't handle the wrap edge** | The whole architecture depends on it. | Milestone 0 test |
| **A large window is too slow on 1.7** | That limits window size, and window size limits render distance. | Milestone 0 measurements |
| **Recycling slots leaves stale state** | Reused cells could keep old region links, caches, reservations or designations. | Milestone 0 test, then fuzz testing |
| **Merging windows misses something** | Jobs, reservations, lords, zones and storage spanning the handover could be lost. | Milestone 3 |
| **Vanilla systems assume edges are real** | Edge-based spawning, map exits, weather and incidents all assume a fixed map. | An audit during milestone 1 |
| **Mod compatibility** | Any mod that caches cell positions or assumes a fixed map breaks. | Accept this; publish a known-incompatible list. |

## Milestones

Each milestone ends in something checkable in game.

0. **Wrap-edge test (throwaway).** One 750² map with ring-buffer addressing. Two pawns walk east through several slot recycles. Check that pathing, regions, rooms and fog stay consistent and that nothing references a stale cell. Measure TPS and memory at 500², 750², 1000² and 1500². **Go/no-go for the architecture.**
1. **One window, one group.** Global grid, cylinder topology, first-visit chunk generation from tile data, saving and loading snapshots, caravans disabled, follow-cam.
2. **Catch-up math.** Snapshot timestamps and v1 catch-up when a chunk is loaded again.
3. **Many windows.** A group splitting off into a new window, the one-window-per-chunk rule, and merging.
4. **Settlements and fast travel.** Placing settlements and landmarks in chunks, discovery, fast travel, and the world-screen overlay.
5. **Later:** summarized events while away, chunk loaders.

Milestones 6–12 come from the 2026-12-10 review ([assumptions-to-review.md](assumptions-to-review.md), "Decisions from review"). The target is performance equal to vanilla with no mods on a 750² map of the same biome and seed: TPS, frame time, memory, and save/load time. Milestone 6 builds the measurement. Milestones 7–10 log `[OWTEST] perf` against it and must not make the gap worse. Milestone 11 closes the gap.

6. **Vanilla baseline test.** A `baseline` self-test runs vanilla with no mods (750², same biome and seed) and records TPS, worst frame, memory, save size and load time. Every other self-test reports its own numbers next to these.
7. **Seamless loading.** Chunks are generated and stored in the background over many frames, ahead of the group. Windows for likely splits and fast-travel destinations are built in advance, so switching only swaps in finished work. No frame may be slower than vanilla's worst frame during walking, recycles, splits, merges, fast travel or settlement generation.
8. **Small loader windows.** A groupless chunk-loader window is a small map (for example 3×3 chunks), not 750². A colonist walking into it merges it into their window. There is still no cap on windows.
9. **World fidelity.** A window's climate (temperature, weather, growing season) follows the tile its group is on, and updates on fast travel and long walks. Landmark tile mutators (lakes, ruins…) run when a landmark's chunk first generates.
10. **Fuller catch-up and settings.** Catch-up adds wild plant regrowth, snow and weather, power grids, and player animal hunger. Mod settings for away raids add an on/off switch, odds and damage.
11. **Vanilla parity.** Profile and optimize until every self-test matches the baseline: tick cost, worst frame, memory, save size (currently 230–270 MB) and load time.
12. **Logo, banner and README.** A logo and a banner for the mod: `About/Preview.png` plus any icon the mod list shows. These are made by Codex `gpt-6.1-sol`. A clear, descriptive `README.md` that can also be used as the Steam Workshop page, written by Opus (`claude-opus-5-5`).

## Open questions

- ~~What does fast travel cost?~~ Instant and free, the whole group, no stragglers (2026-12-10).
- How do faction settlements behave at chunk scale: do they stay frozen, grow, or send people out?
- Where does a new colony start, and how much of the planet is generated before the first tick?
- How do world-level events (quests, raids, traders) choose a location when there are no tile-based maps?
- ~~Does weather run per window or per region of the globe?~~ Per window, following the group's current tile (2026-12-10).
- ~~Should there be a cap on the number of windows?~~ No cap. Loader windows are small instead (2026-12-10).
