# Vehicle move orders (#113)

- 2026-12-22: `Source/VehicleOrders.cs` lets move orders cross the map edge and keeps vehicle paths off the wrap edge. It compiles but has never run with a vehicle.
- `vehicleorders` (without and with the patches) and `vehicles` tested nothing: Vehicle Framework (3014915404) and Vanilla Vehicles Expanded (3014906877) are on disk but not subscribed, so the game drops them. Resubscribe, or link both into `RimWorld\Mods`, then run each mode with `-ExtraMods oskarpotocki.vanillafactionsexpanded.core,smashphil.vehicleframework,oskarpotocki.vanillavehiclesexpanded`. For the reproduction, disable the three `harmony.Patch` calls in `VehicleOrders.TryInstall`.
- 2026-12-22 (later): both mods linked into `RimWorld\Mods` for testing. Reproduced: without the patches all 9 drives across the map edge failed, and vehicles jumped the wrap edge.
- Vehicle Framework claimed diagonal footprints outside the map and wrote outside its native grid (`AccessViolationException`); `ClaimInside` skips those cells.
- Review fixes: orders given twice, crossings after a load, parked vehicles in the lane, worker-thread checks, other factions' targets, breaching over the wrap edge, stale crossings, and a cap on refused searches.
- Clean on the final code: `vehicleorders` 44/0/0 (twice), `vehicles` 87/0/0, `psvehicle` 188/0/0, `windows` 160/0/0, `recycle` 178/0/0. The mod links are removed from `RimWorld\Mods`. Expedition baseline: 93e8155, `maintenance/2026-12-21/release/bench-merged/expedition.csv`.
- PR #115 expedition: 490/0/0 (slow, an installer was running) and 564/0/0; `main` was slow in the same period. That `main` rerun hung loading its save after the trip: `maintenance/2026-12-21/release/bench-main2`.
