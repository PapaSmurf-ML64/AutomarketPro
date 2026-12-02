using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AutomarketPro.Models;
using AutomarketPro.Automation;

namespace AutomarketPro.Services
{
    public class RetainerAutomation : IDisposable
    {
        private readonly AutomarketPro.AutomarketProPlugin Plugin;
        private readonly MarketScanner Scanner;
        private readonly RetainerInteraction RetainerInteraction;
        private readonly ItemListing ItemListing;
        
        private bool IsRunning = false;
        private volatile bool IsPaused = false;
        private CancellationTokenSource? AutomationToken;
        private RunSummary LastRunSummary = new();
        
        public bool Running => IsRunning;
        public bool Paused => IsPaused;
        // True during the auto-reprice countdown, when no retainer is being worked with
        private volatile bool IsWaitingForNextCycle;
        /// <summary>
        /// True while a cycle is actively talking to retainers. The plugin's Talk auto-advance uses
        /// this so it never clicks through other NPCs' dialogue while paused or between reprices.
        /// </summary>
        public bool InteractingWithRetainers => IsRunning && !IsPaused && !IsWaitingForNextCycle;
        public event Action<string>? StatusUpdate;
        private readonly SummoningBell Bell;
        
        public RetainerAutomation(AutomarketPro.AutomarketProPlugin plugin, MarketScanner scanner)
        {
            Plugin = plugin;
            Scanner = scanner;
            
            // Initialize automation helpers
            RetainerInteraction = new RetainerInteraction(plugin);
            ItemListing = new ItemListing(plugin);
            Bell = new SummoningBell(plugin);
            
            // Wire up logging delegates
            RetainerInteraction.Log = (msg) => Plugin.MainWindow?.Log(msg);
            RetainerInteraction.LogError = (msg, ex) => Plugin.MainWindow?.LogError(msg, ex);
            ItemListing.Log = (msg) => Plugin.MainWindow?.Log(msg);
            ItemListing.LogError = (msg, ex) => Plugin.MainWindow?.LogError(msg, ex);
            Bell.Log = (msg) => Plugin.MainWindow?.Log(msg);
            Bell.LogError = (msg, ex) => Plugin.MainWindow?.LogError(msg, ex);
            
            // Set up callback for checking retainer listing count (used during batching)
            
            // Lets per-listing loops (reprice, clear) honour Pause between items
            ItemListing.WaitIfPaused = WaitWhilePausedAsync;
        }
        
        // Helper methods for logging
        private void Log(string message)
        {
            Plugin.MainWindow?.Log(message);
        }
        
        private void LogError(string message, Exception? ex = null)
        {
            Plugin.MainWindow?.LogError(message, ex);
        }
        
