using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        // A colony of mechanoids alone (Mechanoid Hivemind's scenario starts this way): with every human gone the
        // colony mechs hold and move the window. Vanilla's own game over is held off, as such a scenario mod does.
        public static IEnumerable<Func<bool>> MechOnly()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            if (!SelfTest.Check(ModsConfig.BiotechActive, "mechonly: Biotech active")) yield break;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var w = Windows.All.Single(); var map = w.map;
            var humans = w.Group.Where(p => p.RaceProps.Humanlike).ToList();
            if (!SelfTest.Check(humans.Count > 0, "mechonly: start has human colonists")) yield break;
            var mech = PawnGenerator.GeneratePawn(new PawnGenerationRequest(PawnKindDef.Named("Mech_Lifter"), Faction.OfPlayer));
            GenSpawn.Spawn(mech, CellFinder.StandableCellNear(humans[0].Position, map, 5), map);
            SelfTest.Check(!Windows.MechOnly(Faction.OfPlayer) && !Windows.Anchors(w).Contains(mech), "mechonly: with humans alive the mech is no anchor");

            foreach (var p in map.mapPawns.AllPawns.Where(p => p.RaceProps.Humanlike && p.Faction == Faction.OfPlayer).ToList()) p.Destroy();
            Func<bool> Ticks(int count)
            {
                int target = Find.TickManager.TicksGame + count;
                return Until(() =>
                {
                    Find.GameEnder.gameEnding = false;
                    if (Loading.Busy) { target = Math.Max(target, Find.TickManager.TicksGame + 31); return false; }
                    return Find.TickManager.TicksGame >= target;
                });
            }
            yield return Ticks(120); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(Windows.MechOnly(Faction.OfPlayer), "mechonly: no humans left, colony is mech-only");
            if (!SelfTest.Check(Windows.All.Count == 1 && Find.Maps.Contains(map) && mech.Spawned && mech.Map == map,
                $"mechonly: window stays open for the mech (windows={Windows.All.Count} map={Find.Maps.Contains(map)} spawned={mech.Spawned})")) yield break;

            var center = w.Center; var home = Windows.Chunk(w, mech);
            var east = Windows.Addresses(w).Where(c => w.Owns(c.x, c.z) && c.z == home.z).OrderByDescending(c => Windows.Distance(c, home)).First();
            WindowTeleport(mech, east);
            yield return Ticks(300); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Info($"mechonly: centre {center} -> {w.Center}, mech chunk {Windows.Chunk(w, mech)}");
            SelfTest.Check(w.Center != center && Windows.Distance(w.Center, Windows.Chunk(w, mech)) < Windows.Distance(center, Windows.Chunk(w, mech)),
                "mechonly: window follows the mech");

            var human = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
            GenSpawn.Spawn(human, CellFinder.StandableCellNear(mech.Position, map, 5), map);
            yield return Ticks(1); Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(!Windows.MechOnly(Faction.OfPlayer) && !Windows.Anchors(w).Contains(mech), "mechonly: a new human colonist takes over anchoring");
            SelfTest.Check(SelfTest.Errors == 0, $"mechonly: zero red errors ({SelfTest.Errors})");
        }
    }
}
