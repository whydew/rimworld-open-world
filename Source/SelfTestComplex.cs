using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        /// <summary>
        /// Ancient complex quests (Ideology, Biotech, Odyssey) and the relic hunt: each site is built in chunks,
        /// its objective completes and the quest ends. Every site is created at home first so its area is still fresh.
        /// </summary>
        public static IEnumerable<Func<bool>> Complex()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var home = Find.CurrentMap.GetComponent<Window>();
            var first = home.map.mapPawns.FreeColonistsSpawned.First();
            // The mission asks for fewer colonists than the colony has (at least 3) and leaves the rest at home.
            for (int i = 0; i < 2; i++)
                GenSpawn.Spawn(PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDefOf.Colonist, Faction.OfPlayer)),
                    CellFinder.RandomClosewalkCellNear(first.Position, home.map, 5), home.map);
            // RelicHunt picks its own relic among those not yet generated.
            var relic = Faction.OfPlayer.ideos.PrimaryIdeo.GetAllPreceptsOfType<Precept_Relic>().FirstOrDefault(r => r.CanGenerateRelic);
            if (!SelfTest.Check(relic != null, "complex: player ideo has an ungenerated relic")) yield break;
            Quest Make(string defName, float points, Action<Slate> extra = null)
            {
                var slate = new Slate(); slate.Set("points", points); slate.Set("relic", relic); extra?.Invoke(slate);
                var quest = QuestUtility.GenerateQuestAndMakeAvailable(DefDatabase<QuestScriptDef>.GetNamed(defName), slate);
                if (quest.State == QuestState.NotYetAccepted) quest.Accept(first);
                return quest;
            }
            // Site placement on explored land is #87's fix; this test only needs fresh sites, so it rerolls.
            // A site whose area overlaps another test site's would be built as part of that one.
            var taken = new HashSet<IntVec3>();
            Quest Fresh(string defName, Action<Slate> extra = null, Action<Quest> after = null)
            {
                for (int i = 0; ; i++)
                {
                    var quest = Make(defName, 1000f, extra); after?.Invoke(quest); var site = SiteOf(quest);
                    if (i == 9 || site == null || Landmarks.Area(site.Tile).All(c => !Landmarks.Generated(c) && !taken.Contains(c)))
                    { if (site != null) taken.UnionWith(Landmarks.Area(site.Tile)); return quest; }
                    SelfTest.Info($"complex: {defName} site {site.ID} is on explored land; rerolling");
                    site.Destroy(); Find.QuestManager.Remove(quest);
                    // A relic hunt generates its relic; let the next roll generate it again.
                    foreach (var r in Faction.OfPlayer.ideos.PrimaryIdeo.GetAllPreceptsOfType<Precept_Relic>()) r.Notify_NewColonyStarted();
                }
            }
            var mission = Make("AncientComplex_Mission", 300f);
            if (SiteOf(mission) is Site missionSite) taken.UnionWith(Landmarks.Area(missionSite.Tile));
            var loot = Fresh("OpportunitySite_AncientComplex");
            var mech = Fresh("OpportunitySite_AncientComplex_Mechanitor");
            // Givers (traders, beggars, books) name how the site was found.
            var giver = Fresh("OpportunitySite_AncientComplex_Giver", s => s.Set("discoveryMethod", "QuestDiscoveredFromOrbitalScanner".Translate().Resolve()));
            var hack = Fresh("AncientComplex_Standard");
            // Skip the five relic-info subquests (one is the hack above) and reveal the relic's altar.
            var hunt = Fresh("RelicHunt", after: q => Find.SignalManager.SendSignal(new Signal(
                q.PartsListForReading.OfType<QuestPart_SubquestGenerator_RelicHunt>().Single().outSignalsCompleted.Single())));
            foreach (var q in new[] { loot, mech, giver, hack, hunt })
            {
                var site = SiteOf(q);
                SelfTest.Check(site != null && site.Spawned && Landmarks.Area(site.Tile).All(c => !Landmarks.Generated(c)),
                    $"complex: {q.root.defName} site {site?.ID} parts={string.Join(",", site?.parts.Select(p => p.def.defName) ?? new string[0])} is on a fresh area");
            }
            SelfTest.Check(mission.State == QuestState.Ongoing, $"complex: mission accepted ({mission.State})");

            foreach (var step in Mission(home, mission)) yield return step;
            foreach (var step in Loot(loot, "loot")) yield return step;
            foreach (var step in Loot(mech, "mechanitor")) yield return step;
            foreach (var step in Loot(giver, "giver")) yield return step;
            foreach (var step in Hack(hack)) yield return step;
            foreach (var step in Altar(hunt)) yield return step;
        }

        static Site SiteOf(Quest quest) => quest.PartsListForReading.OfType<QuestPart_SpawnWorldObject>().Select(p => p.worldObject).OfType<Site>().FirstOrDefault();
        static IEnumerable<Thing> AreaThings(IntVec3 center) => Windows.All.SelectMany(w =>
            w.map.listerThings.AllThings.Where(t => t.Spawned && Windows.Distance(Windows.Chunk(w, t), center) <= 2));
        static Func<bool> TicksUntil(Func<bool> done, int max)
        {
            int limit = Find.TickManager.TicksGame + max;
            return Until(() => { KeepAlive(Windows.All.SelectMany(w => w.Group).ToList()); return done() || Find.TickManager.TicksGame >= limit; });
        }

        // Relocate builds a new window and closes the old one: always look the group's window up again.
        static Window GroupWindow() => Windows.All.First(w => w.Group.Any(p => p.IsColonist));
        static IEnumerable<Func<bool>> Visit(Site site)
        {
            yield return () => !Loading.Busy;
            Windows.Relocate(GroupWindow(), Destinations.Address(site.Tile));
            yield return () => !Loading.Busy;
            yield return WindowTicks(35);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
        }

        // Every hostile that would keep Site.Tick from firing NoActiveThreats: awake or dormant pawns and turrets.
        static bool ClearThreats(IntVec3 center)
        {
            bool any = false;
            foreach (var w in Windows.All)
                foreach (var target in w.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer).ToList())
                {
                    var t = target.Thing;
                    if (!t.Spawned || Windows.Distance(Windows.Chunk(w, t), center) > 2) continue;
                    if (t is Pawn p) p.Kill(null); else t.Destroy(DestroyMode.KillFinalize);
                    any = true;
                }
            return any;
        }

        static IEnumerable<Func<bool>> Leave(Site site, string label)
        {
            yield return () => !Loading.Busy;
            Windows.Relocate(GroupWindow(), Destinations.Address(site.Tile) + new IntVec3(9, 0, 0));
            yield return () => !Loading.Busy;
            yield return WindowTicks(60);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(!site.Spawned && !ChunkStore.Current.Sites.Any(r => r.Id == site.ID), $"complex {label}: site removed after leaving");
        }

        static IEnumerable<Func<bool>> Loot(Quest quest, string label)
        {
            var site = SiteOf(quest); var center = Destinations.Address(site.Tile);
            foreach (var step in Visit(site)) yield return step;
            var things = AreaThings(center).ToList();
            var actions = things.OfType<SignalAction_DormancyWakeUp>().Where(a => a.lord?.ownedPawns.Count > 0).ToList();
            SelfTest.Check(actions.All(a => a.Map.lordManager.lords.Contains(a.lord) &&
                a.lord.ownedPawns.All(p => p.Map == a.Map && p.lord == a.lord)),
                $"complex {label}: {actions.Count} live wake triggers retain their defender groups");
            SelfTest.Check(Find.Maps.Any(m => m.IsPlayerHome), $"complex {label}: quest home after relocation");
            SelfTest.Check(ChunkStore.Current.Sites.Any(r => r.Id == site.ID) && things.Any(t => t.def.defName.StartsWith("Ancient") && t.def.building != null),
                $"complex {label}: complex built in chunks ({things.Count(t => t.def.defName.StartsWith("Ancient"))} ancient things, " +
                $"{things.OfType<Pawn>().Count(p => p.HostileTo(Faction.OfPlayer))} hostile pawns)");
            // A complex can roll only latent threats; then vanilla also succeeds on arrival.
            if (ClearThreats(center)) SelfTest.Check(quest.State == QuestState.Ongoing, $"complex {label}: quest ongoing while threats remain ({quest.State})");
            // Clearing can trip triggers that bring more threats; keep clearing like a player would.
            yield return TicksUntil(() => { ClearThreats(center); return quest.State != QuestState.Ongoing; }, 2500);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(site.firedNoActiveThreatsSignal && quest.State == QuestState.EndedSuccess, $"complex {label}: quest succeeds once the area is clear ({quest.State})");
            foreach (var step in Leave(site, label)) yield return step;
        }

        static IEnumerable<Func<bool>> Hack(Quest quest)
        {
            var site = SiteOf(quest); var center = Destinations.Address(site.Tile);
            int questId = quest.id, siteId = site.ID, count = CountTerminals(quest);
            foreach (var step in Visit(site)) yield return step;
            var terminals = AreaThings(center).Where(t => t.def == ThingDefOf.AncientTerminal && !t.questTags.NullOrEmpty()).Select(t => t.thingIDNumber).ToList();
            SelfTest.Check(count > 0 && terminals.Count == count, $"complex hack: all {count} quest terminals built in chunks (found {terminals.Count})");
            var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_complex_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_complex_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            quest = Find.QuestManager.QuestsListForReading.Single(q => q.id == questId);
            site = Find.WorldObjects.Sites.Single(s => s.ID == siteId);
            var pawn = GroupWindow().Group.First(p => p.IsColonist);
            var loaded = AreaThings(center).Where(t => terminals.Contains(t.thingIDNumber)).ToList();
            SelfTest.Check(AreaThings(center).OfType<SignalAction_DormancyWakeUp>()
                .All(a => a.lord == null || a.Map.lordManager.lords.Contains(a.lord)),
                "complex hack: wake triggers reference local defenders after reload");
            SelfTest.Check(quest.State == QuestState.Ongoing && loaded.Count == terminals.Count && loaded.All(t => !t.questTags.NullOrEmpty()),
                "complex hack: quest and tagged terminals survive save/load");
            foreach (var t in loaded) { var comp = t.TryGetComp<CompHackable>(); comp.Hack(comp.defence, pawn); }
            yield return WindowTicks(60);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(quest.State == QuestState.EndedSuccess, $"complex hack: quest succeeds once every terminal is hacked ({quest.State})");
            foreach (var step in Leave(site, "hack")) yield return step;
        }
        static int CountTerminals(Quest quest) => quest.PartsListForReading.OfType<QuestPart_PassAllActivable>().Single().inSignals.Count;

        static IEnumerable<Func<bool>> Altar(Quest hunt)
        {
            // The hack step saved and reloaded the game: look the quest up in the loaded game.
            int huntId = hunt.id;
            hunt = Find.QuestManager.QuestsListForReading.Single(q => q.id == huntId);
            var site = SiteOf(hunt); var center = Destinations.Address(site.Tile);
            foreach (var step in Visit(site)) yield return step;
            var w = GroupWindow();
            var relic = site.parts.Select(p => p.relicThing).Single(t => t != null);
            SelfTest.Check(ChunkStore.Current.Sites.Single(r => r.Id == site.ID).Loot.Contains(relic.thingIDNumber) && relic.MapHeld == w.map &&
                Windows.Distance(Windows.Chunk(w, relic.SpawnedParentOrMe), center) <= 2, "complex altar: relic built in chunks and tracked");
            var pawn = w.Group.First(p => p.IsColonist);
            if (relic.Spawned) relic.DeSpawn(); else relic.holdingOwner.Remove(relic);
            SelfTest.Check(pawn.inventory.innerContainer.TryAdd(relic, false), "complex altar: colonist took the relic");
            yield return WindowTicks(60);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(hunt.State == QuestState.EndedSuccess && !site.Spawned, $"complex altar: relic hunt succeeds and the site is removed ({hunt.State})");
        }

        static IEnumerable<Func<bool>> Mission(Window home, Quest quest)
        {
            yield return TicksUntil(() => QuestShuttle(quest)?.Spawned == true, 5000);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var shuttle = QuestShuttle(quest);
            if (!SelfTest.Check(shuttle?.Map == home.map, $"complex mission: shuttle landed at home ({shuttle?.Map?.uniqueID})")) yield break;
            var crew = new List<Pawn>();
            void Board(IEnumerable<Pawn> pawns)
            {
                var transporter = shuttle.TryGetComp<CompTransporter>();
                foreach (var p in pawns.ToList()) { crew.Add(p); p.DeSpawn(); transporter.innerContainer.TryAdd(p); }
            }
            Board(home.map.mapPawns.FreeColonistsSpawned.OrderByDescending(HackUtility.IsCapableOfHacking).Take(shuttle.TryGetComp<CompShuttle>().requiredColonistCount));
            Site site = null;
            bool AtSite() => (site = SiteOf(quest)) != null && shuttle.Spawned && Windows.IsWindow(shuttle.Map) &&
                Windows.Distance(Windows.Chunk(shuttle.Map.GetComponent<Window>(), shuttle), Destinations.Address(site.Tile)) <= 2;
            yield return TicksUntil(() => AtSite() && crew.All(p => p.Spawned), 60000);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            if (!SelfTest.Check(AtSite() && crew.All(p => p.Spawned && p.Map == shuttle.Map), $"complex mission: shuttle landed beside the site in a window (maps={Find.Maps.Count})")) yield break;
            var center = Destinations.Address(site.Tile);
            var terminals = AreaThings(center).Where(t => t.def == ThingDefOf.AncientTerminal && !t.questTags.NullOrEmpty()).ToList();
            SelfTest.Check(terminals.Count == CountTerminals(quest), $"complex mission: {terminals.Count} quest terminals built in chunks");
            foreach (var t in terminals) { var comp = t.TryGetComp<CompHackable>(); comp.Hack(comp.defence, crew.First(HackUtility.IsCapableOfHacking)); }
            yield return WindowTicks(60);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            crew.Clear();
            Board(shuttle.Map.mapPawns.FreeColonistsSpawned);
            yield return TicksUntil(() => quest.State != QuestState.Ongoing && crew.All(p => p.Spawned), 60000);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(quest.State == QuestState.EndedSuccess && !site.Spawned, $"complex mission: quest succeeds after the shuttle leaves the site ({quest.State})");
            SelfTest.Check(crew.All(p => p.Spawned && p.Map == home.map), $"complex mission: crew returned home ({string.Join(",", crew.Select(p => p.MapHeld?.uniqueID))})");
            // The empty shuttle flies off after unloading; leaving before that would store it in a chunk (#94).
            yield return TicksUntil(() => !shuttle.Spawned, 5000);
            SelfTest.Check(!shuttle.Spawned, "complex mission: shuttle flew away");
        }
        static Thing QuestShuttle(Quest quest) => quest.PartsListForReading.OfType<QuestPart_RequiredShuttleThings>().Select(p => p.shuttle).FirstOrDefault()
            ?? Find.Maps.SelectMany(m => m.listerThings.AllThings).FirstOrDefault(t => t.TryGetComp<CompShuttle>() != null && t.questTags != null && t.questTags.Any(q => q.StartsWith("Quest" + quest.id + ".")));
    }
}