        public async Task StartFullCycle()
        {
            if (IsRunning) return;
            
            IsRunning = true;
            IsPaused = false;
            var cts = new CancellationTokenSource();
            AutomationToken = cts;
            LastRunSummary = new RunSummary();
            
            // Send chat message when automation starts
            Plugin.PrintChat("[AutoMarket] Automation started...");
            
            try
            {
                StatusUpdate?.Invoke("Starting automation cycle...");
                Log("[AutoMarket] Starting full automation cycle");
                
                if (!await Bell.EnsureRetainerListOpen(cts.Token))
                {
                    StatusUpdate?.Invoke("No summoning bell in range");
                    return;
                }
                
                Log("[AutoMarket] Proceeding with automation...");
                
                var scanSuccess = await Scanner.StartScanning();
                cts.Token.ThrowIfCancellationRequested();
                if (!scanSuccess)
                {
                    StatusUpdate?.Invoke("Scan failed!");
                    return;
                }
                
                // Wait for scan to complete
                while (Scanner.Scanning)
                    await Task.Delay(66, cts.Token);
                
                var config = Plugin.Configuration;
                
                // Handle mode-specific item routing
                List<ScannedItem> itemsToList = new();
                List<ScannedItem> itemsToVendor = new();
                
                if (config.ListOnlyMode)
                {
                    // List Only Mode: List ALL items (profitable and unprofitable)
                    // Every item the market board accepts; vendor-only items can't be listed at all
                    itemsToList = Scanner.Items.Where(i => i.CanBeListedOnMarketBoard).ToList();
                    Log($"[AutoMarket] List Only Mode enabled - will list all {itemsToList.Count} marketable items");
                }
                else if (config.VendorOnlyMode)
                {
                    // Vendor Only Mode: Vendor ALL items (profitable and unprofitable)
                    itemsToVendor = Scanner.Items.ToList();
                    Log($"[AutoMarket] Vendor Only Mode enabled - will vendor all {itemsToVendor.Count} items");
                }
                else
                {
                    // Normal mode: List profitable, vendor unprofitable
                    itemsToList = Scanner.GetProfitableItems();
                    itemsToVendor = Scanner.GetUnprofitableItems();
                    
                    var skipped = Scanner.GetPriceFailedItems();
                    if (skipped.Count > 0)
                    {
                        Log($"[AutoMarket] Skipping {skipped.Count} item(s) whose market price could not be fetched: {string.Join(", ", skipped.Select(i => i.ItemName))}");
                        Plugin.PrintChat($"[AutoMarket] Skipped {skipped.Count} item(s) - price lookup failed. They were not listed or vendored.");
                    }
                }
                
                // Items with no vendor value can't be sold to a vendor; trying only wastes time and logs errors
                var unvendorable = itemsToVendor.Where(i => i.VendorPrice == 0).ToList();
                if (unvendorable.Count > 0)
                {
                    Log($"[AutoMarket] Not vendoring {unvendorable.Count} item(s) with no vendor value: {string.Join(", ", unvendorable.Select(i => i.ItemName))}");
                    itemsToVendor = itemsToVendor.Where(i => i.VendorPrice > 0).ToList();
                }
                
                if (itemsToList.Count == 0 && itemsToVendor.Count == 0)
                {
                    Log("[AutoMarket] No items to process!");
                    StatusUpdate?.Invoke("No items to process");
                    await Bell.CloseRetainerList(cts.Token);
                    return;
                }
                
                StatusUpdate?.Invoke($"Processing {itemsToList.Count} to list, {itemsToVendor.Count} to vendor...");
                
                // Process retainers
                var (unlisted, unvendored) = await ProcessRetainers(itemsToList, itemsToVendor, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (unlisted.Count > 0)
                {
                    Log($"[AutoMarket] Not listed (no retainer had a free listing slot or listing failed): {string.Join(", ", unlisted.Select(i => $"{i.ItemName} x{i.Quantity}"))}");
                    Plugin.PrintChat($"[AutoMarket] {unlisted.Count} item(s) could not be listed: your retainers are out of listing slots.");
                }
                if (unvendored.Count > 0)
                    Log($"[AutoMarket] Not vendored: {string.Join(", ", unvendored.Select(i => i.ItemName))}");
                
                // Summary
                Log($"[AutoMarket] Cycle complete!");
                Log($"  → Listed {LastRunSummary.ItemsListed} items on MB");
                Log($"  → Vendored {LastRunSummary.ItemsVendored} items");
                Log($"  → Estimated revenue: {LastRunSummary.EstimatedRevenue:N0} gil");
                
                // Send chat message when automation completes successfully
                Plugin.PrintChat($"[AutoMarket] Automation complete! Listed {LastRunSummary.ItemsListed} items, vendored {LastRunSummary.ItemsVendored} items.");
                
                await Bell.CloseRetainerList(cts.Token);
                StatusUpdate?.Invoke("Automation complete!");
            }
            catch (OperationCanceledException)
            {
                // Stopped by the user: not a failure
                Log($"[AutoMarket] Automation stopped (listed {LastRunSummary.ItemsListed}, vendored {LastRunSummary.ItemsVendored} so far)");
                Plugin.PrintChat($"[AutoMarket] Automation stopped. Listed {LastRunSummary.ItemsListed} items, vendored {LastRunSummary.ItemsVendored} items.");
                StatusUpdate?.Invoke("Automation stopped");
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] Automation error", ex);
                StatusUpdate?.Invoke($"Error: {ex.Message}");
                
                // Send chat message if automation failed
                Plugin.PrintChat($"[AutoMarket] Automation failed: {ex.Message}");
            }
            finally
            {
                // Only tear down this cycle's own token, never one belonging to a newer cycle
                if (ReferenceEquals(AutomationToken, cts))
                    AutomationToken = null;
                cts.Dispose();
                IsRunning = false;
                IsPaused = false;
            }
        }
        
