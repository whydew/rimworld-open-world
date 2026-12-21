# Multiplayer plan

Status: phases 0–6 built and passing their two-peer self-tests (2026-12-20); results in [multiplayer-log.md](multiplayer-log.md), open assumptions in [assumptions-to-review.md](assumptions-to-review.md). Not built (phase 5, see the async row of the assumptions): the gap cap, waiting out fights, speed nudging, and shifting stamps other than birth dates. Not yet tested: trade and fights between rival colonies (phase 4), the "re-base a window by a day" stress test (phase 5), and the minimap's "Jump to" teammate option by hand (phase 6). Known issue: an intermittent "wrong random state" desync between rival colonies (3 of 10 phase-4 runs, cause not found; see the log). Uses the glossary in [open-world-design.md](open-world-design.md).

## Goal

Two to four players share one Open World planet as rival colonies (multifaction). Each starts somewhere on the planet, explores at their own speed, and runs into the others: trade, gifts, raids. Plain co-op (one shared colony) comes along for free, because it is the same work with one faction.

## Which multiplayer

| Option | What it is | Verdict |
|---|---|---|
| **Lockstep on rwmt Multiplayer** ([Steve524/Multiplayer](https://github.com/Steve524/Multiplayer), already in `Mods\Multiplayer`) | Every peer runs the same simulation. Only commands go over the network. Has co-op, per-map async time and multifaction. | **Build on this.** It already solves joining, chat, saves, desync detection and vanilla UI sync. |
| Server-authoritative "real MMO" | A server owns the world and streams state to thin clients. | No. It means rewriting RimWorld's netcode. Out of scope. |
| Own RTS-style netcode | A custom lockstep layer just for this mod. | No. It duplicates rwmt with less coverage. |

The fit is good. Open World already gives each group its own `Map` (window), and rwmt already lets each player look at, and with async time run, a different map. A teammate's expedition is a second window, and in multifaction a rival colony is another window somewhere on the planet. "Two windows merge as groups walk up to each other" becomes "two players meet".

The honest ceiling: in lockstep every peer simulates every window, so cost grows with groups, and the session runs at the slowest peer's speed. Expect 2–4 players and a handful of windows, not dozens. That's "MMO-flavoured", not an MMO.

## What breaks today

Lockstep needs every state change to happen on the same tick on every peer. A survey of `Source/` found these blockers:

1. **Loading runs on wall-clock time, per frame.** `Loading.GameComponentUpdate` ([Source/Loading.cs:176](../Source/Loading.cs)) steps recycle, restore, handover, split and merge jobs until a 6–12 ms `Stopwatch` budget runs out. Each peer's map changes on a different tick, so the first recycle desyncs. `Patch_StreamingBudget` also changes how many ticks run per frame. This is the main blocker.
2. **Map creation is frame-sliced.** `WindowCreation` suspends half-built maps per frame ([Source/WindowCreation.cs:56](../Source/WindowCreation.cs)), with the same problem.
3. **Dormancy reads the local camera.** `Dormancy` wakes animals inside `Find.CameraDriver.CurrentViewRect` ([Source/Dormancy.cs:168](../Source/Dormancy.cs)). Each peer's camera differs, so different animals tick.
4. **Away reports flush per frame.** `AwayEventManager.GameComponentUpdate` ([Source/AwayEvents.cs:141](../Source/AwayEvents.cs)) applies away raids from the frame loop and depends on `Loading.Busy`.
5. **Player actions are local.** Fast travel, caravan destinations, town trade, chunk loaders and the world-map destination UI call game code directly from gizmos and windows. Under rwmt they run on one peer only.
6. **Mod settings change the simulation.** Away-raid odds and damage, fast travel, no-build border and streaming distance must match on all peers.
7. **Version drift.** The game is now 1.7.5041. AGENTS.md says 1.7.5005, and the Multiplayer fork says 1.7.5014. Every peer needs the same game, Harmony, Multiplayer and Open World builds.

Unchecked, to confirm in phase 0: the `FrozenChunks` encode thread (must only produce bytes, never decide when the simulation changes), `Rand` use inside loading steps (rwmt only seeds `Rand` inside synced ticks), and the size of the save that rwmt sends a joiner (230–270 MB in the milestone 11 numbers).

## Phases

Each phase ends in a check in the running game, as AGENTS.md requires. Multiplayer is a **soft dependency**: Open World must still run alone, so all integration goes through the Multiplayer API (`RimWorld.MultiplayerAPI`, NuGet 0.6.0; confirm it supports 1.7 before using it) behind `MP.IsInMultiplayer` checks.

### Phase 0: spike (go/no-go)

- Host a session on a fresh Open World start with Open World, Harmony and the local Multiplayer fork, and join it from a second instance (local loopback with separate `-savedatafolder`s, or the fork's two-machine Steam QA in `docs/qa/`).
- Walk a group east until it recycles. Expected result: a desync at the first recycle. Record what desyncs first, the join time and the join transfer size.
- Exit: a short `docs/multiplayer-log.md` that lists the confirmed blockers. If join transfer is unworkable, that changes phase 3.

### Phase 1: deterministic simulation (co-op, shared clock)

Target: async time **off**, one shared clock, one faction first, then the same checks with multifaction on.

- **Tick-driven loading.** In multiplayer, `Loading` advances jobs from a tick hook with a fixed number of steps per tick, not a millisecond budget. Every peer then mutates the map on the same tick. Single-player keeps today's frame budget. Disable `Patch_StreamingBudget` in multiplayer.
- **Tick-driven window creation**, for the same reason.
- **Camera-free dormancy.** In multiplayer, wake animals by pawn positions and home areas only.
- **Away reports** flush from a tick, not a frame.
- **Synced settings.** Simulation-affecting settings come from the host. Prefer rwmt's mod-config sync, and refuse to start if they differ.
- **Rand.** Every `Rand` call that can run outside a synced tick moves inside one or uses a seed derived from the chunk address (chunk generation already is).
- Exit: host + client walk 20 chunks, split, merge and fast-travel with zero desyncs and zero new red errors in both `Player.log`s. Run the [expedition benchmark](expedition-benchmark.md) before and after, because tick-driven loading is a performance change.

### Phase 2: synced player actions

- Mark Open World's state-changing entry points with `[SyncMethod]` (or `MP.RegisterSyncMethod`): fast travel, caravan forming and destination, town trade, chunk-loader placement and the world-map destination picker. Gizmos then send commands instead of acting.
- Keep follow-cam, the minimap and overlays local. They read state and change nothing.
- Register the Open World debug actions as synced so self-tests can drive a session.
- Exit: every gizmo and dialog works from the client as well as the host, with no desync.

### Phase 3: joining and saving

- A joiner loads the host's save, including the chunk store. Measure join time. If it's too slow, trim or compress the snapshot store in the join payload only.
- A rejoin after save and load must rebuild the same windows, ownership and snapshots.
- Exit: a client joins mid-expedition, sees the same chunks, and both peers stay in sync through the next recycle.

### Phase 4: multifaction (rival colonies on one planet)

Depends on how mature rwmt's multifaction is on 1.7. Test it in vanilla first.

- Each player starts a separate faction at their own start site on the same planet. Each colony is its own window.
- When two factions' windows merge, both factions' things, zones, storage and forbidden state must survive the handover. Today's merge assumes one player faction.
- Meetings play out on the live window: trade, gifts, raids. Faction relations between players come from rwmt.
- Exit: two factions start far apart, one walks to the other, they trade and fight, and they split again with no desync or lost items.

### Phase 5: async time (each window runs at its own speed)

This needs the most design work, so it comes last. It's what lets one player fight at 1× while a friend 30 chunks away crosses empty tundra at 3×.

**Rule: the group on the move adapts; the home stays put.** A window's clock is only a number. When two windows on different clocks merge, or come close enough to trade chunks, the absorbed window joins the surviving window's timeline. The surviving window's clock never moves. That protects what depends on the date: a base's season, temperature, crops, quest deadlines and raid timers.

**What breaks today** (rwmt's async time with Open World, from the fork's source):

- A new window starts at the latest clock of any map, paused (`Patches/MapSetup.cs`). An automatic split would jump its group forward and freeze it. Fix: a new window starts on its parent window's clock, through a Harmony patch from Open World on `MapSetup`.
- Pawns and things moving between windows on different clocks distort absolute-tick timers (jobs, cooldowns, rot, lord timers). Moving into a window that's behind freezes them; moving into one that's ahead expires them. Open World moves pawns and chunks between windows constantly (handovers, merges, fast travel), so it only does that between windows on the same clock.
- A snapshot stamped by a window that's ahead can be restored into one that's behind. Catch-up must clamp elapsed time at zero.
- Open World reads the game clock in 39 places. rwmt only swaps in a map's own clock while that map ticks and in some UI, so code in `Windows.GameComponentTick` reads the world clock. Every read needs checking.

**How the clocks line up:**

- **Choosing the survivor.** The existing merge already absorbs one window into the other. Prefer a window with a home base as the survivor, so a base never adapts. If both windows have bases (rare), wait, or ask the player who is behind to skip forward.
- **Absorbed window is behind: skip forward.** A synced command sets its clock to the survivor's. Chunk catch-up runs on its chunks for the gap. New **pawn catch-up** runs on its pawns for the gap, because these advance per tick and would otherwise stand still: needs (pawns eat from what they carry), biological age, healing, disease and immunity, pregnancy and children's growth.
- **Absorbed window is ahead: re-base back.** A synced command sets its clock back by the gap and shifts the window's absolute-tick stamps back by the same amount: jobs, pawns' "last did X" timers, lord and raid timers, pawns' birth dates (so chronological age stays the same), and Open World's own stamps. Nothing is simulated twice and nothing is lost. Biological age is a per-tick counter, so it's unaffected. A stamp the re-base misses (other mods, rare vanilla fields) ends up in the future and waits up to the gap longer than it should.
- **Guardrails.** Small gaps (up to a few in-game hours) line up silently. Large gaps show both players a notice ("Your group catches up 6 hours to meet Alex"). A large re-base back is capped, and past the cap the other player is asked to skip forward instead. Never line up a window during a fight or an open raid; wait until it ends. Optionally, roll away events for a large forward skip.
- **Keep gaps small.** When two windows come within a few chunks of each other, show both clocks and nudge their speeds together, so most meetings land in the "small gap" case.
- World-level systems (factions, quests, the storyteller) stay on the world clock that rwmt already keeps. Pawns elsewhere in the world are unaffected.

Exit:

- Two players at different speeds walk toward each other, in both orders (the group ahead walks to the one behind, and the reverse). The base window's clock, season and pawns' ages don't change. The travellers' biological age and needs advance by exactly the skipped gap, or not at all after a re-base back. No desync and no new red errors on either peer.
- A self-test re-bases a window by a day and proves its pawns keep working: jobs continue, nobody is stuck on a timer, and raids and lords still run.

### Phase 6: make meeting up fun

This is where the game gets good together. Keep it small. Each item works for factions and for co-op teammates.

- **Split up.** Each player can drive a different group in a different window at the same time, for example one guards the base while another scouts east. rwmt already lets players view different maps.
- **Know where your friends are.** Teammates' groups and camera positions on the minimap and world overlay, and a "jump to teammate" button.
- **Ping.** Click the minimap to drop a marker that every player sees.
- **Meet up.** When a teammate's window is about to merge into yours, show a short notice, so the handover reads as an arrival.
- Exit: a two-player session where each player runs a group 10+ chunks apart, pings, then walks back and merges with no desync.

## Later ideas (not planned)

RTS-style modes, kept out of scope until co-op is fun: claiming chunks as territory with beacon buildings (built on chunk loaders), an expedition race to a landmark, or a shared-world server that keeps running between sessions. Each would be its own plan.

## Testing

- **Two-peer self-test.** Add `Tools/selftest.ps1 -Multiplayer`: start a host and a client with separate `-savedatafolder`s, run a scenario on the host through synced debug actions, and pass only with zero desyncs and zero new red errors on both peers. Log `[OWTEST] mp …` lines. The Multiplayer fork's `mp_qa_*` MCP tools and RimBridge companion can drive the client.
- **Every phase re-runs the single-player suite**, so Open World still works without Multiplayer.
- **Perf.** Log `[OWTEST] perf` for both peers. Lockstep runs at the slower peer's speed, so record both.

## Decisions (2026-12-20)

1. **Mode first:** multifaction (rival colonies). Co-op is the same work with one faction.
2. **Async time:** yes, with "the group on the move adapts; the home stays put".
3. **Players:** 2–4. That sets the perf budget: up to four colonies plus their expeditions, each a window, all simulated by every peer.
4. **Where the changes go:** Open World only, through the Multiplayer API. No patches to the Multiplayer fork; anything the fork lacks is a Harmony patch from Open World, applied only when Multiplayer is loaded.
5. **Game version:** 1.7.5041 (the current install).
