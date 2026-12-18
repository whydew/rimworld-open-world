using System;
using System.Collections.Generic;
using System.Linq;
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

                bool tookLoot = visitors.Any(p => p.inventory.innerContainer.Any(t => record.Loot.Contains(t.thingIDNumber)) ||
                    p.carryTracker.CarriedThing is Thing carried && record.Loot.Contains(carried.thingIDNumber));
                // Leaving a temporary encounter corresponds to vanilla map departure. Keep persistent
                // parents and objectives with their own removal rules under their original owner.
                bool departed = visitors.Count == 0 && record.Loot.Count == 0 && site is Site &&
                    Find.QuestManager.QuestsListForReading.Any(q => q.State == QuestState.Ongoing &&
                        q.PartsListForReading.OfType<QuestPart_NoWorldObject>().Any(p => p.worldObject == site && p.State == QuestPartState.Enabled));
                if (!tookLoot && !departed) continue;
                QuestUtility.SendQuestTargetSignals(site.questTags, "MapRemoved", site.Named("SUBJECT"));
                if (site.Spawned) site.Destroy();
                records.Remove(record);
            }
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
