using System;

namespace AutomarketPro.Core
{
    public enum RepriceDecision
    {
        /// <summary>Undercut the cheapest listing.</summary>
        Adjust,
        /// <summary>Our listing is already the cheapest (most likely the cheapest entry is ours): leave it.</summary>
        AlreadyLowest,
        /// <summary>Undercutting would go below vendor price: leave it.</summary>
        BelowVendorFloor,
    }

    /// <summary>
    /// Pure pricing helpers. Kept free of Dalamud types so they can be unit-tested.
    /// </summary>
    public static class PriceMath
    {
        /// <summary>
        /// Returns true if <paramref name="lowest"/> is below <paramref name="outlierPercent"/>% of
        /// <paramref name="secondLowest"/>, i.e. it looks like a bait/mistake listing that should be ignored.
        /// Uses 64-bit math: with 32-bit uints, lowest * 100 overflows above ~42.9M gil.
        /// </summary>
        public static bool IsOutlier(uint lowest, uint secondLowest, int outlierPercent)
        {
            if (outlierPercent <= 0)
                return false;
            return (ulong)lowest * 100UL < (ulong)secondLowest * (ulong)outlierPercent;
        }

        /// <summary>
        /// The price to compete against: the lowest of <paramref name="competitorPrices"/> (other sellers'
        /// listings only - the caller leaves out the player's own retainers, so we never undercut
        /// ourselves), skipping it if it's an outlier against the next lowest. 0 if there are none.
        /// </summary>
        public static uint LowestCompetitorPrice(System.Collections.Generic.IEnumerable<uint> competitorPrices, int outlierPercent, out bool skippedOutlier)
        {
            skippedOutlier = false;
            var sorted = new System.Collections.Generic.List<uint>(competitorPrices);
            if (sorted.Count == 0) return 0;
            sorted.Sort();
            if (sorted.Count >= 2 && IsOutlier(sorted[0], sorted[1], outlierPercent))
            {
                skippedOutlier = true;
                return sorted[1];
            }
            return sorted[0];
        }

        /// <summary>
        /// <paramref name="price"/> minus <paramref name="undercutAmount"/>, never below 1 gil.
        /// </summary>
        public static uint UndercutPrice(uint price, int undercutAmount)
            => (uint)Math.Max(1L, (long)price - undercutAmount);

        /// <summary>
        /// Picks the price for a new listing.
        /// </summary>
        /// <param name="comparedLowest">Lowest price read from in-game Compare Prices (0 if unavailable).</param>
        /// <param name="scanListingPrice">Listing price computed at scan time from Universalis (used if Compare Prices failed).</param>
        /// <param name="vendorPrice">Vendor price of the item: never list below it.</param>
        /// <param name="price">The chosen price when the method returns true.</param>
        /// <returns>False when there is no usable price, or the only price would be below vendor value.</returns>
        public static bool ChooseListingPrice(uint comparedLowest, uint scanListingPrice, bool autoUndercut, int undercutAmount, uint vendorPrice, out uint price)
        {
            if (comparedLowest > 0)
                price = autoUndercut ? UndercutPrice(comparedLowest, undercutAmount) : comparedLowest;
            else
                price = scanListingPrice;

            if (price == 0)
                return false;

            return vendorPrice == 0 || price >= vendorPrice;
        }

        /// <summary>
        /// Decides what to do with one of our listings given the cheapest price on the board.
        /// </summary>
        /// <param name="currentPrice">Our listing's current price (0 if it couldn't be read).</param>
        /// <param name="cheapestPrice">Cheapest price on the board (after outlier filtering).</param>
        /// <param name="vendorPrice">Vendor price of the item (0 if unknown: no floor).</param>
        /// <param name="newPrice">The undercut price, when the decision is <see cref="RepriceDecision.Adjust"/>.</param>
        public static RepriceDecision DecideReprice(uint currentPrice, uint cheapestPrice, uint vendorPrice, int undercutAmount, out uint newPrice)
        {
            newPrice = UndercutPrice(cheapestPrice, undercutAmount);

            // If the cheapest is at or above our price we are already lowest; undercutting would
            // just lower our own price every cycle.
            if (currentPrice > 0 && cheapestPrice >= currentPrice)
                return RepriceDecision.AlreadyLowest;

            if (vendorPrice > 0 && newPrice < vendorPrice)
                return RepriceDecision.BelowVendorFloor;

            return RepriceDecision.Adjust;
        }
    }
}
