using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla removes a despawned thing from map.spawnedThings and map.listerThings with List.IndexOf/LastIndexOf,
    /// which is O(things on map) per thing (~1-2 ms each on a 750² map). Before a slot is cleared, every doomed
    /// thing is taken out of both in one O(n) pass per list; the per-thing removals are then skipped. Doing it up
    /// front (not deferred) matters: despawn code such as Hive.DeSpawn iterates the lister and must not see
    /// half-despawned things.
    /// </summary>
    public static class BatchRemoval
    {
        public static bool Enabled = true;
        /// <summary>Cumulative ms for perf lines: list scan, vanilla despawn.</summary>
        public static readonly double[] PhaseMs = new double[2];
        static Map map;
        // Reference identity: Thing.Equals/GetHashCode are virtual, and a scan visits ~10^6 list entries.
        static readonly HashSet<Thing> doomed = new HashSet<Thing>(ReferenceEqualityComparer.Instance);
        static readonly HashSet<ThingDef> doomedDefs = new HashSet<ThingDef>();

        static readonly AccessTools.FieldRef<ListerThings, Dictionary<ThingDef, List<Thing>>> listsByDef = AccessTools.FieldRefAccess<ListerThings, Dictionary<ThingDef, List<Thing>>>("listsByDef");
        static readonly AccessTools.FieldRef<ListerThings, List<Thing>[]> listsByGroup = AccessTools.FieldRefAccess<ListerThings, List<Thing>[]>("listsByGroup");
        static readonly AccessTools.FieldRef<ListerThings, List<IHaulSource>> haulSources = AccessTools.FieldRefAccess<ListerThings, List<IHaulSource>>("haulSources");
        static readonly AccessTools.FieldRef<DynamicDrawManager, List<Thing>> drawThings = AccessTools.FieldRefAccess<DynamicDrawManager, List<Thing>>("drawThings");
        static readonly AccessTools.FieldRef<ListerThings, int[]> stateHashByGroup = AccessTools.FieldRefAccess<ListerThings, int[]>("stateHashByGroup");

        public static void Run(Map m, IEnumerable<Thing> things, Action destroyAll)
        {
            if (!Enabled) { destroyAll(); return; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            void Lap(int i) { PhaseMs[i] += sw.Elapsed.TotalMilliseconds; sw.Restart(); }
            doomed.Clear();
            doomed.UnionWith(things);
            doomedDefs.Clear();
            foreach (var t in doomed) doomedDefs.Add(t.def);
            ((ThingOwner<Thing>)m.spawnedThings).InnerListForReading.RemoveAll(doomed.Contains);
            // DynamicDrawManager.DeRegisterDrawable is also a List.Remove (most plants and every pawn draw dynamically).
            drawThings(m.dynamicDrawManager).RemoveAll(doomed.Contains);
            // Only lister lists that can hold a doomed thing: its def's list and the groups that include its def.
            var lt = m.listerThings;
            var byDef = listsByDef(lt);
            foreach (var def in doomedDefs) if (byDef.TryGetValue(def, out var list)) list.RemoveAll(doomed.Contains);
            var groups = ThingListGroupHelper.AllGroups; var byGroup = listsByGroup(lt);
            for (int i = 0; i < groups.Length; i++)
                if (byGroup[i] != null && doomedDefs.Any(d => groups[i].Includes(d))) byGroup[i].RemoveAll(doomed.Contains);
            haulSources(lt)?.RemoveAll(h => h is Thing t && doomed.Contains(t));
            var hashes = stateHashByGroup(lt);
            for (int i = 0; i < hashes.Length; i++) hashes[i]++;
            var removed = lt.thingListChangedCallbacks?.onThingRemoved;
            if (removed != null) foreach (var t in doomed) removed(t);
            Lap(0);
            map = m;
            try { destroyAll(); }
            finally
            {
                Lap(1);
                map = null;
                doomed.Clear();
            }
        }

        [HarmonyPatch(typeof(ListerThings), nameof(ListerThings.Remove))]
        static class Patch_ListerRemove
        {
            static bool Prefix(ListerThings __instance, Thing t)
            {
                return map == null || __instance != map.listerThings || !doomed.Contains(t);
            }
        }

        [HarmonyPatch(typeof(DynamicDrawManager), nameof(DynamicDrawManager.DeRegisterDrawable))]
        static class Patch_DrawRemove
        {
            static bool Prefix(DynamicDrawManager __instance, Thing t) => map == null || __instance != map.dynamicDrawManager || !doomed.Contains(t);
        }

        [HarmonyPatch(typeof(ThingOwner<Thing>), nameof(ThingOwner<Thing>.Remove), typeof(Thing))]
        static class Patch_SpawnedRemove
        {
            static bool Prefix(ThingOwner<Thing> __instance, Thing item, ref bool __result)
            {
                if (map == null || __instance != map.spawnedThings || !doomed.Contains(item)) return true;
                if (item.holdingOwner == __instance) item.holdingOwner = null;
                __result = true;
                return false;
            }
        }
    }
}
