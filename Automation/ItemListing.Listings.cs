using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ECommons;
using AutomarketPro.Models;
using AutomarketPro.Services;
using InventoryManager = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager;
using AgentInventoryContext = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentInventoryContext;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType;

namespace AutomarketPro.Automation
{
    // Existing market listings: reading, repricing and withdrawing them
    public partial class ItemListing
    {
        
        
        /// <summary>
        /// Reads the open retainer's market listings from game memory: the RetainerMarket container
        /// holds item, quality and quantity, and InventoryManager.RetainerMarketPrices the unit price
        /// for the same slot. Returned in RetainerSellList row order (container order, empty slots
        /// skipped); each item's InventorySlot is its row index. Framework thread only.
        /// </summary>
        private unsafe List<ScannedItem> ReadRetainerListings()
        {
            AssertFrameworkThread(nameof(ReadRetainerListings));
            var listings = new List<ScannedItem>();
            var inventoryManager = GetInventoryManagerSafe();
            var container = GetInventoryContainerSafe(InventoryType.RetainerMarket);
            if (inventoryManager == null || container == null) return listings;

            var itemSheet = Plugin.DataManager?.GetExcelSheet<Lumina.Excel.Sheets.Item>();
            var prices = inventoryManager->RetainerMarketPrices;
            for (int slot = 0; slot < container->Size; slot++)
            {
                var slotItem = container->GetInventorySlot(slot);
                if (slotItem == null || slotItem->ItemId == 0) continue;

                uint itemId = slotItem->ItemId;
                Lumina.Excel.Sheets.Item row = default;
                bool known = itemSheet != null && itemSheet.TryGetRow(itemId, out row);
                listings.Add(new ScannedItem
                {
                    ItemId = itemId,
                    ItemName = known ? row.Name.ToString() : $"Item#{itemId}",
                    Quantity = (int)slotItem->Quantity,
                    IsHQ = IsHQ(slotItem),
                    VendorPrice = known ? row.PriceLow : 0,
                    ListingPrice = slot < prices.Length ? (uint)Math.Min(prices[slot], uint.MaxValue) : 0,
                    InventoryType = InventoryType.RetainerMarket,
                    InventorySlot = listings.Count,
                });
            }
            return listings;
        }

