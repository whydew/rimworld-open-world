using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    /// <summary>
    /// Vanilla's per-map scatterers for ruins, ancient dangers and steam geysers, run per chunk. Each uses vanilla's
    /// own GenStep (validators, sizes and spawning) with its per-10k-cell density, a seed from the chunk address, and a
    /// cell search confined to the chunk, so a chunk's features never depend on its neighbours or its slot.
    /// </summary>
    public static class ChunkFeatures
    {
        // Vanilla order: ruins and shrines (750) before geysers (950).
        static readonly string[] StepDefs = { "ScatterRuinsSimple", "ScatterShrines", "SteamGeysers" };
        // GenStep_ScatterShrines skips 75% of maps that aren't the starting map. Walking on is the open-world version of a new map.
        const float ShrineNonStartingFactor = 0.25f;
        // Keeps a feature, its validators' radius and its cleared ground inside the chunk.
        const int Margin = 8, Tries = 200;
        public static readonly Dictionary<string, int> Placed = new Dictionary<string, int>();
        public static int Chunks;

        static List<GenStep_Scatterer> steps;
        static CellRect? scope;
        static GenStep_Scatterer scopeStep;
        static readonly FieldInfo workingData = AccessTools.Field(typeof(MapGenerator), "data");
        static readonly FieldInfo usedSpots = AccessTools.Field(typeof(GenStep_Scatterer), "usedSpots");
        static readonly FieldInfo thingsToAvoid = AccessTools.Field(typeof(ScattererValidator_AvoidSpecialThings), "thingsToAvoid");
        static readonly MethodInfo clone = AccessTools.Method(typeof(object), "MemberwiseClone");
        static readonly MethodInfo tryFindCell = AccessTools.Method(typeof(GenStep_Scatterer), "TryFindScatterCell");
        static readonly MethodInfo scatterAt = AccessTools.Method(typeof(GenStep_Scatterer), "ScatterAt");
        static readonly MethodInfo effectiveRect = AccessTools.Method(typeof(GenStep_ScatterRuinsSimple), "EffectiveRectAt");

        static List<GenStep_Scatterer> Steps => steps ??= StepDefs.Select(n => DefDatabase<GenStepDef>.GetNamedSilentFail(n)?.genStep)
            .OfType<GenStep_Scatterer>().Select(ChunkCopy).ToList();
        // Map-edge and start-distance rules have no meaning inside one chunk. The copy keeps its own used spots.
        static GenStep_Scatterer ChunkCopy(GenStep_Scatterer step)
        {
            var copy = (GenStep_Scatterer)clone.Invoke(step, null);
            copy.extraNoBuildEdgeDist = copy.minEdgeDist = copy.minDistToPlayerStart = 0;
            copy.minEdgeDistPct = copy.minDistToPlayerStartPct = 0f;
            copy.nearPlayerStart = copy.nearMapCenter = false;
            usedSpots.SetValue(copy, new List<IntVec3>());
            return copy;
        }

        static int Count(GenStep_Scatterer step, int tileId)
        {
            var tile = Find.WorldGrid[tileId];
            float expected = step.countPer10kCellsRange.RandomInRange * (GlobalGrid.ChunkSize * GlobalGrid.ChunkSize / 10000f);
            if (step is GenStep_ScatterShrines) expected *= ShrineNonStartingFactor;
            if (step is GenStep_ScatterGeysers)
            {
                expected *= tile.PrimaryBiome.geyserCountFactor;
                foreach (var mutator in tile.Mutators) expected *= mutator.geyserCountFactor;
            }
            return Mathf.FloorToInt(expected) + (Rand.Value < expected % 1f ? 1 : 0);
        }

        /// <summary>Scatters every feature into a freshly generated chunk. <paramref name="force"/> runs one step once (self-test).</summary>
        public static void Generate(Map map, CellRect rect, int seed, int tileId, string force = null)
        {
            Chunks++;
            if (Find.WorldGrid[tileId].WaterCovered) return; // all three steps have allowInWaterBiome false
            // The validator builds its table of special things on first use; build it outside the chunk scope.
            if (thingsToAvoid.GetValue(null) == null) ScattererValidator_AvoidSpecialThings.IsValid(rect.CenterCell, map);
            var outer = workingData.GetValue(null);
            // Vanilla scatters before its fog step, and sketches refuse fogged cells. An explored chunk is fogged when it
            // generates, so lift its fog while scattering, or its contents would depend on when it was generated.
            var fog = ChunkSnapshot.Fog(map.fogGrid); var ci = map.cellIndices;
            var fogged = new List<int>();
            foreach (var c in rect) { int i = ci.CellToIndex(c); if (fog.IsSet(i)) { fogged.Add(i); fog.Set(i, false); } }
            try
            {
                for (int s = 0; s < Steps.Count; s++)
                {
                    var step = Steps[s];
                    if (force != null && step.def.defName != force) continue;
                    Rand.PushState(Gen.HashCombineInt(seed, s));
                    workingData.SetValue(null, new Dictionary<string, object>()); // each chunk has its own UsedRects
                    scope = rect; scopeStep = step;
                    var spots = (List<IntVec3>)usedSpots.GetValue(step);
                    try
                    {
                        int count = force != null ? 1 : Count(step, tileId);
                        for (int i = 0; i < count; i++)
                        {
                            var args = new object[] { map, null };
                            if (!(bool)tryFindCell.Invoke(step, args)) break;
                            int before = Output(step, map);
                            scatterAt.Invoke(step, new object[] { args[1], map, default(GenStepParams), 1 });
                            spots.Add((IntVec3)args[1]);
                            if (Output(step, map) > before) Placed[step.def.defName] = Placed.TryGetValue(step.def.defName, out int n) ? n + 1 : 1;
                        }
                    }
                    finally { spots.Clear(); scope = null; scopeStep = null; Rand.PopState(); }
                }
            }
            finally { workingData.SetValue(null, outer); foreach (int i in fogged) fog.Set(i, true); }
        }

        // A shrine can clear hundreds of rocks just appended by this chunk. Search the tail
        // by identity, preserving vanilla's swap removal and all enclosing lister callbacks.
        [HarmonyPatch(typeof(ListerThings), "RemoveSwap")]
        static class Patch_RecentRock
        {
            static bool Prefix(List<Thing> list, Thing t)
            {
                if (scope == null || t is not Mineable) return true;
                int last = list.Count - 1;
                int first = Math.Max(0, list.Count - GlobalGrid.ChunkSize * GlobalGrid.ChunkSize);
                for (int i = last; i >= first; i--)
                {
                    if (!ReferenceEquals(list[i], t)) continue;
                    list[i] = list[last];
                    list.RemoveAt(last);
                    return false;
                }
                return true;
            }
        }

        // Geysers clear rock around themselves, so count what the step makes, not every thing.
        static int Output(GenStep_Scatterer step, Map map) => step is GenStep_ScatterThings things ? map.listerThings.ThingsOfDef(things.thingDef).Count
            : map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingArtificial).Count;

        static bool Fits(IntVec3 c, CellRect rect)
        {
            if (!(scopeStep is GenStep_ScatterRuinsSimple)) return true;
            var area = ((CellRect)effectiveRect.Invoke(scopeStep, new object[] { c })).ExpandedBy(1); // shrines' warning trigger covers this
            return area.minX >= rect.minX && area.minZ >= rect.minZ && area.maxX <= rect.maxX && area.maxZ <= rect.maxZ;
        }

        // GenStep_Scatterer.TryFindScatterCell searches the whole map; search the chunk instead.
        [HarmonyPatch(typeof(CellFinderLoose), nameof(CellFinderLoose.TryFindRandomNotEdgeCellWith))]
        static class Patch_ChunkCells
        {
            static bool Prefix(Predicate<IntVec3> validator, ref IntVec3 result, ref bool __result)
            {
                if (!(scope is CellRect rect)) return true;
                var inner = rect.ContractedBy(Margin);
                for (int i = 0; i < Tries; i++)
                {
                    var c = new IntVec3(Rand.RangeInclusive(inner.minX, inner.maxX), 0, Rand.RangeInclusive(inner.minZ, inner.maxZ));
                    if (Fits(c, rect) && validator(c)) { result = c; __result = true; return false; }
                }
                result = IntVec3.Invalid; __result = false; return false;
            }
        }

        // A window's physical edge is a seam inside the world, not the world's edge: building near it is fine while scattering.
        [HarmonyPatch]
        static class Patch_ChunkEdges
        {
            static IEnumerable<MethodBase> TargetMethods()
            {
                yield return AccessTools.Method(typeof(GenGrid), nameof(GenGrid.InNoBuildEdgeArea));
                yield return AccessTools.Method(typeof(GenGrid), nameof(GenGrid.CloseToEdge));
            }
            static bool Prefix(ref bool __result) => scope == null || (__result = false);
        }

        // Vanilla checks special things anywhere on the map. Only this chunk's count, or its contents would depend on its neighbours.
        [HarmonyPatch(typeof(ScattererValidator_AvoidSpecialThings), nameof(ScattererValidator_AvoidSpecialThings.IsValid))]
        static class Patch_ChunkSpecialThings
        {
            static bool Prefix(IntVec3 c, Map map, ref bool __result)
            {
                if (!(scope is CellRect rect) || !(thingsToAvoid.GetValue(null) is Dictionary<ThingDef, float> avoid)) return true;
                __result = true;
                foreach (var pair in avoid)
                {
                    if (pair.Key == null) continue;
                    foreach (var t in map.listerThings.ThingsOfDef(pair.Key))
                        if (rect.Contains(t.Position) && c.InHorDistOf(t.Position, pair.Value + t.def.size.Magnitude / 2f + pair.Key.size.Magnitude / 2f))
                        { __result = false; return false; }
                }
                return false;
            }
        }
    }
}
