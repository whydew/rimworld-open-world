using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace OpenWorld
{
    /// <summary>Perf diagnostic: logs any single section layer rebuild over 100 ms (layer type and section).</summary>
    [HarmonyPatch]
    static class Patch_SlowLayers
    {
        static IEnumerable<MethodBase> TargetMethods() => typeof(SectionLayer).Assembly.GetTypes()
            .Where(t => typeof(SectionLayer).IsAssignableFrom(t) && !t.IsAbstract)
            .Select(t => t.GetMethod(nameof(SectionLayer.Regenerate), BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly, null, System.Type.EmptyTypes, null))
            .Where(m => m != null && !m.IsAbstract);
        static readonly AccessTools.FieldRef<SectionLayer, Section> sectionOf = AccessTools.FieldRefAccess<SectionLayer, Section>("section");
        static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
        static void Postfix(SectionLayer __instance, long __state, MethodBase __originalMethod)
        {
            double ms = Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
            if (ms > 100) Log.Message($"[OWTEST] perf slowLayer {__originalMethod.DeclaringType.Name} ms={ms:F1} section={sectionOf(__instance)?.botLeft} map={sectionOf(__instance)?.map?.uniqueID}");
        }
    }

    /// <summary>Perf diagnostic: a map update (drawing, meshes, dynamic things) over 200 ms.</summary>
    [HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
    static class Patch_SlowMapUpdate
    {
        [HarmonyPriority(Priority.First)] static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();
        static void Postfix(Map __instance, long __state)
        {
            double ms = Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
            if (ms > 200) Log.Message($"[OWTEST] perf slowMapUpdate ms={ms:F1} map={__instance.uniqueID}");
        }
    }
}
