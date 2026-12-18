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
        /// <summary>Cumulative ms for perf lines: list scan, vanilla despawn.</summary>
        public static readonly double[] PhaseMs = new double[2];
        /// <summary>Cumulative list-scan ms and entries by list: spawned, draw, byDef, group, haul; and pass count.</summary>
        public static readonly double[] ListMs = new double[5];
        public static readonly long[] ListEntries = new long[5];
        public static int Passes;
        static readonly System.Diagnostics.Stopwatch listTimer = new System.Diagnostics.Stopwatch();
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        static bool MatchesBox(Thing t, bool boxed, int minX, int maxX, int minZ, int maxZ)
        {
            if (boxed)
            {
                var c = t.Position;
                if (c.x < minX || c.x > maxX || c.z < minZ || c.z > maxZ) return false;
            }
            return doomed.Contains(t);
        }

        static void ScanThings(int kind, List<Thing> list, bool boxed, int minX, int maxX, int minZ, int maxZ)
        {
            listTimer.Restart();
            int count = list.Count;
            ListEntries[kind] += count;
            if (count > 0)
            {
                int write = 0;
                for (int i = 0; i < count; i++)
                {
                    var t = list[i];
                    if (!MatchesBox(t, boxed, minX, maxX, minZ, maxZ))
                    {
                        if (write != i) list[write] = t;
                        write++;
                    }
                }
                if (write < count) list.RemoveRange(write, count - write);
            }
            ListMs[kind] += listTimer.Elapsed.TotalMilliseconds;
        }
        static void ScanHaulSources(List<IHaulSource> list, bool boxed, int minX, int maxX, int minZ, int maxZ)
        {
            listTimer.Restart();
            int count = list.Count;
            ListEntries[4] += count;
            if (count > 0)
            {
                int write = 0;
                for (int i = 0; i < count; i++)
                {
                    var h = list[i];
                    if (!(h is Thing t && MatchesBox(t, boxed, minX, maxX, minZ, maxZ)))
                    {
                        if (write != i) list[write] = h;
                        write++;
                    }
                }
                if (write < count) list.RemoveRange(write, count - write);
            }
            ListMs[4] += listTimer.Elapsed.TotalMilliseconds;
        }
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
            Begin(m, things);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { destroyAll(); }
            finally
            {
                PhaseMs[1] += sw.Elapsed.TotalMilliseconds;
                End();
            }
        }

        public static void AddDespawnMs(double ms) => PhaseMs[1] += ms;

        public static void Begin(Map m, IEnumerable<Thing> things)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            doomed.Clear();
            doomed.UnionWith(things);
            doomedDefs.Clear();
            // Doomed things share one slot, so a bounding-box test on Position rejects almost every list entry before the
            // hash lookup (the hash lookups were ~0.6 s per recycle on ~260k things). Any doomed thing without a map
            // position (e.g. unspawned) disables the box.
            int minX = int.MaxValue, minZ = int.MaxValue, maxX = int.MinValue, maxZ = int.MinValue; bool boxed = true;
            foreach (var t in doomed)
            {
                doomedDefs.Add(t.def);
                var c = t.Position;
                if (!c.InBounds(m)) { boxed = false; continue; }
                if (c.x < minX) minX = c.x; if (c.x > maxX) maxX = c.x; if (c.z < minZ) minZ = c.z; if (c.z > maxZ) maxZ = c.z;
            }
            Passes++;
            ScanThings(0, ((ThingOwner<Thing>)m.spawnedThings).InnerListForReading, boxed, minX, maxX, minZ, maxZ);
            // DynamicDrawManager.DeRegisterDrawable is also a List.Remove (most plants and every pawn draw dynamically).
            ScanThings(1, drawThings(m.dynamicDrawManager), boxed, minX, maxX, minZ, maxZ);
            // Only lister lists that can hold a doomed thing: its def's list and the groups that include its def.
            var lt = m.listerThings;
            var byDef = listsByDef(lt);
            foreach (var def in doomedDefs) if (byDef.TryGetValue(def, out var list)) ScanThings(2, list, boxed, minX, maxX, minZ, maxZ);
            var groups = ThingListGroupHelper.AllGroups; var byGroup = listsByGroup(lt);
            for (int i = 0; i < groups.Length; i++)
            {
                var gList = byGroup[i];
                if (gList == null || gList.Count == 0) continue;
                var grp = groups[i];
                foreach (var d in doomedDefs)
                    if (grp.Includes(d)) { ScanThings(3, gList, boxed, minX, maxX, minZ, maxZ); break; }
            }
            var hs = haulSources(lt);
            if (hs != null) ScanHaulSources(hs, boxed, minX, maxX, minZ, maxZ);
            var hashes = stateHashByGroup(lt);
            for (int i = 0; i < hashes.Length; i++) hashes[i]++;
            var removed = lt.thingListChangedCallbacks?.onThingRemoved;
            if (removed != null) foreach (var t in doomed) removed(t);
            PhaseMs[0] += sw.Elapsed.TotalMilliseconds;
            map = m;
        }

        public static void End()
        {
            map = null;
            doomed.Clear();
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
