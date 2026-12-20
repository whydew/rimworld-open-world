using System;
using System.Collections.Generic;
using System.Linq;
using CsCheck;
using UnityEngine;
using Verse;
using Xunit;
using Gen = CsCheck.Gen;

namespace OpenWorld.Tests
{
    /// <summary>
    /// Implicit invariants across coordinate transforms, serialization, chunk store indexing,
    /// dormancy grids, minimap projection, and torus wrapping.
    /// </summary>
    public class InvariantPropertyTests
    {
        [Fact]
        public void FrozenLookupsAgreeAcrossWrapAndReplacement()
        {
            Gen.Int[1, 500].Select(Gen.Int[-5000, 5000], Gen.Int[0, 500]).Sample((width, x, z) =>
            {
                var store = new ChunkStore(null) { TestCircumference = width };
                store.PutFrozen(x, z, new byte[] { 1 });
                var bytes = new byte[] { 2 };
                store.PutFrozen(x - width, z, bytes, 1);
                store.PutFrozen(x, z, Array.Empty<byte>());
                return store.FrozenTiles.Count == 1 && store.TryGetFrozenTile(x, z, out var tile)
                    && tile.FormatVersion == 1 && tile.Jpg == bytes
                    && store.TryGetFrozen(x + width, z, out var jpg) && jpg == bytes
                    && !store.TryGetFrozen(x, z + 1, out var missing) && missing == null;
            });
        }

        [Fact]
        public void GlobalGrid_Mod_And_FloorDiv_EuclideanIdentity()
        {
            Gen.Int[-100000, 100000].Select(Gen.Int[1, 1000]).Sample((n, size) =>
            {
                int q = GlobalGrid.FloorDiv(n, size);
                int r = GlobalGrid.Mod(n, size);
                return r >= 0 && r < size && q * size + r == n;
            });
        }

        [Fact]
        public void GlobalGrid_LongLat_Cell_RoundTrip()
        {
            Gen.Int[30, 300].Select(Gen.Float[-179.9f, 179.9f], Gen.Float[-89.9f, 89.9f]).Sample((circChunks, lon, lat) =>
            {
                int circCells = circChunks * 50;
                int latCells = ((circChunks + 1) / 2) * 50;
                var cell = GlobalGrid.CellOfLongLat(lon, lat, circCells, latCells);
                var back = GlobalGrid.LongLatOfCell(cell.x, cell.y, circCells, latCells);
                return Math.Abs(back.x - lon) < 1e-2f && Math.Abs(back.y - lat) < 1e-2f;
            });
        }

        [Fact]
        public void GlobalGrid_Direction_IsUnitVector()
        {
            Gen.Float[-180f, 180f].Select(Gen.Float[-90f, 90f]).Sample((lon, lat) =>
            {
                var d = GlobalGrid.Direction(lon, lat);
                return Math.Abs(d.magnitude - 1f) < 1e-4f;
            });
        }

        [Fact]
        public void Cylinder_Delta_SkewSymmetricAndExactMod()
        {
            Gen.Int[2, 550].Select(Gen.Int[-500, 1000], Gen.Int[-500, 1000]).Sample((size, a, b) =>
            {
                int d = Cylinder.Delta(a, b, size);
                int rev = Cylinder.Delta(b, a, size);
                bool range = d >= -size / 2 && d <= size / 2;
                bool mod = GlobalGrid.Mod(a + d - b, size) == 0;
                // Only unambiguous when not at exact antipode for even sizes
                bool skew = Math.Abs(d) * 2 == size || d == -rev;
                return range && mod && skew;
            });
        }

        [Fact]
        public void Cylinder_CrossesAxis_MatchesUnitStepScan()
        {
            Gen.Int[10, 200].Select(Gen.Int[0, 199], Gen.Int[0, 199], Gen.Int[-99, 99]).Sample((size, origin, highEdge, delta) =>
            {
                origin %= size;
                highEdge %= size;
                if (delta == 0 || Math.Abs(delta) >= size / 2) return !Cylinder.CrossesAxis(origin, delta, highEdge, size);
                int lowEdge = (highEdge + 1) % size;
                int step = Math.Sign(delta);
                bool expected = false;
                int cur = origin;
                for (int i = 0; i < Math.Abs(delta); i++)
                {
                    int next = GlobalGrid.Mod(cur + step, size);
                    if ((cur == highEdge && next == lowEdge) || (cur == lowEdge && next == highEdge)) { expected = true; break; }
                    cur = next;
                }
                return Cylinder.CrossesAxis(origin, delta, highEdge, size) == expected;
            });
        }

