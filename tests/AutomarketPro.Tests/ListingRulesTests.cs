using AutomarketPro.Core;
using Xunit;

namespace AutomarketPro.Tests
{
    public class ListingRulesTests
    {
        [Fact]
        public void SongOrchestrionRolls_AreListedOneAtATime()
            => Assert.Equal(1, ListingRules.MaxUnitsPerListing(ListingRules.OrchestrionRollCategory, hasItemAction: true));

        [Fact]
        public void BlankOrchestrionRolls_SellInStacks()
            => Assert.Equal(99, ListingRules.MaxUnitsPerListing(ListingRules.OrchestrionRollCategory, hasItemAction: false));

        [Theory]
        [InlineData(44u, true)]   // a usable non-roll item (e.g. food)
        [InlineData(58u, false)]  // a material
        public void OtherItems_UseTheGameLimit(uint category, bool usable)
            => Assert.Equal(99, ListingRules.MaxUnitsPerListing(category, usable));
    }
}