        /// <returns>The items still waiting to be listed / vendored when the retainers ran out.</returns>
        private async Task<(List<ScannedItem> Unlisted, List<ScannedItem> Unvendored)> ProcessRetainers(
            List<ScannedItem> profitable, List<ScannedItem> unprofitable, CancellationToken token)
        {
            // Get number of retainers from game
            int retainerCount = RetainerInteraction.GetRetainerCount();
            
            if (retainerCount == 0)
            {
                LogError("[AutoMarket] No retainers found or unable to access retainer list!");
                return (profitable, unprofitable);
            }
            
            Log($"[AutoMarket] Found {retainerCount} retainers to process");
            
            var profitableQueue = new Queue<ScannedItem>(profitable);
            var unprofitableQueue = new Queue<ScannedItem>(unprofitable);
            
            for (int retainerIndex = 0; retainerIndex < retainerCount && !token.IsCancellationRequested; retainerIndex++)
            {
                await WaitWhilePausedAsync(token);
                if (profitableQueue.Count == 0 && unprofitableQueue.Count == 0)
                    break;
                
                StatusUpdate?.Invoke($"Processing Retainer {retainerIndex + 1}...");
                Log($"[AutoMarket] Opening Retainer {retainerIndex + 1}");
                
                await SimulateRetainerInteraction(retainerIndex, profitableQueue, unprofitableQueue, token);
                
                await Task.Delay((int)(Plugin.Configuration.RetainerDelay * 1.1), token);
            }
            
            return (profitableQueue.ToList(), unprofitableQueue.ToList());
        }
        
