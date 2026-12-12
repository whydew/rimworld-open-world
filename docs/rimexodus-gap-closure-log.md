## Gap 6 | Harmony bindings

Checked assembly patch conventions and isolated the self-test deployment under maintenance/2026-12-12/gaps.

player -NoPerf passed 185 checks with 192 bindings and zero errors. Evidence in binding/player.

## Gap 3 | Quest sites

Checked OpportunitySite_ItemStash, Site.ExtraGenStepDefs and vanilla quest timeout and removal signals.
Vanilla stash ended with its scripted unspecified outcome. Added save/load before pickup and departure handling for temporary no-world-object encounters.

site -NoPerf passed 20 checks with zero errors, including vanilla item stash, save/load, removal and EndedUnknownOutcome. See siteFinal/site.

## Gap 4 | Raid entry

Inspected both vanilla edge walk-in workers and the raid incident pipeline.

raid -NoPerf passed 3 checks, zero errors. The fixture selects an available hostile combat faction because quickstart had no Pirate faction.

## Gap 1 | Settlement trade

Inspected settlement commands, arrival actions, inventory transfers and trade validation.
Vanilla ownership checks required a VisitParty-only override. Live purchase passed, then added the trader marker.

trade -NoPerf passed 10 checks with zero errors. Bought one industrial component for 43 silver.
