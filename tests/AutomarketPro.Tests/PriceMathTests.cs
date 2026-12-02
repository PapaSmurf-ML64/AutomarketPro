using AutomarketPro.Core;
using Xunit;

namespace AutomarketPro.Tests
{
    public class PriceMathTests
    {
        [Theory]
        [InlineData(40u, 100u, 50, true)]    // 40 < 50% of 100 -> outlier
        [InlineData(50u, 100u, 50, false)]   // exactly at threshold -> not an outlier
        [InlineData(90u, 100u, 50, false)]
        [InlineData(1u, 100u, 0, false)]     // 0% disables the filter
        [InlineData(1u, 100u, -5, false)]    // negative also disables it
        public void IsOutlier_BasicThresholds(uint lowest, uint second, int pct, bool expected)
        {
            Assert.Equal(expected, PriceMath.IsOutlier(lowest, second, pct));
        }

        [Fact]
        public void IsOutlier_DoesNotOverflowOnExpensiveItems()
        {
            // Regression: with 32-bit math 50M * 100 wrapped to ~705M and was wrongly flagged
            // as below 50% of 60M (3B).
            Assert.False(PriceMath.IsOutlier(50_000_000, 60_000_000, 50));
            Assert.True(PriceMath.IsOutlier(20_000_000, 999_999_999, 50));
            Assert.False(PriceMath.IsOutlier(999_999_999, 999_999_999, 100));
        }

        [Theory]
        [InlineData(1000u, 1, 999u)]
        [InlineData(1000u, 0, 1000u)]
        [InlineData(5u, 10, 1u)]   // never below 1 gil
        [InlineData(1u, 1, 1u)]
        [InlineData(0u, 1, 1u)]
        [InlineData(999_999_999u, 1, 999_999_998u)]
        public void UndercutPrice_ClampsToOneGil(uint price, int undercut, uint expected)
        {
            Assert.Equal(expected, PriceMath.UndercutPrice(price, undercut));
        }

        [Fact]
        public void DecideReprice_UndercutsWhenSomeoneIsCheaper()
        {
            var decision = PriceMath.DecideReprice(currentPrice: 1000, cheapestPrice: 900, vendorPrice: 10, undercutAmount: 1, out var newPrice);
            Assert.Equal(RepriceDecision.Adjust, decision);
            Assert.Equal(899u, newPrice);
        }

        [Theory]
        [InlineData(1000u, 1000u)]  // cheapest equals ours: the cheapest listing is ours
        [InlineData(1000u, 1200u)]  // everyone else is above us
        public void DecideReprice_DoesNotUndercutOwnListing(uint current, uint cheapest)
        {
            // Regression: the reprice loop used to undercut its own listing every cycle
            var decision = PriceMath.DecideReprice(current, cheapest, vendorPrice: 10, undercutAmount: 1, out _);
            Assert.Equal(RepriceDecision.AlreadyLowest, decision);
        }

        [Fact]
        public void DecideReprice_RespectsVendorFloor()
        {
            var decision = PriceMath.DecideReprice(currentPrice: 500, cheapestPrice: 100, vendorPrice: 150, undercutAmount: 1, out var newPrice);
            Assert.Equal(RepriceDecision.BelowVendorFloor, decision);
            Assert.Equal(99u, newPrice);
        }

        [Fact]
        public void DecideReprice_UnknownCurrentPriceStillUndercuts()
        {
            // If our listing's price couldn't be read we fall back to undercutting
            var decision = PriceMath.DecideReprice(currentPrice: 0, cheapestPrice: 900, vendorPrice: 0, undercutAmount: 1, out var newPrice);
            Assert.Equal(RepriceDecision.Adjust, decision);
            Assert.Equal(899u, newPrice);
        }

        [Fact]
        public void DecideReprice_UnknownVendorPriceHasNoFloor()
        {
            var decision = PriceMath.DecideReprice(currentPrice: 10, cheapestPrice: 2, vendorPrice: 0, undercutAmount: 1, out var newPrice);
            Assert.Equal(RepriceDecision.Adjust, decision);
            Assert.Equal(1u, newPrice);
        }
    }
}
