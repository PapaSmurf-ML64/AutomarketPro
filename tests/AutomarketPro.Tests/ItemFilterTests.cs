using AutomarketPro.Core;
using Xunit;

namespace AutomarketPro.Tests
{
    public class ItemFilterTests
    {
        private static readonly ItemFilterSettings None = new(false, false, false);

        [Fact]
        public void NoFiltersEnabled_SkipsNothing()
        {
            Assert.False(ItemFilter.ShouldSkip(isHQ: true, isCollectable: true, isGear: true, None));
        }

        [Theory]
        // Regression: these settings existed in the UI but were never applied, so gear and
        // collectables were scanned and could be vendored.
        [InlineData(true, false, false, true)]   // HQ stack, Skip HQ on
        [InlineData(false, true, false, true)]   // collectable, Skip Collectables on
        [InlineData(false, false, true, true)]   // gear, Skip Gear on
        [InlineData(false, false, false, false)] // plain item is never skipped
        public void EachFilter_SkipsItsCategory(bool hq, bool collectable, bool gear, bool expected)
        {
            var all = new ItemFilterSettings(SkipHQ: true, SkipCollectables: true, SkipGear: true);
            Assert.Equal(expected, ItemFilter.ShouldSkip(hq, collectable, gear, all));
        }

        [Fact]
        public void Filters_AreIndependent()
        {
            var onlyGear = None with { SkipGear = true };
            Assert.False(ItemFilter.ShouldSkip(isHQ: true, isCollectable: true, isGear: false, onlyGear));
            Assert.True(ItemFilter.ShouldSkip(isHQ: false, isCollectable: false, isGear: true, onlyGear));
        }
    }
}
