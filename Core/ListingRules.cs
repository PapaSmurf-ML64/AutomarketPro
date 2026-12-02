namespace AutomarketPro.Core
{
    /// <summary>
    /// How many units go into one market listing. Kept free of Dalamud types so it can be unit-tested.
    /// </summary>
    public static class ListingRules
    {
        /// <summary>The game's limit for a single listing.</summary>
        public const int MaxStackPerListing = 99;

        /// <summary>ItemUICategory row "Orchestrion Roll".</summary>
        public const uint OrchestrionRollCategory = 94;

        /// <param name="itemUiCategory">The item's ItemUICategory row.</param>
        /// <param name="hasItemAction">The item can be used (a song roll unlocks its song; blank rolls can't be used).</param>
        /// <returns>
        /// 1 for song orchestrion rolls: buyers want one copy, so each is listed on its own. Blank
        /// orchestrion rolls are crafting materials and sell in stacks like everything else.
        /// </returns>
        public static int MaxUnitsPerListing(uint itemUiCategory, bool hasItemAction)
            => itemUiCategory == OrchestrionRollCategory && hasItemAction ? 1 : MaxStackPerListing;
    }
}
