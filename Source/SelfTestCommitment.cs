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
            var pod = (Building_CryptosleepCasket)ThingMaker.MakeThing(DefDatabase<ThingDef>.GetNamed("CryptosleepCasket"));
            pod.SetFaction(Faction.OfPlayer);
            GenSpawn.Spawn(pod, cell, w.map);
            sleeper.DeSpawn();
            if (!SelfTest.Check(pod.TryAcceptThing(sleeper, false), "commitment: colonist entered casket")) yield break;
            int podId = pod.thingIDNumber, sleeperId = sleeper.thingIDNumber;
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
            if (!SelfTest.Check(Stored().Contains(pod), "commitment: occupied casket stored")) yield break;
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
                pod = Stored().OfType<Building_CryptosleepCasket>().Single(p => p.thingIDNumber == podId);
                SelfTest.Check(pod.ContainedThing?.thingIDNumber == sleeperId, "commitment: sleeper restored");
                if (shuttleId >= 0)
                {
                    var shuttle = Stored().Single(t => t.thingIDNumber == shuttleId);
                    SelfTest.Check(shuttle.TryGetComp<CompShuttle>()?.shipParent?.shipThing == shuttle, "commitment: transport ship references the stored shuttle");
                }
            }
            foreach (var pawn in Find.Maps.SelectMany(m => m.mapPawns.FreeColonistsSpawned).ToList()) pawn.DeSpawn();
            Find.GameEnder.CheckOrUpdateGameOver();
            SelfTest.Check(!Find.GameEnder.gameEnding, "commitment: stored sleeper prevents defeat");
            pod.GetDirectlyHeldThings().Clear();
            Find.GameEnder.CheckOrUpdateGameOver();
            SelfTest.Check(Find.GameEnder.gameEnding, "commitment: empty casket permits defeat");
        }
    }
}