        /// <summary>
        /// Clicks on a listed item in RetainerSellList to open its context menu.
        /// </summary>
        private async Task<bool> ClickListedItem(int itemIndex, CancellationToken token)
        {
            try
            {
                if (token.IsCancellationRequested) return false;
                
                bool firedCallback = await RunOnFrameworkThreadAsync(() =>
                {
                    unsafe
                    {
                        if (!TryGetReadyAddon("RetainerSellList", out var retainerSellList, requireVisible: true))
                        {
                            LogError?.Invoke("[AutoMarket] RetainerSellList addon not found or not ready", null);
                            return false;
                        }
                        if (itemIndex < 0)
                        {
                            LogError?.Invoke($"[AutoMarket] Invalid item index: {itemIndex}", null);
                            return false;
                        }
                        ECommons.Automation.Callback.Fire(retainerSellList, true, 0, itemIndex, 1);
                        return true;
                    }
                });

                if (!firedCallback)
                    return false;

                await Task.Delay(220, token);
                if (token.IsCancellationRequested) return false;

                bool contextMenuFound = await WaitForAddonAsync("ContextMenu", 10, 55, token, requireVisible: false);
                
                if (!contextMenuFound)
                {
                    LogError?.Invoke("[AutoMarket] Context menu did not appear after clicking listed item", null);
                    return false;
                }
                
                return true;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error clicking listed item: {ex.Message}", ex);
                return false;
            }
        }

        
        /// <summary>
        /// Clicks "Adjust Price" from the context menu of a listed item.
        /// </summary>
        private async Task<bool> ClickAdjustPrice(CancellationToken token)
        {
            try
            {
                if (token.IsCancellationRequested) return false;
                
                string adjustPriceText = GetAddonText(959, "Adjust Price");
                bool clicked = await ClickContextMenuEntryAsync("Adjust Price", text =>
                    text.Equals(adjustPriceText, StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Adjust Price", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("Adjust", StringComparison.OrdinalIgnoreCase), token);
                if (!clicked) return false;

                await Task.Delay(220, token);
                return !token.IsCancellationRequested;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error clicking Adjust Price: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Clicks the listed item's "return" entry: "Return Items to Inventory" (player bags) or the
        /// entry that returns it to the retainer's own inventory.
        /// </summary>
        private async Task<bool> ClickWithdrawContextMenuEntry(bool toRetainerBag, CancellationToken token)
        {
            try
            {
                string toPlayer = GetAddonText(976, "Return Items to Inventory");
                string toRetainer = GetAddonText(958, "Return to Retainer");
                bool IsToPlayer(string text) => text.Equals(toPlayer, StringComparison.OrdinalIgnoreCase)
                    || text.Equals("Return Items to Inventory", StringComparison.OrdinalIgnoreCase);

                // The retainer entry is matched by name: the old loose "contains Return" check also
                // matched the player entry, which comes first, so items went to the player instead.
                bool clicked = await ClickContextMenuEntryAsync(toRetainerBag ? toRetainer : toPlayer,
                    text => toRetainerBag
                        ? text.Equals(toRetainer, StringComparison.OrdinalIgnoreCase)
                          || (!IsToPlayer(text) && text.Contains("Retainer", StringComparison.OrdinalIgnoreCase))
                        : IsToPlayer(text), token);
                if (!clicked) return false;

                await Task.Delay(550, token);
                return true;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error clicking withdraw entry: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Manages listed items on the retainer's market board.
        /// Adjusts prices for each listed item by undercutting the cheapest market price using Compare Price.
        /// </summary>
        public async Task<RepriceResult> ManageListedItems(int retainerIndex, CancellationToken token, bool forceRun = false)
        {
            var result = new RepriceResult();
            try
            {
                if (!forceRun && !Plugin.Configuration.ManageListedItems)
                {
                    return result;
                }
                
                Log?.Invoke("[AutoMarket] Starting price adjustment for listed items...");
                
                // Wait for RetainerSellList to be ready
                bool retainerSellListReady = await WaitForAddonAsync("RetainerSellList", 30, 110, token);
                
                if (!retainerSellListReady)
                {
                    LogError?.Invoke("[AutoMarket] RetainerSellList not ready for listed item management", null);
                    return result;
                }
                
                var listedItems = await RunOnFrameworkThreadAsync(ReadRetainerListings, new List<ScannedItem>());
                int expected = await ReadRetainerMarketItemCountAsync(retainerIndex);
                if (listedItems.Count != expected)
                {
                    // Rows are clicked by index, so a mismatched list would price the wrong item
                    LogError?.Invoke($"[AutoMarket] Read {listedItems.Count} listings but the retainer reports {expected}; skipping reprice for this retainer", null);
                    return result;
                }
                if (listedItems.Count == 0)
                {
                    Log?.Invoke("[AutoMarket] No items listed on retainer market board");
                    return result;
                }
                foreach (var listed in listedItems)
                    Log?.Invoke($"[AutoMarket] Listing {listed.InventorySlot + 1}: {listed.ItemName}{(listed.IsHQ ? " (HQ)" : "")} x{listed.Quantity} at {listed.ListingPrice:N0} gil");
                
                Log?.Invoke($"[AutoMarket] Adjusting prices for {listedItems.Count} listed items...");
                
                // Process each listed item
                for (int i = 0; i < listedItems.Count && !token.IsCancellationRequested; i++)
                {
                    if (WaitIfPaused != null) await WaitIfPaused(token);
                    var listedItem = listedItems[i];
                    
                    Log?.Invoke($"[AutoMarket] Processing listed item {i + 1}/{listedItems.Count} (slot {i})");
                    
                    if (token.IsCancellationRequested) break;
                    if (!await ClickListedItem(i, token))
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to click listed item at slot {i + 1}", null);
                        result.Failed++;
                        await RecoverToSellListAsync(token);
                        continue;
                    }
                    
                    if (!await ClickAdjustPrice(token))
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to click Adjust Price for slot {i + 1}", null);
                        result.Failed++;
                        await RecoverToSellListAsync(token);
                        continue;
                    }
                    
                    await Task.Delay(220, token);
                    if (token.IsCancellationRequested) break;
                    
                    bool uiReady = await IsRetainerUIReady();
                    if (!uiReady)
                    {
                        LogError?.Invoke("[AutoMarket] Retainer UI is not ready before Compare Price", null);
                        result.Failed++;
                        await RecoverToSellListAsync(token);
                        continue;
                    }
                    
                    uint cheapestPrice = await ComparePricesAsync(listedItem.IsHQ, token);
                    
                    if (cheapestPrice == 0 && lastCompareHadListings)
                    {
                        // Board loaded but nobody else lists this quality: nothing to undercut
                        result.AlreadyLowest++;
                        Log?.Invoke($"[AutoMarket] Slot {i + 1}: no other {(listedItem.IsHQ ? "HQ" : "NQ")} listings, leaving price unchanged");
                        await CancelRetainerSellAsync(token);
                        await WaitForRetainerSellListAsync(token);
                        continue;
                    }
                    
                    if (cheapestPrice == 0)
                    {
                        LogError?.Invoke($"[AutoMarket] Could not get market price for slot {i + 1} after retries, canceling and skipping...", null);
                        result.Failed++;
                        await RecoverToSellListAsync(token);
                        continue;
                    }
                    
                    if (token.IsCancellationRequested) break;
                    
                    uint currentPrice = listedItem.ListingPrice;
                    uint vendorFloor = listedItem.VendorPrice;
                    var decision = AutomarketPro.Core.PriceMath.DecideReprice(
                        currentPrice, cheapestPrice, vendorFloor, Plugin.Configuration.UndercutAmount, out uint newPrice);
                    
                    if (decision == AutomarketPro.Core.RepriceDecision.AlreadyLowest)
                    {
                        result.AlreadyLowest++;
                        Log?.Invoke($"[AutoMarket] Slot {i + 1}: already lowest at {currentPrice:N0} gil (cheapest on board {cheapestPrice:N0}), skipping");
                        await CancelRetainerSellAsync(token);
                        await WaitForRetainerSellListAsync(token);
                        continue;
                    }
                    
                    if (decision == AutomarketPro.Core.RepriceDecision.BelowVendorFloor)
                    {
                        result.BelowVendorFloor++;
                        Log?.Invoke($"[AutoMarket] Slot {i + 1}: undercut price {newPrice:N0} is below vendor price {vendorFloor:N0}, skipping");
                        await CancelRetainerSellAsync(token);
                        await WaitForRetainerSellListAsync(token);
                        continue;
                    }
                    
                    Log?.Invoke($"[AutoMarket] Cheapest market price: {cheapestPrice:N0}, new undercut price: {newPrice:N0}");
                    
                    if (await SetPriceInRetainerSell(newPrice, 1, token))
                    {
                        result.Adjusted++;
                        Log?.Invoke($"[AutoMarket] Successfully adjusted price to {newPrice:N0}");
                    }
                    else
                    {
                        result.Failed++;
                        LogError?.Invoke($"[AutoMarket] Failed to set new price {newPrice:N0} for slot {i + 1}", null);
                    }

                    // Close ItemSearchResult if it is still open before moving to the next item.
                    // GetLowestPriceFromComparePrices reads the price but leaves the window open,
                    // which causes UI overlap when the next item's context menu fires.
                    await CloseAddonIfOpenAsync("ItemSearchResult", requireReady: true);
                    await WaitForRetainerSellListAsync(token);
                }

                Log?.Invoke($"[AutoMarket] Listed item price adjustment complete: adjusted {result.Adjusted}, already lowest {result.AlreadyLowest}, below vendor floor {result.BelowVendorFloor}, failed {result.Failed}");
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error managing listed items: {ex.Message}", ex);
            }
            return result;
        }

        
        /// <summary>
        /// Closes any context menu / price window left by a failed step and waits for the sell list,
        /// so the next listing starts from a clean state.
        /// </summary>
        private async Task RecoverToSellListAsync(CancellationToken token)
        {
            await CloseAddonIfOpenAsync("ContextMenu");
            await CancelRetainerSellAsync(token);
            await WaitForRetainerSellListAsync(token);
        }

        /// <summary>
        /// Waits (up to ~3.3s) for RetainerSellList to be visible again. Checked on the framework thread.
        /// </summary>
        private Task WaitForRetainerSellListAsync(CancellationToken token)
            => WaitForAddonAsync("RetainerSellList", 30, 110, token);

        /// <summary>True if the destination for withdrawn listings has at least one free slot.</summary>
        private Task<bool> HasFreeSlotAsync(bool retainerBag)
            => RunOnFrameworkThreadAsync(() => CountFreeSlots(retainerBag ? GameInventory.RetainerBags : GameInventory.PlayerBags) > 0, false);

        /// <summary>
        /// Opens the context menu for a listed item and clicks the appropriate "return" entry.
        /// </summary>
        /// <param name="itemIndex">Slot index in RetainerSellList (always pass 0 when iterating from top).</param>
        /// <param name="toRetainerBag">True = move to retainer's bag; false = return to player's inventory.</param>
        public async Task<bool> WithdrawListedItem(int itemIndex, bool toRetainerBag, CancellationToken token)
        {
            if (!await ClickListedItem(itemIndex, token)) return false;
            return await ClickWithdrawContextMenuEntry(toRetainerBag, token);
        }

        public async Task<(int itemsWithdrawn, bool spaceFull)> ClearAllListedItems(int retainerIndex, bool toRetainerBag, CancellationToken token)
        {
            int itemsWithdrawn = 0;

            // Wait for RetainerSellList to be visible and ready
            bool ready = await WaitForAddonAsync("RetainerSellList", 30, 110, token);

            if (!ready)
            {
                LogError?.Invoke("[AutoMarket] RetainerSellList not ready for clearing", null);
                return (0, false);
            }

            // Read market item count — accurate at session start (just opened retainer)
            int totalToWithdraw = await ReadRetainerMarketItemCountAsync(retainerIndex);

            if (totalToWithdraw == 0)
            {
                Log?.Invoke($"[AutoMarket] Retainer {retainerIndex} has no listed market items to withdraw");
                return (0, false);
            }

            Log?.Invoke($"[AutoMarket] Withdrawing {totalToWithdraw} listed item(s) from retainer {retainerIndex} → {(toRetainerBag ? "retainer bag" : "player inventory")}...");

            for (int i = 0; i < totalToWithdraw && !token.IsCancellationRequested; i++)
            {
                if (WaitIfPaused != null) await WaitIfPaused(token);
                if (!await HasFreeSlotAsync(toRetainerBag))
                {
                    string destination = toRetainerBag ? "retainer bag" : "player inventory";
                    Log?.Invoke($"[AutoMarket] {destination} is full — stopping clear early");
                    return (itemsWithdrawn, true);
                }

                // Always withdraw index 0 — items shift up after each withdrawal
                if (!await WithdrawListedItem(0, toRetainerBag, token))
                {
                    LogError?.Invoke($"[AutoMarket] Failed to withdraw item {i + 1}/{totalToWithdraw}", null);
                    break;
                }

                itemsWithdrawn++;
                Log?.Invoke($"[AutoMarket] Withdrew item {itemsWithdrawn}/{totalToWithdraw}");

                await Task.Delay(Plugin.Configuration.ActionDelay, token);
            }

            return (itemsWithdrawn, false);
        }
    }
}
