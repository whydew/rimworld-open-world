using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using CsCheck;
using RimWorld;
using UnityEngine;
using Verse;
using Xunit;
using Gen = CsCheck.Gen;
using GenDate = RimWorld.GenDate;

namespace OpenWorld.Tests
{
    /// <summary>
    /// Property tests for historical fixed bugs in git history.
    /// Each test captures the general rule broken by the original bug.
    /// </summary>
    public class BugRegressionPropertyTests
    {
        static readonly RiverDef DummyRiver = (RiverDef)RuntimeHelpers.GetUninitializedObject(typeof(RiverDef));

        [Fact]
        public void Bug_f8994c9_RainControllerStaysWithMapRegardlessOfSlot()
        {
            var rain = new TorrentialRainFlood();
            var plant = new Plant();
            Gen.Int[0, 749].Select(Gen.Int[0, 749]).Sample((x, z) =>
            {
                rain.Position = plant.Position = new IntVec3(x, 0, z);
                return ChunkSnapshot.MapScoped(rain) && !ChunkSnapshot.MapScoped(plant);
            });
        }

        // cde1a54: Catch-up multi-year gap must clamp sample span to 1 year (3,600,000 ticks)
        // so samples spread across all seasons instead of wrapping onto one season.
        [Fact]
        public void Bug_cde1a54_MultiYearGapClampsSampleSpanToOneYear()
        {
            Gen.Int[1, GenDate.TicksPerYear * 20].Sample(elapsed =>
            {
                int span = CatchUp.SampleSpan(elapsed);
                int samples = CatchUp.SampleCount(span);
                int first = CatchUp.SampleOffset(span, samples, 0);
                int last = CatchUp.SampleOffset(span, samples, samples - 1);
                return span <= GenDate.TicksPerYear
                    && span == Math.Min(elapsed, GenDate.TicksPerYear)
                    && samples >= 1 && samples <= 24
                    && first >= 0 && last <= span && first <= last;
            });
        }

        // cde1a54: Past lifespan a plant takes ceil(min(elapsed, age - lifespan) * 0.005) HP
        // instead of instant death on first tick past lifespan.
        [Fact]
        public void Bug_cde1a54_PlantLifespanDamageIsGradualNotInstant()
        {
            Gen.Int[1, 50000].Select(Gen.Int[1000, 100000], Gen.Int[1000, 100000], Gen.Bool).Sample((elapsed, age, lifespan, limited) =>
            {
                int dmg = CatchUp.PlantLifespanDamage(elapsed, age, lifespan, limited);
                if (!limited || age <= lifespan) return dmg == 0;
                int overshoot = Math.Min(elapsed, age - lifespan);
                int expected = (int)Math.Ceiling(overshoot * 0.005f);
                return dmg == expected && dmg >= 1 && (overshoot == 1 ? dmg == 1 : true);
            });
        }

        // cde1a54: Rot damage counts whole 60k-tick day crossings in rotting and dessicated stages,
        // never produces negative damage, and uses distinct per-stage rates.
        [Fact]
        public void Bug_cde1a54_RotDamageAcrossStageBoundaries()
        {
            Gen.Float[0, 500000].Select(Gen.Float[0, 500000], Gen.Float[10000, 200000], Gen.Float[200000, 400000]).Sample((before, delta, start, dry) =>
            {
                float after = before + delta;
                float dmg = CatchUp.RotDamage(before, after, start, dry, 5f, 10f);
                float zeroDmg = CatchUp.RotDamage(before, before, start, dry, 5f, 10f);
                return dmg >= 0f && zeroDmg == 0f;
            });
        }

        // f6242d7: Out-of-bounds room border cells wrap across the torus seam instead of staying OOB.
        [Fact]
        public void Bug_f6242d7_RoomBorderCellsWrapAcrossSeam()
        {
            Gen.Int[100, 550].Select(Gen.Int[-1, 550], Gen.Int[-1, 550]).Sample((size, x, z) =>
            {
                // Clamp edge cells to just outside [0, size)
                int cx = x < 0 ? -1 : x >= size ? size : x;
                int cz = z < 0 ? -1 : z >= size ? size : z;
                var wrapped = Patch_WrapRoomBorderCells.WrapBorderCell(
                    new IntVec3(cx, 0, cz), size, size,
                    (o, d) => Cylinder.StepRaw(o, d, size - 1, size - 1, size, size, checkEdge: false));
                return wrapped.x >= 0 && wrapped.x < size && wrapped.z >= 0 && wrapped.z < size;
            });
        }

