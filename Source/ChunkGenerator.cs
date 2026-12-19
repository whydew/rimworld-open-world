using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace OpenWorld
{
    public sealed class ChunkGenerator
    {
        readonly GlobalGrid grid;
        readonly Dictionary<int, ThingDef[]> rocks = new Dictionary<int, ThingDef[]>();
        readonly Dictionary<int, List<Link>> links = new Dictionary<int, List<Link>>();
        readonly Dictionary<IntVec3, float> hillFactors = new Dictionary<IntVec3, float>();
        readonly Dictionary<int, HashSet<TerrainDef>> tileTerrains = new Dictionary<int, HashSet<TerrainDef>>();
        readonly ThingDef[] ores;
        public double TotalMilliseconds, MaxMilliseconds;
        // Phase totals for profiling runtime generation: sample, grids (terrain/roof/snow), rock, plants, ore+animals.
        public readonly double[] PhaseMs = new double[5];
        public int GeneratedChunks, GeneratedThings;
        public readonly Dictionary<IntVec3, ulong> InitialHashes = new Dictionary<IntVec3, ulong>();
        public readonly Dictionary<IntVec3, HashSet<TerrainDef>> AllowedTerrains = new Dictionary<IntVec3, HashSet<TerrainDef>>();
        // a and b are the link's end tile centres; path is the curved centre line from a to b in the same unwrapped cells.
        internal struct Link { public int lo, hi; public Vector2 a, b; public float width; public RiverDef river; public RoadDef road; public Vector2[] path; }
        readonly Dictionary<(int lo, int hi, bool river), Vector2[]> paths = new Dictionary<(int, int, bool), Vector2[]>();

        public ChunkGenerator(GlobalGrid grid)
        {
            this.grid = grid;
            ores = DefDatabase<ThingDef>.AllDefsListForReading.Where(d => d.building != null && d.building.mineableScatterCommonality > 0).OrderBy(d => d.defName).ToArray();
        }

        internal static uint Hash(int x, int z, int seed)
        {
            unchecked
            {
                uint h = (uint)seed ^ (uint)x * 374761393u ^ (uint)z * 668265263u;
                h = (h ^ (h >> 13)) * 1274126177u;
                return h ^ (h >> 16);
            }
        }
        float RandomAt(int x, int z, int salt) => (Hash(GlobalGrid.Mod(x, grid.CircumferenceCells), z, grid.Seed ^ salt) & 0xffffff) / 16777216f;
        internal static float PeriodicNoise(float x, float z, float scale, int salt, int circCells, int seed)
        {
            int period = Math.Max(1, Mathf.RoundToInt(circCells / scale));
            float px = Mathf.Repeat(x, circCells) / circCells * period, pz = z / scale;
            int ix = Mathf.FloorToInt(px), iz = Mathf.FloorToInt(pz);
            float fx = px - ix, fz = pz - iz;
            fx = fx * fx * (3 - 2 * fx); fz = fz * fz * (3 - 2 * fz);
            float H(int a, int b) => (Hash(GlobalGrid.Mod(a, period), b, seed ^ salt) & 0xffffff) / 16777216f;
            return Mathf.Lerp(Mathf.Lerp(H(ix, iz), H(ix + 1, iz), fx), Mathf.Lerp(H(ix, iz + 1), H(ix + 1, iz + 1), fx), fz);
        }
        // Periodic in longitude, smooth in both axes, independent of slot address and generation order.
        public float Noise(float x, float z, float scale, int salt) => PeriodicNoise(x, z, scale, salt, grid.CircumferenceCells, grid.Seed);
        public float Fertility(float x, float z) => Mathf.Clamp01(Noise(x, z, 48, 11) * 0.75f + Noise(x, z, 23, 12) * 0.25f);
        float HillAt(int x, int z)
        {
            var key = new IntVec3(GlobalGrid.Mod(x, grid.CircumferenceCells), 0, z);
            if (hillFactors.TryGetValue(key, out float value)) return value;
            var tile = Find.WorldGrid[grid.TileAtCell(x, z)];
            value = tile.WaterCovered ? 0 : tile.hilliness switch { Hilliness.SmallHills => 0.9f, Hilliness.LargeHills => 1f, Hilliness.Mountainous => 1.1f, Hilliness.Impassable => 1.2f, _ => 0.8f };
            hillFactors[key] = value;
            return value;
        }
        public float Elevation(float x, float z)
        {
            const int spacing = 50;
            int ix = Mathf.FloorToInt(x / spacing) * spacing, iz = Mathf.FloorToInt(z / spacing) * spacing;
            float fx = (x - ix) / spacing, fz = (z - iz) / spacing;
            float factor = Mathf.Lerp(Mathf.Lerp(HillAt(ix, iz), HillAt(ix + spacing, iz), fx), Mathf.Lerp(HillAt(ix, iz + spacing), HillAt(ix + spacing, iz + spacing), fx), fz);
            return (Noise(x, z, 65, 1) * 0.75f + Noise(x, z, 27, 2) * 0.25f) * factor;
        }
        // Biomes! Caverns marks underground biomes with BiomesMap.isCavern; read it by name so the mod stays optional.
        static readonly Dictionary<BiomeDef, bool> caverns = new Dictionary<BiomeDef, bool>();
        public static bool IsCavern(BiomeDef biome)
        {
            if (caverns.TryGetValue(biome, out bool cavern)) return cavern;
            cavern = biome.modExtensions?.Any(e => e.GetType().Name == "BiomesMap" && AccessTools.Field(e.GetType(), "isCavern")?.GetValue(e) is true) ?? false;
            caverns[biome] = cavern;
            return cavern;
        }
        // Caverns roofs its maps with a stable ceiling that its drop pod, scanner and room patches recognise.
        static RoofDef cavernRoof;
        static RoofDef CavernRoof => cavernRoof ??= DefDatabase<RoofDef>.GetNamedSilentFail("BMT_RockRoofStable") ?? RoofDefOf.RoofRockThick;
        // Cavern rock is solid except for chambers and a network of tunnels: the 0.5 contours of two independent
        // noise fields cross each other, so the tunnels link up across chunks instead of forming isolated rings.
        internal static float CavernElevationFromNoise(float n401, float n402, float n403, float n404)
        {
            float chamber = n401 * 0.7f + n402 * 0.3f;
            float tunnel = Math.Min(Math.Abs(n403 - 0.5f), Math.Abs(n404 - 0.5f));
            return chamber > 0.62f || tunnel < 0.035f ? 0.4f : 0.85f;
        }
        public float CavernElevation(float x, float z)
            => CavernElevationFromNoise(Noise(x, z, 26, 401), Noise(x, z, 9, 402), Noise(x, z, 45, 403), Noise(x, z, 45, 404));
        ThingDef RockAt(int tile, int x, int z)
        {
            if (!rocks.TryGetValue(tile, out var types))
                rocks[tile] = types = Find.World.NaturalRockTypesIn(tile).OrderBy(d => d.defName).ToArray();
            ThingDef best = ThingDefOf.Granite; float max = -1;
            foreach (var def in types)
            {
                float value = Noise(x, z, 200, GenText.StableStringHash(def.defName));
                if (value > max) { best = def; max = value; }
            }
            return best;
        }

        HashSet<TerrainDef> TerrainsFor(int tile)
        {
            if (tileTerrains.TryGetValue(tile, out var allowed)) return allowed;
            var b = Find.WorldGrid[tile].PrimaryBiome;
            allowed = new HashSet<TerrainDef>(b.terrainsByFertility.Select(t => t.terrain));
            foreach (var patch in b.terrainPatchMakers) foreach (var threshold in patch.thresholds) allowed.Add(threshold.terrain);
            allowed.UnionWith(new[] { b.coastalBeachTerrain, b.riverbankTerrain, b.mudTerrain, b.gravelTerrain, b.oceanDeepTerrain, b.oceanShallowTerrain, b.waterDeepTerrain, b.waterShallowTerrain, b.waterMovingShallowTerrain,
                TerrainDefOf.Sand, TerrainDefOf.Gravel, TerrainDefOf.WaterOceanDeep, TerrainDefOf.WaterOceanShallow, TerrainDefOf.WaterMovingShallow });
            foreach (var rock in Find.World.NaturalRockTypesIn(tile)) allowed.Add(rock.building.naturalTerrain);
            foreach (var link in LinksAt(tile))
                if (link.road?.roadGenSteps != null)
                    foreach (var place in link.road.roadGenSteps.OfType<RoadDefGenStep_Place>())
                        if (place.place is TerrainDef terrain) allowed.Add(terrain);
            tileTerrains[tile] = allowed;
            return allowed;
        }

        List<Link> LinksAt(int tile)
        {
            if (links.TryGetValue(tile, out var result)) return result;
            result = new List<Link>();
            var nearby = new List<PlanetTile>();
            Find.WorldGrid.GetTileNeighbors(tile, nearby);
            nearby.Add(tile);
            var seen = new HashSet<string>();
            foreach (var t in nearby)
            {
                var data = Find.WorldGrid[t.tileId];
                if (data.Rivers != null)
                    foreach (var r in data.Rivers) Add(t.tileId, r.neighbor.tileId, r.river.widthOnMap, r.river, null);
                if (data.Roads != null)
                    foreach (var r in data.Roads) Add(t.tileId, r.neighbor.tileId, 8, null, r.road);
            }
            links[tile] = result;
            return result;
            void Add(int from, int to, float width, RiverDef river, RoadDef road)
            {
                int lo = Math.Min(from, to), hi = Math.Max(from, to);
                if (!seen.Add(lo + ":" + hi + ":" + (river != null ? "r" : "d"))) return;
                var a = grid.CellOfTile(lo); var b = grid.CellOfTile(hi);
                b.x = a.x + Mathf.Repeat(b.x - a.x + grid.CircumferenceCells / 2f, grid.CircumferenceCells) - grid.CircumferenceCells / 2f;
                result.Add(new Link { lo = lo, hi = hi, a = a, b = b, width = width, river = river, road = road, path = LinkPath(lo, hi, river != null, a, b) });
            }
        }
        // Vanilla links run straight between tile centres 250 cells apart, so every tile would put a hard corner in a river or road.
        // Where a tile has exactly two links of a kind, the corner becomes a quadratic curve that both links share at its midpoint.
        // The path then wanders sideways by smooth noise that fades out at both ends, so neighbouring links still meet.
        Vector2[] LinkPath(int lo, int hi, bool river, Vector2 a, Vector2 b)
        {
            var key = (lo, hi, river);
            if (paths.TryGetValue(key, out var path)) return path;
            var points = new List<Vector2>();
            bool bendA = Bend(lo, hi, river, a, b, out var a0, out var a2), bendB = Bend(hi, lo, river, b, a, out var b0, out var b2);
            if (bendA) AddHalfCurve(points, a0, a, a2, false); else points.Add(a);
            Vector2 from = bendA ? a0 : a, to = bendB ? b0 : b;
            int steps = Math.Max(1, Mathf.CeilToInt(Vector2.Distance(from, to) / 5f));
            for (int i = 1; i < steps; i++) points.Add(Vector2.Lerp(from, to, i / (float)steps));
            if (bendB) AddHalfCurve(points, b0, b, b2, true); else points.Add(b);
            // Sideways wander: sin² fades it to zero, with zero slope, at both ends.
            var lengths = new float[points.Count];
            for (int i = 1; i < points.Count; i++) lengths[i] = lengths[i - 1] + Vector2.Distance(points[i - 1], points[i]);
            float total = Math.Max(1f, lengths[points.Count - 1]);
            float seed = Hash(lo, hi, river ? 1 : 2) % 100000;
            path = new Vector2[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                Vector2 tangent = points[Math.Min(i + 1, points.Count - 1)] - points[Math.Max(i - 1, 0)];
                Vector2 normal = new Vector2(-tangent.y, tangent.x).normalized;
                float fade = Mathf.Sin(Mathf.PI * lengths[i] / total);
                float wander = (Noise(lengths[i], seed, 60, 501) - 0.5f) * 28 + (Noise(lengths[i], seed, 18, 502) - 0.5f) * 8;
                path[i] = points[i] + normal * (wander * fade * fade);
            }
            paths[key] = path;
            return path;
        }
        // The bend at tile `at` runs from p0 on this link to p2 on the tile's only other link of this kind.
        // There is no bend where `at` ends the path or joins three or more links: those meet at the tile centre.
        bool Bend(int at, int other, bool river, Vector2 centre, Vector2 far, out Vector2 p0, out Vector2 p2)
        {
            p0 = p2 = centre;
            var data = Find.WorldGrid[at];
            int next = -1, count = 0;
            if (river) { if (data.Rivers != null) foreach (var r in data.Rivers) if (r.neighbor.tileId != other && r.neighbor.tileId != next) { next = r.neighbor.tileId; count++; } }
            else if (data.Roads != null) foreach (var r in data.Roads) if (r.neighbor.tileId != other && r.neighbor.tileId != next) { next = r.neighbor.tileId; count++; }
            if (count != 1) return false;
            var nextCentre = grid.CellOfTile(next);
            nextCentre.x = centre.x + Mathf.Repeat(nextCentre.x - centre.x + grid.CircumferenceCells / 2f, grid.CircumferenceCells) - grid.CircumferenceCells / 2f;
            float reach = 0.45f * Math.Min(Vector2.Distance(centre, far), Vector2.Distance(centre, nextCentre));
            p0 = centre + (far - centre).normalized * reach;
            p2 = centre + (nextCentre - centre).normalized * reach;
            return true;
        }
        // This link's half of the curve p0 -> centre -> p2: from the curve's midpoint to p0, or from p0 to the midpoint.
        static void AddHalfCurve(List<Vector2> points, Vector2 p0, Vector2 centre, Vector2 p2, bool towardsMid)
        {
            const int samples = 16;
            for (int i = 0; i <= samples; i++)
            {
                float t = 0.5f * (towardsMid ? i : samples - i) / samples;
                points.Add((1 - t) * (1 - t) * p0 + 2 * t * (1 - t) * centre + t * t * p2);
            }
        }
        static readonly List<Link> emptyLinks = new List<Link>();
        List<Link> ChunkLinks(int canonicalX, int cz)
        {
            int x0 = canonicalX * GlobalGrid.ChunkSize, z0 = cz * GlobalGrid.ChunkSize;
            float midX = x0 + (GlobalGrid.ChunkSize - 1) * 0.5f, c = grid.CircumferenceCells, halfC = c * 0.5f;
            var tiles = new HashSet<int>();
            var seen = new HashSet<(int lo, int hi, bool river)>();
            List<Link> result = null;
            for (int dz = 0; dz <= 2; dz++)
                for (int dx = 0; dx <= 2; dx++)
                {
                    int sx = x0 + (dx == 0 ? 0 : dx == 1 ? 25 : 49);
                    int sz = z0 + (dz == 0 ? 0 : dz == 1 ? 25 : 49);
                    int tile = grid.TileAtCell(sx, sz);
                    if (!tiles.Add(tile)) continue;
                    foreach (var link in LinksAt(tile))
                    {
                        if (!seen.Add((link.lo, link.hi, link.river != null))) continue;
                        var shift = new Vector2(Mathf.Repeat(link.a.x - midX + halfC, c) - halfC + midX - link.a.x, 0);
                        float margin = (link.river != null ? link.width * 0.5f + 3f : link.width * 0.5f) + 0.5f;
                        // The chunk gets each short piece of the curved path that comes within reach of it.
                        for (int i = 1; i < link.path.Length; i++)
                        {
                            Vector2 a = link.path[i - 1] + shift, b = link.path[i] + shift;
                            if (Math.Max(a.x, b.x) + margin < x0 || Math.Min(a.x, b.x) - margin > x0 + 49) continue;
                            if (Math.Max(a.y, b.y) + margin < z0 || Math.Min(a.y, b.y) - margin > z0 + 49) continue;
                            (result ??= new List<Link>()).Add(new Link { lo = link.lo, hi = link.hi, a = a, b = b, width = link.width, river = link.river, road = link.road });
                        }
                    }
                }
            return result ?? emptyLinks;
        }
        // Distance from a cell to the centre line of the river between two tiles, for the self-test's river checks.
        internal float RiverDistance(int lo, int hi, int x, int z)
        {
            var link = LinksAt(lo).First(l => l.river != null && l.lo == Math.Min(lo, hi) && l.hi == Math.Max(lo, hi));
            float c = grid.CircumferenceCells, px = link.a.x + Mathf.Repeat(x - link.a.x + c / 2f, c) - c / 2f;
            float best = float.MaxValue;
            for (int i = 1; i < link.path.Length; i++)
                best = Math.Min(best, SegmentDistance(link.path[i - 1], link.path[i], Mathf.RoundToInt(px), z));
            return best;
        }
        // Where the river from `tile` to `neighbor` meets the tile's other river links: the tile centre, or a bend's midpoint.
        internal Vector2 RiverJoin(int tile, int neighbor)
        {
            var link = LinksAt(tile).First(l => l.river != null && l.lo == Math.Min(tile, neighbor) && l.hi == Math.Max(tile, neighbor));
            return tile == link.lo ? link.path[0] : link.path[link.path.Length - 1];
        }
        internal static float SegmentDistance(Vector2 a, Vector2 b, int x, int z)
        {
            Vector2 point = new Vector2(x, z), delta = b - a;
            float t = Mathf.Clamp01(Vector2.Dot(point - a, delta) / Math.Max(1f, delta.sqrMagnitude));
            return Vector2.Distance(point, a + t * delta);
        }
        static float SegmentDistance(Link link, int x, int z) => SegmentDistance(link.a, link.b, x, z);
        internal static void ClassifyRivers(IReadOnlyList<Link> chunkLinks, int x, int z, out bool riverWater, out bool riverBank)
        {
            riverWater = false; riverBank = false;
            for (int i = 0; i < chunkLinks.Count; i++)
            {
                var link = chunkLinks[i];
                if (link.river == null) continue;
                float distance = SegmentDistance(link, x, z);
                float half = link.width * 0.5f;
                if (distance < half) { riverWater = true; riverBank = false; return; }
                if (distance < half + 3f) riverBank = true;
            }
        }

        // Tile borders are straight Voronoi edges: a smooth three-octave warp makes them meander.
        // Per-cell dither would checker the two tiles' rock types and patches along the border.
        internal Vector2 Warped(int x, int z) => new Vector2(
            x + (Noise(x, z, 80, 30) - 0.5f) * 110 + (Noise(x, z, 27, 32) - 0.5f) * 36 + (Noise(x, z, 8, 34) - 0.5f) * 10,
            z + (Noise(x, z, 80, 31) - 0.5f) * 110 + (Noise(x, z, 27, 33) - 0.5f) * 36 + (Noise(x, z, 8, 35) - 0.5f) * 10);
        const float PatchFadeCells = 30;

        TerrainDef TerrainAt(int x, int z, Vector2 at, int tile, ThingDef rock, float elevation, List<Link> chunkLinks, out bool clearRock, float? suppliedFertility = null)
        {
            var data = Find.WorldGrid[tile]; var biome = data.PrimaryBiome;
            // Patches (swamp water, marsh) fade out towards a tile of another biome, which lacks them, instead of being cut off.
            float patchFade = biome.terrainPatchMakers.Count == 0 ? 1 :
                Mathf.Clamp01(grid.CellsToBiomeBorder(at.x, at.y, tile, biome) / PatchFadeCells);
            float fertility = suppliedFertility ?? Fertility(x, z);
            clearRock = data.WaterCovered;
            TerrainDef terrain = TerrainThreshold.TerrainAtValue(biome.terrainsByFertility, fertility) ?? TerrainDefOf.Sand;
            foreach (var patch in biome.terrainPatchMakers)
            {
                if (fertility < patch.minFertility || fertility > patch.maxFertility) continue;
                float value = 0, weight = 1, total = 0, scale = 1f / Math.Max(0.0001f, patch.perlinFrequency);
                for (int i = 0; i < patch.perlinOctaves; i++)
                { value += (Noise(x, z, scale, 100 + i) * 2 - 1) * weight; total += weight; weight *= patch.perlinPersistence; scale /= patch.perlinLacunarity; }
                var candidate = TerrainThreshold.TerrainAtValue(patch.thresholds, value / Math.Max(0.001f, total) - (1 - patchFade) * 1.5f);
                if (candidate != null) { terrain = candidate; break; }
            }
            if (data.WaterCovered)
            {
                bool shore = false;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                        if (!Find.WorldGrid[grid.TileAtCell(at.x + dx * 25, at.y + dz * 25)].WaterCovered) shore = true;
                terrain = shore ? biome.oceanShallowTerrain ?? biome.waterShallowTerrain ?? TerrainDefOf.WaterOceanShallow : biome.oceanDeepTerrain ?? biome.waterDeepTerrain ?? TerrainDefOf.WaterOceanDeep;
            }
            else
            {
                // Signed shore distance from nearby water tiles, including globally sampled displacement.
                float shore = 10000;
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                        if ((dx != 0 || dz != 0) && Find.WorldGrid[grid.TileAtCell(at.x + dx * 25, at.y + dz * 25)].WaterCovered)
                            shore = Math.Min(shore, Mathf.Sqrt(dx * dx + dz * dz) * 25);
                if (shore < 40 && shore + (Noise(x, z, 40, 55) - 0.5f) * 20 < 32)
                    terrain = biome.coastalBeachTerrain ?? TerrainDefOf.Sand;
                else if (elevation > 0.61f) terrain = rock.building.naturalTerrain;
                else if (elevation > 0.55f && !biome.noGravel) terrain = biome.gravelTerrain ?? TerrainDefOf.Gravel;
                else if (data.swampiness > 0.3f && Noise(x, z, 38, 77) < data.swampiness * 0.25f)
                    terrain = biome.mudTerrain ?? terrain;
            }
            if (chunkLinks.Count > 0)
            {
                // Resolve river water across all links before riverbanks and roads so one segment's bank cannot bridge another's water.
                ClassifyRivers(chunkLinks, x, z, out bool riverWater, out bool riverBank);
                if (riverWater)
                {
                    terrain = biome.waterMovingShallowTerrain ?? TerrainDefOf.WaterMovingShallow;
                    clearRock = true;
                }
                else if (riverBank && !data.WaterCovered && !terrain.IsWater)
                {
                    terrain = biome.riverbankTerrain ?? TerrainDefOf.Sand;
                    clearRock = true;
                }
                if (!data.WaterCovered)
                {
                    for (int i = 0; i < chunkLinks.Count; i++)
                    {
                        var link = chunkLinks[i];
                        if (link.road == null) continue;
                        float distance = SegmentDistance(link, x, z);
                        if (distance >= link.width * 0.5f) continue;
                        foreach (var step in link.road.roadGenSteps ?? new List<RoadDefGenStep>())
                            if (step is RoadDefGenStep_Place place && place.place is TerrainDef roadTerrain &&
                                (roadTerrain.bridge ? terrain.IsWater : !terrain.IsWater && !terrain.bridge) &&
                                (step.chancePerPositionCurve == null || RandomAt(x, z, 88) < step.chancePerPositionCurve.Evaluate(distance)))
                                terrain = roadTerrain;
                        clearRock = true;
                    }
                }
            }
            return terrain;
        }

        struct WildPlantPool { public ThingDef[] Plants; public float[] Weights; public float TotalWeight; }
        readonly Dictionary<(BiomeDef biome, TerrainDef terrain), WildPlantPool> wildPlantCache = new Dictionary<(BiomeDef, TerrainDef), WildPlantPool>();
        WildPlantPool WildPlantsFor(BiomeDef biome, TerrainDef terrain)
        {
            if (wildPlantCache.TryGetValue((biome, terrain), out var cached)) return cached;
            var list = biome.AllWildPlants.Where(p => p.plant.fertilityMin <= terrain.fertility && (!p.plant.cavePlant || IsCavern(biome)) && !p.plant.RequiresPollution &&
                (p.plant.WildTerrainTags.Count == 0 || p.plant.WildTerrainTags.Overlaps(terrain.tags.OrElseEmptyEnumerable())) &&
                (p.plant.terrainBlacklist == null || !p.plant.terrainBlacklist.Contains(terrain))).ToArray();
            var weights = new float[list.Length];
            float total = 0f;
            for (int i = 0; i < list.Length; i++) { weights[i] = biome.CommonalityOfPlant(list[i]); total += weights[i]; }
            var pool = new WildPlantPool { Plants = list, Weights = weights, TotalWeight = total };
            wildPlantCache[(biome, terrain)] = pool;
            return pool;
        }
        static ThingDef PickPlant(WildPlantPool pool)
        {
            float r = Rand.Value * pool.TotalWeight;
            float acc = 0f;
            for (int i = 0; i < pool.Plants.Length - 1; i++)
            {
                acc += pool.Weights[i];
                if (r < acc) return pool.Plants[i];
            }
            return pool.Plants[pool.Plants.Length - 1];
        }
        // Preserve the chunk's exact random sequence without exposing it to other frames.
        static readonly Func<ulong> ReadRandom = AccessTools.MethodDelegate<Func<ulong>>(AccessTools.PropertyGetter(typeof(Rand), "StateCompressed"));
        static readonly Action<ulong> WriteRandom = AccessTools.MethodDelegate<Action<ulong>>(AccessTools.PropertySetter(typeof(Rand), "StateCompressed"));

        // Caller owns removing old contents. Only the landmark terrain pass reads generation buffers.
        public void Generate(Map map, int cx, int cz, CellRect rect, bool landmarkTerrain = false, bool landmarkThings = false)
        {
            foreach (var step in GenerateSteps(map, cx, cz, rect, landmarkTerrain, landmarkThings)) { }
        }

        internal IEnumerable<int> GenerateSteps(Map map, int cx, int cz, CellRect rect, bool landmarkTerrain = false, bool landmarkThings = false)
        {
            if (rect.Width != GlobalGrid.ChunkSize || rect.Height != GlobalGrid.ChunkSize) throw new ArgumentException("Chunk rect must be 50x50");
            var timer = Stopwatch.StartNew();
            int canonicalX = GlobalGrid.Mod(cx, grid.CircumferenceChunks);
            int seed = unchecked((int)Hash(canonicalX, cz, grid.Seed));
            int countBefore = map.listerThings.AllThings.Count;
            var clearing = Settlements.Clearing(cx, cz, rect);
            bool collectAllowed = SelfTest.Enabled && SelfTest.Mode is "gen" or "features";
            var allowed = collectAllowed ? new HashSet<TerrainDef>() : null;
            var sampledTiles = collectAllowed ? new HashSet<int>() : null;
            var voidDef = DefDatabase<TerrainDef>.GetNamed("OpenWorld_Void");
            var tg = map.terrainGrid; var tgUnder = ChunkSnapshot.Under(tg); var tgTemp = ChunkSnapshot.Temp(tg);
            var tgWater = ChunkSnapshot.Water(tg); var ci = map.cellIndices;
            var rg = map.roofGrid; var sg = map.snowGrid; var rd = map.regionDirtyer;
            bool fastDirty = false;
            int processed = 0;
            bool polar = grid.IsPolar(cz);
            var chunkLinks = !landmarkThings && !polar ? ChunkLinks(canonicalX, cz) : emptyLinks;
            var plants = new List<(IntVec3 cell, Plant plant)>();
            Rand.PushState(seed);
            try
            {
                double lap = 0;
                double Lap() { double now = timer.Elapsed.TotalMilliseconds, d = now - lap; lap = now; return d; }
                foreach (var cell in rect)
                {
                    if (processed == Loading.CellsPerStep)
                    {
                        timer.Stop();
                        ulong state = ReadRandom();
                        Rand.PopState();
                        try { yield return processed; }
                        finally { Rand.PushState(seed); WriteRandom(state); }
                        timer.Start();
                        processed = 0;
                    }
                    processed++;
                    PhaseMs[3] += Lap();
                    int x = canonicalX * 50 + cell.x - rect.minX, z = cz * 50 + cell.z - rect.minZ;
                    var at = Warped(x, z);
                    int tile = grid.TileAtCell(at.x, at.y);
                    var data = Find.WorldGrid[tile]; var biome = data.PrimaryBiome;
                    var rock = RockAt(tile, x, z);
                    bool cavern = !landmarkTerrain && !landmarkThings && IsCavern(biome);
                    float elevation = landmarkTerrain ? MapGenerator.Elevation[cell] : cavern ? CavernElevation(x, z) : Elevation(x, z);
                    bool clearRock;
                    bool settlement = clearing.HasValue && clearing.Value.Contains(cell);
                    TerrainDef terrain = TerrainAt(x, z, at, tile, rock, elevation, chunkLinks, out clearRock, landmarkTerrain ? MapGenerator.Fertility[cell] : null);
                    if (polar) terrain = TerrainDefOf.Ice;
                    if (collectAllowed)
                    {
                        if (sampledTiles.Add(tile)) allowed.UnionWith(TerrainsFor(tile));
                        if (polar) allowed.Add(TerrainDefOf.Ice);
                    }
                    // A recycled rect can still have a foundation or temporary terrain over its old floor.
                    PhaseMs[0] += Lap();
                    RoofDef roof = null;
                    if (!landmarkThings)
                    {
                        roof = polar ? RoofDefOf.RoofRockThick : cavern ? CavernRoof : !clearRock && elevation > 0.798f ? RoofDefOf.RoofRockThick : !clearRock && elevation > 0.728f ? RoofDefOf.RoofRockThin : null;
                        int idx = ci.CellToIndex(cell);
                        if (tg.topGrid[idx] == voidDef && tgUnder[idx] == null && tgTemp[idx] == null && tg.foundationGrid[idx] == null &&
                            !terrain.layerable && !terrain.isFoundation && terrain.glowRadius == 0f)
                        {
                            tg.topGrid[idx] = terrain;
                            if (voidDef.waterBodyType != terrain.waterBodyType) map.waterBodyTracker?.Notify_TerrainChanged(cell, voidDef, terrain);
                            if (terrain.IsWater) tgWater.Add(cell);
                            if (roof != null) rg.SetRoof(cell, roof);
                            if (polar) sg.SetDepth(cell, 1f);
                            map.pathing.RecalculatePerceivedPathCostAt(cell);
                            if (terrain.passability != Traversability.Impassable) ChunkSnapshot.NotifyWalkability(rd, cell, true);
                            fastDirty = true;
                        }
                        else
                        {
                            if (tgTemp[idx] != null) tg.RemoveTempTerrain(cell, false, true);
                            if (tg.FoundationAt(idx) != null) tg.RemoveFoundation(cell, false);
                            if (terrain.layerable || terrain.isFoundation) tg.SetTerrain(cell, TerrainDefOf.Sand);
                            tg.SetTerrain(cell, terrain);
                            rg.SetRoof(cell, roof);
                            sg.SetDepth(cell, polar ? 1f : 0f);
                        }
                        PhaseMs[1] += Lap();
                        if (polar || (!settlement && !clearRock && elevation > 0.7f)) { GenSpawn.Spawn(rock, cell, map); PhaseMs[2] += Lap(); continue; }
                    }
                    if (landmarkTerrain) continue;
                    if (landmarkThings)
                    {
                        terrain = cell.GetTerrain(map);
                        if (cell.GetEdifice(map) != null || terrain.IsWater) continue;
                        roof = rg.RoofAt(cell);
                    }
                    // WildPlantSpawner.GetDesiredPlantsCountAt multiplies the base fertility by
                    // density * fertility again. Use its target as a chunk-local expectation;
                    // vanilla's region/global saturation checks would depend on loaded slots.
                    // VanillaSaturation stands in for SaturatedAt, which has no per-cell closed form: measured on clear unroofed Soil,
                    // vanilla map gen gave 0.4959 plants per cell against our 0.6472 (TemperateForest, seed openworld, 2026-12-11).
                    // Biomes more than 15% off with it have their own factor (docs/plant-density.md).
                    float saturation = BiomeSaturation.TryGetValue(biome.defName, out float own) ? own : VanillaSaturation;
                    float plantChance = Mathf.Clamp01(biome.plantDensity * data.PlantDensityFactor * terrain.fertility * terrain.fertility * saturation);
                    if (!settlement && !terrain.passability.Equals(Traversability.Impassable) && terrain.fertility > 0 && (roof == null || cavern) && Rand.Value < plantChance)
                    {
                        // As vanilla CanEverPlantAt (chunks are never polluted): a wild plant off its terrain tags or pollution dies, and each death scans whole-map lists.
                        var pool = WildPlantsFor(biome, terrain);
                        if (pool.Plants.Length > 0 && pool.TotalWeight > 0f)
                        {
                            var def = PickPlant(pool);
                            var plant = (Plant)ThingMaker.MakeThing(def);
                            plant.Growth = Mathf.Clamp01(WildPlantSpawner.InitialGrowthRandomRange.RandomInRange);
                            if (plant.def.plant.LimitedLifespan)
                                plant.Age = Rand.Range(0, Mathf.Max(plant.def.plant.LifespanTicks - 50, 0));
                            plants.Add((cell, plant));
                        }
                    }
                }
                PhaseMs[3] += Lap();
                if (!landmarkTerrain && !grid.IsPolar(cz))
                {
                    GenerateOre(map, rect, canonicalX, cz);
                    // A landmark's own structures come after its things pass; a settlement replaces its clearing.
                    if (!landmarkThings && !clearing.HasValue)
                    {
                        timer.Stop();
                        ulong fState = ReadRandom();
                        Rand.PopState();
                        try { yield return 0; }
                        finally { Rand.PushState(seed); WriteRandom(fState); }
                        timer.Start();
                        ChunkFeatures.Generate(map, rect, unchecked((int)Hash(canonicalX, cz, grid.Seed ^ 1301)), grid.TileAtChunk(canonicalX, cz));
                    }
                }
                // Plants go in after features, as vanilla's plant step follows its scatterers: wiping a plant from a live map scans
                // its whole thing lists. respawningAfterLoad skips CheckMakeLeafless, whose GetRoom() rebuilds dirty regions per
                // plant on a live map (a recycle). The plant's long tick makes the same check.
                Lap();
                var plantStep = Stopwatch.StartNew();
                for (int pi = 0; pi < plants.Count; pi++)
                {
                    var (cell, plant) = plants[pi];
                    if (cell.GetFirstBuilding(map) == null && cell.GetTerrain(map).fertility > 0f)
                        GenSpawn.Spawn(plant, cell, map, Rot4.North, WipeMode.Vanish, respawningAfterLoad: true);
                    if (pi % 150 == 149 && plantStep.ElapsedMilliseconds >= 6)
                    {
                        PhaseMs[3] += Lap();
                        timer.Stop();
                        ulong state = ReadRandom();
                        Rand.PopState();
                        try { yield return 0; }
                        finally { Rand.PushState(seed); WriteRandom(state); }
                        timer.Start();
                        plantStep.Restart();
                    }
                }
                PhaseMs[3] += Lap();
                if (!landmarkTerrain && !grid.IsPolar(cz))
                {
                    if (plantStep.ElapsedMilliseconds >= 4)
                    {
                        timer.Stop();
                        ulong aState = ReadRandom();
                        Rand.PopState();
                        try { yield return 0; }
                        finally { Rand.PushState(seed); WriteRandom(aState); }
                        timer.Start();
                    }
                    GenerateAnimals(map, rect, canonicalX, cz);
                }
                if (fastDirty) { ChunkSnapshot.DirtySections(map, rect); tg.Drawer.SetDirty(); map.fertilityGrid.Drawer.SetDirty(); }
            }
            finally { Rand.PopState(); }
            PhaseMs[4] += timer.Elapsed.TotalMilliseconds;
            timer.Stop();
            GeneratedChunks++; TotalMilliseconds += timer.Elapsed.TotalMilliseconds; MaxMilliseconds = Math.Max(MaxMilliseconds, timer.Elapsed.TotalMilliseconds);
            GeneratedThings += map.listerThings.AllThings.Count - countBefore;
            var address = new IntVec3(cx, 0, cz);
            if (SelfTest.Enabled && SelfTest.Mode is "gen" or "features")
            {
                InitialHashes[address] = ContentHash(map, rect);
                AllowedTerrains[address] = allowed;
            }
            yield return processed;
        }

        void GenerateOre(Map map, CellRect rect, int cx, int cz)
        {
            if (ores.Length == 0) return;
            var hill = Find.WorldGrid[grid.TileAtChunk(cx, cz)].hilliness;
            float density = hill switch { Hilliness.SmallHills => 8, Hilliness.LargeHills => 11, Hilliness.Mountainous => 15, Hilliness.Impassable => 16, _ => 4 };
            int count = Mathf.FloorToInt(density / 4) + (Rand.Value < density / 4 % 1 ? 1 : 0);
            for (int i = 0; i < count; i++)
            {
                var ore = ores.RandomElementByWeight(d => d.building.mineableScatterCommonality);
                int size = ore.building.mineableScatterLumpSizeRange.RandomInRange;
                var at = new IntVec3(Rand.RangeInclusive(rect.minX, rect.maxX), 0, Rand.RangeInclusive(rect.minZ, rect.maxZ));
                for (int j = 0; j < size; j++)
                {
                    var old = at.GetEdifice(map);
                    if (old != null && old.def.IsNonResourceNaturalRock)
                    {
                        // While playing, destroyed rock leaves rough-hewn floor; a chunk regenerated live must match its first generation.
                        old.canChangeTerrainOnDestroyed = false;
                        old.Destroy(DestroyMode.Vanish); GenSpawn.Spawn(ore, at, map);
                    }
                    var next = at + GenAdj.CardinalDirections[Rand.Range(0, 4)];
                    if (rect.Contains(next)) at = next;
                }
            }
        }
        const float VanillaSaturation = 0.763f;
        // Measured 2026-12-18 (docs/plant-density.md): vanilla Desert saturates on the whole map, not locally, and vanilla
        // Scarlands puts more plants on its low-fertility megastructure ground; both were about 20% short with 0.763.
        static readonly Dictionary<string, float> BiomeSaturation = new Dictionary<string, float> { { "Desert", 0.976f }, { "Scarlands", 0.949f } };
        readonly Dictionary<BiomeDef, PawnKindDef[]> sortedAnimalsByBiome = new Dictionary<BiomeDef, PawnKindDef[]>();

        void GenerateAnimals(Map map, CellRect rect, int cx, int cz)
        {
            int tileId = grid.TileAtChunk(cx, cz);
            var tile = Find.WorldGrid[tileId];
            var biome = tile.PrimaryBiome;
            // Freeze the season at world start so recycling a chunk later has identical contents.
            float temperature = biome.constantOutdoorTemperature ??
                (tile.temperature + GenTemperature.OffsetFromSeasonCycle(Math.Max(1, Find.TickManager.gameStartAbsTick), tileId));
            float Commonality(PawnKindDef kind) => biome.CommonalityOfAnimal(kind) + (tile.IsCoastal ? biome.CommonalityOfCoastalAnimal(kind) : 0f);
            bool Acceptable(PawnKindDef kind) => temperature > kind.race.GetStatValueAbstract(StatDefOf.ComfyTemperatureMin) &&
                temperature < kind.race.GetStatValueAbstract(StatDefOf.ComfyTemperatureMax);
            if (!sortedAnimalsByBiome.TryGetValue(biome, out var allKinds))
                sortedAnimalsByBiome[biome] = allKinds = biome.AllWildAnimals.OrderBy(a => a.defName).ToArray();
            float allCommonality = 0f;
            for (int i = 0; i < allKinds.Length; i++) allCommonality += Commonality(allKinds[i]);
            var kinds = new List<PawnKindDef>(allKinds.Length);
            float acceptableCommonality = 0f;
            for (int i = 0; i < allKinds.Length; i++)
            {
                var k = allKinds[i];
                float c = Commonality(k);
                if (c > 0 && k.ecoSystemWeight > 0 && Acceptable(k)) { kinds.Add(k); acceptableCommonality += c; }
            }
            if (kinds.Count == 0 || allCommonality <= 0) return;
            float budget = tile.AnimalDensity * (rect.Area / 10000f) * acceptableCommonality / allCommonality;
            if (ModsConfig.BiotechActive)
                budget *= Mathf.Lerp(1f, 0.25f, Mathf.InverseLerp(0.1f, 1f, tile.pollution));
            float GroupCommonality(PawnKindDef kind)
            {
                float commonality = Commonality(kind);
                foreach (var mutator in tile.Mutators)
                    if (mutator.Worker != null) commonality *= mutator.Worker.AnimalCommonalityFactorFor(kind, tileId);
                return commonality / kind.wildGroupSize.Average;
            }
            float groupCommonality = kinds.Sum(GroupCommonality);
            if (groupCommonality <= 0) return;
            float meanGroupWeight = kinds.Sum(k => GroupCommonality(k) * k.wildGroupSize.Average * k.ecoSystemWeight) / groupCommonality;
            float expectedGroups = budget / meanGroupWeight;
            int groupCount = Mathf.FloorToInt(expectedGroups) + (Rand.Value < expectedGroups % 1f ? 1 : 0);
            // A residual-budget acceptance test biases tiny chunks towards cheap animals.
            // Sample independent groups instead: E[groups] * E[group weight] = target weight,
            // preserving vanilla's species proportions even for herds heavier than one chunk.
            for (int groups = 0; groups < groupCount; groups++)
            {
                var kind = kinds.RandomElementByWeight(GroupCommonality);
                int herd = kind.wildGroupSize.RandomInRange;
                for (int n = 0; n < herd; n++)
                {
                    for (int attempt = 0; attempt < 30; attempt++)
                    {
                        var cell = new IntVec3(Rand.RangeInclusive(rect.minX, rect.maxX), 0, Rand.RangeInclusive(rect.minZ, rect.maxZ));
                        if (!cell.Standable(map) || cell.Roofed(map) && !IsCavern(biome)) continue;
                        // PawnGenerator draws a game-state-dependent number of values; keep it off the chunk's sequence.
                        Rand.PushState(unchecked((int)Hash(cx * 50 + cell.x - rect.minX, cz * 50 + cell.z - rect.minZ, grid.Seed ^ 977)));
                        Pawn animal;
                        try { animal = PawnGenerator.GeneratePawn(kind); }
                        finally { Rand.PopState(); }
                        GenSpawn.Spawn(animal, cell, map);
                        break;
                    }
                }
            }
        }
        public static ulong ContentHash(Map map, CellRect rect)
        {
            ulong hash = 14695981039346656037ul;
            void Add(string s) { unchecked { foreach (char c in s) hash = (hash ^ c) * 1099511628211ul; hash = (hash ^ 255) * 1099511628211ul; } }
            foreach (var c in rect)
            {
                Add(c.GetTerrain(map).defName); Add(c.GetRoof(map)?.defName ?? "-");
                foreach (var t in c.GetThingList(map).Where(t => t.Position == c).OrderBy(t => t.def.defName))
                    Add(t.def.defName + ":" + (c.x - rect.minX) + ":" + (c.z - rect.minZ));
            }
            return hash;
        }
    }
}
