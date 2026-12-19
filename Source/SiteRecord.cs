using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    // 1.7.5005 retries an ancient soldier with disabled Shooting without discarding
    // the failed roll. A colonist can retain a relationship to that unsaved pawn.
    [HarmonyPatch(typeof(PawnGenerator), "TryGenerateNewPawnInternal")]
    static class Patch_RejectedSitePawn
    {
        static readonly Action<Pawn> discard = AccessTools.MethodDelegate<Action<Pawn>>(
            AccessTools.Method(typeof(PawnGenerator), "DiscardGeneratedPawn"));

        static void DiscardSiteRoll(Pawn pawn)
        {
            if (MapGenerator.mapBeingGenerated?.Parent is not Site || !WindowCreation.Constructing(MapGenerator.mapBeingGenerated)) return;
            if (SelfTest.Enabled) SelfTest.Info($"site: discard failed {pawn.kindDef.defName} roll {pawn.ThingID} relations={pawn.relations?.DirectRelations.Count}");
            discard(pawn);
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            // Reuse the pawn load from the adjacent rejection branch. Leave a
            // version or another mod that already discards this roll alone.
            var code = instructions.ToList();
            int skill = code.FindIndex(i => i.operand as string == "Generated pawn incapable of required skill: ");
            if (skill < 5 || code[skill - 1].opcode != OpCodes.Ldarg_1 ||
                code[skill - 2].opcode.FlowControl != FlowControl.Cond_Branch) return code;
            var method = AccessTools.Method(typeof(PawnGenerator), "DiscardGeneratedPawn");
            int prior = code.FindLastIndex(skill, i => i.Calls(method));
            if (prior < 2 || code[prior - 2].opcode != OpCodes.Ldloc_0 || code[prior - 1].opcode != OpCodes.Ldfld) return code;
            code.InsertRange(skill - 1, new[] {
                new CodeInstruction(OpCodes.Ldloc_0),
                new CodeInstruction(OpCodes.Ldfld, code[prior - 1].operand),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Patch_RejectedSitePawn), nameof(DiscardSiteRoll)))
            });
            return code;
        }
    }

    public sealed class SiteRecord : IExposable
    {
        public int Id;
        public List<int> Loot = new List<int>();
        bool visited;

        public void ExposeData()
        {
            Scribe_Values.Look(ref Id, "id");
            Scribe_Values.Look(ref visited, "visited");
            Scribe_Collections.Look(ref Loot, "loot", LookMode.Value);
        }

        public static SiteRecord Generate(MapParent site, Map map)
        {
            var record = new SiteRecord { Id = site.ID };
            var steps = site.ExtraGenStepDefs.OrderBy(s => s.def.order).ToList();
            foreach (var step in steps)
                if (step.def.genStep is GenStep_ItemStash && step.parms.sitePart?.things is ThingOwner items)
                    record.Loot.AddRange(items.Select(t => t.thingIDNumber));
            var parent = map.info.parent;
            try
            {
                // Only the generation steps see the site as parent. Scratch disposal must not remove it.
                map.info.parent = site;
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                foreach (var step in steps)
                    step.def.genStep.Generate(map, step.parms);
                // The wild animals were generated before the site layout. Move any
                // trapped by its walls while all 25 chunks are still on the same map.
                foreach (var animal in map.mapPawns.AllPawnsSpawned.ToList())
                {
                    if (!animal.RaceProps.Animal || animal.Faction != null || animal.Position.Walkable(map)) continue;
                    var free = GenRadial.RadialCellsAround(animal.Position, 20, false)
                        .FirstOrDefault(c => c.InBounds(map) && c.Standable(map) && c.GetFirstPawn(map) == null, IntVec3.Invalid);
                    if (!free.IsValid) continue;
                    if (SelfTest.Enabled) SelfTest.Info($"site: moving {animal.ThingID} from blocked {animal.Position} to {free}");
                    animal.Position = free;
                    animal.Notify_Teleported();
                }
            }
            finally { map.info.parent = parent; }
            // Ideology's relic hunt ends when its altar's relic leaves the site; track it like a stash stack.
            if (site is Site withParts)
                foreach (var part in withParts.parts)
                    if (part.relicWasSpawned && part.relicThing != null) record.Loot.Add(part.relicThing.thingIDNumber);
            Perf.TestLog.Trace($"[OWTEST] perf site id={site.ID} steps={string.Join(",", steps.Select(s => s.def.defName))} loot={record.Loot.Count}");
            return record;
        }

        public static void Update()
        {
            var records = ChunkStore.Current.Sites;
            if (records.Count == 0) return;
            foreach (var record in records.ToList())
            {
                var site = Find.WorldObjects.AllWorldObjects.OfType<MapParent>().FirstOrDefault(s => s.ID == record.Id);
                if (site == null) { records.Remove(record); continue; }
                var center = Destinations.Address(site.Tile);
                var visitors = Windows.All.SelectMany(w => w.map.mapPawns.FreeColonistsSpawned
                    .Where(p => Windows.Distance(Windows.Chunk(w, p), center) <= 2)).ToList();
                if (visitors.Count > 0 && !record.visited)
                {
                    record.visited = true;
                    QuestUtility.SendQuestTargetSignals(site.questTags, "MapGenerated", site.Named("SUBJECT"));
                }
                if (!record.visited || !site.Spawned || site.HasMap) continue;
                // Site.Tick fires this once the site map has no hostile threat; here the map is the 5x5 area,
                // checked only while every chunk of it is loaded.
                if (visitors.Count > 0 && site is Site open && !open.firedNoActiveThreatsSignal &&
                    Landmarks.Area(site.Tile).All(Loaded) && !AnyThreat(center, !open.CanReformFoggedEnemies))
                {
                    QuestUtility.SendQuestTargetSignals(open.questTags, "NoActiveThreats");
                    open.firedNoActiveThreatsSignal = true;
                }

                bool tookLoot = visitors.Any(p => p.inventory.innerContainer.Any(t => record.Loot.Contains(t.thingIDNumber)) ||
                    p.carryTracker.CarriedThing is Thing carried && record.Loot.Contains(carried.thingIDNumber));
                // Leaving a temporary encounter corresponds to vanilla map departure. Keep persistent
                // parents and objectives with their own removal rules under their original owner.
                // Ancient complexes have no such rule: vanilla removes them with their map. A timed-out
                // site (see Patch_TimeoutWithVisitors) is removed on departure like a vanilla map.
                bool departed = !Present(center) && site is Site temporary && (temporary.forceRemoveWorldObjectWhenMapRemoved ||
                    record.Loot.Count == 0 && (temporary.parts.Any(p => p.def.Worker is SitePartWorker_AncientComplex) ||
                    Find.QuestManager.QuestsListForReading.Any(q => q.State == QuestState.Ongoing &&
                        q.PartsListForReading.OfType<QuestPart_NoWorldObject>().Any(p => p.worldObject == site && p.State == QuestPartState.Enabled))));
                if (!tookLoot && !departed) continue;
                // SitePartWorker_AncientAltar sends this when the map goes without the relic on it.
                if (site is Site altar)
                    foreach (var part in altar.parts)
                        if (part.def.Worker is SitePartWorker_AncientAltar && !part.parms.relicLostSignal.NullOrEmpty())
                            Find.SignalManager.SendSignal(new Signal(part.parms.relicLostSignal));
                QuestUtility.SendQuestTargetSignals(site.questTags, "MapRemoved", site.Named("SUBJECT"));
                if (site.Spawned) site.Destroy();
                records.Remove(record);
            }
        }

        static bool Loaded(IntVec3 c) => Windows.All.Any(w => !w.Building && Windows.Addresses(w).Any(a => w.Owns(a.x, a.z) && Windows.Distance(a, c) == 0));
        // Colonists in the area, including those inside something there (a shuttle about to leave), like vanilla map removal.
        static bool Present(IntVec3 center) => Windows.All.Any(w => w.map.mapPawns.FreeColonists.Any(p =>
            p.SpawnedParentOrMe is Thing t && t.Spawned && t.Map == w.map && Windows.Distance(Windows.Chunk(w, t), center) <= 2));

        // Vanilla only flags a site with a map for removal when its timer runs out; a site the player is in has no map here.
        [HarmonyPatch(typeof(QuestPart_DestroyWorldObject), nameof(QuestPart_DestroyWorldObject.TryRemove))]
        static class Patch_TimeoutWithVisitors
        {
            static bool Prefix(WorldObject worldObject)
            {
                if (!(worldObject is Site site) || !site.Spawned || site.HasMap || !ChunkStore.Current.Sites.Any(r => r.Id == site.ID && r.visited) ||
                    !Present(Destinations.Address(site.Tile))) return true;
                site.forceRemoveWorldObjectWhenMapRemoved = true;
                return false;
            }
        }

        // GenHostility.AnyHostileActiveThreatToPlayer(map, countDormantPawnsAsHostile: true, canBeFogged), limited to the area.
        static bool AnyThreat(IntVec3 center, bool canBeFogged)
        {
            foreach (var w in Windows.All)
                {
                // A sleeping lord can disable its pawns as attack targets. They
                // still guard the objective until awakened and defeated.
                foreach (var pawn in w.map.mapPawns.AllPawnsSpawned)
                    if (!pawn.Downed && pawn.HostileTo(Faction.OfPlayer) && Windows.Distance(Windows.Chunk(w, pawn), center) <= 2 &&
                        pawn.lord?.LordJob is LordJob_SleepThenAssaultColony or LordJob_SleepThenMechanoidsDefend)
                        return true;
                foreach (var target in w.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer))
                {
                    var thing = target.Thing;
                    if (!thing.Spawned || Windows.Distance(Windows.Chunk(w, thing), center) > 2) continue;
                    if (GenHostility.IsActiveThreatTo(target, Faction.OfPlayer, true, canBeFogged)) return true;
                    if (thing is Pawn pawn && pawn.HostileTo(Faction.OfPlayer) && !pawn.Dead && !pawn.Downed &&
                        pawn.GetComp<CompCanBeDormant>() is CompCanBeDormant dormant && !dormant.Awake) return true;
                }
            }
            return false;
        }
    }
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> SiteQuest()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Find.CurrentMap.GetComponent<Window>();
            var pawn = w.map.mapPawns.FreeColonistsSpawned.First();
            // Explore the nearest vanilla-valid free site tile by walking the window over it and back.
            var home = w.map.Tile; var free = Landmarks.SiteAreaFree(); var next = new List<PlanetTile>();
            var seen = new HashSet<PlanetTile> { home }; var ring = new List<PlanetTile> { home }; var explored = new List<PlanetTile>(); int distance = 0;
            var workTiles = RimWorld.QuestGen.QuestNode_Root_WorkSite.PotentialSiteTiles(home);
            while (explored.Count == 0 && ++distance <= 30)
            {
                ring = ring.SelectMany(t => { Find.WorldGrid.GetTileNeighbors(t, next); return next.ToList(); }).Where(seen.Add).ToList();
                explored = ring.Where(t => !Find.WorldObjects.AnyWorldObjectAt(t) && !Find.World.Impassable(t) &&
                    TileFinder.IsValidTileForNewSettlement(t) && free(t) && workTiles.Contains(t)).Take(1).ToList();
            }
            if (!SelfTest.Check(explored.Count == 1, $"site: free tile {distance} tiles from home")) yield break;
            var target = explored[0];
            bool before = TileFinder.TryFindNewSiteTile(out var control, home, 1, distance + 3, selectLandmarkChance: 0f, validator: t => t == target);
            SelfTest.Check(before && control == target,
                $"site: finders accept tile {target} before it is explored (found={before})");
            Quest Offer(PlanetTile tile, bool delayed = false)
            {
                var offer = Quest.MakeRaw();
                offer.root = DefDatabase<QuestScriptDef>.GetNamed("OpportunitySite_ItemStash");
                offer.AddPart(new QuestPart_SpawnWorldObject
                {
                    worldObject = SiteMaker.MakeSite(DefDatabase<SitePartDef>.GetNamed("ItemStash"), tile, null, true, 200f),
                    inSignal = delayed ? $"Quest{offer.id}.Later" : offer.InitiateSignal
                });
                Find.QuestManager.Add(offer);
                return offer;
            }
            var restricted = Offer(control);
            int restrictedId = restricted.id;
            var homeChunk = Windows.Chunk(w, pawn);
            yield return () => !Loading.Busy;
            Windows.Relocate(w, Destinations.Address(target));
            yield return () => !Loading.Busy;
            Windows.Relocate(pawn.Map.GetComponent<Window>(), homeChunk);
            yield return () => !Loading.Busy;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            w = pawn.Map.GetComponent<Window>();
            SelfTest.Check(!Landmarks.SiteAreaFree()(target), $"site: explored tile {target} is no longer free");
            bool found = TileFinder.TryFindNewSiteTile(out var probe, home, 1, distance + 3, selectLandmarkChance: 0f, validator: t => t == target);
            SelfTest.Check(!found, $"site: finder rejects the explored tile (found={found} tile={probe})");
            SelfTest.Check(!RimWorld.QuestGen.QuestNode_Root_WorkSite.PotentialSiteTiles(home).Contains(target), "site: work site candidates skip the explored tile");
            // A second quest takes the same fresh tile between acceptance and a delayed signal.
            if (!SelfTest.Check(TileFinder.TryFindNewSiteTile(out var available, home, 1, distance + 6,
                selectLandmarkChance: 0f), "site: found a free control tile")) yield break;
            var delayed = Offer(available, true);
            delayed.Accept(pawn);
            var success = Offer(available);
            success.Accept(pawn);
            var occupant = success.GetFirstPartOfType<QuestPart_SpawnWorldObject>().worldObject;
            SelfTest.Check(occupant.Spawned && occupant.Tile == available, "site: valid offer spawns on the original tile");
            var later = delayed.GetFirstPartOfType<QuestPart_SpawnWorldObject>();
            delayed.Notify_SignalReceived(new Signal(later.inSignal));
            SelfTest.Check(delayed.Historical && !later.worldObject.Spawned && later.worldObject.Tile == available &&
                occupant.Spawned, "site: occupied delayed spawn ends without vanilla relocation");
            occupant.Destroy();
            success.End(QuestEndOutcome.Unknown, sendLetter: false);
            var slate = new RimWorld.QuestGen.Slate();
            slate.Set("points", 200f); slate.Set("map", w.map); slate.Set("siteDistRange", new IntRange(distance, distance + 3));
            var quest = QuestUtility.GenerateQuestAndMakeAvailable(DefDatabase<QuestScriptDef>.GetNamed("OpportunitySite_ItemStash"), slate);
            yield return WindowTicks(35);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var site = quest.PartsListForReading.OfType<QuestPart_NoWorldObject>().Select(p => p.worldObject).OfType<Site>().First();
            var center = Destinations.Address(site.Tile);
            SelfTest.Check(Landmarks.Area(site.Tile).All(c => !Landmarks.Generated(c)),
                $"site: quest site {site.Tile} near explored land has a fresh 5x5 area");
            var loot = site.parts.First(p => p.def.Worker is SitePartWorker_ItemStash).things.First();
            SelfTest.Info($"site: {site.ID} center={center} fresh={Landmarks.Area(site.Tile).Count(c => !Landmarks.Generated(c))} parts={string.Join(",", site.parts.Select(p => p.def.defName))}");
            Windows.Relocate(w, center);
            yield return () => !Loading.Busy;
            w = pawn.Map.GetComponent<Window>();
            if (!SelfTest.Check(loot.Map == w.map && Windows.Distance(Windows.Chunk(w, loot), center) <= 2,
                "site: original quest reward spawned in site chunks")) yield break;
            yield return WindowTicks(35);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            int id = site.ID, rewardId = loot.thingIDNumber, questId = quest.id;
            var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_site_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_site_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing &&
                Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            w = Windows.All.Single();
            pawn = w.map.mapPawns.FreeColonistsSpawned.First();
            restricted = Find.QuestManager.QuestsListForReading.Single(q => q.id == restrictedId);
            var stale = restricted.GetFirstPartOfType<QuestPart_SpawnWorldObject>().worldObject;
            restricted.Accept(pawn);
            SelfTest.Check(restricted.State == QuestState.EndedOfferExpired && !restricted.EverAccepted &&
                stale.Destroyed && !stale.Spawned && stale.Tile == target,
                "site: loaded single-tile offer expires when its only candidate is exhausted");
            quest = Find.QuestManager.QuestsListForReading.Single(q => q.id == questId);
            site = Find.WorldObjects.Sites.Single(s => s.ID == id);
            loot = w.map.listerThings.AllThings.Single(t => t.thingIDNumber == rewardId);
            SelfTest.Check(quest.State == QuestState.Ongoing && ChunkStore.Current.Sites.Single(r => r.Id == id).Loot.Contains(rewardId),
                "site: quest still active and original reward tracked after save/load");
            TravelInvariant("loaded", "site");
            Teleport(pawn, CellFinder.RandomClosewalkCellNear(loot.Position, w.map, 2));
            loot.DeSpawn();
            SelfTest.Check(pawn.inventory.innerContainer.TryAdd(loot, false), "site: colonist took reward");
            yield return WindowTicks(120);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(!site.Spawned && !Find.WorldObjects.Sites.Contains(site), "site: world object removed");
            // Script_ItemStash.xml ends via NoWorldObject with no explicit outcome.
            SelfTest.Check(quest.State == QuestState.EndedUnknownOutcome, $"site: quest ended {quest.State}");
        }
    }
}
