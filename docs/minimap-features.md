# Minimap feature parity with Dubs Mint Minimap

Goal: give Open World's own minimap (`Source/Minimap.cs`) every feature and the customization of [Dubs Mint Minimap](https://github.com/Dubwise56/Dubs-Mint-Minimap), plus visual polish. Dubs' mod has no license and ships only a DLL and textures, so nothing is copied: all code and textures are original, and marker textures are generated procedurally.

## Feature map

| Dubs feature | Open World version |
|---|---|
| Draggable minimap window, adjustable size | Drag the panel by its header strip; drag the bottom-left corner to resize. A **Dock** action puts it back in the top-right corner, where it keeps dodging the alert stack (existing `Panel`). Position, size and docked state are saved. |
| Toggle button, can be hidden; keybind | Existing play-settings toggle and `=` key. A setting hides the play-settings button. |
| Terrain, water, buildings, optional plants; live updates | Existing image, plus a **Draw plants** setting. Rebuild every 1 s instead of 3 s, and right away when zoom or the visible area changes. |
| Click or drag to move camera; camera box | Existing. |
| Scroll-wheel zoom, follows camera while zoomed | Zoom 1x to 8x. While zoomed, the image is centred on the camera and the texture covers only the visible area, so zoomed views get finer detail (5 cells per pixel at 1x down to 1 cell per pixel at 5x and above) at constant build cost. |
| Anchor: lock view at current zoom and position; click returns camera there | **Anchor** button: freezes the minimap's centre and zoom and stores the camera's global position. While anchored a **Return** button jumps the camera back. Click anchor again to release. |
| Spyglass: highlight every thing of the selected thing's type | **Find** button: blinking markers on every unfogged thing with the selected thing's def. Click again or change selection to clear. |
| Coordinates readout | Optional line under the image: camera global cell and chunk. |
| Markers: colonists (pulsing when downed, highlight when selected), prisoners, colony animals, wildlife, predators, hostiles, other factions (optionally faction colours), fires, small-arms and overhead projectiles, drop pods | One `MarkerKind` table (see Data shape). Each kind can be switched off and given a shape and colour. |
| Attack alert pings | When a hostile damages a player pawn or building, a red ping ring appears at that spot on the minimap for 4 s (one per spot per 2 s). Existing active-threat pulse kept. |
| Respects fog; hidden Anomaly creatures stay hidden | Existing fog checks, plus skip pawns hidden from the player. |
| Marker shape and colour per category; marker scale and colonist scale | Settings dialog. |
| Colours for ground, plants, buildings, water, fog, or real colours | Settings: **Real colours** (current curated terrain colours and building stuff colours) or a custom palette. |
| Modes: Free, Comms console, Rimatomics TACS | Free and Comms console. With no powered comms console on the window's map, the panel shows a generated static "No signal" screen and plays a vanilla sound when the signal is lost or found. Rimatomics TACS is left out: Rimatomics is not a dependency. |
| Multiplayer ping tool | Single-player ping: a **Ping** keybind (unbound by default) and an optional mouse button (none, mouse 3, mouse 4) ping the spot under the cursor, on the map or the minimap. The ping shows on both for 4 s with a sound. |
| Settings menu button on the minimap | Gear button opens the minimap settings dialog; the same options appear from the Open World mod settings page through a **Minimap settings** button. |

## Data shape

- `MinimapSettings` (static, `IExposable` data saved through `OpenWorldSettings.ExposeData`): mode, panel rect and docked flag, zoom, show button, coordinates, draw plants, real colours, custom palette, icon scale, colonist scale, faction colours, attack alerts, ping mouse button, and `MarkerStyle[]` indexed by `MarkerKind`.
- `enum MarkerKind { Colonist, Prisoner, ColonyAnimal, Wildlife, Predator, Hostile, Friendly, Fire, Projectile, DropPod }` with a defaults table `(Label, Color, Shape, Size)`.
- `struct MarkerStyle { bool Show; Color Color; MarkerShape Shape; }`, `enum MarkerShape { Dot, DotCentre, Ring, Diamond, Square, Triangle }`. One generated `Texture2D` per shape.
- `struct Marker { IntVec3 Cell; MarkerKind Kind; Color Color; bool Pulse; bool Selected; }` collected from the window's map.
- Pings: `List<(IntVec3 Global, float Until, bool Attack)>` in global cells so slot recycles don't move them.
- View: `(float CenterX, float CenterZ, float Zoom)` in window cells, from the camera or the anchor.

## Progress log

- 2026-12-13: design written; implementation delegated (Sol, medium) on a worktree off `t3/implement-dubs-minimap`.
