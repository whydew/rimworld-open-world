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
            public int X, Z, Days, BuildingsDamaged, BuildingsDestroyed, StacksStolen, ItemsStolen;
            public int Raids, Deteriorated, AnimalDeaths, FoodSpoiled;
            public void ExposeData()
            {
                Scribe_Values.Look(ref X, "x"); Scribe_Values.Look(ref Z, "z"); Scribe_Values.Look(ref Days, "days");
                Scribe_Values.Look(ref BuildingsDamaged, "damaged"); Scribe_Values.Look(ref BuildingsDestroyed, "destroyed");
                Scribe_Values.Look(ref StacksStolen, "stacks"); Scribe_Values.Look(ref ItemsStolen, "items");
                Scribe_Values.Look(ref Raids, "raids", 1);
                Scribe_Values.Look(ref Deteriorated, "deteriorated");
                Scribe_Values.Look(ref AnimalDeaths, "animalDeaths");
                Scribe_Values.Look(ref FoodSpoiled, "foodSpoiled");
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

        public static void Resolve(Map map, ChunkSnapshot snapshot, int elapsed) =>
            Resolve(map, snapshot, elapsed, 0, 0, 0);

        internal static bool Resolve(Map map, ChunkSnapshot snapshot, int elapsed, int deteriorated, int animalDeaths, int foodSpoiled)
        {
            var report = new Report
            {
                X = snapshot.X, Z = snapshot.Z, Days = elapsed / 60000,
                Deteriorated = deteriorated, AnimalDeaths = animalDeaths, FoodSpoiled = foodSpoiled
            };
            ResolveRaid(map, snapshot, report);
            if (report.Raids + deteriorated + animalDeaths + foodSpoiled > 0)
            {
                Pending.Add(report);
                Last = report;
            }
            return report.BuildingsDamaged + report.BuildingsDestroyed + report.StacksStolen > 0;
        }

        static void ResolveRaid(Map map, ChunkSnapshot snapshot, Report report)
        {
            if (!Enabled || report.Days == 0) return;
            var things = snapshot.Things.Where(t => t.Spawned && t.Map == map).ToList();
            var buildings = things.OfType<Building>().Where(t => t.Faction == Faction.OfPlayer).ToList();
            if (buildings.Count == 0) return;
            var timer = Stopwatch.StartNew();
            int days = report.Days;
            float chance = RaidChance(ChancePerDay, days), roll;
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
                    report.Raids = 1;
                }
            }
            finally { if (!popped) Rand.PopState(); }
            if (SelfTest.Enabled) SelfTest.Info($"away chunk=({snapshot.X},{snapshot.Z}) days={days} chance={chance:F4} roll={roll:F4} raided={raided} damaged={report.BuildingsDamaged} destroyed={report.BuildingsDestroyed} stacksStolen={report.StacksStolen} itemsStolen={report.ItemsStolen} ms={timer.Elapsed.TotalMilliseconds:F2}");
        }

        public static void Flush()
        {
            if (Pending.Count == 0) return;
            string text = "Changes while your chunks were stored\n\n" +
                $"Things deteriorated: {Pending.Sum(r => r.Deteriorated)}\n" +
                $"Colony animals lost: {Pending.Sum(r => r.AnimalDeaths)}\n" +
                $"Food units spoiled: {Pending.Sum(r => r.FoodSpoiled)}\n" +
                $"Raids: {Pending.Sum(r => r.Raids)}\n" +
                $"Buildings damaged: {Pending.Sum(r => r.BuildingsDamaged)}\n" +
                $"Buildings destroyed: {Pending.Sum(r => r.BuildingsDestroyed)}\n" +
                $"Items stolen: {Pending.Sum(r => r.ItemsStolen)} in {Pending.Sum(r => r.StacksStolen)} stacks";
            var windows = Windows.All;
            var cells = new List<TargetInfo>();
            foreach (var report in Pending)
                foreach (var window in windows)
                {
                    var chunk = window.ResolveChunk(new IntVec3(report.X, 0, report.Z));
                    if (!window.Owns(chunk.x, chunk.z)) continue;
                    cells.Add(new TargetInfo(window.SlotRect(chunk.x, chunk.z).CenterCell, window.map));
                    break;
                }
            var targets = new LookTargets(cells);
            Find.LetterStack.ReceiveLetter("Return report", text, LetterDefOf.NegativeEvent, targets);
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
        public override void GameComponentUpdate()
        {
            if (!Mp.Active && AwayEvents.Pending.Count > 0 && Current.ProgramState == ProgramState.Playing
                && !LongEventHandler.AnyEventNowOrWaiting && !Loading.Busy) AwayEvents.Flush();
        }
        /// <summary>Multiplayer only, from <see cref="Mp.MapsTicked"/>: away reports change maps, so every peer applies them on the same map tick.</summary>
        internal static void MpTick()
        {
            if (AwayEvents.Pending.Count > 0 && !Loading.Busy) AwayEvents.Flush();
        }
    }
}
