using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // Kill a hostile base's defenders, store its chunk before the defeat check runs, save and load, and come back:
        // the reloaded chunk runs vanilla's defeat outcome once, and the defeated base stays defeated.
        public static IEnumerable<Func<bool>> Defeat()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Find.CurrentMap.GetComponent<Window>();
            var home = Destinations.Current.Entries.First(d => d.Landing).Chunk;
            var town = Destinations.Current.Entries.FirstOrDefault(d => d.Settlement?.Faction != null && d.Settlement.Faction.HostileTo(Faction.OfPlayer) &&
                !GlobalGrid.Current.IsPolar(d.Chunk.z) && Destinations.Current.Entries.Count(o => o.Settlement?.Faction == d.Settlement.Faction) > 1);
            if (!SelfTest.Check(town != null, "defeat: hostile settlement found")) yield break;
            int settlementId = town.Settlement.ID, factionId = town.Settlement.Faction.loadID; var chunk = town.Chunk;
            Settlement settlement = null; Faction faction = null, friend = null;
            void Reacquire()
            {
                w = Find.CurrentMap.GetComponent<Window>();
                settlement = Find.WorldObjects.AllWorldObjects.OfType<Settlement>().FirstOrDefault(s => s.ID == settlementId);
                faction = Find.FactionManager.AllFactions.First(f => f.loadID == factionId);
                friend = Find.FactionManager.AllFactions.FirstOrDefault(f => !f.Hidden && !f.IsPlayer && f != faction && f.HostileTo(faction) &&
                    f.PlayerGoodwill < 80 && Faction.OfPlayer.CanChangeGoodwillFor(f, 20));
            }
            Reacquire();
            SelfTest.Info($"defeat: {settlement.Label} ({faction.Name}) chunk={chunk} goodwillWith={friend?.Name ?? "none"}");
            List<Pawn> Defenders() => w.map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => p.RaceProps.Humanlike && !p.Dead &&
                Windows.Distance(Windows.Chunk(w, p), chunk) <= 1).ToList();
            IEnumerable<Func<bool>> Go(IntVec3 target)
            {
                Windows.Relocate(w, target);
                yield return () => !Loading.Busy;
                w = Find.CurrentMap.mapPawns.FreeColonistsSpawned.Count > 0 ? Find.CurrentMap.GetComponent<Window>() :
                    Windows.All.First(x => x.map.mapPawns.FreeColonistsSpawned.Count > 0);
            }

            foreach (var step in Go(chunk)) yield return step;
            if (!SelfTest.Check(town.TraderId >= 0 && Defenders().Count > 0, $"defeat: base built with {Defenders().Count} defenders")) yield break;
            var defenders = Defenders();
            var kind = defenders.First(p => GenHostility.IsActiveThreatToPlayer(p, canBeFogged: true)).kindDef;
            var ids = defenders.Select(p => p.thingIDNumber).ToList();
            var distant = w.SlotRect(chunk.x + 2, chunk.z).CenterCell;
            foreach (var p in defenders)
            {
                p.jobs.StopAll();
                p.Position = CellFinder.StandableCellNear(distant, w.map, 10);
                p.Notify_Teleported();
            }
            int before = friend?.PlayerGoodwill ?? 0;
            SelfTest.Check(w.map.mapPawns.FreeColonistsSpawned.Any(p => Windows.Distance(Windows.Chunk(w, p), chunk) <= 1) &&
                Defenders().Count == 0 && defenders.Any(p => GenHostility.IsActiveThreatToPlayer(p, canBeFogged: true)),
                "defeat: active defenders kited beyond one chunk");
            Settlements.CheckDefeated(w);
            if (!SelfTest.Check(!settlement.Destroyed && (friend?.PlayerGoodwill ?? 0) == before,
                "defeat: kiting does not defeat the base or award goodwill")) yield break;

            var original = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_defeat_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_defeat_selftest");
            yield return () => Current.Game != original && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Reacquire();
            Settlements.CheckDefeated(w);
            if (!SelfTest.Check(settlement is { Destroyed: false } && Defenders().Count == 0, "defeat: distant defenders still protect the base after save/load")) yield break;
            // Relocation builds the next window while the current map can still tick.
            // Leave the approach radius before killing the pursuers.
            foreach (var colonist in w.map.mapPawns.FreeColonistsSpawned.ToList()) Teleport(colonist, distant);
            foreach (var p in w.map.mapPawns.SpawnedPawnsInFaction(faction).Where(p => ids.Contains(p.thingIDNumber)).ToList()) p.Kill(null);
            foreach (var step in Go(home)) yield return step;
            yield return WindowTicks(300);
            SelfTest.Check(ChunkStore.Current.HasSnapshot(chunk.x, chunk.z) && !settlement.Destroyed,
                "defeat: chunk stored with dead defenders, no defeat while colonists are away");

            var stored = StoreHashes(); var game = Current.Game;
            GameDataSaveLoader.SaveGame("OpenWorld_defeat_selftest");
            GameDataSaveLoader.LoadGame("OpenWorld_defeat_selftest");
            yield return () => Current.Game != game && Current.ProgramState == ProgramState.Playing && Find.CurrentMap?.GetComponent<Window>().Initialized == true;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Reacquire();
            if (!SelfTest.Check(stored.SequenceEqual(StoreHashes()) && settlement is { Destroyed: false }, "defeat: stored chunk and settlement survive save/load")) yield break;
            int goodwill = friend?.PlayerGoodwill ?? 0;
            int letters = Find.LetterStack.LettersListForReading.Count;

            foreach (var step in Go(chunk)) yield return step;
            var outsider = PawnGenerator.GeneratePawn(new PawnGenerationRequest(kind, faction));
            GenSpawn.Spawn(outsider, CellFinder.StandableCellNear(w.map.mapPawns.FreeColonistsSpawned.First().Position, w.map, 5), w.map);
            FloodFillerFog.FloodUnfog(outsider.Position, w.map);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(!settlement.Destroyed && Defenders().Contains(outsider) && outsider.Faction == faction && GenHostility.IsActiveThreatToPlayer(outsider, canBeFogged: true), $"defeat: unrelated same-faction enemy present (active={outsider.mindState.Active}, disabled={outsider.ThreatDisabled(null)}, baseDestroyed={settlement.Destroyed})");
            Settlements.CheckDefeated(w);
            SelfTest.Check(settlement.Destroyed, "defeat: unrelated enemy does not protect the base");
            outsider.Destroy();
            yield return WindowTicks(300);
            var label = "LetterLabelFactionBaseDefeated".Translate().ToString();
            int DefeatLetters() => Find.LetterStack.LettersListForReading.Skip(letters).Count(l => l.Label == label);
            SelfTest.Check(settlement.Destroyed && !Find.WorldObjects.Settlements.Contains(settlement), "defeat: settlement world object removed after reload");
            SelfTest.Check(DefeatLetters() == 1, $"defeat: {DefeatLetters()} defeat letter(s)");
            SelfTest.Check(!Destinations.Current.Entries.Any(d => d.Settlement == settlement), "defeat: destination list updated");
            if (friend == null) SelfTest.Info("defeat: no faction eligible for the goodwill bonus; goodwill not checked");
            else SelfTest.Check(friend.PlayerGoodwill > goodwill, $"defeat: goodwill with {friend.Name} {goodwill}->{friend.PlayerGoodwill}");
            SelfTest.Check(!faction.defeated, "defeat: faction with other bases not defeated");

            foreach (var step in Go(home)) yield return step;
            foreach (var step in Go(chunk)) yield return step;
            yield return WindowTicks(300);
            SelfTest.Check(Defenders().Count == 0 && DefeatLetters() == 1, $"defeat: base stays defeated after another reload ({Defenders().Count} defenders, {DefeatLetters()} letters)");
        }
    }
}
