using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla caches that outlive a removed map and keep it (about 1.5 GB for a 750² window) reachable.
    /// Vanilla rarely removes a map; Open World removes one on every close, merge and fast travel.
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.DeinitAndRemoveMap))]
    static class Patch_ReleaseRemovedMap
    {
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>> penCalculators =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Dictionary<Map, AnimalPenBalanceCalculator>>("balanceCalculatorsCached");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, Pawn> penPawn =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, Pawn>("balanceCalculatorsCachedForPawn");
        static readonly AccessTools.FieldRef<StudyManager, Dictionary<Map, HashSet<Thing>>> studiableThings =
            AccessTools.FieldRefAccess<StudyManager, Dictionary<Map, HashSet<Thing>>>("studiableThingsCache");
        static readonly AccessTools.FieldRef<WorkGiver_TakeToPen, int> penTick =
            AccessTools.FieldRefAccess<WorkGiver_TakeToPen, int>("balanceCalculatorsCachedTick");

        static readonly System.Lazy<List<System.Reflection.FieldInfo>> StaticMapCaches = new System.Lazy<List<System.Reflection.FieldInfo>>(() =>
            typeof(Map).Assembly.GetTypes().Where(t => !t.ContainsGenericParameters)
                .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                .Where(f => f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(Dictionary<,>) && f.FieldType.GetGenericArguments()[0] == typeof(Map))
                .ToList());
        static readonly List<(int id, System.WeakReference<Map> map)> removed = new List<(int, System.WeakReference<Map>)>();
        /// <summary>Self-test diagnostic: logs removed maps still alive after a full GC and the live pawns that point into them.</summary>
        public static void ReportLeaks()
        {
            WindowMeshes.ReleasePending(flush: true);
            System.GC.Collect(); System.GC.WaitForPendingFinalizers(); System.GC.Collect();
            var alive = new List<Map>();
            foreach (var (id, weak) in removed) if (weak.TryGetTarget(out var m)) alive.Add(m);
            Perf.TestLog.Trace($"[OWTEST] perf removedMaps total={removed.Count} alive={alive.Count} ids={string.Join(",", alive.Select(m => m.uniqueID))}");
            if (alive.Count == 0) return;
            Perf.TestLog.Trace($"[OWTEST] perf removedMap {alive[0].uniqueID} held by {PathFromStatics(alive[0])}");
            foreach (var def in DefDatabase<WorkGiverDef>.AllDefsListForReading)
                if (def.Worker is WorkGiver_TakeToPen pen && penCalculators(pen).Keys.Any(alive.Contains))
                    Perf.TestLog.Trace($"[OWTEST] perf removedMap held by {def.defName} cache");
            var pawns = Find.Maps.SelectMany(m => m.mapPawns.AllPawns).Concat(Find.WorldPawns.AllPawnsAliveOrDead);
            foreach (var p in pawns.Concat(pawns.SelectMany(p => p.relations?.DirectRelations?.Select(r => r.otherPawn) ?? Enumerable.Empty<Pawn>())).Distinct())
                if (p?.holdingOwner?.Owner is Map m && alive.Contains(m))
                    Perf.TestLog.Trace($"[OWTEST] perf removedMap {m.uniqueID} holds pawn {p.ThingID} spawned={p.Spawned} dead={p.Dead} worldPawn={Find.WorldPawns.Contains(p)} faction={p.Faction}");
        }

        /// <summary>Shortest chain of fields from any static field to <paramref name="target"/>, by a breadth-first walk of the heap.</summary>
        static string PathFromStatics(object target)
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
            var nodes = new List<(object obj, int parent, string name)>();
            void Add(object v, int parent, string name)
            {
                if (v == null || v is string || v is System.Type || v is System.Reflection.MemberInfo || v.GetType().IsPrimitive || v.GetType().IsEnum || !seen.Add(v)) return;
                nodes.Add((v, parent, name));
            }
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                System.Type[] types;
                if (asm.IsDynamic) continue;
                try { types = asm.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }
                foreach (var t in types)
                {
                    System.Reflection.FieldInfo[] statics;
                    try { if (t.ContainsGenericParameters) continue; statics = t.GetFields(any | System.Reflection.BindingFlags.Static); } catch { continue; }
                    foreach (var f in statics)
                    {
                        object v; try { if (f.IsLiteral || f.FieldType.IsPointer || f.FieldType.IsPrimitive) continue; v = f.GetValue(null); } catch { continue; }
                        Add(v, -1, $"{t.FullName}.{f.Name}");
                    }
                }
            }
            var fieldCache = new Dictionary<System.Type, List<System.Reflection.FieldInfo>>();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < nodes.Count; i++)
            {
                var obj = nodes[i].obj;
                if (ReferenceEquals(obj, target))
                {
                    var path = new List<string>();
                    for (int at = i; at >= 0; at = nodes[at].parent) path.Add(nodes[at].name);
                    path.Reverse();
                    return string.Join(" -> ", path);
                }
                if (watch.ElapsedMilliseconds > 60000) return $"(not found in 60 s, {nodes.Count} objects)";
                if (obj is System.Array array)
                {
                    try
                    {
                        var et = array.GetType().GetElementType();
                        if (et.IsPrimitive || et.IsPointer || array.Rank != 1) continue;
                        for (int k = 0; k < array.Length; k++) Add(array.GetValue(k), i, $"[{k}]");
                    }
                    catch { }
                    continue;
                }
                var type = obj.GetType();
                if (!fieldCache.TryGetValue(type, out var fields))
                {
                    fields = new List<System.Reflection.FieldInfo>();
                    try
                    {
                        for (var t = type; t != null; t = t.BaseType)
                            fields.AddRange(t.GetFields(any | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                                .Where(f => !f.FieldType.IsPointer && !f.FieldType.IsPrimitive && !f.FieldType.IsEnum && !f.FieldType.IsByRefLike));
                    }
                    catch { }
                    fieldCache[type] = fields;
                }
                foreach (var f in fields)
                {
                    object v; try { v = f.GetValue(obj); } catch { continue; }
                    Add(v, i, $"({type.Name}).{f.Name}");
                }
            }
            return $"(no path from statics, {nodes.Count} objects)";
        }

        static void Prefix(out long __state) => __state = Perf.PerfProbe.TrackedNativeBytes();
        static void Postfix(Map map, long __state)
        {
            Perf.TestLog.Trace($"[OWTEST] perf mapRemoved id={map.uniqueID} nativeFreedMB={(__state - Perf.PerfProbe.TrackedNativeBytes()) / 1048576d:F1} nativeMB={Perf.PerfProbe.TrackedNativeBytes() / 1048576d:F1} frame={UnityEngine.Time.frameCount}");
            removed.Add((map.uniqueID, new System.WeakReference<Map>(map)));
            Mp.ForgetMap(map);
            CylinderRender.ForgetMap(map);
            Dormancy.ClearMapCache(map);
            VoidEnvironment.ClearCache(map);
            studiableThings(Find.StudyManager).Remove(map);
            if (Windows.LastBuilt?.map == map) Windows.LastBuilt = null;
            // Static per-map caches (e.g. SlaveRebellionUtility's rebellion MTB) keep their key forever.
            foreach (var field in StaticMapCaches.Value) (field.GetValue(null) as System.Collections.IDictionary)?.Remove(map);
            foreach (var def in DefDatabase<WorkGiverDef>.AllDefsListForReading)
                if (def.Worker is WorkGiver_TakeToPen pen)
                {
                    penCalculators(pen).Remove(map);
                    penPawn(pen) = null; penTick(pen) = -1; // rebuilt on next use
                }
        }
    }
}
