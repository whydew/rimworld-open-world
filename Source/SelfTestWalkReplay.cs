using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Verse;
using RimWorld;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> WalkReplay()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var previous = Current.Game;
            GameDataSaveLoader.LoadGame("OpenWorldFixture");
            yield return () => Current.Game != previous && Perf.PerfProbe.Ready;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Frames(5);
            var home = Windows.All.OrderByDescending(w => w.Group.Count).First();
            var origin = home.GlobalCell(home.StartCell);
            var away = Windows.All.Single(w => w != home);
            var pawn = away.Group.Single(p => p.IsColonistPlayerControlled);
            var crew = new List<Pawn> { pawn };
            var at = away.GlobalCell(pawn.Position);
            SelfTest.Info($"walkreplay: from={at} home={origin} pawn={pawn.LabelShort}");
            // The saved walker is at the west edge of an unowned, stored chunk.
            if (!SelfTest.Check(away.InRange(6147, 1349) && !away.Owns(6147, 1349) && !home.Owns(6147, 1349)
                && ChunkStore.Current.HasSnapshot(6147, 1349), "walkreplay: stored gap ahead")) yield break;
            bool Home() => pawn.Spawned && pawn.Map == home.map && home.GlobalCell(pawn.Position).DistanceTo(origin) <= 30
                && Windows.All.Count == 1 && !Loading.Busy;
            int start = Find.TickManager.TicksGame;
            pawn.drafter.Drafted = true;
            bool ordered = away.WalkToGlobal(crew, origin);
            SelfTest.Check(ordered, "walkreplay: issued return order");
            if (ordered)
            {
                yield return Until(() =>
                {
                    KeepAlive(crew);
                    Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                    return Find.TickManager.TicksGame - start > 18000 || Home();
                });
            }
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(Home(), "walkreplay: reunited at home on one order");
            TravelInvariant("return", "walkreplay");

            // Last operation on the isolated fixture. Regenerate the two known slow shrine
            // chunks in a pawn-free slot on a populated map, with the usual step budget.
            var map = home.map;
            var gen = new ChunkGenerator(GlobalGrid.Current);
            foreach (var address in new[] { new IntVec3(6159, 0, 1356), new IntVec3(6162, 0, 1347) })
            {
                var rect = Windows.Addresses(home).Where(c => home.Owns(c.x, c.z))
                    .OrderByDescending(c => Windows.Distance(c, home.Center)).Select(c => home.SlotRect(c.x, c.z))
                    .First(r => !map.mapPawns.AllPawnsSpawned.Any(p => r.Contains(p.Position)));
                var snap = ChunkSnapshot.Capture(map, rect);
                foreach (var _ in ChunkSnapshot.UnloadManySteps(map, new[] { snap }, clearToVoid: true)) { }
                var sw = Stopwatch.StartNew();
                double worst = 0;
                foreach (var _ in gen.GenerateSteps(map, address.x, address.z, rect))
                {
                    worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds);
                    sw.Restart();
                }
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds);
                SelfTest.Check(map.listerThings.ThingsOfDef(ThingDefOf.AncientCryptosleepCasket).Any(t => rect.Contains(t.Position)),
                    $"walkreplay: shrine caskets present at {address}");
                SelfTest.Check(worst <= 351, $"walkreplay: generated {address} worst={worst:F1} ms");
            }
        }
    }
}
