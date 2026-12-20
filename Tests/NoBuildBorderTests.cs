using System;
using System.Linq;
using CsCheck;
using Xunit;
using Gen = CsCheck.Gen;

namespace OpenWorld.Tests
{
    /// <summary>The optional no-build border rule for a window cell (<see cref="NoBuildBorder.Restricted(bool,int,int,int,int,int)"/>).</summary>
    public class NoBuildBorderTests
    {
        // A window size in cells, and a wrap edge for each axis: the last cell of a chunk column, or -1 (fixed window).
        static readonly Gen<(int size, int east, int north)> Window =
            Gen.Int[Window_MinSlots, Window_MaxSlots].SelectMany(slots => Gen.Int[-1, slots - 1].Select(Gen.Int[-1, slots - 1],
                (e, n) => (slots * 50, e < 0 ? -1 : e * 50 + 49, n < 0 ? -1 : n * 50 + 49)));
        const int Window_MinSlots = OpenWorld.Window.MinRingSlots, Window_MaxSlots = OpenWorld.Window.MaxRingSlots;

        static bool Flank(int v, int edge, int size) => edge >= 0 && edge < size - 1 && (v == edge || v == edge + 1);

        [Fact]
        public void LiveCellsIgnoreThePhysicalEdge()
        {
            Window.SelectMany(w => Gen.Int[0, w.size - 1].Select(Gen.Int[0, w.size - 1], (x, z) => (w, x, z))).Sample(t =>
            {
                var (w, x, z) = t;
                bool? r = NoBuildBorder.Restricted(true, x, z, w.east, w.north, w.size);
                return r == (Flank(x, w.east, w.size) || Flank(z, w.north, w.size));
            });
        }

        [Fact]
        public void CellsNearThePhysicalEdgeAreBuildableWhenLive()
        {
            // Every live cell within vanilla's 10-cell border, away from the wrap edge, is buildable.
            Window.Sample(w =>
            {
                for (int d = 0; d < 10; d++)
                    foreach (int v in new[] { d, w.size - 1 - d })
                    {
                        int mid = Enumerable.Range(0, w.size / 50).Select(s => s * 50 + 25).First(m => !Flank(m, w.east, w.size) && !Flank(m, w.north, w.size));
                        if (!Flank(v, w.east, w.size) && NoBuildBorder.Restricted(true, v, mid, w.east, w.north, w.size) != false) return false;
                        if (!Flank(v, w.north, w.size) && NoBuildBorder.Restricted(true, mid, v, w.east, w.north, w.size) != false) return false;
                    }
                return true;
            });
        }

        [Fact]
        public void PendingAndUnownedCellsKeepVanillasAnswer()
        {
            Window.SelectMany(w => Gen.Int[0, w.size - 1].Select(Gen.Int[0, w.size - 1], (x, z) => (w, x, z))).Sample(t =>
                NoBuildBorder.Restricted(false, t.x, t.z, t.w.east, t.w.north, t.w.size) == null);
        }

        [Fact]
        public void NoFootprintCanStraddleTheWrapEdge()
        {
            // Any in-bounds footprint holding cells on both sides of the wrap edge holds a restricted cell.
            Window.SelectMany(w => Gen.Int[1, 7].Select(Gen.Int[1, 7], Gen.Int[0, w.size - 1], Gen.Int[0, w.size - 1],
                (fw, fh, x, z) => (w, minX: Math.Min(x, w.size - fw), minZ: Math.Min(z, w.size - fh), fw, fh))).Sample(t =>
            {
                var (w, minX, minZ, fw, fh) = t;
                int maxX = minX + fw - 1, maxZ = minZ + fh - 1;
                bool straddles = (w.east >= 0 && minX <= w.east && maxX > w.east) || (w.north >= 0 && minZ <= w.north && maxZ > w.north);
                bool refused = false;
                for (int x = minX; x <= maxX; x++)
                    for (int z = minZ; z <= maxZ; z++)
                        refused |= NoBuildBorder.Restricted(true, x, z, w.east, w.north, w.size) == true;
                return !straddles || refused;
            });
        }

        [Fact]
        public void OnlyTwoColumnsFlankAWrapEdgeInsideTheMap()
        {
            Window.Sample(w =>
            {
                int columns = Enumerable.Range(0, w.size).Count(x => NoBuildBorder.FlanksWrapEdge(x, w.east, w.size));
                return columns == (w.east >= 0 && w.east < w.size - 1 ? 2 : 0);
            });
        }
    }
}
