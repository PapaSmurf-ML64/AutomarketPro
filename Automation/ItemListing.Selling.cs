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
    // Listing and vendoring items from the player's inventory
    public partial class ItemListing
    {
        public async Task<bool> ListItemOnMarket(ScannedItem item, CancellationToken token, int? retainerIndex = null, int maxListings = 20)
        {
            try
            {
                uint lowestPrice = item.ListingPrice;
                bool skipComparePrices = Plugin.Configuration.DataCenterScan;
                
                // Handle items with quantity > 99 by listing in batches
                int startingQuantity = item.Quantity; // Track starting quantity for debugging
                int remainingQuantity = item.Quantity;
                int totalListed = 0; // Track total actually listed
                bool firstBatch = true;
                bool anyBatchSucceeded = false;
                
                // Track which inventory slot we're currently working with
                // Start with the slot from the scanned item, but may need to find new stacks as we deplete them
                InventoryType currentInventoryType = item.InventoryType;
                int currentInventorySlot = item.InventorySlot;
                
                while (remainingQuantity > 0 && !token.IsCancellationRequested)
                {
                    // Check limit using SessionListingCount — game memory (MarketItemCount) is stale
                    // mid-session and cannot be re-read reliably after listings are made.
                    if (retainerIndex.HasValue && SessionListingCount >= maxListings)
                    {
                        Log?.Invoke($"[AutoMarket] Retainer {retainerIndex.Value} reached max listings ({SessionListingCount}/{maxListings}). Cannot list more batches of {item.ItemName}. Remaining quantity: {remainingQuantity}");
                        item.Quantity = remainingQuantity;
                        item.InventoryType = currentInventoryType;
                        item.InventorySlot = currentInventorySlot;
                        return anyBatchSucceeded;
                    }
                    
                    // Check actual quantity in current slot before calculating batch quantity
                    // Use safe wrapper to re-validate pointer (may have changed since last check)
                    int actualSlotQuantity = await GetSlotQuantityAsync(item.ItemId, item.IsHQ, currentInventoryType, currentInventorySlot);
                    
                    // If current slot is empty, find the next stack
                    if (actualSlotQuantity <= 0)
                    {
                        Log?.Invoke($"[AutoMarket] Current slot ({currentInventoryType} slot {currentInventorySlot}) is empty. Finding next stack of {item.ItemName}...");
                        var (foundType, foundSlot) = await FindNextStackOfItemAsync(item, currentInventoryType, currentInventorySlot);
                        if (foundSlot >= 0)
                        {
                            currentInventoryType = foundType;
                            currentInventorySlot = foundSlot;
                            Log?.Invoke($"[AutoMarket] Found next stack at {currentInventoryType} slot {currentInventorySlot}");
                            
                            // Re-check quantity in the new slot
                            actualSlotQuantity = await GetSlotQuantityAsync(item.ItemId, item.IsHQ, currentInventoryType, currentInventorySlot);
                        }
                        else
                        {
                            LogError?.Invoke($"[AutoMarket] No more stacks found for {item.ItemName}. Expected {remainingQuantity} remaining but no stacks available.", null);
                            break; // Exit loop - no more stacks
                        }
                    }
                    
                    // Units in this listing: capped by the item's per-listing limit (1 for song orchestrion
                    // rolls, 99 otherwise), what's left to list, and what this slot holds
                    int batchQuantity = Math.Min(item.MaxUnitsPerListing, Math.Min(remainingQuantity, actualSlotQuantity));
                    
                    if (batchQuantity <= 0)
                    {
                        LogError?.Invoke($"[AutoMarket] Cannot list batch: batchQuantity={batchQuantity}, remainingQuantity={remainingQuantity}, actualSlotQuantity={actualSlotQuantity}", null);
                        break;
                    }
                    
                    if (!firstBatch)
                    {
                        Log?.Invoke($"[AutoMarket] Listing remaining {remainingQuantity} of {item.ItemName} (batch: {batchQuantity} from slot with {actualSlotQuantity})");
                    }
                    
                    // Add delay before opening context menu to ensure UI is stable
                    await Task.Delay(110, token);
                    
                    // Open context menu for the item
                    bool menuOpened = await OpenItemContextMenuForSlot(item, currentInventoryType, currentInventorySlot, token);
                    
                    if (!menuOpened)
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to open context menu for {item.ItemName} at {currentInventoryType} slot {currentInventorySlot}", null);
                        break; // Exit loop if we can't open the menu
                    }
                    
                    // Add delay after opening context menu to ensure it's fully ready
                    await Task.Delay(110, token);
                    
                    if (!await ClickPutUpForSale(item, token))
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to click 'Put Up for Sale' for {item.ItemName}", null);
                        break;
                    }
                    
                    await Task.Delay(66, token);
                    
                    // Decide the price on the first batch; later batches reuse it.
                    // Compare Prices reflects the board right now (Data Center Scan uses its cached price instead).
                    bool priceOk = true;
                    if (firstBatch)
                    {
                        uint compared = 0;
                        if (!skipComparePrices)
                            compared = await ComparePricesAsync(item.IsHQ, token);
                        else
                            Log?.Invoke($"[AutoMarket] Using cached data center price for {item.ItemName}: {item.ListingPrice} (skipping compare prices)");
                        
                        var config = Plugin.Configuration;
                        // List Only mode lists everything by design, so it has no vendor floor
                        uint vendorFloor = config.ListOnlyMode ? 0 : item.VendorPrice;
                        priceOk = AutomarketPro.Core.PriceMath.ChooseListingPrice(
                            compared, item.ListingPrice, config.AutoUndercut, config.UndercutAmount, vendorFloor, out lowestPrice);
                        
                        if (!priceOk)
                        {
                            LogError?.Invoke(lowestPrice == 0
                                ? $"[AutoMarket] No price available for {item.ItemName} - not listing"
                                : $"[AutoMarket] {item.ItemName}: listing price {lowestPrice:N0} would be below vendor price {vendorFloor:N0} - not listing", null);
                        }
                        else if (compared > 0 && lowestPrice != item.ListingPrice)
                        {
                            Log?.Invoke($"[AutoMarket] {item.ItemName}: board price now {compared:N0}, listing at {lowestPrice:N0} (scan estimated {item.ListingPrice:N0})");
                        }
                        
                        // Record the real price so the run summary's revenue matches what was listed
                        if (priceOk)
                            item.ListingPrice = lowestPrice;
                    }
                    
                    await Task.Delay(66, token);
                    
                    if (!await WaitForAddonAsync("RetainerSell", 30, 66, token, requireVisible: false))
                    {
                        LogError?.Invoke("[AutoMarket] RetainerSell addon not found or not ready after waiting 2 seconds", null);
                        break;
                    }
                    
                    if (!priceOk || lowestPrice == 0)
                    {
                        await CancelRetainerSellAsync(token);
                        break;
                    }
                    
                    if (!await ConfirmRetainerSellPriceAsync(lowestPrice, batchQuantity))
                        break;
                    
                    remainingQuantity -= batchQuantity;
                    totalListed += batchQuantity;
                    anyBatchSucceeded = true;
                    firstBatch = false;
                    Log?.Invoke($"[AutoMarket] Listed {batchQuantity} of {item.ItemName} from slot {currentInventoryType}:{currentInventorySlot} (slot had {actualSlotQuantity}, remaining total: {remainingQuantity}, total listed so far: {totalListed})");

                    // Each successful batch uses exactly one listing slot — increment the shared counter
                    // so subsequent batches (and other items) see the updated count.
                    SessionListingCount++;

                    // Add delay after UI operations
                    await Task.Delay(100, token);

                    // If there's more to list, check if current slot is depleted and find next stack if needed
                    if (remainingQuantity > 0)
                    {
                        await Task.Delay(330, token); // Delay between batches
                        
                        // Verify current slot still has items, if not find next stack
                        // Use safe wrapper to re-validate pointer after delay
                        bool slotDepleted = await GetSlotQuantityAsync(item.ItemId, item.IsHQ, currentInventoryType, currentInventorySlot) <= 0;
                        
                        if (slotDepleted)
                        {
                            // Current slot is depleted, find next stack
                            Log?.Invoke($"[AutoMarket] Current slot ({currentInventoryType} slot {currentInventorySlot}) is depleted. Finding next stack...");
                            var (foundType, foundSlot) = await FindNextStackOfItemAsync(item, currentInventoryType, currentInventorySlot);
                            if (foundSlot >= 0)
                            {
                                currentInventoryType = foundType;
                                currentInventorySlot = foundSlot;
                                Log?.Invoke($"[AutoMarket] Moving to next stack at {currentInventoryType} slot {currentInventorySlot}");
                            }
                            else
                            {
                                LogError?.Invoke($"[AutoMarket] No more stacks found for {item.ItemName}. Expected {remainingQuantity} remaining but no stacks available.", null);
                                break; // Exit loop - no more stacks
                            }
                        }
                    }
                }
                
                // Update item quantity to reflect what's remaining (should be 0 if all listed successfully)
                item.Quantity = remainingQuantity;
                // Update inventory location in case we moved to a different stack
                item.InventoryType = currentInventoryType;
                item.InventorySlot = currentInventorySlot;
                
                // Log summary for debugging
                if (remainingQuantity > 0)
                {
                    Log?.Invoke($"[AutoMarket] Listing complete for {item.ItemName}: {remainingQuantity} items remaining (started with {startingQuantity}, listed {totalListed}, math check: {startingQuantity} - {totalListed} = {startingQuantity - totalListed})");
                }
                else
                {
                    Log?.Invoke($"[AutoMarket] Successfully listed all {item.ItemName} (started with {startingQuantity}, listed {totalListed})");
                }
                
                return anyBatchSucceeded;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error listing item {item.ItemName}: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Opens the inventory context menu for a specific slot, after checking the slot still holds the item.
        /// </summary>
        private async Task<bool> OpenItemContextMenuForSlot(ScannedItem item, InventoryType inventoryType, int slot, CancellationToken token)
        {
            try
            {
                if (!await IsRetainerUIReady())
                {
                    LogError?.Invoke("[AutoMarket] Retainer UI is not ready - cannot open context menu", null);
                    return false;
                }

                if (await CloseExistingContextMenu())
                {
                    Log?.Invoke("[AutoMarket] Closed existing context menu before opening new one");
                    await Task.Delay(110, token);
                }

                // The slot may have been emptied since the scan
                int quantity = slot < 0 ? 0 : await GetSlotQuantityAsync(item.ItemId, item.IsHQ, inventoryType, slot);
                if (quantity <= 0)
                    return false;

                await Task.Delay(55, token);

                bool opened = await RunOnFrameworkThreadAsync(() =>
                {
                    unsafe
                    {
                        // Guard against a menu that appeared during the delay
                        if (TryGetReadyAddon("ContextMenu", out var existing))
                        {
                            Log?.Invoke("[AutoMarket] Context menu still open, closing it...");
                            existing->Close(true);
                        }

                        var agent = GetAgentInventoryContextSafe();
                        if (agent == null)
                        {
                            LogError?.Invoke("[AutoMarket] AgentInventoryContext is null", null);
                            return false;
                        }

                        Log?.Invoke($"[AutoMarket] Opening context menu for {item.ItemName} at {inventoryType} slot {slot} (quantity: {quantity})");
                        agent->OpenForItemSlot(inventoryType, slot, 0, 0);
                        return true;
                    }
                }, false);
                if (!opened)
                    return false;

                await Task.Delay(110, token);

                if (await WaitForAddonAsync("ContextMenu", 10, 33, token, requireVisible: false))
                    return true;

                LogError?.Invoke("[AutoMarket] Context menu did not appear after opening", null);
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error opening context menu for slot: {ex.Message}", ex);
                return false;
            }
        }

        /// <summary>
        /// Opens the context menu for an item: tries its scanned slot first, then searches the bags.
        /// </summary>
        public async Task<bool> OpenItemContextMenu(ScannedItem item, CancellationToken token)
        {
            Log?.Invoke($"[AutoMarket] Finding item {item.ItemName} (ID: {item.ItemId}) in inventory...");

            if (item.InventorySlot >= 0 && await OpenItemContextMenuForSlot(item, item.InventoryType, item.InventorySlot, token))
                return true;

            // The item moved since the scan: search the bags for it
            var (foundType, foundSlot) = await RunOnFrameworkThreadAsync(
                () => FindStackOfItem(item.ItemId, item.IsHQ), (InventoryType.Inventory1, -1));
            if (foundSlot < 0)
            {
                LogError?.Invoke($"[AutoMarket] Item {item.ItemName} not found in inventory", null);
                return false;
            }

            Log?.Invoke($"[AutoMarket] Found item at {foundType} slot {foundSlot}");
            return await OpenItemContextMenuForSlot(item, foundType, foundSlot, token);
        }

        public async Task<bool> ClickPutUpForSale(ScannedItem item, CancellationToken token)
            => await ClickNamedContextMenuEntry("Put Up for Sale", new[] { "Put Up for Sale", "Sell items" }, 99, token);

        
        /// <summary>
        /// Sells every stack of the item (same id and quality) to the vendor through the retainer, up to the
        /// scanned quantity. "Have Retainer Sell Items" sells one stack at a time, so this loops over stacks.
        /// </summary>
        /// <returns>The number of items actually sold (0 if nothing could be sold).</returns>
        public async Task<int> VendorItem(ScannedItem item, CancellationToken token)
        {
            int unitsSold = 0;
            int stacksSold = 0;
            try
            {
                Log?.Invoke($"[AutoMarket] Attempting to vendor item: {item.ItemName} (ID: {item.ItemId}, {item.Quantity} total)");

                // Bags hold 140 slots; the cap guards against looping on a slot that never empties
                for (int stackAttempt = 0; stackAttempt < 140 && unitsSold < item.Quantity && !token.IsCancellationRequested; stackAttempt++)
                {
                    var (type, slot) = await RunOnFrameworkThreadAsync(
                        () => FindStackOfItem(item.ItemId, item.IsHQ), (InventoryType.Inventory1, -1));
                    if (slot < 0)
                        break; // no stacks left

                    int stackQuantity = await GetSlotQuantityAsync(item.ItemId, item.IsHQ, type, slot);
                    if (stackQuantity <= 0)
                        break;

                    if (!await OpenItemContextMenuForSlot(item, type, slot, token))
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to open context menu for {item.ItemName} at {type} slot {slot}", null);
                        break;
                    }

                    if (!await ClickHaveRetainerSellItems(item, token))
                    {
                        LogError?.Invoke($"[AutoMarket] Failed to click 'Have Retainer Sell Items' for {item.ItemName}", null);
                        break;
                    }

                    // Confirmation dialog (shown for some items); clicked on the framework thread
                    await Task.Delay(330, token);
                    if (await ClickSelectYesnoIfVisibleAsync())
                    {
                        Log?.Invoke("[AutoMarket] Found confirmation dialog, clicked Yes");
                        await Task.Delay(198, token);
                    }

                    // Only count the stack once its slot has actually emptied
                    bool emptied = false;
                    for (int check = 0; check < 10 && !emptied; check++)
                    {
                        emptied = await GetSlotQuantityAsync(item.ItemId, item.IsHQ, type, slot) == 0;
                        if (!emptied) await Task.Delay(66, token);
                    }
                    if (!emptied)
                    {
                        LogError?.Invoke($"[AutoMarket] {item.ItemName} at {type} slot {slot} was not sold", null);
                        break;
                    }

                    unitsSold += stackQuantity;
                    stacksSold++;
                    if (unitsSold < item.Quantity)
                        await Task.Delay(Plugin.Configuration.ActionDelay, token);
                }

                if (stacksSold > 1)
                    Log?.Invoke($"[AutoMarket] Vendored {unitsSold} {item.ItemName} across {stacksSold} stacks");
                return unitsSold;
            }
            catch (OperationCanceledException)
            {
                return unitsSold;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error vendoring item {item.ItemName}: {ex.Message}", ex);
                return unitsSold;
            }
        }

        
        public async Task<bool> ClickHaveRetainerSellItems(ScannedItem item, CancellationToken token)
            => await ClickNamedContextMenuEntry("Have Retainer Sell Items", new[] { "Have Retainer Sell Items", "Sell Items" }, 5480, token);
    }
}