        [Fact]
        public void Window_LocalCell_GlobalCell_BijectionOnLiveSlots()
        {
            Gen.Int[7, 19].Select(Gen.Int[-100, 100], Gen.Int[0, 100], Gen.Int[0, 49], Gen.Int[0, 49]).Sample((slots, ox, oz, lx, lz) =>
            {
                int size = slots * 50;
                var cx = new int[slots * slots];
                var cz = new int[slots * slots];
                for (int z = oz; z < oz + slots; z++)
                    for (int x = ox; x < ox + slots; x++)
                    {
                        var slot = Window.SlotOf(x, z, 0, 0, slots);
                        int idx = slot.z * slots + slot.x;
                        cx[idx] = x; cz[idx] = z;
                    }
                int pickX = ox + GlobalGrid.Mod(lx, slots);
                int pickZ = oz + GlobalGrid.Mod(lz, slots);
                var global = new IntVec3(pickX * 50 + lx, 0, pickZ * 50 + lz);
                var local = Window.LocalCell(global, 0, 0, size);
                int sIdx = (local.z / 50) * slots + (local.x / 50);
                var back = Window.GlobalCell(local, cx[sIdx], cz[sIdx]);
                return back == global;
            });
        }

        [Fact]
        public void ChunkSnapshot_CellAt_IndexOfCell_ExactInverse()
        {
            Gen.Int[-1000, 1000].Select(Gen.Int[-1000, 1000], Gen.Int[0, 2499]).Sample((ox, oz, idx) =>
            {
                var snap = new ChunkSnapshot { OriginX = ox, OriginZ = oz, CellCount = 2500 };
                var c = snap.CellAt(idx);
                return snap.IndexOfCell(c) == idx
                    && snap.IndexOfCell(new IntVec3(ox - 1, 0, oz)) == -1
                    && snap.IndexOfCell(new IntVec3(ox + 50, 0, oz)) == -1;
            });
        }

        [Fact]
        public void ChunkSnapshot_IsStandardChunkRect_RecognizesRowMajor50x50()
        {
            Gen.Int[-500, 500].Select(Gen.Int[-500, 500]).Sample((ox, oz) =>
            {
                var cells = new List<IntVec3>(2500);
                for (int z = 0; z < 50; z++)
                    for (int x = 0; x < 50; x++)
                        cells.Add(new IntVec3(ox + x, 0, oz + z));
                bool ok = ChunkSnapshot.IsStandardChunkRect(cells, out int rx, out int rz) && rx == ox && rz == oz;
                // Swapping two elements must break recognition
                (cells[0], cells[1]) = (cells[1], cells[0]);
                return ok && !ChunkSnapshot.IsStandardChunkRect(cells, out _, out _);
            });
        }

        [Fact]
        public void ChunkSnapshot_PackedPlantAndRock_BinaryRoundTrip()
        {
            var gPlant = Gen.Select(Gen.UShort, Gen.UShort[0, 2499], Gen.Float[0, 1], Gen.Int[0, 100000], Gen.Int[0, 10000], Gen.Int[-1, 50000],
                (d, c, gr, age, u, ml) => new ChunkSnapshot.PackedPlant { DefIndex = d, CellIndex = c, Growth = gr, Age = age, UnlitTicks = u, MadeLeaflessTick = ml });
            var gRock = Gen.Select(Gen.UShort, Gen.UShort[0, 2499], Gen.UShort, Gen.Byte[0, 1],
                (d, c, p, f) => new ChunkSnapshot.PackedRock { DefIndex = d, CellIndex = c, PaintColorIndex = p, Flags = f });

            gPlant.Array[1, 30].Select(gRock.Array[1, 30]).Sample((plants, rocks) =>
            {
                var backP = ChunkSnapshot.UnpackPlants(ChunkSnapshot.PackPlants(plants));
                var backR = ChunkSnapshot.UnpackRocks(ChunkSnapshot.PackRocks(rocks));
                return plants.SequenceEqual(backP) && rocks.SequenceEqual(backR);
            });
        }

