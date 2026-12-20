using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    static class Departure
    {
        internal static bool Warn = true;
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, Decision> decisions = new();
        sealed class Decision { public int Until; public bool Pending; public IntVec3 StoppedAt = IntVec3.Invalid; }

        internal static string Risk(Window w, List<IntVec3> leaving)
        {
            if (leaving != null)
                leaving = leaving.Where(c => w.Owns(c.x, c.z) && !Windows.All.Any(other =>
                    other != w && !other.Building && other.InRange(other.ResolveChunk(c).x, c.z))).ToList();
            var buildings = w.map.listerBuildings.allBuildingsColonist
                .Where(b => leaving == null || leaving.Contains(Windows.Chunk(w, b))).ToList();
            var loaders = Windows.Loaders(w).Select(t => Windows.Chunk(w, t)).ToList();
            buildings.RemoveAll(b => loaders.Any(c => Windows.Distance(c, Windows.Chunk(w, b)) <= 1));
            if (buildings.Count == 0) return null;
            int coolers = buildings.OfType<Building_Cooler>().Count();
            int animals = leaving == null ? 0 : w.map.mapPawns.SpawnedPawnsInFaction(Faction.OfPlayer)
                .Count(p => p.RaceProps.Animal && leaving.Contains(Windows.Chunk(w, p)));
            return $"{buildings.Count} player buildings may stop ticking. Stored supplies can spoil and outposts can be raided." +
                (animals == 0 ? "" : $"\n\n{animals} player animals are in the departing strip. They will need food.") +
                (coolers == 0 ? "" : $"\n\n{coolers} cooler(s) here. Freezers need a sealed room and powered grid within one chunk to stay cold while stored.") +
                "\n\nA chunk loader keeps nearby chunks running. You can turn off these warnings in Open World settings.";
        }

        internal static bool Confirm(Window w, List<IntVec3> leaving, Action resume = null)
        {
            // In multiplayer, a recycle can't wait on one player's dialog.
            if (!Warn || Mp.Active && resume == null) return true;
            var state = decisions.GetOrCreateValue(w);
            if (state.Pending) return false;
            if (Find.TickManager.TicksGame < state.Until) return true;
            var leader = w.Group.FirstOrDefault();
            if (resume == null && leader != null && state.StoppedAt == leader.Position) return false;
            state.StoppedAt = IntVec3.Invalid;
            string risk = Risk(w, leaving);
            if (risk == null) return true;
            state.Pending = true;
            void Continue()
            {
                state.Pending = false;
                state.Until = Find.TickManager.TicksGame + 2500;
                resume?.Invoke();
            }
            void Stay()
            {
                state.Pending = false;
                if (resume != null) return;
                foreach (var caravan in OpenWorldCaravan.All.Where(c => c.LiveWindow == w && c.HasOrder))
                    MpSync.Caravan(caravan, MpSync.CaravanOp.Pause);
                foreach (var pawn in w.Group)
                {
                    w.CancelWalk(pawn);
                    if (pawn.CurJobDef == JobDefOf.Goto) pawn.jobs.EndCurrentJob(JobCondition.InterruptForced);
                }
                state.StoppedAt = leader?.Position ?? IntVec3.Invalid;
            }
            Find.WindowStack.Add(new Dialog_MessageBox(risk, "Continue", Continue, "Stay", Stay,
                "Leaving a settlement", cancelAction: Stay)
            {
                buttonCText = "Don't remind me",
                buttonCAction = () =>
                {
                    Warn = false;
                    LoadedModManager.GetMod<OpenWorldMod>().WriteSettings();
                    Continue();
                }
            });
            return false;
        }
    }
}