        // 994814a: Away raid damage never destroys a building holding a pawn (clamped to >= 1 HP).
        [Fact]
        public void Bug_994814a_CasketWithOccupantNeverDestroyedByAwayRaid()
        {
            Gen.Int[1, 1000].Select(Gen.Int[1, 1000], Gen.Float[0.01f, 3f], Gen.Bool).Sample((hp, maxHp, hitFrac, holdsPawn) =>
            {
                int next = AwayEvents.ApplyBuildingHitDamage(hp, maxHp, hitFrac, holdsPawn);
                return !holdsPawn || next >= 1;
            });
        }

        // 98e14ac: Moving the wrap edge sets EastEdge/NorthEdge to (origin + slots) * 50 - 1 mod size,
        // and StepRaw blocks crossing it while allowing wrap around 0 <-> size-1 when edge is interior.
        [Fact]
        public void Bug_98e14ac_WrapEdgeBlocksStepAcrossMovingBoundary()
        {
            Gen.Int[7, 19].Select(Gen.Int[-100, 100]).Sample((slots, originX) =>
            {
                int size = slots * 50;
                int east = GlobalGrid.Mod((originX + slots) * 50 - 1, size);
                int west = (east + 1) % size;
                var blockedE = Cylinder.StepRaw(new IntVec3(east, 0, 0), new IntVec3(1, 0, 0), east, size - 1, size, size, true);
                var blockedW = Cylinder.StepRaw(new IntVec3(west, 0, 0), new IntVec3(-1, 0, 0), east, size - 1, size, size, true);
                return blockedE == IntVec3.Invalid && blockedW == IntVec3.Invalid;
            });
        }

        // cb0be68: Minimap.CameraBox rejects disjoint views and never yields inverted rects (width/height < 0).
        [Fact]
        public void Bug_cb0be68_MinimapCameraBoxNeverInverts()
        {
            var r = Gen.Float[-500, 1500];
            Gen.Select(r, r, Gen.Float[1, 400], Gen.Float[1, 400]).Sample((vx, vy, vw, vh) =>
            {
                var image = new Rect(10, 20, 200, 200);
                var view = new Rect(vx, vy, vw, vh);
                var box = Minimap.CameraBox(image, view);
                if (box == default)
                {
                    float ox = Math.Min(image.xMax, view.xMax) - Math.Max(image.xMin, view.xMin);
                    float oy = Math.Min(image.yMax, view.yMax) - Math.Max(image.yMin, view.yMin);
                    return ox < 1f || oy < 1f;
                }
                return box.width >= 1f && box.height >= 1f
                    && box.xMin >= image.xMin && box.xMax <= image.xMax
                    && box.yMin >= image.yMin && box.yMax <= image.yMax;
            });
        }

        // 57b8b38: DirtySectionPoints hits every 17-cell section overlapping [min, max] even when unaligned,
        // and marks boundary rows/cols with edge = true.
        [Fact]
        public void Bug_57b8b38_DirtySectionPointsCoverAllSectionsInRect()
        {
            Gen.Int[0, 500].Select(Gen.Int[0, 500], Gen.Int[1, 120], Gen.Int[1, 120]).Sample((x0, z0, w, h) =>
            {
                const int mapSize = 550;
                const int sec = 17;
                var rect = new CellRect(x0, z0, w, h);
                var pts = ChunkSnapshot.DirtySectionPoints(rect, mapSize, mapSize, sec);
                int maxX = Math.Min(rect.maxX, mapSize - 1), maxZ = Math.Min(rect.maxZ, mapSize - 1);
                if (rect.minX > maxX || rect.minZ > maxZ) return pts.Count == 0;
                var hitX = pts.Select(p => p.x / sec).ToHashSet();
                var hitZ = pts.Select(p => p.z / sec).ToHashSet();
                for (int sx = rect.minX / sec; sx <= maxX / sec; sx++)
                    if (!hitX.Contains(sx)) return false;
                for (int sz = rect.minZ / sec; sz <= maxZ / sec; sz++)
                    if (!hitZ.Contains(sz)) return false;
                return pts.Any(p => p.x == rect.minX && p.edge) && pts.Any(p => p.x == maxX && p.edge);
            });
        }

        // 74d22a9: Window.ResolveChunk unwraps foreign chunk x onto [OriginX, OriginX + circ).
        [Fact]
        public void Bug_74d22a9_ResolveChunkNormalizesAcrossCircumference()
        {
            Gen.Int[30, 300].Select(Gen.Int[-500, 500], Gen.Int[-500, 500]).Sample((circ, originX, x) =>
            {
                var r = Window.ResolveChunk(x, 10, originX, circ);
                return r.x >= originX && r.x < originX + circ && GlobalGrid.Mod(r.x - x, circ) == 0;
            });
        }

