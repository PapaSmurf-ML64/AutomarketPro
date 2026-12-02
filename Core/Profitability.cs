using System;

namespace AutomarketPro.Core
{
    /// <summary>Inputs for deciding whether an item should be listed or vendored.</summary>
    public readonly record struct ProfitInputs(
        uint MarketPrice,
        uint RecentSalePrice,
        uint VendorPrice,
        int Quantity,
        bool CanBeListedOnMarketBoard,
        bool PriceFetchFailed);

    public readonly record struct ProfitSettings(bool AutoUndercut, int UndercutAmount, int MinProfitThreshold);

    public readonly record struct ProfitResult(uint MarketPrice, uint ListingPrice, int ProfitPerItem, long TotalProfit, bool IsProfitable);

    /// <summary>
    /// Pure list-vs-vendor decision. Kept free of Dalamud types so it can be unit-tested.
    /// </summary>
    public static class Profitability
    {
        public static ProfitResult Evaluate(ProfitInputs item, ProfitSettings settings)
        {
            // Can't be listed on the market board: always vendor
            if (!item.CanBeListedOnMarketBoard)
            {
                return new ProfitResult(
                    MarketPrice: 0,
                    ListingPrice: 0,
                    ProfitPerItem: -(int)item.VendorPrice,
                    TotalProfit: -((long)item.VendorPrice * item.Quantity),
                    IsProfitable: false);
            }

            // Price unknown: never profitable (callers must also not vendor it)
            if (item.PriceFetchFailed)
                return new ProfitResult(item.MarketPrice, 0, 0, 0, false);

            // Normal evaluation. A recent sale price is trusted over the board when the board looks
            // depressed: the sale is more than twice the lowest listing, or the listing is near
            // vendor price while the sale clears vendor + threshold.
            bool usingRecentSale = false;
            if (item.RecentSalePrice > 0)
            {
                bool saleFarAboveBoard = (ulong)item.RecentSalePrice > (ulong)item.MarketPrice * 2;
                bool boardNearVendor = (ulong)item.MarketPrice < (ulong)item.VendorPrice * 2
                    && (long)item.RecentSalePrice > (long)item.VendorPrice + settings.MinProfitThreshold;
                usingRecentSale = saleFarAboveBoard || boardNearVendor;
            }

            uint listingPrice = settings.AutoUndercut && item.MarketPrice > 0
                ? PriceMath.UndercutPrice(item.MarketPrice, settings.UndercutAmount)
                : item.MarketPrice;

            uint expectedSalePrice = usingRecentSale ? item.RecentSalePrice : listingPrice;
            int profitMargin = (int)expectedSalePrice - (int)item.VendorPrice;
            long totalProfit = (long)profitMargin * item.Quantity;

            // The threshold is per item: a big stack of near-vendor-price items is still worth vendoring
            return new ProfitResult(item.MarketPrice, listingPrice, profitMargin, totalProfit, profitMargin > settings.MinProfitThreshold);
        }
    }
}