        private async Task SimulateRetainerInteraction(int retainerIndex, Queue<ScannedItem> profitable, Queue<ScannedItem> unprofitable, CancellationToken token)
        {
            // Step 1: Open and select the retainer from the RetainerList
            var success = await RetainerInteraction.OpenAndSelectRetainer(retainerIndex, token);
            if (!success)
            {
                LogError($"[AutoMarket] Failed to open retainer {retainerIndex}");
                return;
            }
            
            // Step 2: Wait for RetainerSell window and list items
            var maxListings = 20;

            // Read the retainer's current listing count ONCE — this initial read from RetainerManager
            // is accurate (loaded when the retainer bell was accessed). Mid-session reads are stale
            // because MarketItemCount doesn't update as items are listed. We seed SessionListingCount
            // here and ItemListing increments it per successful batch.
            int currentListings = RetainerInteraction.GetRetainerMarketItemCount(retainerIndex);
            ItemListing.SessionListingCount = currentListings;
            Log($"[AutoMarket] Retainer {retainerIndex} currently has {currentListings} items listed on market board");

            int availableSlots = maxListings - currentListings;
            int itemsToAttempt = Math.Min(profitable.Count, availableSlots);

            if (availableSlots <= 0)
            {
                Log($"[AutoMarket] Retainer {retainerIndex} is already at max listings ({currentListings}/{maxListings}). Moving to next retainer.");
            }
            else
            {
                Log($"[AutoMarket] Can list {itemsToAttempt} items on retainer {retainerIndex} ({availableSlots} slots available, {profitable.Count} items in queue)");
            }
            
            // Add delay after selecting "Sell items" before starting to list items
            await Task.Delay(660, token);
            
            // Step 2.5: Manage listed items if enabled (before processing inventory items)
            // This adjusts prices for currently listed items by undercutting the market
            if (Plugin.Configuration.ManageListedItems)
            {
                Log($"[AutoMarket] Adjusting prices for listed items on retainer {retainerIndex}...");
                await ItemListing.ManageListedItems(retainerIndex, token);
            }
            
            int itemsListedThisRetainer = 0;
            while (profitable.Count > 0 && itemsListedThisRetainer < itemsToAttempt && !token.IsCancellationRequested)
            {
                var item = profitable.Peek(); // Peek to check before dequeueing
                
                // Use SessionListingCount (locally tracked) — game memory is stale mid-session
                if (ItemListing.SessionListingCount >= maxListings)
                {
                    Log($"[AutoMarket] Retainer {retainerIndex} reached max listings ({ItemListing.SessionListingCount}/{maxListings}) during listing. Moving to next retainer.");
                    break;
                }
                
                // Store original quantity before listing (in case item is listed in batches)
                int originalQuantity = item.Quantity;
                
                // Try to list the item (pass retainer index and max listings for limit checking during batching)
                success = await ItemListing.ListItemOnMarket(item, token, retainerIndex, maxListings);
                if (!success)
                {
                    LogError($"[AutoMarket] Failed to list item {item.ItemName} (ID: {item.ItemId})");
                    // Remove failed item and continue
                    profitable.Dequeue();
                    continue;
                }
                
                // Successfully listed - calculate how many were actually listed
                int itemsListed = originalQuantity - item.Quantity; // item.Quantity now contains remaining quantity
                
                // Check if item still has remaining quantity (hit retainer limit during batching)
                if (item.Quantity > 0)
                {
                    // Item was partially listed - keep it in queue for next retainer
                    Log($"[AutoMarket] Partially listed {item.ItemName}: {itemsListed} listed, {item.Quantity} remaining (retainer {retainerIndex} at limit)");
                    // Don't dequeue - item stays in queue for next retainer
                    // Don't increment itemsListedThisRetainer since we're not done with this item
                }
                else
                {
                    // Fully listed - remove from queue
                    profitable.Dequeue();
                    itemsListedThisRetainer++;
                }
                
                StatusUpdate?.Invoke($"Listed {itemsListed} of {item.ItemName ?? "Item#" + item.ItemId} for {item.ListingPrice:N0} gil each");
                
                LastRunSummary.ItemsListed += itemsListed;
                LastRunSummary.EstimatedRevenue += item.ListingPrice * itemsListed;
                
                // If item still has remaining quantity, we hit the retainer limit - move to next retainer
                if (item.Quantity > 0)
                {
                    Log($"[AutoMarket] Retainer {retainerIndex} reached listing limit. Moving to next retainer to continue listing {item.ItemName}");
                    break; // Exit loop to move to next retainer
                }
                
                // Delay between listings — use SessionListingCount (locally tracked, not stale game memory)
                await Task.Delay(330, token);
                if (ItemListing.SessionListingCount > 1)
                {
                    await Task.Delay((int)(Plugin.Configuration.ActionDelay * 2 * 1.1), token);
                }
                else
                {
                    await Task.Delay((int)(Plugin.Configuration.ActionDelay * 1.1), token);
                }
                
                // Check for pause
                await WaitWhilePausedAsync(token);
            }
            
            // Process unprofitable items (vendor them)
            bool weVendored = false; // Track if we vendored any items during this retainer session
            while (unprofitable.Count > 0 && !token.IsCancellationRequested)
            {
                var item = unprofitable.Peek(); // Peek to check before dequeueing
                
                // Vendor every stack of the item; returns the number actually sold
                int unitsSold = await ItemListing.VendorItem(item, token);
                unprofitable.Dequeue();
                if (unitsSold == 0)
                {
                    LogError($"[AutoMarket] Failed to vendor item {item.ItemName} (ID: {item.ItemId})");
                    continue;
                }
                
                weVendored = true; // Mark that we vendored at least one item
                if (unitsSold < item.Quantity)
                    LogError($"[AutoMarket] Only vendored {unitsSold} of {item.Quantity} {item.ItemName}");
                StatusUpdate?.Invoke($"Vendored {unitsSold} {item.ItemName} for {item.VendorPrice * unitsSold:N0} gil");
                
                LastRunSummary.ItemsVendored += unitsSold;
                LastRunSummary.EstimatedRevenue += (long)item.VendorPrice * unitsSold;
                
                // Delay between vendoring actions
                await Task.Delay(Plugin.Configuration.ActionDelay, token);
                
                // Check for pause
                await WaitWhilePausedAsync(token);
            }
            
            // Back out to the retainer list (the bell is closed once the whole cycle is done)
            Log($"[AutoMarket] Closing retainer {retainerIndex} - {profitable.Count} profitable, {unprofitable.Count} unprofitable items remaining, {ItemListing.SessionListingCount}/{maxListings} listings");
            await ItemListing.CloseRetainerWindow(weVendored, token);
            await ItemListing.CloseRetainerList(weVendored, token);
            
        }
        
        public async Task StartRepriceCycle()
        {
            if (IsRunning) return;

            IsRunning = true;
            IsPaused = false;
            var cts = new CancellationTokenSource();
            AutomationToken = cts;
            var rng = new Random();

            Plugin.PrintChat("[AutoMarket] Starting reprice cycle...");

            try
            {
                do
                {
                    StatusUpdate?.Invoke("Starting reprice...");
                    Log("[AutoMarket] Starting reprice cycle");

                    if (!await Bell.EnsureRetainerListOpen(cts.Token))
                    {
                        StatusUpdate?.Invoke("No summoning bell in range");
                        break;
                    }

                    int retainerCount = RetainerInteraction.GetRetainerCount();
                    if (retainerCount == 0)
                    {
                        LogError("[AutoMarket] No retainers found");
                        break;
                    }

                    var totals = new RepriceResult();

                    for (int retainerIndex = 0; retainerIndex < retainerCount && !cts.Token.IsCancellationRequested; retainerIndex++)
                    {
                        await WaitWhilePausedAsync(cts.Token);
                        StatusUpdate?.Invoke($"Repricing Retainer {retainerIndex + 1}...");
                        Log($"[AutoMarket] Opening Retainer {retainerIndex + 1} for reprice");

                        var success = await RetainerInteraction.OpenAndSelectRetainer(retainerIndex, cts.Token);
                        if (!success)
                        {
                            LogError($"[AutoMarket] Failed to open retainer {retainerIndex + 1} for repricing");
                            continue;
                        }

                        await Task.Delay(660, cts.Token);

                        int listedCount = RetainerInteraction.GetRetainerMarketItemCount(retainerIndex);
                        Log($"[AutoMarket] Retainer {retainerIndex + 1} has {listedCount} listed item(s) to check");

                        var result = await ItemListing.ManageListedItems(retainerIndex, cts.Token, forceRun: true);
                        totals.Add(result);

                        // Always close retainer windows after each retainer — last retainer returns
                        // to the RetainerList instead of leaving the window open.
                        await ItemListing.CloseRetainerWindow(false, cts.Token);
                        await ItemListing.CloseRetainerList(false, cts.Token);

                        await Task.Delay((int)(Plugin.Configuration.RetainerDelay * 1.1), cts.Token);
                    }

                    await Bell.CloseRetainerList(cts.Token);
                    Plugin.PrintChat($"[AutoMarket] Reprice complete! Adjusted {totals.Adjusted}, already lowest {totals.AlreadyLowest}"
                        + (totals.BelowVendorFloor > 0 ? $", held at vendor floor {totals.BelowVendorFloor}" : "")
                        + (totals.Failed > 0 ? $", failed {totals.Failed}" : "") + ".");
                    StatusUpdate?.Invoke("Reprice complete!");
                    Log($"[AutoMarket] Reprice cycle done — adjusted {totals.Adjusted}, already lowest {totals.AlreadyLowest}, below vendor floor {totals.BelowVendorFloor}, failed {totals.Failed}");

                    // Auto-reprice: wait a random delay then run again
                    bool autoReprice = Plugin.Configuration.AutoRepriceEnabled;
                    if (autoReprice && !cts.Token.IsCancellationRequested)
                    {
                        int minMins = Plugin.Configuration.AutoRepriceMinDelayMinutes;
                        int maxMins = Plugin.Configuration.AutoRepriceMaxDelayMinutes;
                        if (minMins > maxMins) minMins = maxMins;
                        int delayMins = rng.Next(minMins, maxMins + 1);
                        int totalSeconds = delayMins * 60;

                        Log($"[AutoMarket] Auto-reprice: waiting {delayMins} minute(s) before next cycle");
                        Plugin.PrintChat($"[AutoMarket] Next reprice in {delayMins} minute(s).");

                        IsWaitingForNextCycle = true;
                        try
                        {
                            for (int remaining = totalSeconds; remaining > 0 && !cts.Token.IsCancellationRequested; remaining--)
                            {
                                await WaitWhilePausedAsync(cts.Token); // countdown freezes while paused
                                int mins = remaining / 60;
                                int secs = remaining % 60;
                                StatusUpdate?.Invoke($"Next reprice in {mins}m {secs:D2}s...");
                                await Task.Delay(1000, cts.Token);
                            }
                        }
                        finally
                        {
                            IsWaitingForNextCycle = false;
                        }
                    }

                } while (Plugin.Configuration.AutoRepriceEnabled == true && !cts.Token.IsCancellationRequested);
            }
            catch (OperationCanceledException)
            {
                StatusUpdate?.Invoke("Reprice stopped");
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] Reprice error", ex);
                StatusUpdate?.Invoke($"Error: {ex.Message}");
                Plugin.PrintChat($"[AutoMarket] Reprice failed: {ex.Message}");
            }
            finally
            {
                // Only tear down this cycle's own token, never one belonging to a newer cycle
                if (ReferenceEquals(AutomationToken, cts))
                    AutomationToken = null;
                cts.Dispose();
                IsRunning = false;
                IsPaused = false;
            }
        }

