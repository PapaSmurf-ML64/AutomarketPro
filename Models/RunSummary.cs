namespace AutomarketPro.Models
{
    public class RunSummary
    {
        /// <summary>Total units handled (listed + vendored).</summary>
        public int TotalItems => ItemsListed + ItemsVendored;
        /// <summary>Units listed on the market board.</summary>
        public int ItemsListed { get; set; }
        /// <summary>Units sold to the vendor (counts every item in a stack, same as ItemsListed).</summary>
        public int ItemsVendored { get; set; }
        public long EstimatedRevenue { get; set; }
    }
}

namespace AutomarketPro.Models
{
    /// <summary>Outcome of repricing one retainer's listings.</summary>
    public class RepriceResult
    {
        /// <summary>Listings whose price was actually changed.</summary>
        public int Adjusted { get; set; }
        /// <summary>Listings left alone because they were already the cheapest.</summary>
        public int AlreadyLowest { get; set; }
        /// <summary>Listings left alone because undercutting would go below vendor price.</summary>
        public int BelowVendorFloor { get; set; }
        /// <summary>Listings that could not be processed (UI step failed or no market price found).</summary>
        public int Failed { get; set; }

        public void Add(RepriceResult other)
        {
            Adjusted += other.Adjusted;
            AlreadyLowest += other.AlreadyLowest;
            BelowVendorFloor += other.BelowVendorFloor;
            Failed += other.Failed;
        }
    }
}
