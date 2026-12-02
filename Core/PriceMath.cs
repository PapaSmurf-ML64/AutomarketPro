namespace AutomarketPro.Core
{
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
    }
}