        public async Task StartClearCycle()
        {
            if (IsRunning) return;

            IsRunning = true;
            IsPaused = false;
            var cts = new CancellationTokenSource();
            AutomationToken = cts;

            var config = Plugin.Configuration;
            bool toRetainerBag = config.ClearReturnToRetainerInventory;
            string destination = toRetainerBag ? "retainer bag" : "player inventory";

            Plugin.PrintChat($"[AutoMarket] Starting retainer clear (destination: {destination})...");

            try
            {
                StatusUpdate?.Invoke("Starting clear...");
                Log("[AutoMarket] Starting clear cycle");

                if (!await Bell.EnsureRetainerListOpen(cts.Token))
                {
                    StatusUpdate?.Invoke("No summoning bell in range");
                    return;
                }

                int retainerCount = RetainerInteraction.GetRetainerCount();
                if (retainerCount == 0)
                {
                    LogError("[AutoMarket] No retainers found");
                    return;
                }

                // Read after the bell is open, so the game has loaded the retainer data
                var retainers = GetRetainers();
                int totalWithdrawn = 0;
                bool stoppedEarly = false;

                for (int retainerIndex = 0; retainerIndex < retainerCount && !cts.Token.IsCancellationRequested; retainerIndex++)
                {
                    await WaitWhilePausedAsync(cts.Token);
                    
                    // Opt-out: skip retainers the user has excluded (by ID, so list reordering doesn't matter)
                    if (retainerIndex < retainers.Count && config.ClearExcludedRetainerIds.Contains(retainers[retainerIndex].Id))
                    {
                        Log($"[AutoMarket] Skipping excluded retainer {retainers[retainerIndex].Name}");
                        continue;
                    }

                    StatusUpdate?.Invoke($"Clearing Retainer {retainerIndex + 1}...");
                    Log($"[AutoMarket] Opening Retainer {retainerIndex + 1} for clear");

                    var success = await RetainerInteraction.OpenAndSelectRetainer(retainerIndex, cts.Token);
                    if (!success)
                    {
                        LogError($"[AutoMarket] Failed to open retainer {retainerIndex + 1} for clearing");
                        continue;
                    }

                    await Task.Delay(660, cts.Token);

                    var (withdrawn, spaceFull) = await ItemListing.ClearAllListedItems(retainerIndex, toRetainerBag, cts.Token);
                    totalWithdrawn += withdrawn;

                    if (spaceFull)
                    {
                        Plugin.PrintChat($"[AutoMarket] {(toRetainerBag ? "Retainer bag" : "Inventory")} is full — stopped clearing early.");
                        stoppedEarly = true;
                    }

                    await ItemListing.CloseRetainerWindow(false, cts.Token);
                    await ItemListing.CloseRetainerList(false, cts.Token);

                    if (stoppedEarly) break;

                    await Task.Delay((int)(Plugin.Configuration.RetainerDelay * 1.1), cts.Token);
                }

                await Bell.CloseRetainerList(cts.Token);
                if (!stoppedEarly)
                {
                    Plugin.PrintChat($"[AutoMarket] Clear complete! Withdrew {totalWithdrawn} item(s) to {destination}.");
                }

                StatusUpdate?.Invoke("Clear complete!");
                Log($"[AutoMarket] Clear cycle done — withdrew {totalWithdrawn} item(s) total");
            }
            catch (OperationCanceledException)
            {
                StatusUpdate?.Invoke("Clear stopped");
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] Clear error", ex);
                StatusUpdate?.Invoke($"Error: {ex.Message}");
                Plugin.PrintChat($"[AutoMarket] Clear failed: {ex.Message}");
            }
            finally
            {
                // Only tear down this cycle's own token, never one belonging to a newer cycle
                if (ReferenceEquals(AutomationToken, cts))
                    AutomationToken = null;
                cts.Dispose();
                IsRunning = false;
                IsPaused = false;
            }
        }

