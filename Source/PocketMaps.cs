using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Pocket maps (undercave, labyrinth, ancient stockpile, insect lair, modded dimensions) hang off a source map.
    /// A window only sees its own pawns, so a group that went below would leave it "empty": the window closed and
    /// vanilla then destroyed every pocket map of the removed map, with the colonists inside it.
    /// </summary>
    public static class PocketMaps
    {
        static readonly List<Thing> none = new List<Thing>();

        /// <summary>Surface things on this window that lead into an occupied pocket map. They hold the window like colonists.</summary>
        public static List<Thing> Entrances(Window w)
        {
            var pockets = Find.World?.pocketMaps;
            if (pockets == null || pockets.Count == 0) return none;
            List<Thing> result = null;
            foreach (var parent in pockets)
            {
                var pocket = parent.Map;
                if (pocket == null || !Occupied(pocket)) continue;
                var entrance = Entrance(pocket);
                if (entrance != null ? entrance.Map != w.map : parent.sourceMap != w.map) continue;
                // No surface entrance (a modded dimension): hold the window by one of its buildings so it cannot close.
                var anchor = entrance ?? Fallback(w);
                if (anchor != null) (result ??= new List<Thing>()).Add(anchor);
            }
            return result ?? none;
        }

        static bool Occupied(Map pocket) => pocket.mapPawns.AnyPawnBlockingMapRemoval;

        /// <summary>The spawned surface thing a pocket map returns its pawns to.</summary>
        static Thing Entrance(Map pocket)
        {
            foreach (var map in Find.Maps)
            {
                if (map == pocket || map.IsPocketMap) continue;
                foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.MapPortal))
                    if (t is MapPortal portal && t is not PocketMapExit && portal.PocketMap == pocket) return t;
            }
            var obelisk = pocket.GetComponent<LabyrinthMapComponent>()?.abductorObelisk;
            return obelisk is { Spawned: true } && !obelisk.Map.IsPocketMap ? obelisk : null;
        }

        static Thing Fallback(Window w) => w.map.listerBuildings.allBuildingsColonist.FirstOrDefault(b => b.Spawned)
            ?? (Thing)w.map.listerThings.AllThings.FirstOrDefault(t => t.Spawned && t.def.category == ThingCategory.Building);

        /// <summary>Point a pocket map at the window holding its entrance, so the right map counts as its parent.</summary>
        static void Reparent(Map pocket, Map to)
        {
            if (pocket.Parent is PocketMapParent parent && parent.sourceMap != to)
            {
                Perf.TestLog.Trace($"[OWTEST] pocket reparent map={pocket.uniqueID} from={parent.sourceMap?.uniqueID} to={to.uniqueID}");
                parent.sourceMap = to;
            }
            var labyrinth = pocket.GetComponent<LabyrinthMapComponent>();
            if (labyrinth != null && labyrinth.sourceMap != null && labyrinth.sourceMap != to) labyrinth.sourceMap = to;
        }

        // Chunk handovers respawn the same portal on another window map.
        [HarmonyPatch(typeof(MapPortal), nameof(MapPortal.SpawnSetup))]
        static class Patch_PortalMoved
        {
            static void Postfix(MapPortal __instance, Map map)
            {
                if (__instance is PocketMapExit || map.IsPocketMap || !Windows.IsWindow(map)) return;
                var pocket = __instance.PocketMap;
                if (pocket != null) Reparent(pocket, map);
            }
        }

        // A closing window gives its pocket maps to the window that now holds their entrance, or any other window.
        [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
        static class Patch_KeepPocketMaps
        {
            [HarmonyPriority(Priority.First)]
            static void Prefix(Map map)
            {
                if (map == null || !Windows.IsWindow(map) || Find.World?.pocketMaps == null) return;
                foreach (var parent in Find.World.pocketMaps.ToList())
                {
                    if (parent.sourceMap != map || parent.Map == null) continue;
                    var entrance = Entrance(parent.Map);
                    var to = entrance != null && entrance.Map != map ? entrance.Map
                        : Windows.All.FirstOrDefault(o => o.map != map && !o.Building)?.map;
                    if (to != null) Reparent(parent.Map, to);
                }
            }
        }
    }
}
