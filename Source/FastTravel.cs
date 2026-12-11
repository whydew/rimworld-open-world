using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public static class FastTravel
    {
        public const int ThreatRadius = 100;
        public static List<Destination> Offered { get { Destinations.Current.Ensure(); return Destinations.Current.Entries.Where(d => d.Discovered).ToList(); } }
        public static string Refusal(Window w, Destination d, bool preparing = false)
        {
            if (Loading.Busy && !preparing) return "A window operation is already in progress.";
            if (w.Idle || !Find.Maps.Contains(w.map) || w.Group.Count == 0) return "This group is no longer available.";
            if (!d.Discovered) return "This destination has not been discovered.";
            if (d.Settlement != null && d.Settlement.Destroyed) return "This settlement no longer exists.";
            // A colonist in a cryptosleep casket or similar would stay behind with the building.
            if (w.map.mapPawns.AllPawnsUnspawned.Any(p => (p.Faction == Faction.OfPlayer || p.IsPrisonerOfColony) && p.ParentHolder is not Pawn_CarryTracker && p.ParentHolder is not Pawn_InventoryTracker)) return "A colonist is inside a building.";
            // A window holds whole settlements; only an active threat near the group blocks travel, not a distant hostile base.
            var travellers = Windows.Travellers(w);
            if (w.map.attackTargetsCache.TargetsHostileToFaction(Faction.OfPlayer).Any(t => GenHostility.IsActiveThreatToPlayer(t) &&
                travellers.Any(p => p.Position.DistanceToSquared(t.Thing.Position) <= ThreatRadius * ThreatRadius))) return "Hostiles threaten this group.";
            if (travellers.Any(p => p.carryTracker?.CarriedThing is Pawn)) return "A traveller is carrying a pawn.";
            if (w.Group.Any(p => Windows.Distance(Windows.Chunk(w, p), d.Chunk) <= 1)) return "The group is already near this destination.";
            return null;
        }
        public static bool Go(Window w, Destination d)
        {
            string refusal = Refusal(w, d);
            if (refusal != null) { Messages.Message(refusal, MessageTypeDefOf.RejectInput, false); return false; }
            Messages.Message("Preparing fast travel...", MessageTypeDefOf.TaskCompletion, false);
            Windows.Relocate(w, d.Arrival, d); return true;
        }
        public static Destination AtTile(PlanetTile tile, WorldObject preferred = null)
        {
            if (!tile.Valid || tile.Layer != Find.WorldGrid.Surface) return null;
            Destination first = null;
            foreach (var d in Destinations.Current.Entries)
            {
                if (!d.Discovered || d.Tile != tile.tileId) continue;
                if (preferred != null && d.Settlement == preferred) return d;
                first ??= d;
            }
            return first;
        }
        public static void TargetFrom(Window w)
        {
            Destinations.Current.Ensure();
            var lastTile = PlanetTile.Invalid;
            WorldObject lastObject = null;
            Destination destination = null;
            string refusal = null;
            float refreshAt = -1;
            void Resolve(GlobalTargetInfo target)
            {
                float now = Time.realtimeSinceStartup;
                if (target.Tile == lastTile && target.WorldObject == lastObject && now < refreshAt) return;
                lastTile = target.Tile; lastObject = target.WorldObject; refreshAt = now + .5f;
                destination = AtTile(lastTile, lastObject);
                refusal = destination == null ? "Choose a discovered destination." : Refusal(w, destination);
            }
            Find.WorldTargeter.BeginTargeting(
                target => { var d = AtTile(target.Tile, target.WorldObject); return d != null && Go(w, d); },
                true, TexButton.ShowWorldFeatures,
                extraLabelGetter: target => { Resolve(target); return refusal ?? ("Fast travel to " + destination.Name); },
                canSelectTarget: target => { Resolve(target); return refusal == null; }, showCancelButton: true);
        }
        public static List<FloatMenuOption> GroupOptions(Destination d)
        {
            var options = new List<FloatMenuOption>();
            foreach (var w in Windows.All)
            {
                var group = w.Group;
                if (w.Building || group.Count == 0) continue;
                string refusal = Refusal(w, d);
                string label = "Fast travel " + string.Join(", ", group.Select(p => p.LabelShortCap)) + " to " + d.Name;
                options.Add(new FloatMenuOption(label + (refusal == null ? "" : " (" + refusal + ")"), refusal == null ? () => Go(w, d) : (Action)null));
            }
            if (options.Count == 0) options.Add(new FloatMenuOption("No travelling groups", null));
            return options;
        }
        public static void GroupMenu(Destination d) => Find.WindowStack.Add(new FloatMenu(GroupOptions(d)));
        [DebugAction("Open World", "Relocate window N chunks", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DebugOffset()
        {
            var w = Find.CurrentMap.GetComponent<Window>();
            Find.WindowStack.Add(new FloatMenu(new[] { -30, -15, -6, 6, 15, 30 }.Select(n => new FloatMenuOption(n + " chunks east", () => Windows.Relocate(w, new IntVec3(w.Center.x + n, 0, w.Center.z)))).ToList()));
        }
        [DebugAction("Open World", "Relocate to destination", allowedGameStates = AllowedGameStates.PlayingOnMap)]
        public static void DebugDestination()
        {
            var w = Find.CurrentMap.GetComponent<Window>(); Destinations.Current.Ensure();
            Find.WindowStack.Add(new FloatMenu(Destinations.Current.Entries.Select(d => new FloatMenuOption(d.Name, () => Windows.Relocate(w, d.Arrival))).ToList()));
        }
    }
    [HarmonyPatch(typeof(MapParent), nameof(MapParent.GetGizmos))]
    static class Patch_FastTravelGizmo
    {
        static IEnumerable<Gizmo> Postfix(IEnumerable<Gizmo> values, MapParent __instance)
        {
            foreach (var value in values) yield return value;
            var w = __instance.Map?.GetComponent<Window>();
            if (w?.Initialized == true && !w.Idle && !w.Building && HasGroup(w))
                yield return new Command_Action { defaultLabel = "Fast travel", defaultDesc = "Move this window's whole group to a discovered destination. Choose a destination on the globe.", icon = TexButton.ShowWorldFeatures, action = () => FastTravel.TargetFrom(w) };
        }

        static bool HasGroup(Window w)
        {
            var pawns = w.map.mapPawns;
            if (pawns.PrisonersOfColonySpawnedCount > 0) return true;
            foreach (var p in pawns.SpawnedPawnsInFaction(Faction.OfPlayer))
                if (p.RaceProps.Humanlike) return true;
            return false;
        }
    }
}
