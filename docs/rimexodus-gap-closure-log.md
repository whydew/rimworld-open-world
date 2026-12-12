## Gap 3 | Quest sites

Checked OpportunitySite_ItemStash, Site.ExtraGenStepDefs and vanilla quest timeout and removal signals.
Vanilla stash ended with its scripted unspecified outcome. Added save/load before pickup and departure handling for temporary no-world-object encounters.

site -NoPerf passed 20 checks with zero errors, including vanilla item stash, save/load, removal and EndedUnknownOutcome. See siteFinal/site.
