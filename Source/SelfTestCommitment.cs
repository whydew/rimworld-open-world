using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Commitment()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            const string slot = "OpenWorld_commitment_selftest";
            Current.Game.Info.permadeathMode = true;
            Current.Game.Info.permadeathModeUniqueName = slot;
            var w = Windows.All.Single();
            var sleeper = w.Group.First();
            var home = Windows.Chunk(w, sleeper);
            var cell = w.SlotRect(home.x, home.z).CenterCell + new IntVec3(10, 0, 0);
            ClearFixture(w.map, CellRect.CenteredOn(cell, 6));
            var shelf = (Building_Bookcase)ThingMaker.MakeThing(ThingDef.Named("BookcaseSmall"), ThingDefOf.WoodLog);
            GenSpawn.Spawn(shelf, cell + IntVec3.East * 4, w.map);
            int authors = BookAuthor.VerifiedAuthors;
            var novel = ThingMaker.MakeThing(ThingDef.Named("Novel"));
            ((Book)novel).GenerateBook();
            SelfTest.Check(BookAuthor.VerifiedAuthors > authors, "commitment: temporary book author has no pawn relations");
            int novelId = novel.thingIDNumber;
            SelfTest.Check(shelf.GetDirectlyHeldThings().TryAdd(novel), "commitment: book filed");
            int packId = -1;
            if (ModsConfig.BiotechActive)
            {
                var bank = ThingMaker.MakeThing(ThingDef.Named("GeneBank"));
                GenSpawn.Spawn(bank, cell + IntVec3.North * 4, w.map);
                var pack = ThingMaker.MakeThing(ThingDefOf.Genepack);
                packId = pack.thingIDNumber;
                SelfTest.Check(bank.TryGetComp<CompGenepackContainer>().innerContainer.TryAdd(pack), "commitment: gene bank filled");
            }
            int shuttleId = -1;
            if (ModsConfig.RoyaltyActive)
            {
                var ship = TransportShipMaker.MakeTransportShip(DefDatabase<TransportShipDef>.GetNamed("Ship_Shuttle"), null);
                GenSpawn.Spawn(ship.shipThing, cell + new IntVec3(-4, 0, 0), w.map);
                shuttleId = ship.shipThing.thingIDNumber;
            }
            Windows.Relocate(w, home + new IntVec3(20, 0, 0));
            yield return () => !Loading.Busy;
            IEnumerable<Thing> Stored() => ChunkStore.Current.Snapshots.SelectMany(s => s.Things);
            if (!SelfTest.Check(Stored().Any(), "commitment: first window stored")) yield break;
            w = sleeper.Map.GetComponent<Window>();
            home = Windows.Chunk(w, sleeper);
            cell = w.SlotRect(home.x, home.z).CenterCell + new IntVec3(10, 0, 0);
            ClearFixture(w.map, CellRect.CenteredOn(cell, 6));
            // Vanilla counts only player-ejectable caskets for game over. The
            // ordinary cryptosleep casket requires a rescuer, the ship pod doesn't.
            var pod = (Building_CryptosleepCasket)ThingMaker.MakeThing(ThingDefOf.Ship_CryptosleepCasket);
            pod.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(pod, cell, w.map);
            sleeper.DeSpawn();
            if (!SelfTest.Check(pod.TryAcceptThing(sleeper, false), "commitment: colonist entered casket")) yield break;
            SelfTest.Check(pod.def.building.isPlayerEjectable && w.map.mapPawns.FreeColonistsSpawnedOrInPlayerEjectablePodsCount
                == w.map.mapPawns.FreeColonistsSpawned.Count + 1, "commitment: vanilla counts the sleeper before travel");
            int podId = pod.thingIDNumber, sleeperId = sleeper.thingIDNumber;
            Windows.Relocate(w, home + new IntVec3(20, 0, 0));
            yield return () => !Loading.Busy;
            if (!SelfTest.Check(pod.Spawned && Windows.Anchors(w).Contains(pod) && Windows.All.Count == 2,
                "commitment: occupied casket keeps its window active")) yield break;
            for (int i = 0; i < 2; i++)
            {
                Find.TickManager.DebugSetTicksGame(Find.TickManager.TicksGame + 400);
                int tick = Find.TickManager.TicksGame;
                var hashes = StoreHashes();
                var images = FrozenHashes().ToList();
                TravelInvariant("before save", "commitment");
                Find.Autosaver.DoAutosave();
                if (!SelfTest.Check(File.Exists(GenFilePaths.FilePathForSavedGame(slot)), "commitment: named slot written")) yield break;
                var previous = Current.Game;
                GameDataSaveLoader.LoadGame(slot);
                yield return () => Current.Game != previous && Perf.PerfProbe.Ready;
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(Current.Game.Info.permadeathMode && Current.Game.Info.permadeathModeUniqueName == slot &&
                    Find.TickManager.TicksGame == tick, $"commitment: slot restored at tick {tick}");
                SelfTest.Check(hashes.SequenceEqual(StoreHashes()) && images.SequenceEqual(FrozenHashes()), "commitment: stored contents and images intact");
                TravelInvariant("reloaded", "commitment");
                pod = Find.Maps.SelectMany(m => m.listerThings.AllThings).OfType<Building_CryptosleepCasket>().Single(p => p.thingIDNumber == podId);
                SelfTest.Check(pod.ContainedThing?.thingIDNumber == sleeperId, "commitment: sleeper restored");
                SelfTest.Check(Stored().OfType<Building_Bookcase>().Any(b => b.HeldBooks.Any(book => book.thingIDNumber == novelId)),
                    "commitment: book stays in stored shelf");
                if (packId >= 0)
                    SelfTest.Check(Stored().Any(t => t.TryGetComp<CompGenepackContainer>()?.innerContainer.Any(pack => pack.thingIDNumber == packId) == true),
                        "commitment: genepack stays inside the stored bank");
                if (shuttleId >= 0)
                {
                    var shuttle = Stored().Single(t => t.thingIDNumber == shuttleId);
                    SelfTest.Check(shuttle.TryGetComp<CompShuttle>()?.shipParent?.shipThing == shuttle, "commitment: transport ship references the stored shuttle");
                }
            }
            foreach (var pawn in Find.Maps.SelectMany(m => m.mapPawns.FreeColonistsSpawned).ToList()) pawn.DeSpawn();
            Find.GameEnder.CheckOrUpdateGameOver();
            SelfTest.Check(!Find.GameEnder.gameEnding, "commitment: anchored sleeper prevents defeat");
            pod.GetDirectlyHeldThings().Clear();
            Find.GameEnder.CheckOrUpdateGameOver();
            SelfTest.Check(Find.GameEnder.gameEnding, "commitment: empty casket permits defeat");
        }
    }
}
