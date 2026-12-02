namespace AutomarketPro.Core
{
    public readonly record struct ItemFilterSettings(bool SkipHQ, bool SkipCollectables, bool SkipGear);

    /// <summary>
    /// Decides which inventory items the scan excludes. Kept free of Dalamud types so it can be unit-tested.
    /// </summary>
    public static class ItemFilter
    {
        /// <param name="isHQ">The inventory stack is high quality.</param>
        /// <param name="isCollectable">The stack is a collectable (inventory flag or the item is always collectable).</param>
        /// <param name="isGear">The item is equippable (has an equip slot).</param>
        public static bool ShouldSkip(bool isHQ, bool isCollectable, bool isGear, ItemFilterSettings settings)
            => (settings.SkipHQ && isHQ)
            || (settings.SkipCollectables && isCollectable)
            || (settings.SkipGear && isGear);
    }
}