        // ebf7a47: Caravan ETA subtracts arrival stop radius (24 settlement / 18 tile) and clamps >= 1.
        [Fact]
        public void Bug_ebf7a47_CaravanRemainingCellsSubtractsStopRadiusAndClamps()
        {
            Gen.Float[0, 5000].Select(Gen.Bool).Sample((routeCells, isSettlement) =>
            {
                float rem = OpenWorldCaravan.RemainingArrivalCells(routeCells, isSettlement);
                float stop = isSettlement ? 24f : 18f;
                return rem >= 1f && (routeCells - stop >= 1f ? Math.Abs(rem - (routeCells - stop)) < 1e-4f : rem == 1f);
            });
        }

        // 57cda22: Multi-cell thing footprints leaving [0, mapSize) are shifted minimally inward so OccupiedRect fits.
        [Fact]
        public void Bug_57cda22_ClampThingInwardFitsAnyFootprintInsideWindow()
        {
            Gen.Int[100, 550].Select(Gen.Int[-10, 560], Gen.Int[-10, 560], Gen.Int[1, 6], Gen.Int[1, 6]).Sample((size, x, z, w, h) =>
            {
                var pos = new IntVec3(x, 0, z);
                var rect = new CellRect(x, z, w, h);
                var shifted = ChunkSnapshot.ClampThingInward(rect, pos, size, size);
                var delta = shifted - pos;
                var nextRect = new CellRect(rect.minX + delta.x, rect.minZ + delta.z, w, h);
                return nextRect.minX >= 0 && nextRect.maxX < size && nextRect.minZ >= 0 && nextRect.maxZ < size;
            });
        }

        // 5bb08fb: WrapGlow.Unwrap returns closest periodic representative within [-size/2, size/2].
        [Fact]
        public void Bug_5bb08fb_WrapGlowUnwrapMinimizesTorusDistance()
        {
            Gen.Int[100, 550].Select(Gen.Int[0, 549], Gen.Int[0, 549]).Sample((size, wx, px) =>
            {
                wx = GlobalGrid.Mod(wx, size);
                px = GlobalGrid.Mod(px, size);
                var u = WrapGlow.Unwrap(new IntVec3(wx, 0, 0), new IntVec3(px, 0, 0), size, size);
                return Math.Abs(u.x - px) <= size / 2 && GlobalGrid.Mod(u.x - wx, size) == 0;
            });
        }

        // 35196f0: River water across any segment takes precedence over any other segment's riverbank.
        [Fact]
        public void Bug_35196f0_RiverWaterBeatsOtherSegmentRiverbank()
        {
            Gen.Int[0, 49].Select(Gen.Int[0, 49], Gen.Float[2f, 12f]).Sample((x, z, width) =>
            {
                // Link 0: riverbank covers (x, z); Link 1: river water covers (x, z); Link 2: riverbank covers (x, z)
                var links = new List<ChunkGenerator.Link>
                {
                    new() { a = new Vector2(x, z + width * 0.5f + 1f), b = new Vector2(x + 10, z + width * 0.5f + 1f), width = width, river = DummyRiver },
                    new() { a = new Vector2(x, z), b = new Vector2(x + 10, z), width = width, river = DummyRiver },
                    new() { a = new Vector2(x, z - width * 0.5f - 1f), b = new Vector2(x + 10, z - width * 0.5f - 1f), width = width, river = DummyRiver },
                };
                ChunkGenerator.ClassifyRivers(links, x, z, out bool water, out bool bank);
                return water && !bank;
            });
        }

        // 682e50c: AreaDrag square snap equalizes |dx| and |dz| while preserving sign.
        [Fact]
        public void Bug_682e50c_AreaDragSnapSquarePreservesQuadrantAndEqualizesSides()
        {
            var g = Gen.Int[-500, 500];
            Gen.Select(g, g, g, g).Sample((sx, sz, ex, ez) =>
            {
                var start = new IntVec3(sx, 0, sz);
                var end = new IntVec3(ex, 0, ez);
                var snapped = AreaDrag.SnapSquare(start, end);
                int dx = snapped.x - start.x, dz = snapped.z - start.z;
                return Math.Abs(dx) == Math.Abs(dz)
                    && Math.Abs(dx) == Math.Max(Math.Abs(ex - sx), Math.Abs(ez - sz))
                    && (ex - sx >= 0 ? dx >= 0 : dx < 0)
                    && (ez - sz >= 0 ? dz >= 0 : dz < 0);
            });
        }

