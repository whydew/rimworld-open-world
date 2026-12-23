# Steam comments after 1.0.4 (Dec 22)

No GitHub issues are open. These are the Workshop comments posted after the 1.0.4 upload (Dec 22, 09:03 UTC):

1. Echidna: a gray screen after creating a world with Perspective Shift and As Above So Below 2 (3776015553).
2. Gryn: vehicles still can't leave the starting chunk ("not enough space on border").
3. Gryn: with Vehicle Physics (3857279032), cars are janky and drive back to the bottom of the map.
4. Gryn: Map Preview (2800857642) doesn't work well.
5. Gryn: faction buildings have no doors when you travel by car.
6. Gryn: questions and ideas (mechanoid worlds, trading on the map, hex chunks). These get a reply only.

- 2026-12-22: Downloaded the three missing mods with Steamworks `DownloadItem` (no subscription). Copies are in `maintenance/2026-12-22/steam-comments/mods`.
- Gray screen (1): reproduced with `droppods` and As Above So Below 2. The game hung on "Generating map". The start window was stacked into 550x1656 floors, and `Cylinder.Patches.Compute` threw `IndexOutOfRangeException`. `Source/AsAboveSoBelowCompat.cs` keeps Open World windows single-floor. Afterwards `droppods` passed 4/0/0 with ASAB2 and Perspective Shift. The only remaining flag is ASAB's own "native portal pathfinding unavailable" warning, caused by our `PathFinderJob` transpiler. Its portals only link floors, and windows now have one floor. Pass `-ExtraMods` as lowercase IDs: `ModsConfig.IsActive` misses mixed-case IDs written into the test `ModsConfig.xml`.
- Doors (5): vehicles had nothing to do with it. `Patch_SettlementMapEdge` skipped `ensureCanReachMapEdge`, which is how vanilla gives a base's rooms their doors. A settlement now treats its clearing as the map edge (`Source/Settlements.cs`). New check: before the fix `defeat` failed with 2/16 rooms having a door out; after it, 27/27 and 28/28 (`defeat` 52/0/0, `travel` 92/0/0).
- Vehicle Physics (2, 3): reproduced with `vehicleorders` plus `ch4acko3.vehiclephysics`, 31/13 failing. Vehicle Physics drives with its own physics and routes. It took the edge hop as an order across the whole map, couldn't drive off the map-edge cells, and its routes (through `IPathFinder.RequestPath`) cross the wrap edge. `Source/VehiclePhysicsCompat.cs` makes Vehicle Physics defer to Vehicle Framework's follower and targeter in windows; its other features stay on. Result: `vehicleorders` 44/0/0 and `vehicles` 87/0/0. A new targeter check failed without the patch (43/1).
- Map Preview (4): its preview of a surface tile is a vanilla map that Open World never generates, and its toolbar sits on our start panel. `Source/MapPreviewCompat.cs` stops previews of surface tiles, and `StartSitePreview` moves below the toolbar. New mode `mappreview`: before the fix the probe showed `MapPreviewWindow` open with a soil-and-gravel vanilla map; after, 3/0/0. The panel move on the start page is untested in the game, because no self-test reaches `Page_SelectStartingSite`.
- Regressions on the branch: `vehicleorders` 44/0/0 and `vehicles` 87/0/0 without Vehicle Physics; `windows,recycle,seam,gen,ui,droppods` all clean (`maintenance/2026-12-22/steam-comments/reg-core`). `psvehicle` was flaky: 2 of 4 runs failed (a Vehicle Framework "Collection was modified" error, z-seam offsets), 2 were clean; the 8b8cb22 baseline was clean in 1 run.
