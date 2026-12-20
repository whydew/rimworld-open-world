# Open World

![Open World preview](About/Preview.png)

Open World is a RimWorld 1.7 mod that turns the whole planet into one continuous world you can walk across. There are no world-map caravan hops: your colonists and caravans walk to the horizon, and the land loads around them as they go.

Subscribe on the [Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3855041091).

**Open World 1.0** requires Harmony and a new colony. No DLC is required. Back up prototype saves before loading them. See [Starting a game](#starting-a-game) for save compatibility.

## What it does

- **One walkable planet.** The planet is split into square chunks of 50x50 cells. Every chunk has a fixed place on a global grid.
- **A cylinder world.** East and west wrap around: keep walking east and you come back from the west. North and south end at impassable polar ice.
- **Land is made when you first see it.** A chunk is generated the first time it loads, from the world tile under it: biome, terrain, rock, plants, rivers, roads and animals.
- **Windows follow your colonists.** The loaded area around a group of colonists is a "window": a real map of 11x11 chunks (550x550 cells) by default; the Render distance setting adjusts it from 7 to 19 chunks across. As the group walks, chunks behind it are saved and new chunks ahead of it load. The window recentres when the group is 2 or more chunks off centre.
- **Fog of war and frozen views.** Past the edge of a window, land you have never seen is under fog of war. Chunks you have seen before show a greyed-out snapshot of how they last looked.
- **Places you leave are kept.** A chunk that leaves every window is saved exactly as you left it. When it loads again, time catches up: food rots, plants grow and age, buildings deteriorate, fuel burns, batteries charge or drain, snow builds up or melts, wild plants regrow, and penned animals eat (or starve).
- **Several groups at once.** A group that walks far enough from the rest gets its own window (4 or more chunks with the default 11-chunk window, 6 with a 15-chunk window). Groups that come back close together merge into one window. Each chunk belongs to exactly one window at a time.
- **Overlays across chunks.** Map overlays such as rooms, zones, beauty and power draw across chunk borders.
- **Settlements, landmarks and quest sites are in the world.** Faction settlements are built into the chunk that holds their tile, the first time that chunk loads. Landmarks (lakes, ruins and other landmark features) and surface quest sites are built into a 5x5-chunk area around their tile.
- **Caravans and settlement trade.** Vanilla's Form caravan dialog starts on-map auto-walking caravans with pack animals, needs/night pauses, and live-map ambushes, demands and meetings. Colonists visiting a discovered settlement on foot can also right-click the marked settlement trader to trade or offer gifts.
- **Discovery and optional fast travel.** Settlements and landmarks become destinations when a colonist comes within 1 chunk of them. Instant fast travel to discovered destinations can be enabled in mod settings (off by default).
- **Ore near the start.** The 250x250 cells around a new colony's arrival spot always hold some of every ore: at least three lumps of steel and of compacted machinery and one of each rarer ore, as most vanilla maps do. Small chunks of flat ground would otherwise often have none.
- **Build up to map borders.** Vanilla's no-build and no-zone strips follow the map's physical edge, which in a window lies inside the walkable world. **Build up to map borders** removes them by default in Open World maps. Turn it off in mod settings to restore the vanilla borders. Chunks still loading keep vanilla's rule, and nothing can be built across the window's far wrap edge.
- **World map.** The world screen tints explored tiles and each window's range, rings discovered destinations, and shows a dot for every colonist at its exact position, plus a house marker for your base. Click a colonist or the base to jump straight to it.
- **Minimap.** A live map of the current window, one pixel per cell, with markers for colonists, prisoners, animals, hostiles, friendlies, fires, projectiles and drop pods. Scroll to zoom, drag to move or resize it, anchor a view, find every thing like the selected one, and ping spots. Colours, markers and size are all customizable.
- **Chunk loaders.** A small building that keeps the area around it running while your colonists are far away.
- **Raids while you are away.** Outposts you left behind can be raided. You find out when you come back.
- **Climate follows the group.** Each window takes its temperature, weather, growing season and biome from the world tile under its centre.
- **Follow camera.** An optional camera that follows the selected pawn.

## How to play

### Starting a game

Select a landing tile to see the world's walkable span, distances to adjacent tiles and the estimated walk to the nearest reachable settlement. The estimate assumes a typical human walking by day and resting at night.

Enable Harmony and Open World, then start a new colony as usual. While the mod is active, every new game is an Open World game: the start map is the first window (550x550 cells with the default window size), generated by the mod.

Open World needs a new game. It can't be added to a colony started without it: loading one shows an "Open World needs a new game" message and returns to the main menu, leaving the save file unchanged. Removing Open World from an Open World save isn't supported either; the mod isn't loaded then, so it can't warn you. New Open World saves use save format 1. Unmarked Open World saves load with a warning and get the current format on the next save. Back up prototype saves before trying this. Newer formats require an updated mod. From 1.0 onward the compatibility target is to keep loading format 1 and migrate supported older formats on save. Downgrades and removing the mod are unsupported.

### Walking

Order colonists to move as usual. The map keeps loading around them in the direction they walk. Drafted colonists can also be ordered into greyed-out areas you have seen before. Loading work is spread over multiple frames. Large windows and several simultaneous expeditions can still cause pauses.

Keep a group together. A window can only stretch so far. If one colonist walks too far from the others, you see the message "Too far apart: the window can't stretch further". A colonist far enough from the rest (4 or more chunks with the default window size) splits off into a new window after a few seconds.

### Caravans and settlement trade

Select a walking caravan to see what is holding it up and compare the food carried for people with the remaining journey. **Return home** directs it to the base marked on the world map, or the original landing site if there is no base. Click the arrival message to jump to the group.

Form a caravan from the world map or a colonist marker's **Form caravan...** menu. Pawns pack locally and stay spawned on the map as an `OpenWorldCaravan` that auto-walks to the target tile or settlement, pausing for meals, sleep, drafts, manual orders, threats and caravan events (ambush, demand, meeting) on the live window. The destination picker and the caravan's inspect pane show roughly how long the trip takes, based on the slowest walker and night rest at first, then on the caravan's measured pace. Walking colonists visiting a discovered settlement without a caravan can also right-click the marked defender (`?`) to trade or offer gifts.

### Markers, home and outposts

Right-click a surface tile without a caravan selected and choose **Add map marker**. Right-click the marker to rename or remove it, or send a walking caravan there. The **Discovered places** list includes your markers. With a caravan selected, right-click still gives the usual travel order.

Right-click the globe and choose **Manage home and outposts**. Each connected group of chunks containing player buildings is one outpost. Name it, make it the primary destination for **Return home**, or abandon its designation. Abandoning leaves everything in the world. Reclaim it from the same menu. Without a primary designation, the largest remaining cluster is home. A travelling group can still receive quests when home is stored.

Before a walking window recycles a strip with player buildings or a group fast-travels away, a warning explains storage and freezer risks. **Stay** stops the march or cancels fast travel. **Don't remind me** disables the prompt. Re-enable it under **Mod settings > Open World**. The warning estimates risk from buildings and nearby loaders. It cannot predict how long power will last.

For a stopped caravan, read its inspection panel for the cause and recovery steps. Losing a member pauses travel so you can recover cargo before resuming. A blocked route can be replaced with a reachable waypoint.

### Reporting a problem

Open **Mod settings > Open World > Compatibility and diagnostics**. Copy the report to include game and save versions, loaded and stored chunks, memory, simulation state, declared mod conflicts and the active mod list. Review it before sharing. The panel can only flag conflicts declared in mod metadata.

### Fast travel (opt-in)

Enable **Enable fast travel** in **Options > Mod settings > Open World** (off by default). When enabled, fast travel starts from the world screen:

1. Open the world screen and click one of your colonist dots.
2. Pick **Fast travel...**.
3. Click a discovered destination.

You can also right-click a discovered destination and pick which group travels there. If your base is saved away, clicking its house marker offers fast travel back to it.

The whole group in that window travels: colonists, their animals and prisoners. You arrive next to the destination; for a settlement, in the chunk just south of it. Your start point is always listed as **Landing site**.

Fast travel is refused when:

- an active hostile threat is within 100 cells of a traveller,
- a traveller is carrying a pawn, or
- a colonist is inside a building, such as a cryptosleep casket.

### Chunk loaders

Build a **chunk loader** from the **Misc** architect tab. It costs 100 steel and 4 industrial components. It needs no power and no research.

- When all your colonists are far away (4 or more chunks with the default window size), the loader keeps its area running in a small window of its own (3x3 chunks for a single loader).
- When your colonists come back within about 2 chunks, that window merges back into theirs.
- If the loader is destroyed, its window closes and the area is saved.
- Each far-off loader adds a map to the game, which costs memory and some speed.

### Follow camera

Use the **Follow selected pawn** toggle in the play-settings buttons at the bottom right of the screen. It only shows on Open World maps. While it is on, the camera follows the first selected pawn. The `\` key toggles it too.

### World screen

Open the world screen to see:

- explored tiles and each window's range,
- a ring for each discovered destination,
- a dot for each colonist; colonists close together show as one dot with a count. Hover for names. Click for a menu: fast travel with that group, or zoom to a colonist,
- a house marker for your base: the largest cluster of chunks with your buildings. Hover for its size, wealth, colonists there, and weather (or when you last saw it). Click to jump to it, or fast travel there if it is saved away,
- a **Discovered places** button in the play-settings buttons at the bottom right: a list of every discovered destination, nearest to your colonists first. Click one to look at it.

### Minimap

Toggle the minimap with the button in the play-settings buttons at the bottom right (the button can be hidden in the minimap settings), or press `=`.

- **Camera.** Click or drag on the minimap to move the camera. A box shows the camera's view; a gold marker on the edge points toward the camera when it is outside the minimap's view.
- **Zoom.** Scroll over the minimap to zoom in up to 8x. Zoomed in, it follows the camera.
- **Move and resize.** Drag the empty part of the header to move the minimap; drag the corner grip to resize it. Right-click the header to dock it back in the top-right corner, where it moves left of vanilla's alerts and letters when they stack up.
- **World view.** The globe button (or **World view** in settings) shows the planet around the camera like the world map: biomes, hills, mountains, rivers, roads, settlements and sites, plus your windows and colonists. Click inside your window's box to move the camera there.
- **Header buttons**, left to right: hide the minimap; **world view**; **anchor** (lock the minimap's view and remember the camera; a back arrow then returns the camera there); **finder** (mark every thing like the selected one); **ping**; **follow** the selected pawn; **next** colonist; and the **gear**, which opens the settings beside the minimap.
- **Markers.** Colonists (downed ones pulse, the selected pawn is ringed), prisoners, colony animals, wildlife, predators, hostiles, friendlies, fires, small-arms fire, mortar shells and drop pods. Active threats pulse, and an attack on your pawns or buildings shows a red ping where it happened. Markers respect fog of war and hidden creatures.
- **Pings.** Arm the ping button and click the map or minimap, right-click the minimap and choose **Ping here**, or set a ping key (Options > Controls) or a spare mouse button (settings). The ping shows on both the map and the minimap for 4 seconds. Pings go through one entry point, `MinimapPings.Add`, so a multiplayer mod can sync them later.
- **Settings** (gear, or **Minimap settings...** in the mod settings): Free or Comms console mode (without a powered comms console the minimap shows no signal), the ping button, attack alerts, faction colours, glowing markers, plants, real or custom colours for ground, plants, buildings, water and fog, a shape, colour and on/off switch for each marker type, the map size and the marker and colonist scales.
- **Coordinates.** The line under the minimap shows the global cell under the cursor.
- **Bug reports.** Right-click a spot and choose **Copy location for bug report** to copy its seed, tile, chunk and window details.

The minimap's features follow Dubs Mint Minimap; the code and icons are Open World's own.

### Raids while away

The house marker shows whether your base is active, stored, or running with a chunk loader. You get a warning when your base enters storage. Hover over the marker to see how time passes there.

A stored chunk with one of your buildings is an outpost. A raid can damage or destroy buildings and steal items. It never touches pawns. A **Return report** groups raids, deterioration, animal deaths and spoiled food from the same load. Stored freezers can preserve food when the sealed room and power network fit in one chunk and the cooler has enough power for the whole absence. Use a chunk loader for larger setups.

## Mod settings

Open **Options > Mod settings > Open World**.

| Setting | Range | Default |
|---|---|---|
| Render distance | 350-950 cells across in steps of 50 | 550x550 cells |
| Show live chunk diagnostics | Active windows and loaded and stored chunk counts | Off |
| Compact travel windows | on / off | off |
| Enable fast travel | on / off | off |
| Raids on outposts while away | on / off | on |
| Raid chance per day | 0-25% | 4% |
| Building hit chance | 0-100% | 50% |
| Damage multiplier | 0-2x | 1x |
| Item steal chance | 0-100% | 50% |

Render distance controls the area loaded and simulated around each group. The **Light** (7x7), **Balanced** (11x11) and **Large** (15x15) buttons under the slider set common sizes. Larger windows use more memory and take longer to update. The setting applies to new games. A running game keeps its size, since all of its windows must share one. As you walk, terrain generation and snapshot grid restoration run in batches of up to 150 cells within each 50x50 chunk.

**Compact travel windows** reduces the terrain simulated around a newly separated group when all its members, including pack animals, are within one chunk of its center. At the default render distance, travelers get 5×5 live chunks (250×250 cells) and home keeps 11×11. Even-sized windows use 6×6 live chunks. The outer slots stay empty, so less nearby wildlife and terrain remain active. While a compact window is open, ultrafast speed spends less time ticking per frame to draw frames and service loading more often. This can reduce ticks per second. Changing the option affects future splits. Each existing window keeps its live area across saves.

The damage multiplier scales the damage a hit building takes (20-120% of its max hit points at 1x).

## Requirements

- RimWorld 1.7.
- Harmony (brrainz.harmony, Steam Workshop item 2009463077). Load Open World after Harmony.
- No DLC is required. The mod has specific handling for Odyssey and Biotech when they are active, and it was tested with all official DLCs enabled.

## Compatibility and known limits

**Other mods.** Open World changes how maps work. Mods that cache cell positions, or that assume a map has a fixed edge, may break. Mods that keep their own per-map caches may hold memory after a window closes.

**Performance.** Measured in automated tests on one machine, a 750x750 temperate forest map, against vanilla with no mods:

- Memory is at most 1.29x vanilla, and at or below vanilla with one window.
- Saves are smaller than vanilla's (except with extra chunk-loader windows, about 1.09x) and load about 5x faster.
- Tick cost is close to vanilla at the same game age.
- No loading frame went over 351 ms, the worst frame of a vanilla run.

Other biomes and machines have not been measured.

**Not done or approximate:**

- **Vanilla map-edge events.** Hostile walk-in raids enter from loaded offscreen cells on torus windows, while visitors and non-hostile arrivals still use vanilla edge logic. Quest sites are placed only where their 5x5 area is still unexplored, so a site quest with no such tile in range is not offered. Ancient complexes and relic hunts work, but leaving the 5x5 area of a complex counts as leaving the site.
- **Catch-up is partial.** Weather while away is an average: no storms, fires or game conditions such as cold snaps. Only your animals get hungry; stored colonists and wild animals do not. Power grids that cross a chunk border only lose battery charge. Pregnancy does not progress.
- **Raids while away are on paper.** There is no fight and there are no corpses. Pawns are never hurt.
- **Plant density** is within 15% of vanilla's fertility-based target in the 11 biomes measured ([docs/plant-density.md](docs/plant-density.md)). Plants favour fertile ground more than vanilla's do, so sand and Scarlands megastructure are barer. Where our terrain is less fertile than vanilla's map (Desert, Scarlands, glacial plain), visible cover is 20–40% lower. Swamps, cold bog and extreme desert are unmeasured.
- **Terrain features** on ordinary tiles (rivers, coasts, mixed biomes, caves) are the mod's own approximation. Only landmarks run the vanilla generators, and some of their extra steps are skipped.
- **Climate** changes up to 2 chunks after the group crosses a tile border. Snow and plants already on the map stay when the climate changes.
- **Chunk borders.** A large object that crosses a chunk border belongs to the chunk of its root cell. Plans don't cross windows.
- **Settlements.** Every 250 ticks, a built hostile base checks for free colonists within one chunk. Its defenders still count if they chase you farther away, sleep or hide in fog. If no defenders remain a threat when you arrive or return, the base disappears from the world map. You receive a letter and +20 goodwill with eligible enemies of that faction. Losing its last base defeats the faction. The ruins remain in the chunk without a destroyed-settlement marker or revenge-raid countdown.
- **Chunk loader windows** have real map edges, so animals can leave and arrivals can enter there. A player animal left beside a loader keeps a full-size window open.
- **Short visual delays.** A recently changed area can show its old look for a few frames.
- **Walking around the whole planet.** Two groups a full circumference apart could both load the same chunk.

## For developers

- Design and milestones: [docs/open-world-design.md](docs/open-world-design.md)
- Build, test tools and rules for agents: [AGENTS.md](AGENTS.md)
- Summary of the work: [docs/final-summary.md](docs/final-summary.md)
- Decisions made without review: [docs/assumptions-to-review.md](docs/assumptions-to-review.md)
- Steam Workshop page text and publishing steps: [docs/steam-workshop.bbcode](docs/steam-workshop.bbcode), [docs/steam-workshop.md](docs/steam-workshop.md)

Build with `dotnet build -c Release` in `Source/`. Run the in-game self-tests with `Tools/selftest.ps1 -Mode <mode>` (close RimWorld first). Per-milestone results, including the latest performance numbers, are in `docs/milestone-*-results.md`.
