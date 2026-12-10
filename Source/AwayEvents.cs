using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static class AwayEvents
    {
        public static bool Enabled = true;
        public static float ChancePerDay = .04f;
        public sealed class Report
        {
            public int X, Z, Days, BuildingsDamaged, BuildingsDestroyed, StacksStolen, ItemsStolen;
            public IntVec3 Cell;
            public Map Map;
        }
        public static readonly List<Report> Pending = new List<Report>();
        public static Report Last;

        public static void Resolve(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            if (!Enabled || elapsed < 60000) return;
            var things = snapshot.Things.Where(t => t.Spawned && t.Map == map).ToList();
            var buildings = things.OfType<Building>().Where(t => t.Faction == Faction.OfPlayer).ToList();
            if (buildings.Count == 0) return;
            var timer = Stopwatch.StartNew();
            int days = elapsed / 60000;
            float chance = 1f - (float)Math.Pow(1f - ChancePerDay, days), roll;
            var report = new Report { X = snapshot.X, Z = snapshot.Z, Days = days, Cell = buildings[0].Position, Map = map };
            bool raided;
            Rand.PushState(Gen.HashCombineInt(Gen.HashCombineInt(snapshot.X, snapshot.Z), snapshot.UnloadTick));
            try
            {
                roll = Rand.Value;
                raided = chance >= 1f || roll < chance;
                if (raided)
                {
                    foreach (var building in buildings)
                    {
                        if (!building.Spawned || Rand.Value >= .5f) continue;
                        int hp = building.HitPoints - (int)(Rand.Range(.2f, 1.2f) * building.MaxHitPoints);
                        if (hp <= 0) { building.Destroy(DestroyMode.KillFinalize); report.BuildingsDestroyed++; }
                        else { building.HitPoints = hp; report.BuildingsDamaged++; }
                    }
                    foreach (var thing in things)
                    {
                        if (!thing.Spawned || !thing.def.EverHaulable || thing is Pawn || thing is Corpse || thing is Building || thing is Plant || Rand.Value >= .5f) continue;
                        report.StacksStolen++; report.ItemsStolen += thing.stackCount;
                        thing.Destroy(DestroyMode.Vanish);
                    }
                    Pending.Add(report); Last = report;
                }
            }
            finally { Rand.PopState(); }
            if (SelfTest.Enabled) SelfTest.Info($"away chunk=({snapshot.X},{snapshot.Z}) days={days} chance={chance:F4} roll={roll:F4} raided={raided} damaged={report.BuildingsDamaged} destroyed={report.BuildingsDestroyed} stacksStolen={report.StacksStolen} itemsStolen={report.ItemsStolen} ms={timer.Elapsed.TotalMilliseconds:F2}");
        }

        public static void Flush()
        {
            if (Pending.Count == 0) return;
            string text = $"While you were away, raiders hit {Pending.Count} outpost(s):\n" + string.Join("\n", Pending.Select(r =>
                $"Chunk ({r.X},{r.Z}), {r.Days} days: {r.BuildingsDamaged} buildings damaged, {r.BuildingsDestroyed} destroyed; {r.ItemsStolen} items stolen in {r.StacksStolen} stacks."));
            var targets = new LookTargets(Pending.Where(r => Find.Maps.Contains(r.Map)).Select(r => new TargetInfo(r.Cell, r.Map)));
            Find.LetterStack.ReceiveLetter("Raided while away", text, LetterDefOf.NegativeEvent, targets);
            Pending.Clear();
        }
    }

    public sealed class AwayEventManager : GameComponent
    {
        public AwayEventManager(Game game) { AwayEvents.Pending.Clear(); AwayEvents.Last = null; }
        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % 30 == 0) AwayEvents.Flush();
        }
    }
}