        public void StopAutomation()
        {
            // Only request cancellation. IsRunning stays true until the running cycle's finally
            // block has unwound, so a new cycle cannot start while the old one is still active.
            try { AutomationToken?.Cancel(); }
            catch (ObjectDisposedException) { }
            // A full cycle starts with a scan, which has its own token
            Scanner.StopScanning();
            IsPaused = false;
            StatusUpdate?.Invoke(IsRunning ? "Stopping automation..." : "Automation stopped");
        }
        
        public void PauseAutomation()
        {
            if (!IsRunning)
            {
                IsPaused = false;
                return;
            }
            IsPaused = !IsPaused;
            StatusUpdate?.Invoke(IsPaused ? "Automation paused" : "Automation resumed");
        }
        
        /// <summary>
        /// Blocks while paused. Called only at safe points (between retainers / items), never mid-dialog.
        /// Returns immediately on cancellation so Stop always works while paused.
        /// </summary>
        private async Task WaitWhilePausedAsync(CancellationToken token)
        {
            while (IsPaused && !token.IsCancellationRequested)
            {
                try { await Task.Delay(100, token); }
                catch (OperationCanceledException) { return; }
            }
        }
        
        public RunSummary GetLastRunSummary() => LastRunSummary;
        
        /// <summary>
        /// Retainers in RetainerList order (empty until a summoning bell has been used this session).
        /// Also converts old position-based clear exclusions to IDs once the retainers are known.
        /// </summary>
        public List<AutomarketPro.Automation.GameRetainers.Info> GetRetainers()
        {
            var retainers = RetainerInteraction.GetRetainers();
            if (Plugin.Configuration.MigrateClearExclusions(retainers.Select(r => r.Id).ToList()))
                Plugin.Configuration.Save();
            return retainers;
        }
        
        public void Dispose()
        {
            try { AutomationToken?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }
}
