using UnityEngine;
using Xunit;

namespace OpenWorld.Tests
{
    public class StartSitePreviewTests
    {
        [Theory]
        [InlineData(990, 10)]
        [InlineData(10, 990)]
        public void WorldCellDistanceUsesTheShortWayAcrossTheWrapEdge(float fromX, float toX)
        {
            var from = new Vector2(fromX, 100);
            var to = new Vector2(toX, 115);
            Assert.Equal(25f, StartSitePreview.WrappedDistance(from, to, 1000));
        }

        [Fact]
        public void TypicalWalkingTimeIncludesDetoursAndRest()
        {
            Assert.Equal(6359, StartSitePreview.TypicalTravelTicks(250));
        }

        [Fact]
        public void PrivateMemoryEstimateMatchesMeasuredSizesAndGrowsWithArea()
        {
            Assert.Equal(4.5, PerformanceUi.EstimatedPrivateMemoryGb(11), 8);
            Assert.Equal(6.3, PerformanceUi.EstimatedPrivateMemoryGb(15), 8);

            double previous = 0;
            for (int slots = Window.MinRingSlots; slots <= Window.MaxRingSlots; slots++)
            {
                double estimate = PerformanceUi.EstimatedPrivateMemoryGb(slots);
                Assert.True(estimate > previous);
                previous = estimate;
            }
        }
    }
}
