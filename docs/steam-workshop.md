# Steam Workshop Publishing Guide

Everything needed to publish **Open World** to the Steam Workshop.

## 1. Workshop Metadata

| Field | Value |
|---|---|
| **Title** | `Open World` |
| **Game / Version** | RimWorld `1.7` |
| **Category / Type** | `Mod` (and gameplay/world/map tags if prompted, e.g. `1.7`, `Mod`) |
| **Package ID** | `matt.openworld` |
| **Required Workshop Item** | [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077) (`2009463077`) |
| **Visibility** | Your choice (`Public`, `Friends-only`, or `Hidden` for initial upload review) |

## 2. Images & Media

| Asset | File | Specs |
|---|---|---|
| **Workshop Preview / Cover** | `About/Preview.png` | `1280×720`, 159 KB (under Steam's 1 MB preview limit) |
| **In-Game Mod Icon** | `About/ModIcon.png` | `256×256`, 33 KB (shown in Options → Mod options) |
| **Gallery 1 — Fog of War & Frozen Chunks** | `docs/workshop/fog-of-war-frozen-chunks.jpg` | `1920×1080`, 387 KB — *Suggested caption:* `Previously visited chunks freeze into desaturated last-seen snapshots beyond your active window, with the minimap and Next / Follow / Expand controls.` |
| **Gallery 2 — Faction Settlement in Chunk** | `docs/workshop/settlement-in-chunk.jpg` | `1920×1080`, 397 KB — *Suggested caption:* `Walk straight into faction settlements generated directly inside the continuous chunk grid.` |
| **Gallery 3 — World Map & Explored Range** | `docs/workshop/world-map-explored.jpg` | `1920×1080`, 299 KB — *Suggested caption:* `The world map highlights explored tiles, each active window's footprint, colonist groups, and discovered fast-travel destinations.` |
| **Gallery 4 — Base Readout on World Map** | `docs/workshop/world-map-base.jpg` | `1920×1080`, 239 KB — *Suggested caption:* `Hover your base's house marker for chunk count, wealth, colonists present, and live weather (or last-seen time when unloaded).` |

## 3. Description Text

- **In-game mod list (`About/About.xml`)**: short plain-text summary.
- **Steam Workshop page (`docs/steam-workshop.bbcode`)**: the uploader sends this as the Workshop description. Steam caps descriptions at 8,000 characters; keep the file under that.

## 4. Publishing

Published item: [Open World on the Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3855041091) (`About/PublishedFileId.txt`).

`Tools/WorkshopUpload` uploads through the running Steam client with Steamworks.NET from the RimWorld folder. With Steam open and logged in:

```sh
S=maintenance/<date>/steam-publish
(cd Source && dotnet build -c Release -p:DeployDir="$(cygpath -w ../$S/OpenWorld)")
dotnet build Tools/WorkshopUpload -c Release -o $S/uploader
$S/uploader/WorkshopUpload.exe $S/OpenWorld docs/steam-workshop.bbcode "<change note>"
```

Building into a clean staging folder keeps stray files (such as `maintenance/`) out of the upload. The build copies `About/PublishedFileId.txt`, so the tool updates the existing item: content, title, description, preview and tags. It sets visibility, gallery images and the Harmony dependency only when it creates a new item; change those on the Workshop page.
