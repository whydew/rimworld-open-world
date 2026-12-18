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
        public static float BuildingHitChance = .5f, DamageMultiplier = 1f, ItemStealChance = .5f;
        public sealed class Report : IExposable
        {
            public int X, Z, Days, BuildingsDamaged, BuildingsDestroyed, StacksStolen, ItemsStolen, MapId;
            public IntVec3 Cell;
            public Map Map => Find.Maps.FirstOrDefault(m => m.uniqueID == MapId);
            public void ExposeData()
            {
                Scribe_Values.Look(ref X, "x"); Scribe_Values.Look(ref Z, "z"); Scribe_Values.Look(ref Days, "days"); Scribe_Values.Look(ref MapId, "map");
                Scribe_Values.Look(ref BuildingsDamaged, "damaged"); Scribe_Values.Look(ref BuildingsDestroyed, "destroyed");
                Scribe_Values.Look(ref StacksStolen, "stacks"); Scribe_Values.Look(ref ItemsStolen, "items"); Scribe_Values.Look(ref Cell, "cell");
            }
        }
        // Saved: a raid already applied must still be reported after a load.
        public static List<Report> Pending = new List<Report>();
        public static Report Last;

        internal static float RaidChance(float chancePerDay, int days) => 1f - (float)Math.Pow(1f - chancePerDay, days);
        internal static int ApplyBuildingHitDamage(int currentHp, int maxHp, float hitFraction, bool holdsPawn)
        {
            int hp = currentHp - (int)(hitFraction * maxHp);
            // A casket's destruction would injure its occupant; pawns are never touched, so it keeps 1 HP.
            if (hp <= 0 && holdsPawn) return 1;
            return hp;
        }

        public static void Resolve(Map map, ChunkSnapshot snapshot, int elapsed)
        {
            if (!Enabled || elapsed < 60000) return;
            var things = snapshot.Things.Where(t => t.Spawned && t.Map == map).ToList();
            var buildings = things.OfType<Building>().Where(t => t.Faction == Faction.OfPlayer).ToList();
            if (buildings.Count == 0) return;
            var timer = Stopwatch.StartNew();
            int days = elapsed / 60000;
            float chance = RaidChance(ChancePerDay, days), roll;
            var report = new Report { X = snapshot.X, Z = snapshot.Z, Days = days, Cell = buildings[0].Position, MapId = map.uniqueID };
            bool raided, popped = false;
            Rand.PushState(Gen.HashCombineInt(Gen.HashCombineInt(snapshot.X, snapshot.Z), snapshot.UnloadTick));
            try
            {
                roll = Rand.Value;
                raided = chance >= 1f || roll < chance;
                if (raided)
                {
                    // Draw every decision before changing anything: destroying a building spends Rand on its leavings.
                    var items = things.Where(t => t.def.EverHaulable && !(t is Pawn) && !(t is Corpse) && !(t is Building) && !(t is Plant)).ToList();
                    var hits = buildings.Select(b => Rand.Value < BuildingHitChance ? Rand.Range(.2f, 1.2f) * DamageMultiplier : 0f).ToList();
                    var stolen = items.Where(t => Rand.Value < ItemStealChance).ToList();
                    Rand.PopState(); popped = true;
                    for (int i = 0; i < buildings.Count; i++)
                    {
                        var building = buildings[i];
                        if (hits[i] <= 0 || !building.Spawned) continue;
                        bool holdsPawn = building is IThingHolder holder && holder.GetDirectlyHeldThings()?.Any(t => t is Pawn) == true;
                        int hp = ApplyBuildingHitDamage(building.HitPoints, building.MaxHitPoints, hits[i], holdsPawn);
                        if (hp <= 0) { building.Destroy(DestroyMode.KillFinalize); report.BuildingsDestroyed++; }
                        else { building.HitPoints = hp; report.BuildingsDamaged++; }
                    }
                    foreach (var thing in stolen)
                    {
                        if (!thing.Spawned) continue;
                        report.StacksStolen++; report.ItemsStolen += thing.stackCount;
                        thing.Destroy(DestroyMode.Vanish);
                    }
                    Pending.Add(report); Last = report;
                }
            }
            finally { if (!popped) Rand.PopState(); }
            if (SelfTest.Enabled) SelfTest.Info($"away chunk=({snapshot.X},{snapshot.Z}) days={days} chance={chance:F4} roll={roll:F4} raided={raided} damaged={report.BuildingsDamaged} destroyed={report.BuildingsDestroyed} stacksStolen={report.StacksStolen} itemsStolen={report.ItemsStolen} ms={timer.Elapsed.TotalMilliseconds:F2}");
        }

        public static void Flush()
        {
            if (Pending.Count == 0) return;
            string text = $"While you were away, raiders hit {Pending.Count} outpost(s):\n" + string.Join("\n", Pending.Select(r =>
                $"Chunk ({r.X},{r.Z}), {r.Days} days: {r.BuildingsDamaged} buildings damaged, {r.BuildingsDestroyed} destroyed; {r.ItemsStolen} items stolen in {r.StacksStolen} stacks."));
            var targets = new LookTargets(Pending.Where(r => r.Map != null).Select(r => new TargetInfo(r.Cell, r.Map)));
            Find.LetterStack.ReceiveLetter("Raided while away", text, LetterDefOf.NegativeEvent, targets);
            Pending.Clear();
        }
    }

    public sealed class AwayEventManager : GameComponent
    {
        public AwayEventManager(Game game) { AwayEvents.Pending = new List<AwayEvents.Report>(); AwayEvents.Last = null; }
        public override void ExposeData()
        {
            Scribe_Collections.Look(ref AwayEvents.Pending, "awayReports", LookMode.Deep);
            AwayEvents.Pending ??= new List<AwayEvents.Report>();
        }
        public override void GameComponentTick()
        {
            if (Find.TickManager.TicksGame % 30 == 0) AwayEvents.Flush();
        }
    }
}
