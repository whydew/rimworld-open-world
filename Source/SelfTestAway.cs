using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using RimWorld;
using Verse;

namespace OpenWorld
{
    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Away()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            var map = Find.CurrentMap; var window = map.GetComponent<Window>();
            if (!SelfTest.Check(window.Initialized && window.Group.Count > 0, "away: start window and group")) yield break;
            bool savedEnabled = AwayEvents.Enabled;
            float savedChance = AwayEvents.ChancePerDay, savedHit = AwayEvents.BuildingHitChance, savedDamage = AwayEvents.DamageMultiplier, savedSteal = AwayEvents.ItemStealChance;
            window.AutoMove = false; CatchUp.Enabled = AwayEvents.Enabled = true;
            AwayEvents.BuildingHitChance = AwayEvents.ItemStealChance = .5f; AwayEvents.DamageMultiplier = 1;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var group = window.Group.ToList(); var positions = group.Select(p => p.Position).ToList();
            var global = window.GlobalCell(group[0].Position);
            int x = GlobalGrid.FloorDiv(global.x, 50) + 2, z = GlobalGrid.FloorDiv(global.z, 50);
            int canonicalX = GlobalGrid.Mod(x, GlobalGrid.Current.CircumferenceChunks);
            var rect = window.SlotRect(x, z); var controlRect = window.SlotRect(x, z + 1);
            List<Thing> Fixture(CellRect area, bool player)
            {
                ClearFixture(map, area);
                foreach (var c in area) map.fogGrid.Unfog(c);
                var result = new List<Thing>(); var center = area.CenterCell;
                for (int i = 0; i < 12; i++)
                {
                    var def = i == 10 ? DefDatabase<ThingDef>.GetNamed("Battery") : i == 11 ? DefDatabase<ThingDef>.GetNamed("TorchLamp") : ThingDefOf.Wall;
                    var t = ThingMaker.MakeThing(def, def.MadeFromStuff ? ThingDefOf.BlocksGranite : null);
                    if (player) t.SetFaction(Faction.OfPlayer);
                    GenSpawn.Spawn(t, center + new IntVec3(-18 + i * 3, 0, -5), map); result.Add(t);
                }
                for (int i = 0; i < 10; i++)
                {
                    var t = ThingMaker.MakeThing(ThingDefOf.Steel); t.stackCount = 20 + i;
                    GenSpawn.Spawn(t, center + new IntVec3(-18 + i * 3, 0, 5), map); result.Add(t);
                    map.roofGrid.SetRoof(t.Position, RoofDefOf.RoofConstructed);
                }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                return result;
            }
            var outpost = Fixture(rect, true); var control = Fixture(controlRect, false);
            string State(List<Thing> things) => string.Join(";", things.Select(t => $"{t.Destroyed}:{t.HitPoints}:{t.stackCount}"));
            string controlBefore = State(control);
            int steelBefore = outpost.Where(t => t.def == ThingDefOf.Steel).Sum(t => t.stackCount);
            int LetterCount() => Find.LetterStack.LettersListForReading.Count(l => l.Label.ToString() == "Return report");
            AwayEvents.Pending.Clear(); AwayEvents.Last = null;
            int lettersBefore = LetterCount();
            var timer = Stopwatch.StartNew();
            try
            {
                AwayEvents.ChancePerDay = 1;
                var ahead = window.SlotRect(x + 3, z).CenterCell;
                for (int i = 0; i < group.Count; i++) Teleport(group[i], ahead + new IntVec3(i, 0, 0));
                ChunkSnapshot Stored(int cz) => ChunkStore.Current.Snapshots.FirstOrDefault(s => s.X == canonicalX && s.Z == cz);
                int steps = 0;
                while ((Stored(z) == null || Stored(z + 1) == null) && steps < 15)
                {
                    if (!SelfTest.Check(window.Recycle(1, 0) != null, "away: forced east recycle")) yield break;
                    yield return () => !Loading.Busy;
                    steps++;
                }
                var snapshot = Stored(z); var controlSnapshot = Stored(z + 1);
                if (!SelfTest.Check(snapshot != null && controlSnapshot != null, "away: both fixtures stored")) yield break;
                const int elapsed = 30 * 60000;
                snapshot.UnloadTick -= elapsed; controlSnapshot.UnloadTick -= elapsed;
                int seedTick = snapshot.UnloadTick;
                var order = snapshot.Things.Select(t => outpost.IndexOf(t)).ToList();
                if (!SelfTest.Check(order.All(i => i >= 0) && order.Count == outpost.Count, "away: stored fixture contains exactly the original things")) yield break;
                for (int i = 0; i < steps; i++)
                {
                    if (!SelfTest.Check(window.Recycle(-1, 0) != null, "away: forced west recycle")) yield break;
                    yield return () => !Loading.Busy;
                }
                var report = AwayEvents.Last;
                if (!SelfTest.Check(report != null && report.X == canonicalX && report.Z == z,
                    "away: raid report for the outpost, none for the control")) yield break;
                SelfTest.Check(report.Days == 30 && outpost.OfType<Building>().Count(t => t.Destroyed) == report.BuildingsDestroyed
                    && outpost.OfType<Building>().Count(t => !t.Destroyed && t.HitPoints < t.MaxHitPoints) == report.BuildingsDamaged
                    && report.BuildingsDamaged + report.BuildingsDestroyed > 0, "away: building damage matches report");
                SelfTest.Check(outpost.Count(t => t.def == ThingDefOf.Steel && t.Destroyed) == report.StacksStolen && report.StacksStolen > 0
                    && steelBefore - outpost.Where(t => t.def == ThingDefOf.Steel && t.Spawned).Sum(t => t.stackCount) == report.ItemsStolen,
                    "away: stolen stacks and item counts match report");
                SelfTest.Check(controlBefore == State(control) && control.All(t => t.Spawned), "away: control buildings and items unchanged");
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                SelfTest.Check(rect.Cells.Where(c => c.Walkable(map)).All(c => map.regionGrid.GetValidRegionAt(c) != null), "away: restored walkable cells have valid regions");
                SelfTest.Check(Reach(map, rect.CenterCell, rect.CenterCell + new IntVec3(6, 0, 0)) && !map.fogGrid.IsFogged(rect.CenterCell), "away: restored path and fog consistent");
                yield return Frames(2);
                SelfTest.Check(LetterCount() == lettersBefore + 1 && AwayEvents.Pending.Count == 0, "away: return letter arrives while paused");
                AwayEvents.Pending.Add(report);
                AwayEvents.Resolve(map, controlSnapshot, elapsed, 2, 3, 4);
                AwayEvents.Flush(); AwayEvents.Flush();
                SelfTest.Check(LetterCount() == lettersBefore + 2 && AwayEvents.Pending.Count == 0
                    && Find.LetterStack.LettersListForReading.OfType<ChoiceLetter>().Any(l => l.Label.ToString() == "Return report"
                        && l.Text.ToString().Contains("Raids: 1") && l.Text.ToString().Contains("Things deteriorated: 2")
                        && l.Text.ToString().Contains("Colony animals lost: 3") && l.Text.ToString().Contains("Food units spoiled: 4")),
                    "away: one return letter aggregates raid and catch-up losses across chunks");

                string first = State(outpost);
                var replay = Fixture(rect, true);
                var fresh = new ChunkSnapshot { X = canonicalX, Z = z, UnloadTick = seedTick, Things = order.Select(i => replay[i]).ToList() };
                AwayEvents.Resolve(map, fresh, elapsed);
                SelfTest.Check(first == State(replay), "away: identical address, tick and fixture reproduce exact HP and stolen stacks");
                AwayEvents.Pending.Clear(); AwayEvents.Last = null;
                var shortSnapshot = ChunkSnapshot.Capture(map, rect.Cells); shortSnapshot.X = canonicalX; shortSnapshot.Z = z;
                string unchanged = State(replay);
                CatchUp.Apply(map, shortSnapshot, 0);
                AwayEvents.Resolve(map, shortSnapshot, 59999);
                SelfTest.Check(unchanged == State(replay) && AwayEvents.Pending.Count == 0 && AwayEvents.Last == null, "away: zero and under-one-day elapsed cause no raid");
                AwayEvents.ChancePerDay = 0;
                AwayEvents.Resolve(map, shortSnapshot, elapsed);
                SelfTest.Check(unchanged == State(replay) && AwayEvents.Pending.Count == 0, "away: zero chance causes no raid");
                AwayEvents.Enabled = false; AwayEvents.ChancePerDay = 1;
                AwayEvents.Resolve(map, shortSnapshot, elapsed);
                SelfTest.Check(unchanged == State(replay) && AwayEvents.Pending.Count == 0, "away: disabled setting prevents a certain raid");
                AwayEvents.Enabled = true; AwayEvents.BuildingHitChance = 1; AwayEvents.DamageMultiplier = 0; AwayEvents.ItemStealChance = 0;
                var protectedFixture = Fixture(rect, true); fresh.Things = protectedFixture;
                string protectedBefore = State(protectedFixture);
                AwayEvents.Resolve(map, fresh, elapsed);
                SelfTest.Check(AwayEvents.Pending.Count == 1 && AwayEvents.Last.BuildingsDamaged == 0 && AwayEvents.Last.BuildingsDestroyed == 0,
                    "away: certain hits with zero damage report a raid without building damage");
                SelfTest.Check(AwayEvents.Last.ItemsStolen == 0 && protectedBefore == State(protectedFixture), "away: zero steal chance preserves all item stacks");
                AwayEvents.Pending.Clear();
                AwayEvents.BuildingHitChance = AwayEvents.ItemStealChance = .5f; AwayEvents.DamageMultiplier = 1;
                // Default chance also repeats the same roll and outcome from a clean fixture.
                AwayEvents.ChancePerDay = .04f;
                var defaultA = Fixture(rect, true); fresh.Things = defaultA;
                AwayEvents.Resolve(map, fresh, elapsed); string defaultState = State(defaultA);
                AwayEvents.Pending.Clear();
                var defaultB = Fixture(rect, true); fresh.Things = defaultB;
                AwayEvents.Resolve(map, fresh, elapsed);
                SelfTest.Check(defaultState == State(defaultB), "away: default four-percent chance is deterministic");
                AwayEvents.Pending.Clear();
                var roundtrip = ChunkSnapshot.Capture(map, rect.Cells); ulong hash = roundtrip.ContentHash();
                roundtrip.Unload(map); roundtrip.Restore(map); map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                SelfTest.Check(hash == ChunkSnapshot.Capture(map, rect.Cells).ContentHash(), "away: post-raid snapshot round trip");
                var settingsDialog = new Dialog_ModSettings(LoadedModManager.GetMod<OpenWorldMod>());
                Find.WindowStack.Add(settingsDialog);
                try
                {
                    yield return Seconds(1.5f);
                    ScreenshotTaker.TakeNonSteamShot("owtest_away_settings");
                    SelfTest.Info("screenshot owtest_away_settings.png");
                    yield return Frames(20);
                }
                finally { settingsDialog.Close(); }
            }
            finally
            {
                AwayEvents.Enabled = savedEnabled; AwayEvents.ChancePerDay = savedChance; AwayEvents.BuildingHitChance = savedHit;
                AwayEvents.DamageMultiplier = savedDamage; AwayEvents.ItemStealChance = savedSteal;
                AwayEvents.Pending.Clear();
                for (int i = 0; i < group.Count; i++) Teleport(group[i], positions[i]);
            }
            SelfTest.Info($"perf away ms={timer.Elapsed.TotalMilliseconds:F2} gcMB={GC.GetTotalMemory(false) / 1048576}");
            SelfTest.Check(SelfTest.Errors == 0, $"away: zero red errors ({SelfTest.Errors})");
        }
    }
}
