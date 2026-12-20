# Pocket map compatibility log

Workshop report (2026-12-20, Rilur): pawns in a pocket map were abandoned once nobody stayed on an open world map.

- Cause: a window counted only its own pawns as anchors, so it closed with the whole group below; vanilla `Game.DeinitAndRemoveMap` then destroys pocket maps whose `sourceMap` was removed (`destroyOnParentMapAbandoned` defaults to true).
- Fix (`Source/PocketMaps.cs`): an occupied pocket map's surface entrance (MapPortal, labyrinth abductor obelisk, else a window building) anchors its window; a moved portal reparents its pocket map; a closing window hands its pocket maps to another window.
- Proof: `Tools/selftest.ps1 -Mode pocket -NoPerf` passes 24/0, clean (`maintenance/2026-12-20/pocket-maps/run2`). With the fix disabled the same mode fails "window stays open" and "colonists still alive" (`run-unfixed`).
