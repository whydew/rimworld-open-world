using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    // Project the vanilla approach ray as in RimExodus SeamlessRaidDirectSpawn.cs.
    static class RaidEntry
    {
        internal static IntVec3 Anchor(Window w)
        {
            var cells = w.map.mapPawns.FreeColonistsSpawned.Select(p => w.GlobalCell(p.Position)).ToList();
            if (cells.Count == 0) return IntVec3.Invalid;
            var center = new IntVec3((int)cells.Average(c => c.x), 0, (int)cells.Average(c => c.z));
            return cells.MinBy(c => c.DistanceToSquared(center));
        }

        static IntVec3 Project(IncidentParms parms, IntVec3 edge)
        {
            if (parms.target is not Map map || !Cylinder.On(map) || parms.raidStrategy == null ||
                parms.faction?.HostileTo(Faction.OfPlayer) != true || !edge.InBounds(map)) return edge;
            var w = map.GetComponent<Window>();
            if (!w.Initialized || w.Fixed) return edge;
            var home = Anchor(w);
            if (!home.IsValid) return edge;
            var delta = w.GlobalCell(edge) - home;
            double angle = Math.Atan2(delta.z, delta.x);
            var view = map == Find.CurrentMap ? CylinderRender.GetGlobalViewRect(w).ExpandedBy(9) : CellRect.Empty;
            // Leave room for vanilla's eight-cell scatter, including across slot boundaries.
            for (int i = 0; i < 32; i++)
            {
                double a = angle + (i % 2 == 0 ? 1 : -1) * ((i + 1) / 2) * Math.PI / 16;
                for (int r = 140; r >= 120; r--)
                {
                    var g = home + new IntVec3((int)Math.Round(Math.Cos(a) * r), 0, (int)Math.Round(Math.Sin(a) * r));
                    var c = w.LocalCell(g);
                    if (view.Contains(g) || w.GlobalCell(c) != g || !c.Standable(map)) continue;
                    bool loaded = true;
                    foreach (var corner in CellRect.CenteredOn(g, 9).Corners)
                    {
                        var local = w.LocalCell(corner);
                        int slot = local.z / 50 * w.Slots + local.x / 50;
                        if (w.GlobalCell(local) != corner || w.Pending.Contains(slot) || (w.Owned.Count > 0 && !w.Owned[slot]))
                            loaded = false;
                    }
                    if (loaded && map.reachability.CanReach(c, w.LocalCell(home), PathEndMode.Touch,
                        TraverseMode.NoPassClosedDoors, Danger.Deadly)) return c;
                }
            }
            return edge;
        }

        [HarmonyPatch(typeof(PawnsArrivalModeWorker_EdgeWalkIn), nameof(PawnsArrivalModeWorker_EdgeWalkIn.TryResolveRaidSpawnCenter))]
        static class Single
        {
            static void Postfix(IncidentParms parms, bool __result)
            {
                if (__result) parms.spawnCenter = Project(parms, parms.spawnCenter);
            }
        }

        [HarmonyPatch(typeof(PawnsArrivalModeWorkerUtility), nameof(PawnsArrivalModeWorkerUtility.SetPawnGroupsInfo))]
        static class Groups
        {
            static void Prefix(IncidentParms parms, List<Pair<List<Pawn>, IntVec3>> groups)
            {
                if (parms.raidArrivalMode?.Worker is not PawnsArrivalModeWorker_EdgeWalkInGroups) return;
                for (int i = 0; i < groups.Count; i++)
                    groups[i] = new Pair<List<Pawn>, IntVec3>(groups[i].First, Project(parms, groups[i].Second));
            }
        }
    }

    public static partial class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Raid()
        {
            foreach (var wait in WaitForGame()) yield return wait;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var map = Find.CurrentMap;
            var w = map.GetComponent<Window>();
            var home = RaidEntry.Anchor(w);
            var faction = Find.FactionManager.AllFactions.First(f => f.def.humanlikeFaction && !f.def.hidden && f.HostileTo(Faction.OfPlayer) && f.def.pawnGroupMakers?.Any(m => m.kindDef == PawnGroupKindDefOf.Combat) == true);
            var before = map.mapPawns.AllPawnsSpawned.ToHashSet();
            var parms = new IncidentParms { target = map, points = 400, faction = faction, forced = true,
                raidStrategy = RaidStrategyDefOf.ImmediateAttack, raidArrivalMode = PawnsArrivalModeDefOf.EdgeWalkIn };
            if (!SelfTest.Check(IncidentDefOf.RaidEnemy.Worker.TryExecute(parms), "raid: enemy incident fired")) yield break;
            var enemies = map.mapPawns.AllPawnsSpawned.Where(p => !before.Contains(p) && p.Faction == faction).ToList();
            float Distance(Pawn p) => w.GlobalCell(p.Position).DistanceTo(home);
            var view = CylinderRender.GetGlobalViewRect(w);
            SelfTest.Check(enemies.Count > 0 && enemies.All(p => Distance(p) >= 111 && Distance(p) <= 149 &&
                !view.Contains(w.GlobalCell(p.Position))), $"raid: {enemies.Count} offscreen raiders at distances {string.Join(",", enemies.Select(p => Distance(p).ToString("F1")))}");
            int end = Find.TickManager.TicksGame + 3500;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            yield return () => Find.TickManager.TicksGame >= end || enemies.Any(p => p.Spawned && Distance(p) < 65);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(enemies.Any(p => p.Spawned && Distance(p) < 65), "raid: raiders advanced within 65 cells of colony");
        }
    }
}