        [Fact]
        public void ChunkStore_PutPeekHasTake_MaintainsBijectiveIndex()
        {
            Gen.Int[30, 100].Select(Gen.Select(Gen.Int[-200, 200], Gen.Int[0, 50]).Array[1, 40]).Sample((circ, coords) =>
            {
                var store = new ChunkStore(null) { TestCircumference = circ };
                var model = new Dictionary<(int x, int z), ChunkSnapshot>();
                foreach (var (rawX, z) in coords)
                {
                    int cx = GlobalGrid.Mod(rawX, circ);
                    if (model.ContainsKey((cx, z)))
                    {
                        var taken = store.Take(rawX, z);
                        if (taken != model[(cx, z)]) return false;
                        model.Remove((cx, z));
                    }
                    else
                    {
                        var snap = new ChunkSnapshot { CellCount = 2500 };
                        store.Put(rawX, z, snap);
                        model[(cx, z)] = snap;
                    }
                    if (store.Snapshots.Count != model.Count) return false;
                }
                foreach (var kv in model)
                    if (!store.HasSnapshot(kv.Key.x, kv.Key.z) || store.Peek(kv.Key.x, kv.Key.z) != kv.Value)
                        return false;
                return true;
            });
        }

        [Fact]
        public void Minimap_Split_PartitionsSpanInsideBounds()
        {
            Gen.Int[50, 950].Select(Gen.Float[0, 949], Gen.Float[1, 950]).Sample((size, local, span) =>
            {
                local = local % size;
                span = Math.Min(span, size);
                var parts = Minimap.Split(local, span, size).ToList();
                float sum = parts.Sum(p => p.Length);
                return parts.Count is 1 or 2
                    && Math.Abs(sum - span) < 1e-3f
                    && parts.All(p => p.Local >= 0 && p.Local + p.Length <= size + 1e-3f);
            });
        }

        [Fact]
        public void Minimap_CellAt_AlwaysWithinWindowBounds()
        {
            Gen.Int[7, 19].Select(Gen.Float[-50, 250], Gen.Float[-50, 250]).Sample((slots, px, py) =>
            {
                int size = slots * 50;
                var view = new MinimapView(0, 0, size);
                var img = new Rect(10, 10, 180, 180);
                var c = Minimap.CellAt(size, view, img, new Vector2(px, py));
                return c.x >= 0 && c.x < size && c.z >= 0 && c.z < size;
            });
        }

        [Fact]
        public void Dormancy_MarkRadius_NeverOutOfBoundsAndMarksSquare()
        {
            Gen.Int[5, 19].Select(Gen.Int[-5, 25], Gen.Int[-5, 25]).Sample((slots, sx, sz) =>
            {
                var grid = new bool[slots * slots];
                Dormancy.MarkRadius(grid, slots, sx, sz);
                for (int z = 0; z < slots; z++)
                    for (int x = 0; x < slots; x++)
                    {
                        bool expected = Math.Abs(x - sx) <= Dormancy.ActiveRadius && Math.Abs(z - sz) <= Dormancy.ActiveRadius;
                        if (grid[z * slots + x] != expected) return false;
                    }
                return true;
            });
        }

        [Fact]
        public void OpenWorldCaravan_TorusCentroid_ClusterInvariance()
        {
            Gen.Int[100, 1000].Select(Gen.Int[0, 999], Gen.Int[-10, 10].Array[1, 10]).Sample((circ, anchor, offsets) =>
            {
                var cells = offsets.Select(o => new IntVec3(GlobalGrid.Mod(anchor + o, circ), 0, 100)).ToList();
                var (gx, gz) = OpenWorldCaravan.TorusCentroid(cells, circ);
                float expectedX = Mathf.Repeat(anchor + (float)offsets.Average(), circ);
                float diff = Math.Abs(gx - expectedX);
                diff = Math.Min(diff, circ - diff);
                return gx >= 0 && gx < circ && Math.Abs(gz - 100f) < 1e-4f && diff < 1e-2f;
            });
        }

        [Fact]
        public void CatchUp_SnowAndRoomTemp_StayWithinBounds()
        {
            Gen.Float[0f, 1f].Select(Gen.Float[-50f, 50f], Gen.Float[0f, 2f], Gen.Int[1, 600000]).Sample((depth, temp, snowRate, elapsed) =>
            {
                float nextSnow = CatchUp.SnowCellStep(depth, new[] { temp }, new[] { snowRate }, 0.5f, 0.8f);
                float nextTemp = CatchUp.RoomTempAfterGap(20f, temp, elapsed);
                float lo = Math.Min(20f, temp), hi = Math.Max(20f, temp);
                return nextSnow >= 0f && nextSnow <= 1f && nextTemp >= lo - 1e-4f && nextTemp <= hi + 1e-4f;
            });
        }
    }
}
