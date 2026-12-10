using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace OpenWorld
{
    /// <summary>
    /// In-game self-test, active only with <c>-quicktest -openWorldSelfTest=&lt;mode&gt;</c> (optional
    /// <c>-openWorldSize=N</c>, default 750). Logs <c>[OWTEST]</c> lines and owtest_*.png screenshots, then quits.
    /// </summary>
    public static class SelfTest
    {
        public const string Tag = "[OWTEST]";
        public static string Mode => GenCommandLine.TryGetCommandLineArg("openWorldSelfTest", out var m) ? m : null;
        public static bool Enabled => Mode != null;
        public static int Size => GenCommandLine.TryGetCommandLineArg("openWorldSize", out var s) && int.TryParse(s, out int n) ? n : 750;
        public static int Passed, Failed, Errors;
        public static double MapGenSeconds;

        public static bool Check(bool ok, string what)
        {
            if (ok) Passed++; else Failed++;
            Log.Message($"{Tag} {(ok ? "PASS" : "FAIL")}: {what}");
            return ok;
        }

        public static void Info(string what) => Log.Message($"{Tag} INFO: {what}");
    }

    [HarmonyPatch(typeof(Root_Play), nameof(Root_Play.SetupForQuickTestPlay))]
    public static class Patch_QuickTestMapSize
    {
        public static void Postfix()
        {
            if (SelfTest.Enabled) Find.GameInitData.mapSize = SelfTest.Size;
        }
    }

    /// <summary>No raids or other incidents during a self-test: they kill the walkers and add noise to perf numbers.</summary>
    [HarmonyPatch(typeof(Storyteller), nameof(Storyteller.StorytellerTick))]
    public static class Patch_NoIncidentsInSelfTest
    {
        public static bool Prefix() => !SelfTest.Enabled;
    }

    [HarmonyPatch(typeof(MapGenerator), nameof(MapGenerator.GenerateMap))]
    public static class Patch_TimeMapGen
    {
        public static void Prefix(out Stopwatch __state) => __state = Stopwatch.StartNew();
        public static void Postfix(Stopwatch __state) => SelfTest.MapGenSeconds = __state.Elapsed.TotalSeconds;
    }

    [HarmonyPatch(typeof(Log), nameof(Log.Error), typeof(string))]
    public static class Patch_CountErrors
    {
        public static void Prefix() => SelfTest.Errors++;
    }

    [HarmonyPatch(typeof(Root), nameof(Root.Update))]
    public static class SelfTestRunner
    {
        static IEnumerator<Func<bool>> script;
        static Func<bool> waiting;
        static float waitStart;
        static bool finished;
        const float TimeoutSeconds = 900f;

        public static void Postfix()
        {
            if (!SelfTest.Enabled || finished) return;
            if (script == null)
            {
                SelfTest.Info($"starting mode '{SelfTest.Mode}' size={SelfTest.Size}");
                script = (SelfTest.Mode switch
                {
                    "walk" => SelfTestScripts.Walk(),
                    "perf" => SelfTestScripts.Perf(),
                    "seam" => SelfTestScripts.Seam(),
                    "gen" => SelfTestScripts.Gen(),
                    "player" => SelfTestPlayer.Run(),
                    _ => SelfTestScripts.Unknown(),
                }).GetEnumerator();
            }
            try
            {
                if (waiting != null)
                {
                    if (Time.realtimeSinceStartup - waitStart > TimeoutSeconds)
                    {
                        SelfTest.Check(false, "step timed out");
                        Finish();
                        return;
                    }
                    if (LongEventHandler.ShouldWaitForEvent || !waiting()) return;
                    waiting = null;
                }
                if (!script.MoveNext()) { Finish(); return; }
                waiting = script.Current;
                waitStart = Time.realtimeSinceStartup;
            }
            catch (Exception ex)
            {
                SelfTest.Check(false, "exception: " + ex);
                Finish();
            }
        }

        static void Finish()
        {
            finished = true;
            Log.Message($"{SelfTest.Tag} DONE mode={SelfTest.Mode} size={SelfTest.Size} passed={SelfTest.Passed} failed={SelfTest.Failed} errors={SelfTest.Errors}");
            LongEventHandler.ExecuteWhenFinished(() => LongEventHandler.QueueLongEvent(Root.Shutdown, "Shutdown", false, null));
        }
    }

    public static class SelfTestScripts
    {
        public static IEnumerable<Func<bool>> Gen()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            var window = map.GetComponent<Window>();
            if (!SelfTest.Check(window.Initialized && map.Size.x == 750 && map.Size.z == 750,
                "gen: quicktest used the 750x750 OpenWorld start generator")) yield break;
            var grid = GlobalGrid.Current;
            var generator = window.Generator;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            SelfTest.Check(Cylinder.On(map) && window.ChunkX.Count == 225 && window.ChunkZ.Count == 225,
                "gen: torus enabled and all 225 slot owners recorded");
            foreach (int offset in new[] { 0, 3, 7, 14 })
            {
                int x = window.OriginX + offset, z = window.OriginZ + offset;
                int tile = grid.TileAtChunk(x, z);
                var biome = Find.WorldGrid[tile].PrimaryBiome;
                SelfTest.Check(tile >= 0 && tile < Find.WorldGrid.TilesCount && biome != null,
                    $"gen: chunk ({x},{z}) -> tile {tile} -> biome {biome?.defName}");
                var center = grid.CellOfTile(tile);
                SelfTest.Check(grid.TileAtCell(center.x, center.y) == tile, $"gen: tile {tile} centre round-trips through lat/long");
            }
            SelfTest.Check(grid.TileAtChunk(0, window.OriginZ) == grid.TileAtChunk(grid.CircumferenceChunks, window.OriginZ),
                $"gen: cx wraps at circumference {grid.CircumferenceChunks}");
            SelfTest.Check(grid.IsPolar(-1) && grid.IsPolar(grid.LatitudeChunks) && !grid.IsPolar(grid.LatitudeChunks / 2),
                $"gen: pole rows outside [{grid.SouthPoleRow},{grid.NorthPoleRow}] are impassable");

            IntVec3 tileBorder = window.StartCell;
            bool foundBorder = false;
            for (int index = 0; index < 225; index++)
            {
                int cx = window.ChunkX[index], cz = window.ChunkZ[index];
                var rect = GlobalGrid.SlotRect(cx, cz);
                var dominant = rect.Cells.GroupBy(c => c.GetTerrain(map)).OrderByDescending(g => g.Count()).First().Key;
                var key = new IntVec3(cx, 0, cz);
                SelfTest.Check(generator.AllowedTerrains[key].Contains(dominant),
                    $"gen: slot ({index % 15},{index / 15}) chunk ({cx},{cz}) dominant {dominant.defName} is in sampled biome terrain/rock/road palette");
                // Look near the centre, so the close-up isn't dominated by the wrap edge. Keep the border cell nearest the start.
                if (Math.Abs(cx - (window.OriginX + 7)) <= 4 && Math.Abs(cz - (window.OriginZ + 7)) <= 4)
                    foreach (var c in rect)
                    {
                        int gx = cx * 50 + c.x - rect.minX, gz = cz * 50 + c.z - rect.minZ;
                        if ((grid.TileAtCell(gx, gz) != grid.TileAtCell(gx + 1, gz) || grid.TileAtCell(gx, gz) != grid.TileAtCell(gx, gz + 1)) &&
                            (!foundBorder || TorusDistSq(c, window.StartCell) < TorusDistSq(tileBorder, window.StartCell)))
                        { tileBorder = c; foundBorder = true; }
                    }
            }
            SelfTest.Check(foundBorder, "gen: window contains a tile border for the close-up screenshot");

            double elevationBorder = 0, elevationInside = 0, fertilityBorder = 0, fertilityInside = 0;
            int borders = 0, inside = 0;
            for (int x = window.OriginX * 50; x < (window.OriginX + 15) * 50 - 1; x++)
                for (int z = window.OriginZ * 50; z < (window.OriginZ + 15) * 50 - 1; z += 5)
                {
                    Measure(x, z, x + 1, z, GlobalGrid.Mod(x + 1, 50) == 0);
                    if (GlobalGrid.Mod(z, 50) == 0) Measure(x, z - 1, x, z, true);
                    else Measure(x, z, x, z + 1, false);
                }
            void Measure(int x, int z, int nx, int nz, bool border)
            {
                double e = Math.Abs(generator.Elevation(x, z) - generator.Elevation(nx, nz));
                double f = Math.Abs(generator.Fertility(x, z) - generator.Fertility(nx, nz));
                if (border) { elevationBorder += e; fertilityBorder += f; borders++; }
                else { elevationInside += e; fertilityInside += f; inside++; }
            }
            elevationBorder /= Math.Max(1, borders); fertilityBorder /= Math.Max(1, borders);
            elevationInside /= Math.Max(1, inside); fertilityInside /= Math.Max(1, inside);
            SelfTest.Check(elevationBorder <= elevationInside * 1.25 + 0.001 && fertilityBorder <= fertilityInside * 1.25 + 0.001,
                $"gen: continuous fields border/inside mean abs delta elevation={elevationBorder:F5}/{elevationInside:F5} fertility={fertilityBorder:F5}/{fertilityInside:F5} (25% sampling tolerance + .001)");
            SelfTest.Check(Math.Abs(generator.Elevation(0, 1000) - generator.Elevation(grid.CircumferenceCells, 1000)) < 0.00001f &&
                Math.Abs(generator.Fertility(0, 1000) - generator.Fertility(grid.CircumferenceCells, 1000)) < 0.00001f,
                "gen: elevation and fertility also join at planetary longitude wrap");

            // Reuse a non-central, non-edge slot as scratch. Compare to its hash captured before simulation.
            int testX = window.OriginX + 2, testZ = window.OriginZ + 2;
            var scratch = GlobalGrid.SlotRect(testX, testZ);
            var address = new IntVec3(testX, 0, testZ);
            ulong first = generator.InitialHashes[address];
            foreach (var t in map.listerThings.AllThings.Where(t => scratch.Contains(t.Position)).ToList()) t.Destroy(DestroyMode.Vanish);
            generator.Generate(map, testX, testZ, scratch);
            SelfTest.Check(first == ChunkGenerator.ContentHash(map, scratch), $"gen: deterministic terrain/roof/thing-def+relative-position hash {first:X16}");
            // Exercise polar content too, then restore the scratch slot for the overview and idle run.
            foreach (var t in map.listerThings.AllThings.Where(t => scratch.Contains(t.Position)).ToList()) t.Destroy(DestroyMode.Vanish);
            generator.Generate(map, testX, grid.LatitudeChunks + 1, scratch);
            SelfTest.Check(scratch.Cells.All(c => c.GetTerrain(map) == TerrainDefOf.Ice && c.GetRoof(map) == RoofDefOf.RoofRockThick &&
                c.GetEdifice(map)?.def.IsNonResourceNaturalRock == true && !c.Standable(map)), "gen: past-pole chunk is solid rock, thick roof and ice");
            foreach (var t in map.listerThings.AllThings.Where(t => scratch.Contains(t.Position)).ToList()) t.Destroy(DestroyMode.Vanish);
            generator.Generate(map, testX, testZ, scratch);

            bool blocked = true;
            for (int n = 0; n < 750; n++)
                blocked &= !new IntVec3(window.EastEdge, 0, n).Standable(map) && !new IntVec3(n, 0, window.NorthEdge).Standable(map);
            SelfTest.Check(blocked, "gen: wrap edge is a complete impassable wall column and wall row");
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            SelfTest.Check(!Reach(map, window.StartCell, new IntVec3(window.EastEdge, 0, window.StartCell.z)) &&
                !Reach(map, window.StartCell, new IntVec3(window.StartCell.x, 0, window.NorthEdge)), "gen: pathing cannot enter either wrap wall");
            SelfTest.Check(ThingDefOf.Wall.MakeFog, "gen: wrap walls stop the vanilla fog flood predicate");

            yield return Until(() => map.mapPawns.FreeColonistsSpawned.Count > 0);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            var centerChunk = GlobalGrid.SlotRect(window.OriginX + 7, window.OriginZ + 7);
            SelfTest.Check(map.mapPawns.FreeColonistsSpawned.All(p => centerChunk.Contains(p.Position) && p.Position.Standable(map)),
                $"gen: {map.mapPawns.FreeColonistsSpawned.Count} colonists spawned and standing in the centre chunk");
            // The wrap walls cut the torus into one rectangle, so the start's flood unfog must reach all open ground,
            // including across the map seams.
            int open = 0, openFogged = 0;
            foreach (var c in map.AllCells)
                if (c.Standable(map) && !c.Roofed(map)) { open++; if (map.fogGrid.IsFogged(c)) openFogged++; }
            SelfTest.Check(openFogged <= open / 100, $"gen: start reveals open ground across the map seams (fogged {openFogged}/{open} open unroofed cells)");
            foreach (var w in Screenshot("gen_overview", window.StartCell, 200)) yield return w;
            foreach (var w in Screenshot("gen_tile_border", tileBorder, 45)) yield return w;

            int ticks0 = Find.TickManager.TicksGame, frames0 = Time.frameCount;
            var idle = Stopwatch.StartNew();
            var tickTimes = new List<float>();
            yield return Until(() => { tickTimes.Add(Find.TickManager.MeanTickTime); return idle.Elapsed.TotalSeconds >= 30; });
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            using (var process = Process.GetCurrentProcess())
            {
                process.Refresh();
                Log.Message($"[OWTEST] perf gen idleSeconds={idle.Elapsed.TotalSeconds:F1} tps={(Find.TickManager.TicksGame - ticks0) / idle.Elapsed.TotalSeconds:F0} msPerTick={tickTimes.Average():F2} fps={(Time.frameCount - frames0) / idle.Elapsed.TotalSeconds:F0} gcMB={GC.GetTotalMemory(false) / 1048576} privateMB={process.PrivateMemorySize64 / 1048576} workingSetMB={process.WorkingSet64 / 1048576} mapGenS={SelfTest.MapGenSeconds:F2} thingsPerChunk={map.listerThings.AllThings.Count / 225f:F1} plants={map.listerThings.ThingsInGroup(ThingRequestGroup.Plant).Count} pawns={map.mapPawns.AllPawnsSpawnedCount} biome={map.Biome.defName}");
            }
            SelfTest.Check(Find.TickManager.TicksGame > ticks0, "gen: simulation advanced during 30 seconds idle");
            SelfTest.Check(SelfTest.Errors == 0, $"gen: no errors logged ({SelfTest.Errors})");
        }

        public static IEnumerable<Func<bool>> Unknown()
        {
            SelfTest.Check(false, $"unknown self-test mode '{SelfTest.Mode}'");
            yield break;
        }

        static Func<bool> Frames(int n)
        {
            int until = Time.frameCount + n;
            return () => Time.frameCount >= until;
        }

        static Func<bool> Seconds(float s)
        {
            float until = Time.realtimeSinceStartup + s;
            return () => Time.realtimeSinceStartup >= until;
        }

        static Func<bool> Until(Func<bool> done)
        {
            Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
            return () =>
            {
                if (done()) return true;
                if (Find.TickManager.Paused) Find.TickManager.CurTimeSpeed = TimeSpeed.Ultrafast;
                return false;
            };
        }

        static IEnumerable<Func<bool>> WaitForGame()
        {
            yield return () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
            yield return Frames(30);
        }

        static IEnumerable<Func<bool>> Screenshot(string name, IntVec3 at, float size = 45f)
        {
            var tm = Find.TickManager;
            var speed = tm.CurTimeSpeed;
            tm.CurTimeSpeed = TimeSpeed.Paused;
            Find.CameraDriver.SetRootPosAndSize(at.ToVector3Shifted(), size);
            yield return Seconds(1.5f);
            ScreenshotTaker.TakeNonSteamShot("owtest_" + name);
            SelfTest.Info($"screenshot owtest_{name}.png at {at}");
            yield return Frames(20);
            tm.CurTimeSpeed = speed == TimeSpeed.Paused ? TimeSpeed.Ultrafast : speed;
        }

        static bool Reach(Map map, IntVec3 a, IntVec3 b) =>
            map.reachability.CanReach(a, b, PathEndMode.OnCell, TraverseParms.For(TraverseMode.PassDoors));

        static void BuildWalls(Map map, CellRect outer, bool roof)
        {
            foreach (var c in outer.EdgeCells)
                if (c.InBounds(map) && c.GetEdifice(map) == null)
                    GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
            if (roof)
                foreach (var c in outer.ContractedBy(1)) map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
        }

        // ------------------------------------------------------------------ walk

        public static IEnumerable<Func<bool>> Walk()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            int W = map.Size.x, lane = map.Size.z / 2;
            SelfTest.Info($"map {map.Size.x}x{map.Size.z}, mapgen {SelfTest.MapGenSeconds:F1}s");

            var colonists = map.mapPawns.FreeColonistsSpawned.ToList();
            var group = colonists.Take(2).ToList();
            foreach (var p in colonists.Skip(2)) p.Destroy(DestroyMode.Vanish);

            Cylinder.Enable(map);
            foreach (var w in TorusMovement(map)) yield return w;
            RingWindow.ClearLane(map, lane);
            int startX = W - 150;
            for (int i = 0; i < group.Count; i++)
            {
                group[i].Position = new IntVec3(startX, 0, lane + i * 2 - 1);
                group[i].Notify_Teleported();
                group[i].drafter.Drafted = true;
            }
            FloodFillerFog.FloodUnfog(group[0].Position, map);

            // Room R1 straddles a chunk border near the start; it is recycled later in the walk.
            int border = startX / RingWindow.ChunkSize * RingWindow.ChunkSize;
            var r1 = new CellRect(border - 3, lane + 12, 7, 7);
            RingWindow.Regenerate(map, r1.ExpandedBy(2));
            BuildWalls(map, r1, roof: true);
            // Room RS spans the fixed map seam (x = W-1 | 0).
            var rsWest = new CellRect(W - 3, lane + 30, 3, 7);
            var rsEast = new CellRect(0, lane + 30, 3, 7);
            RingWindow.Regenerate(map, rsWest.ExpandedBy(1).ClipInsideMap(map));
            RingWindow.Regenerate(map, rsEast.ExpandedBy(1).ClipInsideMap(map));
            foreach (var c in rsWest.Cells.Concat(rsEast.Cells))
                if (c.z == rsWest.minZ || c.z == rsWest.maxZ || c.x == W - 3 || c.x == 2)
                    GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
            foreach (var c in rsWest.ContractedBy(1).Cells.Concat(rsEast.ContractedBy(1).Cells)) map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
            FloodFillerFog.FloodUnfog(group[0].Position, map);

            var window = new RingWindow(map, group, lane);
            RingWindow.Active = window;
            SelfTest.Info("window " + window.DumpOwnership());
            SelfTest.Check(Math.Abs(RingWindow.Mod(window.SeamX - startX, W) - W / 2) <= RingWindow.ChunkSize,
                $"wrap edge x={window.SeamX} sits about half a window from the group at x={startX}");

            // Room R2 uses the wrap edge as its west wall.
            int s = window.SeamX;
            var r2 = new CellRect(s, lane + 40, 5, 5);
            RingWindow.Regenerate(map, new CellRect(s + 1, lane + 39, 6, 7));
            BuildWalls(map, r2, roof: true);
            var r2West = new IntVec3(RingWindow.Mod(s - 1, W), 0, lane + 42);
            RingWindow.Regenerate(map, new CellRect(s - 4, lane + 40, 4, 5).ClipInsideMap(map));
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            // ---- static checks before walking
            var r1Room = new IntVec3(border - 2, 0, lane + 15).GetRoom(map);
            var r1East = new IntVec3(border + 2, 0, lane + 15).GetRoom(map);
            SelfTest.Check(r1Room != null && r1Room == r1East && !r1Room.TouchesMapEdge && !r1Room.UsesOutdoorTemperature && r1Room.CellCount == 25,
                $"rooms: a 5x5 roofed room straddling the chunk border x={border} is one enclosed room (cells={r1Room?.CellCount}, outdoorTemp={r1Room?.UsesOutdoorTemperature})");

            var r2Room = new IntVec3(s + 2, 0, lane + 42).GetRoom(map);
            var r2Other = r2West.GetRoom(map);
            SelfTest.Check(r2Room != null && r2Room != r2Other && r2Room.CellCount == 9,
                $"rooms: a room built against the wrap edge stops at it (cells={r2Room?.CellCount}, other side is a different room)");
            SelfTest.Info($"rooms: wrap-edge room reads as enclosed={!(r2Room?.UsesOutdoorTemperature ?? true)} touchesMapEdge={r2Room?.TouchesMapEdge} (the wrap edge behaves as a wall, not as a map edge)");

            WrapEdgeChecks(map, window, "start");

            var seamA = new IntVec3(W - 2, 0, lane);
            var seamB = new IntVec3(1, 0, lane);
            bool seamReach = Reach(map, seamA, seamB);
            using (var path = map.pathFinder.FindPathNow(new IntVec3(W - 3, 0, lane), new IntVec3(2, 0, lane), TraverseParms.For(TraverseMode.PassDoors)))
                SelfTest.Check(seamReach && path.Found && path.NodesLeftCount <= 7,
                    $"map seam pathing: x={W - 2} -> x=1 (5 cells apart globally) reachable={seamReach}, path found={path.Found}, path nodes={path.NodesLeftCount} (straight line is 6)");
            var rsA = new IntVec3(W - 2, 0, lane + 33).GetRoom(map);
            var rsB = new IntVec3(1, 0, lane + 33).GetRoom(map);
            SelfTest.Check(rsA != null && rsA == rsB && !rsA.TouchesMapEdge,
                $"map seam rooms: a walled room spanning x={W - 3}..2 is one enclosed room (same room={rsA == rsB}, touchesMapEdge west={rsA?.TouchesMapEdge} east={rsB?.TouchesMapEdge})");
            var regA = map.regionGrid.GetValidRegionAt(seamA);
            var regB = map.regionGrid.GetValidRegionAt(new IntVec3(0, 0, lane));
            bool linked = regA != null && regB != null && regA.links.Any(l => l.GetOtherRegion(regA) == regB);
            SelfTest.Check(linked, $"map seam regions: regions at x={W - 1} and x=0 are linked={linked}");

            foreach (var w in Screenshot("01_start", new IntVec3(startX, 0, lane + 10))) yield return w;
            foreach (var w in Screenshot("02_wrap_edge_start", new IntVec3(s, 0, lane + 30))) yield return w;

            // ---- walk
            var recycles = new List<RingWindow.RecycleInfo>();
            bool r1Gone = false;
            Room r1Old = r1Room, r2Old = r2Room;
            RingWindow.AfterRecycle = info =>
            {
                recycles.Add(info);
                RecycleChecks(map, window, info);
                var slot = new CellRect(info.slotX, 0, RingWindow.ChunkSize, map.Size.z);
                if (r2Old != null && slot.Overlaps(r2))
                {
                    SelfTest.Check(!map.regionGrid.AllRooms.Contains(r2Old) && (new IntVec3(s + 2, 0, lane + 42).GetRoom(map)?.CellCount ?? 0) > 25,
                        $"rooms after recycle: the wrap-edge room is gone and its cells joined open ground (#{recycles.Count})");
                    r2Old = null;
                }
                if (!r1Gone && slot.Overlaps(r1))
                {
                    var now = new IntVec3(border - 2, 0, lane + 15).GetRoom(map);
                    SelfTest.Check(!map.regionGrid.AllRooms.Contains(r1Old) && now != null && now != r1Old && now.UsesOutdoorTemperature,
                        $"rooms after recycle: the chunk-border room is gone, no stale Room object (#{recycles.Count}, now cells={now?.CellCount})");
                    r1Gone = true;
                }
            };

            int startGlobal = window.GroupGlobalX;
            int target = startGlobal + 460;
            window.walkTargetGlobalX = target;
            int t0 = Find.TickManager.TicksGame;
            var sw = Stopwatch.StartNew();
            var tickTimes = new List<float>();
            bool shotFirstRecycle = false, shotSeam = false, shotCross = false, walkedRecycled = false;

            while (window.group.Min(window.GlobalX) < target - 2)
            {
                yield return Until(() =>
                {
                    tickTimes.Add(Find.TickManager.MeanTickTime);
                    return (!shotFirstRecycle && recycles.Count >= 1)
                        || (!shotSeam && window.group.Max(p => p.Position.x) >= W - 12)
                        || (!shotCross && window.seamCrossings >= 2)
                        || (!walkedRecycled && WalkedIntoRecycled(window, recycles))
                        || window.group.Min(window.GlobalX) >= target - 2
                        || window.group.Any(p => p.Dead)
                        || sw.Elapsed.TotalSeconds > 600;
                });
                if (window.group.Any(p => p.Dead)) { SelfTest.Check(false, "walk: a walker died"); break; }
                if (sw.Elapsed.TotalSeconds > 600) { SelfTest.Check(false, "walk did not finish in 600 s"); break; }
                if (!shotFirstRecycle && recycles.Count >= 1)
                {
                    shotFirstRecycle = true;
                    foreach (var w in Screenshot("03_after_first_recycle", new IntVec3(recycles[0].newSeamX, 0, lane + 20))) yield return w;
                }
                if (!shotSeam && window.group.Max(p => p.Position.x) >= W - 12)
                {
                    shotSeam = true;
                    int ghostBefore = CylinderRender.GhostDraws;
                    foreach (var w in Screenshot("04_map_seam_approach", new IntVec3(W - 8, 0, lane + 15))) yield return w;
                    SelfTest.Check(CylinderRender.GhostDraws > ghostBefore, $"map seam rendering: with the camera at x={W - 8} the far side was drawn past x={W - 1} ({CylinderRender.GhostDraws - ghostBefore} ghost meshes queued)");
                    foreach (var w in Screenshot("04b_map_seam_centered", new IntVec3(W - 1, 0, lane + 5), 25f)) yield return w;
                    foreach (var w in Screenshot("04c_map_seam_centered_past_edge", new IntVec3(W + 3, 0, lane + 5), 25f)) yield return w;
                }
                if (!shotCross && window.seamCrossings >= 2)
                {
                    shotCross = true;
                    SelfTest.Check(window.group.All(p => window.laps[p] == 1 && p.Position.x < W / 2 && window.GlobalX(p) >= W), "map seam walk: both pawns walked from x=W-1 to x=0 on an ordinary path (no teleport) and kept their global position");
                    foreach (var w in Screenshot("05_after_seam_crossing", new IntVec3(8, 0, lane + 15))) yield return w;
                }
                if (!walkedRecycled && WalkedIntoRecycled(window, recycles))
                {
                    walkedRecycled = true;
                    var p = window.group[0];
                    SelfTest.Check(p.Position.InBounds(map) && map.regionGrid.GetValidRegionAt(p.Position) != null,
                        $"pathing after recycle: {p.LabelShort} walked into a recycled slot at x={p.Position.x} (global {window.GlobalX(p)})");
                    foreach (var w in Screenshot("06_walking_in_recycled_slot", p.Position)) yield return w;
                }
            }

            int ticks = Find.TickManager.TicksGame - t0;
            SelfTest.Check(window.group.Min(window.GlobalX) >= target - 2, $"walk: group walked {window.GroupGlobalX - startGlobal} cells east in {ticks} ticks ({sw.Elapsed.TotalSeconds:F0} s real)");
            int expected = RingWindow.FloorDiv(window.GroupGlobalX, RingWindow.ChunkSize) - RingWindow.FloorDiv(startGlobal, RingWindow.ChunkSize);
            SelfTest.Check(window.recycles == expected && window.recycles >= 5, $"walk: {window.recycles} slot recycles (expected {expected})");
            SelfTest.Check(window.seamCrossings == 2, $"walk: {window.seamCrossings} map-seam crossings on foot (expected 2)");
            SelfTest.Check(r1Gone, "walk: the chunk-border room's slot was recycled");
            WrapEdgeChecks(map, window, "end");
            if (recycles.Count > 0)
                SelfTest.Info($"perf walk W={W}: recycle ms avg={recycles.Average(r => r.ms):F1} max={recycles.Max(r => r.ms):F1}; mean tick {tickTimes.DefaultIfEmpty(0).Average():F2} ms");
            SelfTest.Info("window " + window.DumpOwnership());
            foreach (var w in Screenshot("07_end", window.group[0].Position)) yield return w;
            SelfTest.Check(SelfTest.Errors == 0, $"no errors logged during the run ({SelfTest.Errors})");
            RingWindow.Active = null;
        }

        static bool WalkedIntoRecycled(RingWindow w, List<RingWindow.RecycleInfo> recycles)
        {
            var p = w.group[0];
            int g = w.GlobalX(p);
            return recycles.Any(r => g >= r.globalCol * RingWindow.ChunkSize + 5 && g < (r.globalCol + 1) * RingWindow.ChunkSize - 5);
        }

        /// <summary>Both sides of the wrap edge are reachable locally, but not from each other.</summary>
        static void WrapEdgeChecks(Map map, RingWindow w, string when)
        {
            int W = map.Size.x, s = w.SeamX, z = w.laneZ;
            var west = new IntVec3(RingWindow.Mod(s - 1, W), 0, z);
            var east = new IntVec3(RingWindow.Mod(s + 1, W), 0, z);
            // On the cylinder both sides are still joined the long way round (the window is one continuous strip),
            // so "blocked" means the shortest path goes all the way around instead of stepping through the edge.
            int nodes;
            using (var path = map.pathFinder.FindPathNow(west, east, TraverseParms.For(TraverseMode.PassDoors)))
                nodes = path.Found ? path.NodesLeftCount : -1;
            bool westOk = Reach(map, west, new IntVec3(RingWindow.Mod(s - 20, W), 0, z));
            bool eastOk = Reach(map, east, new IntVec3(RingWindow.Mod(s + 20, W), 0, z));
            var rw = map.regionGrid.GetValidRegionAt(west);
            var re = map.regionGrid.GetValidRegionAt(east);
            bool linked = rw != null && re != null && rw.links.Any(l => l.GetOtherRegion(rw) == re);
            SelfTest.Check((nodes == -1 || nodes > W - 20) && westOk && eastOk && rw != null && re != null && rw != re && !linked,
                $"wrap edge ({when}, x={s}): shortest path from x={west.x} to x={east.x} is {nodes} nodes (2 cells apart; must go the long way round), open on west side={westOk}, open on east side={eastOk}, regions differ={rw != re}, regions linked={linked}");
        }

        static void RecycleChecks(Map map, RingWindow w, RingWindow.RecycleInfo info)
        {
            int W = map.Size.x, z = w.laneZ;
            var slot = new CellRect(info.slotX, 0, RingWindow.ChunkSize, map.Size.z);
            string tag = $"recycle #{w.recycles} (slot x={info.slotX} -> col {info.globalCol}, {info.ms:F0} ms, removed {info.thingsRemoved})";
            if (info.playerPawnsRemoved > 0) SelfTest.Info($"{tag} dropped {info.playerPawnsRemoved} player-owned pawn(s) left outside the window (milestone 1 snapshots them)");

            var leftovers = slot.Cells.SelectMany(c => map.thingGrid.ThingsListAtFast(c)).Where(t => t.def != ThingDefOf.Wall).Distinct().ToList();
            int despawnedListed = map.listerThings.AllThings.Count(t => !t.Spawned);
            var badRes = map.reservationManager.ReservationsReadOnly.Count(r => r.Target.HasThing ? r.Target.Thing.Destroyed : slot.Contains(r.Target.Cell));
            int staleJobs = map.mapPawns.AllPawnsSpawned.Count(p => p.CurJob != null &&
                new[] { p.CurJob.targetA, p.CurJob.targetB, p.CurJob.targetC }.Any(t => t.HasThing && t.Thing.Destroyed));
            SelfTest.Check(info.colonistsInSlot == 0 && leftovers.Count == 0 && despawnedListed == 0 && badRes == 0 && staleJobs == 0 && info.unhandledLayers == 0,
                $"{tag} stale state: colonists in slot={info.colonistsInSlot}, leftover things={leftovers.Count} [{string.Join(",", leftovers.Take(5).Select(t => t.def.defName))}], despawned in lister={despawnedListed}, bad reservations={badRes}, jobs on destroyed things={staleJobs}, unhandled terrain layers={info.unhandledLayers}");

            SelfTest.Check(info.foggedAfterRegen == info.cellsInSlot, $"{tag} fog: slot fully refogged before reveal ({info.foggedAfterRegen}/{info.cellsInSlot})");

            // Fog must not flood across the wrap edge: fog a probe strip on both sides, flood from the new chunk.
            int s = w.SeamX;
            var inside = new CellRect(s - 8, z + 60, 8, 5);
            var beyond = new CellRect(RingWindow.Mod(s + 1, W), z + 60, 5, 5).ClipInsideMap(map);
            map.fogGrid.Refog(inside);
            map.fogGrid.Refog(beyond);
            map.fogGrid.Refog(new CellRect(s, z + 60, 1, 5));
            FloodFillerFog.FloodUnfog(new IntVec3(s - 4, 0, z + 62), map);
            int insideFogged = inside.Cells.Count(c => map.fogGrid.IsFogged(c));
            int beyondFogged = beyond.Cells.Count(c => map.fogGrid.IsFogged(c));
            SelfTest.Check(insideFogged == 0 && beyondFogged == beyond.Area, $"{tag} fog: flood unfog stops at the wrap edge (new side fogged={insideFogged}, far side fogged={beyondFogged}/{beyond.Area})");
            foreach (var c in beyond) map.fogGrid.Unfog(c);

            int sampled = 0, missing = 0;
            for (int x = slot.minX; x <= slot.maxX; x += 3)
                for (int zz = 0; zz < map.Size.z; zz += 7)
                {
                    var c = new IntVec3(x, 0, zz);
                    if (x == s || !c.Walkable(map)) continue;
                    sampled++;
                    if (map.regionGrid.GetValidRegionAt(c) == null) missing++;
                }
            SelfTest.Check(missing == 0 && sampled > 0, $"{tag} regions: every sampled walkable cell has a valid region ({sampled - missing}/{sampled})");

            var mid = new IntVec3(info.slotX + 25, 0, z);
            SelfTest.Check(Reach(map, mid, new IntVec3(RingWindow.Mod(info.slotX - 25, W), 0, z)), $"{tag} pathing: new chunk connects to its west neighbour{(info.slotX == 0 ? " across the map seam" : "")}");
            WrapEdgeChecks(map, w, $"after recycle #{w.recycles}");
        }

        // ------------------------------------------------------------------ seam

        /// <summary>Every original neighbour-system probe runs at both seams.</summary>
        public static IEnumerable<Func<bool>> Seam()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            Cylinder.Enable(map);
            foreach (var w in SeamSystems(map, false)) yield return w;
            foreach (var w in SeamSystems(map, true)) yield return w;
            foreach (var w in TorusMovement(map)) yield return w;

            Find.CameraDriver.SetRootPosAndSize(new IntVec3(0, 0, 0).ToVector3Shifted(), 40f);
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            yield return Frames(30);
            int f0 = Time.frameCount, p0 = CylinderRender.GhostPasses;
            var sw = Stopwatch.StartNew();
            yield return () => sw.Elapsed.TotalSeconds >= 5;
            int frames = Time.frameCount - f0, passes = CylinderRender.GhostPasses - p0;
            Log.Message($"{SelfTest.Tag} perf torus corner fps={frames / sw.Elapsed.TotalSeconds:F1} ghostPassesPerFrame={(double)passes / Math.Max(1, frames):F2} frames={frames} seconds={sw.Elapsed.TotalSeconds:F2} gcMB={GC.GetTotalMemory(false) / 1048576}");
            SelfTest.Check(passes == frames * 3, $"torus corner rendering: three ghost passes per frame ({passes}/{frames})");
            SelfTest.Check(SelfTest.Errors == 0, $"no errors logged during the run ({SelfTest.Errors})");
        }

        static IEnumerable<Func<bool>> SeamSystems(Map map, bool north)
        {
            int W = north ? map.Size.z : map.Size.x;
            int mid = (north ? map.Size.x : map.Size.z) / 2;
            string axis = north ? "z" : "x";
            IntVec3 C(int across, int along) => Cylinder.Wrap(north
                ? new IntVec3(mid + along, 0, across) : new IntVec3(across, 0, mid + along));
            void Check(bool ok, string text) => SelfTest.Check(ok, $"{axis} seam: {(north ? text.Replace("x=", "z=").Replace("west", "south") : text)}");
            ClearWrappedRect(map, north ? new CellRect(mid - 32, -12, 64, 24) : new CellRect(-12, mid - 32, 24, 64));
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            Thing Wall(IntVec3 c) => GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);

            // Gas: toxic gas released at x=W-1 diffuses to x=0.
            // Vanilla diffusion halves the gas into shuffled directions until the step is under 17, so one release
            // leaves the last direction empty. Keep the source topped up so every neighbour gets gas.
            int gasAcross = 0, gasBack = 0;
            for (int i = 0; i < 400; i++)
            {
                if (i < 60) map.gasGrid.AddGas(C(-1, -25), GasType.ToxGas, 255, false);
                map.gasGrid.Tick();
                gasAcross = Math.Max(gasAcross, map.gasGrid.DensityAt(C(0, -25), GasType.ToxGas));
                gasBack = Math.Max(gasBack, map.gasGrid.DensityAt(C(-2, -25), GasType.ToxGas));
            }
            Check(gasAcross > 0 && gasBack > 0, $"gas: toxic gas released at x={W - 1} spreads across the seam (max density x=0: {gasAcross}, x={W - 2}: {gasBack})");

            // Fire: a fire at x=W-1 in grass spreads to grass at x=0..2.
            for (int x = -3; x <= 2; x++)
                for (int dz = -16; dz <= -14; dz++)
                    ((Plant)GenSpawn.Spawn(ThingDefOf.Plant_Grass, C(x, dz), map)).Growth = 1f;
            FireUtility.TryStartFireIn(C(-1, -15), map, 1f, null);
            var fire = C(-1, -15).GetFirstThing<Fire>(map);
            var trySpread = AccessTools.Method(typeof(Fire), "TrySpread");
            for (int i = 0; i < 200 && fire != null; i++) trySpread.Invoke(fire, null);
            int firesAcross = map.listerThings.ThingsOfDef(ThingDefOf.Fire).Count(f => Enumerable.Range(0, 3).Any(n => Enumerable.Range(-18, 7).Any(d => f.Position == C(n, d))));
            Check(fire != null && firesAcross > 0, $"fire: a fire at x={W - 1} spreads across the seam (fires at x=0..2: {firesAcross})");
            foreach (var t in map.listerThings.ThingsOfDef(ThingDefOf.Fire).Concat(map.listerThings.ThingsOfDef(ThingDefOf.Spark)).ToList()) t.Destroy();

            // Power: conduits at x=W-2..1 form one net.
            var conduits = new[] { -2, -1, 0, 1 }.Select(x => GenSpawn.Spawn(ThingDefOf.PowerConduit, C(x, -5), map)).ToList();
            foreach (var c in conduits) c.SetFaction(Faction.OfPlayer);
            map.powerNetManager.UpdatePowerNetsAndConnections_First();
            var netW = conduits[1].TryGetComp<CompPower>()?.PowerNet;
            var netE = conduits[2].TryGetComp<CompPower>()?.PowerNet;
            Check(netW != null && netW == netE, $"power: conduits either side of the seam share one power net (same net={netW == netE})");

            // Linked walls: a wall at x=0 links to a wall at x=W-1, and not to an empty cell there.
            var wallW = Wall(C(-1, 5));
            var wallE = Wall(C(0, 5));
            var lone = Wall(C(0, 8));
            var linked = wallE.Graphic as Graphic_Linked;
            bool linksWall = linked != null && linked.ShouldLinkWith(wallE.Position + (north ? IntVec3.South : IntVec3.West), wallE);
            bool linksEmpty = linked != null && linked.ShouldLinkWith(lone.Position + (north ? IntVec3.South : IntVec3.West), lone);
            Check(linksWall && !linksEmpty, $"linked walls: a wall at x=0 links west to a wall at x={W - 1} ({linksWall}) but not to an empty cell ({linksEmpty}); graphic={wallE.Graphic?.GetType().Name}");

            // Map mesh: changing a building at x=0 redraws the section across the seam.
            var section = map.mapDrawer.SectionAt(C(-1, 5));
            section.dirtyFlags = 0;
            map.mapDrawer.MapMeshDirty(C(0, 5), (ulong)MapMeshFlagDefOf.Buildings);
            Check(section.dirtyFlags != 0, $"map mesh: a building change at x=0 dirties the section at x={W - 1}");

            // Temperature: heat pushed into a wall at x=0 warms the room behind it at x=W-3..W-1.
            for (int x = -4; x <= 0; x++)
                for (int dz = 13; dz <= 17; dz++)
                {
                    var c = C(x, dz);
                    if (x == -4 || x == 0 || dz == 13 || dz == 17) Wall(c);
                    else map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            var room = C(-2, 15).GetRoom(map);
            bool enclosed = room != null && !room.UsesOutdoorTemperature;
            if (enclosed) room.Temperature = 20f;
            GenTemperature.PushHeat(C(0, 15), map, 1000f);
            float temp = room?.Temperature ?? 0f;
            Check(enclosed && temp > 20.5f, $"temperature: heat pushed into the seam wall at x=0 warms the room at x={W - 3}..{W - 1} (enclosed={enclosed}, 20 -> {temp:F1} C)");

            // Blight: blight on a crop at x=W-1 spreads to the crop at x=0.
            var rice = DefDatabase<ThingDef>.GetNamed("Plant_Rice");
            Plant Crop(IntVec3 c) { var p = (Plant)GenSpawn.Spawn(rice, c, map); p.sown = true; p.Growth = 0.5f; return p; }
            var cropW = Crop(C(-1, 25));
            var cropE = Crop(C(0, 25));
            bool blightable = cropE.BlightableNow;
            cropW.CropBlighted();
            cropW.Blight?.TryReproduceNow();
            Check(blightable && cropE.Blighted, $"blight: blight at x={W - 1} spreads to the crop at x=0 (blightable={blightable}, blighted={cropE.Blighted})");


            for (int across = -12; across < 12; across++)
                for (int along = -32; along < 32; along++) map.fogGrid.Unfog(C(across, along));
            foreach (var w in Screenshot(north ? "torus_z" : "seam_systems", C(-1, 0), 40f)) yield return w;
        }

        // Split a virtual rectangle into up to four ordinary map rectangles before clearing it.
        static void ClearWrappedRect(Map map, CellRect rect)
        {
            for (int x = rect.minX; x <= rect.maxX;)
            {
                int wx = RingWindow.Mod(x, map.Size.x), width = Math.Min(rect.maxX - x + 1, map.Size.x - wx);
                for (int z = rect.minZ; z <= rect.maxZ;)
                {
                    int wz = RingWindow.Mod(z, map.Size.z), height = Math.Min(rect.maxZ - z + 1, map.Size.z - wz);
                    RingWindow.Regenerate(map, new CellRect(wx, wz, width, height));
                    z += height;
                }
                x += width;
            }
        }

        static int TorusDistSq(IntVec3 a, IntVec3 b)
        {
            int dx = Cylinder.DeltaX(a.x, b.x), dz = Cylinder.DeltaZ(a.z, b.z);
            return dx * dx + dz * dz;
        }

        static bool RegionsLinked(Map map, IntVec3 a, IntVec3 b)
        {
            var ra = map.regionGrid.GetValidRegionAt(a);
            var rb = map.regionGrid.GetValidRegionAt(b);
            return ra != null && rb != null && (ra == rb || ra.links.Any(l => l.GetOtherRegion(ra) == rb));
        }

        static IEnumerable<Func<bool>> TorusMovement(Map map)
        {
            int W = map.Size.x, H = map.Size.z;
            var pawn = map.mapPawns.FreeColonistsSpawned.First();
            foreach (string axis in new[] { "x", "z", "corner" })
            {
                int cx = axis == "z" ? W / 2 + 80 : 0, cz = axis == "x" ? H / 2 + 80 : 0;
                IntVec3 C(int x, int z) => Cylinder.Wrap(new IntVec3(cx + x, 0, cz + z));
                ClearWrappedRect(map, new CellRect(cx - 8, cz - 8, 16, 16));
                // A 5x5 interior spans the tested seam(s), including all four corners of the map.
                for (int x = -3; x <= 3; x++)
                    for (int z = -3; z <= 3; z++)
                    {
                        var c = C(x, z);
                        if (Math.Abs(x) == 3 || Math.Abs(z) == 3)
                            GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite), c, map);
                        else map.roofGrid.SetRoof(c, RoofDefOf.RoofConstructed);
                    }
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                var a = axis == "x" ? C(-2, 0) : axis == "z" ? C(0, -2) : C(-2, -2);
                var b = axis == "x" ? C(1, 0) : axis == "z" ? C(0, 1) : C(1, 1);
                var room = a.GetRoom(map);
                SelfTest.Check(room != null && room == b.GetRoom(map) && room.CellCount == 25 && !room.TouchesMapEdge && !room.UsesOutdoorTemperature,
                    $"torus {axis} room: one enclosed 5x5 room (cells={room?.CellCount}, same room={room == b.GetRoom(map)}, edge={room?.TouchesMapEdge})");
                bool linked = axis == "x" ? RegionsLinked(map, C(-1, 0), C(0, 0))
                    : axis == "z" ? RegionsLinked(map, C(0, -1), C(0, 0))
                    : RegionsLinked(map, C(-1, -1), C(0, -1)) && RegionsLinked(map, C(0, -1), C(0, 0))
                      && RegionsLinked(map, C(-1, -1), C(-1, 0)) && RegionsLinked(map, C(-1, 0), C(0, 0));
                SelfTest.Check(linked, $"torus {axis} regions linked={linked}");
                using (var path = map.pathFinder.FindPathNow(a, b, TraverseParms.For(TraverseMode.PassDoors)))
                    SelfTest.Check(Reach(map, a, b) && path.Found && path.NodesLeftCount >= 4 && path.NodesLeftCount <= 5,
                        $"torus {axis} path: {a} -> {b}, found={path.Found}, nodes={path.NodesLeftCount} (straight line=4)");
                // Spawn/despawn an interior barrier after regions already exist. This exercises incremental
                // connectivity and dirtying on the far side of the seam, including the wrapped corner.
                var barrier = new List<Thing>();
                for (int n = -2; n <= 2; n++)
                    barrier.Add(GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Wall, ThingDefOf.BlocksGranite),
                        axis == "z" ? C(n, -1) : C(-1, n), map));
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                bool blocked = !Reach(map, a, b);
                foreach (var wall in barrier) wall.Destroy(DestroyMode.Vanish);
                map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
                using (var path = map.pathFinder.FindPathNow(a, b, TraverseParms.For(TraverseMode.PassDoors)))
                    SelfTest.Check(blocked && Reach(map, a, b) && path.Found && path.NodesLeftCount <= 5,
                        $"torus {axis} dirtying: barrier blocks={blocked}, removal restores a short path={path.Found}, nodes={path.NodesLeftCount}");
                foreach (var c in new CellRect(cx - 8, cz - 8, 16, 16)) map.fogGrid.Unfog(Cylinder.Wrap(c));
                pawn.jobs.StopAll();
                pawn.Position = a;
                pawn.Notify_Teleported();
                pawn.drafter.Drafted = true;
                pawn.jobs.StartJob(JobMaker.MakeJob(JobDefOf.Goto, b), JobCondition.InterruptForced);
                var sw = Stopwatch.StartNew();
                yield return Until(() => pawn.Position == b || pawn.Dead || sw.Elapsed.TotalSeconds >= 30);
                SelfTest.Check(pawn.Position == b && !pawn.Dead, $"torus {axis} walk: ordinary path {a} -> {b}, arrived={pawn.Position == b}");
                foreach (var c in new CellRect(cx - 8, cz - 8, 16, 16)) map.fogGrid.Unfog(Cylinder.Wrap(c));
                if (axis == "corner")
                    foreach (var w in Screenshot("torus_corner", C(0, 0), 40f)) yield return w;
            }
        }

        // ------------------------------------------------------------------ perf

        public static IEnumerable<Func<bool>> Perf()
        {
            foreach (var w in WaitForGame()) yield return w;
            var map = Find.CurrentMap;
            SelfTest.Info($"perf map {map.Size.x}x{map.Size.z}, mapgen {SelfTest.MapGenSeconds:F1}s, things {map.listerThings.AllThings.Count}, pawns {map.mapPawns.AllPawnsSpawnedCount}");
            yield return Until(() => Find.TickManager.TicksGame > 600);

            int tick0 = Find.TickManager.TicksGame;
            int frames0 = Time.frameCount;
            var tickTimes = new List<float>();
            var sw = Stopwatch.StartNew();
            yield return Until(() =>
            {
                tickTimes.Add(Find.TickManager.MeanTickTime);
                return sw.Elapsed.TotalSeconds >= 30;
            });
            double secs = sw.Elapsed.TotalSeconds;
            int ticks = Find.TickManager.TicksGame - tick0;
            int frames = Time.frameCount - frames0;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            // Vanilla per-thing removal on one slot, then the batched removal patch on another.
            int slots = map.Size.x / RingWindow.ChunkSize;
            var vanillaSlot = new CellRect(slots / 4 * RingWindow.ChunkSize, 0, RingWindow.ChunkSize, map.Size.z);
            var vinfo = new RingWindow.RecycleInfo();
            BatchRemoval.Enabled = false;
            RingWindow.Regenerate(map, vanillaSlot, vinfo);
            BatchRemoval.Enabled = true;
            SelfTest.Info($"perf recycle (vanilla removal) of a 50x{map.Size.z} slot: removed {vinfo.thingsRemoved}, destroy {vinfo.destroyMs:F0} ms; {vinfo.destroyBreakdown}");
            var rsw = Stopwatch.StartNew();
            int slotX = slots * 3 / 4 * RingWindow.ChunkSize;
            var slot = new CellRect(slotX, 0, RingWindow.ChunkSize, map.Size.z);
            var info = new RingWindow.RecycleInfo();
            RingWindow.Regenerate(map, slot, info);
            SelfTest.Info($"perf recycle (batched removal) of a 50x{map.Size.z} slot: removed {info.thingsRemoved}, destroy {info.destroyMs:F0} ms; {info.destroyBreakdown}");
            SelfTest.Check(map.listerThings.AllThings.TrueForAll(t => t.Spawned) && ((ThingOwner<Thing>)map.spawnedThings).InnerListForReading.TrueForAll(t => t.Spawned),
                "perf: batched removal leaves no despawned thing in map.listerThings or map.spawnedThings");
            FloodFillerFog.FloodUnfog(new IntVec3(slotX, 0, map.Size.z / 2), map);
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            double recycleMs = rsw.Elapsed.TotalMilliseconds;

            long gc = GC.GetTotalMemory(true);
            var proc = Process.GetCurrentProcess();
            proc.Refresh();
            SelfTest.Info($"perf size={map.Size.x} tps={ticks / secs:F0} msPerTick={tickTimes.Average():F2} fps={frames / secs:F0} " +
                          $"gcMB={gc / 1048576} privateMB={proc.PrivateMemorySize64 / 1048576} workingSetMB={proc.WorkingSet64 / 1048576} " +
                          $"mapGenS={SelfTest.MapGenSeconds:F1} recycleMs={recycleMs:F0} vanillaDestroyMs={vinfo.destroyMs:F0} vanillaRemoved={vinfo.thingsRemoved} batchedRemoved={info.thingsRemoved} things={map.listerThings.AllThings.Count}");
            SelfTest.Check(ticks > 0, $"perf: ran {ticks} ticks at ultrafast in {secs:F0} s");
            foreach (var w in Screenshot($"perf_{map.Size.x}", map.Center, 60f)) yield return w;
            SelfTest.Check(SelfTest.Errors == 0, $"no errors logged during the run ({SelfTest.Errors})");
        }
    }
}
