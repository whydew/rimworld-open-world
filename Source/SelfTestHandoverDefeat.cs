using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // One free colonist and a sealed prisoner (an anchor that is not a free colonist), so the colonist is the pawn
        // that leaves in a split, rejoins in a merge and moves in a relocate. Vanilla runs its game-over check on any
        // pawn spawn, death or faction change; the probe forces it after every loading step while the colonist is despawned.
        public static IEnumerable<Func<bool>> HandoverDefeat()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            bool catchup = CatchUp.Enabled, split = Windows.AutoSplit, merge = Windows.AutoMerge;
            CatchUp.Enabled = false; Windows.AutoSplit = Windows.AutoMerge = false;
            Pawn solo = null, prisoner = null; string phase = null;
            int gapStart = -1, gapSteps = 0, gapFrame = -1, gapFrames = 0, gapTicks = 0; bool ending = false;
            bool GameOverLetter() => Find.LetterStack.LettersListForReading.Any(l => l.def == LetterDefOf.GameEnded);
            void Probe()
            {
                if (solo == null || phase == null) return;
                if (!solo.Spawned)
                {
                    if (gapStart < 0) gapStart = Find.TickManager.TicksGame;
                    gapSteps++; if (gapFrame != Time.frameCount) { gapFrame = Time.frameCount; gapFrames++; }
                    gapTicks = Math.Max(gapTicks, Find.TickManager.TicksGame - gapStart);
                    Find.GameEnder.CheckOrUpdateGameOver();
                }
                else gapStart = -1;
                if (Find.GameEnder.gameEnding && !ending) { ending = true; SelfTest.Info($"handoverdefeat: game-over countdown started in {phase} gap step {gapSteps}"); }
            }
            void Begin(string name) { phase = name; gapStart = gapFrame = -1; gapSteps = gapFrames = gapTicks = 0; ending = false; }
            void End()
            {
                SelfTest.Info($"handoverdefeat gap phase={phase} steps={gapSteps} frames={gapFrames} ticks={gapTicks}");
                SelfTest.Check(gapSteps > 0, $"handoverdefeat: {phase} despawned the only colonist for {gapSteps} loading steps");
                SelfTest.Check(!ending && !Find.GameEnder.gameEnding && !GameOverLetter(), $"handoverdefeat: no game-over check fired across the {phase}");
                phase = null;
            }
            Func<bool> Done(Func<bool> done) => Until(() => { KeepAlive(new List<Pawn> { solo, prisoner }); return done(); });
            Loading.StepDone = Probe;
            try
            {
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                var w = Windows.All.Single(); w.AutoMove = false;
                var colonists = w.Group.Where(p => p.IsFreeColonist).ToList();
                if (!SelfTest.Check(Windows.All.Count == 1 && colonists.Count > 0, "handoverdefeat: one window with colonists")) yield break;
                solo = colonists[0];
                solo.drafter.Drafted = true;
                foreach (var p in w.map.mapPawns.AllPawnsSpawned.Where(p => p != solo && p.Faction == Faction.OfPlayer).ToList()) p.Destroy();
                var home = Windows.Chunk(w, solo); WindowTeleport(solo, home);
                var cell = w.SlotRect(home.x, home.z).CenterCell + new IntVec3(-8, 0, 8);
                ClearFixture(w.map, CellRect.CenteredOn(cell, 3)); BuildWalls(w.map, CellRect.CenteredOn(cell, 2), true);
                var enemy = Find.FactionManager.RandomEnemyFaction();
                prisoner = PawnGenerator.GeneratePawn(new PawnGenerationRequest(enemy.RandomPawnKind(), enemy));
                prisoner.equipment?.DestroyAllEquipment(); prisoner.inventory?.DestroyAll();
                GenSpawn.Spawn(prisoner, cell, w.map); prisoner.guest.SetGuestStatus(Faction.OfPlayer, GuestStatus.Prisoner);
                prisoner.guest.WaitInsteadOfEscapingForDefaultTicks(); // open arrival cells after the relocate
                w.map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms(); FloodFillerFog.FloodUnfog(solo.Position, w.map);
                // Vanilla skips the check before tick 300.
                yield return WindowTicks(Math.Max(1, 301 - Find.TickManager.TicksGame)); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                int free = Find.Maps.Sum(m => m.mapPawns.FreeColonistsSpawnedCount);
                SelfTest.Check(free == 1 && prisoner.IsPrisonerOfColony && w.Group.Count == 2, $"handoverdefeat: one free colonist ({free}) and a prisoner anchor");
                Find.GameEnder.CheckOrUpdateGameOver();
                SelfTest.Check(!Find.GameEnder.gameEnding, "handoverdefeat: no game over while the colonist is spawned");

                WindowTeleport(solo, home + new IntVec3(Windows.LinkDistance + 1, 0, 0));
                yield return () => !Loading.Busy;
                Begin("split"); Windows.Split(w, new List<Pawn> { solo });
                if (!SelfTest.Check(Loading.Busy, "handoverdefeat: split queued")) yield break;
                yield return Done(() => !Loading.Busy);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; End();
                var away = solo.Map?.GetComponent<Window>();
                if (!SelfTest.Check(Windows.All.Count == 2 && away != null && away != w && prisoner.Map == w.map, "handoverdefeat: colonist split into its own window; prisoner stayed")) yield break;

                yield return () => !Loading.Busy;
                Begin("merge"); Windows.Merge(away, w);
                if (!SelfTest.Check(Loading.Busy, "handoverdefeat: merge queued")) yield break;
                yield return Done(() => !Loading.Busy);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; End();
                if (!SelfTest.Check(Windows.All.Count == 1 && solo.Map == w.map && prisoner.Map == w.map, "handoverdefeat: merge reunited colonist and prisoner")) yield break;

                yield return () => !Loading.Busy;
                var oldMap = w.map;
                Begin("relocate"); Windows.Relocate(w, home + new IntVec3(20, 0, 0));
                if (!SelfTest.Check(Loading.Busy, "handoverdefeat: relocate queued")) yield break;
                yield return Done(() => !Loading.Busy);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused; End();
                SelfTest.Check(Windows.All.Count == 1 && !Find.Maps.Contains(oldMap) && solo.Spawned && prisoner.Spawned && solo.Map == prisoner.Map, "handoverdefeat: relocate moved colonist and prisoner into one new window and closed the old one");

                // Past vanilla's 400-tick countdown: no letter appears later either.
                yield return WindowTicks(450); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(!Find.GameEnder.gameEnding && !GameOverLetter() && !solo.Dead, "handoverdefeat: no game over 450 ticks after the transitions");
                solo.Kill(null);
                Find.GameEnder.CheckOrUpdateGameOver();
                SelfTest.Check(solo.Dead && Find.GameEnder.gameEnding, "handoverdefeat: last colonist death starts the countdown");
                yield return WindowTicks(450); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                SelfTest.Check(GameOverLetter(), "handoverdefeat: genuine game over sends the letter");
                // Keep a live window for the shared performance summary after the negative control.
                if (!SelfTest.NoPerf)
                {
                    var replacement = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                    GenSpawn.Spawn(replacement, CellFinder.StandableCellNear(prisoner.Position, prisoner.Map, 10), prisoner.Map);
                    replacement.drafter.Drafted = true;
                }
                SelfTest.Check(SelfTest.Errors == 0, $"handoverdefeat: zero red errors ({SelfTest.Errors})");
            }
            finally { Loading.StepDone = null; CatchUp.Enabled = catchup; Windows.AutoSplit = split; Windows.AutoMerge = merge; }
        }
    }
}
