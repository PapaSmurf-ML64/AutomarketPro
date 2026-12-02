using FFXIVClientStructs.FFXIV.Client.Game;

namespace AutomarketPro.Automation
{
    /// <summary>The inventory containers the plugin works with, in the game's bag order.</summary>
    public static class GameInventory
    {
        public static readonly InventoryType[] PlayerBags =
        {
            InventoryType.Inventory1, InventoryType.Inventory2,
            InventoryType.Inventory3, InventoryType.Inventory4,
        };

        public static readonly InventoryType[] RetainerBags =
        {
            InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
            InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
            InventoryType.RetainerPage7,
        };
    }
}
