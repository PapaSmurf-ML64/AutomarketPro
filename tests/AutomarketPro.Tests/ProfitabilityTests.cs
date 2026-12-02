using AutomarketPro.Core;
using Xunit;

namespace AutomarketPro.Tests
{
    public class ProfitabilityTests
    {
        private static readonly ProfitSettings Default = new(AutoUndercut: true, UndercutAmount: 1, MinProfitThreshold: 100);

        private static ProfitInputs Item(
            uint market = 0, uint recentSale = 0, uint vendor = 10, int qty = 1,
            bool listable = true, bool failed = false, uint? dcPrice = null)
            => new(market, recentSale, vendor, qty, listable, failed, dcPrice);

        [Fact]
        public void ProfitableItem_IsListedAtUndercut()
        {
            var r = Profitability.Evaluate(Item(market: 1000, vendor: 10, qty: 5), Default);
            Assert.Equal(999u, r.ListingPrice);
            Assert.Equal(989, r.ProfitPerItem);
            Assert.Equal(4945, r.TotalProfit);
            Assert.True(r.IsProfitable);
        }

        [Fact]
        public void Threshold_IsPerItemNotPerStack()
        {
            // 50 gil over vendor each is below the 100 per-item threshold, even though 500 of them make 25,000
            var r = Profitability.Evaluate(Item(market: 61, vendor: 10, qty: 500), Default);
            Assert.Equal(50, r.ProfitPerItem);
            Assert.False(r.IsProfitable);

            var dc = Profitability.Evaluate(Item(vendor: 10, qty: 500, dcPrice: 61), Default);
            Assert.False(dc.IsProfitable);
        }

        [Fact]
        public void LowMargin_IsNotProfitable()
        {
            var r = Profitability.Evaluate(Item(market: 50, vendor: 10, qty: 1), Default);
            Assert.False(r.IsProfitable);
        }

        [Fact]
        public void Threshold_IsStrictlyGreaterThan()
        {
            // listing 111 - vendor 10 = 101 > 100 -> profitable; 110 - 10 = 100 is not
            Assert.True(Profitability.Evaluate(Item(market: 112), Default).IsProfitable);
            Assert.False(Profitability.Evaluate(Item(market: 111), Default).IsProfitable);
        }

        [Fact]
        public void AutoUndercutOff_ListsAtMarketPrice()
        {
            var r = Profitability.Evaluate(Item(market: 1000), Default with { AutoUndercut = false });
            Assert.Equal(1000u, r.ListingPrice);
        }

        [Fact]
        public void NotListable_IsVendoredWithNegativeProfit()
        {
            var r = Profitability.Evaluate(Item(market: 5000, vendor: 20, qty: 3, listable: false), Default);
            Assert.Equal(0u, r.MarketPrice);
            Assert.Equal(0u, r.ListingPrice);
            Assert.Equal(-20, r.ProfitPerItem);
            Assert.Equal(-60, r.TotalProfit);
            Assert.False(r.IsProfitable);
        }

        [Fact]
        public void PriceFetchFailed_IsNeverProfitableAndHasNoListingPrice()
        {
            // Regression: a failed Universalis lookup used to fall back to vendor price and get vendored
            var r = Profitability.Evaluate(Item(market: 0, vendor: 500, qty: 99, failed: true), Default);
            Assert.False(r.IsProfitable);
            Assert.Equal(0u, r.ListingPrice);
            Assert.Equal(0, r.TotalProfit);
        }

        [Fact]
        public void DataCenterCachedPrice_OverridesMarketPrice()
        {
            var r = Profitability.Evaluate(Item(market: 5000, dcPrice: 800, vendor: 10), Default);
            Assert.Equal(800u, r.MarketPrice);
            Assert.Equal(799u, r.ListingPrice);
            Assert.True(r.IsProfitable);
        }

        [Fact]
        public void RecentSale_UsedWhenFarAboveBoard()
        {
            // Sale 3000 > 2 x board 1000 -> profit is judged on the sale price
            var r = Profitability.Evaluate(Item(market: 1000, recentSale: 3000, vendor: 10), Default);
            Assert.Equal(999u, r.ListingPrice);      // still listed at the undercut board price
            Assert.Equal(2990, r.ProfitPerItem);     // but profit uses the recent sale
        }

        [Fact]
        public void RecentSale_UsedWhenBoardNearVendor()
        {
            // Board 15 < 2 x vendor 10, sale 500 > vendor + threshold -> sale price wins
            var r = Profitability.Evaluate(Item(market: 15, recentSale: 500, vendor: 10), Default);
            Assert.Equal(490, r.ProfitPerItem);
            Assert.True(r.IsProfitable);
        }

        [Fact]
        public void RecentSale_IgnoredWhenBoardLooksNormal()
        {
            var r = Profitability.Evaluate(Item(market: 1000, recentSale: 1500, vendor: 10), Default);
            Assert.Equal(989, r.ProfitPerItem);
        }

        [Fact]
        public void LargeStack_TotalProfitDoesNotOverflow()
        {
            // Regression: int * int overflowed above ~2.1B and turned huge profits negative
            var r = Profitability.Evaluate(Item(market: 900_000_000, vendor: 10, qty: 999), Default);
            Assert.True(r.TotalProfit > 0);
            Assert.Equal((long)(900_000_000 - 1 - 10) * 999, r.TotalProfit);
            Assert.True(r.IsProfitable);
        }
    }
}
