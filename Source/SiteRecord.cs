using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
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
            }
            finally { map.info.parent = parent; }
            // Ideology's relic hunt ends when its altar's relic leaves the site; track it like a stash stack.
            if (site is Site withParts)
                foreach (var part in withParts.parts)
                    if (part.relicWasSpawned && part.relicThing != null) record.Loot.Add(part.relicThing.thingIDNumber);
            Log.Message($"[OWTEST] perf site id={site.ID} steps={string.Join(",", steps.Select(s => s.def.defName))} loot={record.Loot.Count}");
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
            var quest = QuestUtility.GenerateQuestAndMakeAvailable(DefDatabase<QuestScriptDef>.GetNamed("OpportunitySite_ItemStash"), 200f);
            yield return WindowTicks(35);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var site = quest.PartsListForReading.OfType<QuestPart_NoWorldObject>().Select(p => p.worldObject).OfType<Site>().First();
            var center = Destinations.Address(site.Tile);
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