        // d4b3e64 / 81624ee: AlignSpringPos brings tweenedPos within size/2 of cell modulo size.
        [Fact]
        public void Bug_81624ee_AlignSpringPosStaysNearPawnCell()
        {
            Gen.Int[100, 550].Select(Gen.Int[0, 549], Gen.Float[-50, 600]).Sample((size, cellX, tweenX) =>
            {
                cellX = GlobalGrid.Mod(cellX, size);
                tweenX = Mathf.Repeat(tweenX, size);
                var aligned = VehicleSteering.AlignSpringPos(new Vector3(tweenX, 0, 0), new IntVec3(cellX, 0, 0), size);
                return Math.Abs(aligned.x - cellX) <= size / 2f + 1e-4f;
            });
        }

        // 2199a0d: PackedPlant / PackedRock binary search finds duplicate entries at same cell.
        [Fact]
        public void Bug_2199a0d_PackedBinarySearchFindsAllDefsAtCell()
        {
            Gen.Int[0, 2499].Select(Gen.Int[1, 5], Gen.Int[0, 4]).Sample((cellIdx, dupCount, pick) =>
            {
                var snap = new ChunkSnapshot { OriginX = 0, OriginZ = 0, CellCount = 2500 };
                snap.Palette = Enumerable.Range(0, dupCount).Select(i => $"Plant_{i}").ToList();
                var list = new List<ChunkSnapshot.PackedPlant>();
                if (cellIdx > 0) list.Add(new ChunkSnapshot.PackedPlant { CellIndex = 0, DefIndex = 1 });
                for (int i = 0; i < dupCount; i++)
                    list.Add(new ChunkSnapshot.PackedPlant { CellIndex = (ushort)cellIdx, DefIndex = (ushort)(i + 1) });
                if (cellIdx < 2499) list.Add(new ChunkSnapshot.PackedPlant { CellIndex = 2499, DefIndex = 1 });
                snap.PackedPlants = list.ToArray();
                return snap.HasPackedPlant(cellIdx, $"Plant_{pick % dupCount}")
                    && !snap.HasPackedPlant(cellIdx, "Plant_Missing");
            });
        }

        // c3a3ccb: ApplyGreyOvertoneBytes always outputs valid RGB bytes and forces opaque alpha=255.
        [Fact]
        public void Bug_c3a3ccb_FrozenGreyOvertoneKeepsOpaqueAlpha()
        {
            Gen.Byte.Array[16].Sample(rgba =>
            {
                FrozenChunks.ApplyGreyOvertoneBytes(rgba);
                for (int i = 3; i < rgba.Length; i += 4)
                    if (rgba[i] != 255) return false;
                return true;
            });
        }

        // b3a8403: CavernElevation returns only open-chamber (0.4f) or solid-rock (0.85f), periodically in longitude.
        [Fact]
        public void Bug_b3a8403_CavernNoiseIsPeriodicAndBinary()
        {
            Gen.Int[50, 200].Select(Gen.Int[-1000, 1000], Gen.Int[0, 500], Gen.Int).Sample((circChunks, x, z, seed) =>
            {
                int circ = circChunks * 50;
                float Sample(int gx) => ChunkGenerator.CavernElevationFromNoise(
                    ChunkGenerator.PeriodicNoise(gx, z, 26, 401, circ, seed),
                    ChunkGenerator.PeriodicNoise(gx, z, 9, 402, circ, seed),
                    ChunkGenerator.PeriodicNoise(gx, z, 45, 403, circ, seed),
                    ChunkGenerator.PeriodicNoise(gx, z, 45, 404, circ, seed));
                float a = Sample(x), b = Sample(x + circ);
                return (a == 0.4f || a == 0.85f) && Math.Abs(a - b) < 1e-6f;
            });
        }

        // a5484b7 / Window.UpdateWindow: torus bounding-arc calculation picks minimal span across date line.
        [Fact]
        public void Bug_a5484b7_TorusRecenterHandlesDateLineWrap()
        {
            Gen.Int[30, 100].Select(Gen.Int[0, 29], Gen.Int[1, 3]).Sample((circ, startX, span) =>
            {
                int x1 = startX;
                int x2 = (startX + span) % circ;
                var cells = new[] { new IntVec3(x1 * 50 + 25, 0, 250), new IntVec3(x2 * 50 + 25, 0, 250) };
                var res = Window.ComputeRecenter(cells, new IntVec3(x1, 0, 5), 11, circ);
                return res.width == span + 1 && !res.wide;
            });
        }
    }
}
