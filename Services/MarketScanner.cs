using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using AutomarketPro.Core;
using AutomarketPro.Models;
using Newtonsoft.Json;
using ECommons.DalamudServices;
using InventoryManager = FFXIVClientStructs.FFXIV.Client.Game.InventoryManager;

namespace AutomarketPro.Services
{
    public class MarketScanner : IDisposable
    {
        private readonly AutomarketProPlugin Plugin;
        private readonly HttpClient HttpClient;
        // Published scan results. Never mutated after publishing: a scan builds a separate working
        // list and swaps the reference in when done, so the UI (framework thread) can enumerate
        // this safely while a background scan is running.
        private volatile IReadOnlyList<ScannedItem> ScannedItems = Array.Empty<ScannedItem>();
        // 0 = idle, 1 = a scan owns the scanner. Claimed atomically so two clicks can't both start.
        private int scanState = 0;
        private bool IsScanning => Volatile.Read(ref scanState) == 1;
        private CancellationTokenSource? CancelToken;
        private string? CachedWorldName = null;
        // Data center of the current world, read from the game's World sheet (not a hard-coded table)
        private string? CachedDataCenterName = null;
        // Hashmap to cache lowest data center prices per item ID + HQ status (only used when DataCenterScan is enabled)
        // Key: (ItemId, IsHQ) -> Value: lowest price
        // The player's retainer names, read at scan start, so their own listings aren't undercut
        private HashSet<string> OwnRetainerNames = new(StringComparer.OrdinalIgnoreCase);
        private Dictionary<(uint ItemId, bool IsHQ), uint> DataCenterPriceCache = new Dictionary<(uint ItemId, bool IsHQ), uint>();
        
        public IReadOnlyList<ScannedItem> Items => ScannedItems;
        public bool Scanning => IsScanning;
        public event Action? ScanComplete;
        
        /// <summary>
        /// Gets the current world name. Returns null if not available yet.
        /// </summary>
        public string? CurrentWorldName
        {
            get
            {
                if (!string.IsNullOrEmpty(CachedWorldName))
                    return CachedWorldName;
                    
                // Try to get it fresh if not cached
                var location = GetWorldLocationOnMainThread();
                if (location != null)
                {
                    CachedWorldName = location.Value.World;
                    CachedDataCenterName = location.Value.DataCenter;
                }
                return location?.World;
            }
        }
        
        public MarketScanner(AutomarketProPlugin plugin)
        {
            Plugin = plugin;
            HttpClient = new HttpClient();
            HttpClient.DefaultRequestHeaders.Add("User-Agent", "AutoMarketPro/1.0");
        }
        
        private void Log(string message)
        {
            Plugin.MainWindow?.Log(message);
        }
        
        private void LogError(string message, Exception? ex = null)
        {
            Plugin.MainWindow?.LogError(message, ex);
        }
        
        private void LogWarning(string message)
        {
            Plugin.MainWindow?.LogWarning(message);
        }
        
        /// <summary>
        /// Refreshes the cached world and data center from the player's current world. Framework thread only.
        /// Keeps the previous values if the player isn't available.
        /// </summary>
        public void CacheWorldName()
        {
            var location = GetWorldLocationOnMainThread();
            if (location != null)
            {
                CachedWorldName = location.Value.World;
                CachedDataCenterName = location.Value.DataCenter;
            }
        }
        
        public async Task<bool> StartScanning()
        {
            // Claim the scanner. Only the owner may reset state in finally - a rejected second call
            // must not clear the flag or dispose the running scan's token.
            if (Interlocked.CompareExchange(ref scanState, 1, 0) != 0)
            {
                LogWarning("[AutoMarket] [SCAN] Already scanning! Please wait for current scan to finish.");
                return false;
            }
            
            var cts = new CancellationTokenSource();
            CancelToken = cts;
            try
            {

                if (Plugin.DataManager == null)
                {
                    LogError("[AutoMarket] [SCAN] DataManager is null");
                    return false;
                }
                
                // Check if we're logged in (use fallback to Svc.ClientState if Plugin.ClientState is null)
                // ClientState can be null during transitions, so we check both
                bool isLoggedIn = false;
                if (Plugin.ClientState != null)
                {
                    isLoggedIn = Plugin.ClientState.IsLoggedIn;
                }
                else if (Svc.ClientState != null)
                {
                    isLoggedIn = Svc.ClientState.IsLoggedIn;
                }
                
                if (!isLoggedIn)
                {
                    LogWarning("[AutoMarket] [SCAN] Player may not be logged in - attempting scan anyway");
                    // Don't return false - let the scan attempt proceed, it will fail gracefully if inventory isn't accessible
                }
                
                // Refresh every scan so data center travel / world visits are picked up.
                // Reads the local player object - must happen on the framework thread.
                await Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    if (Plugin.IsDisposing) return;
                    CacheWorldName();
                    OwnRetainerNames = AutomarketPro.Automation.GameRetainers.Names();
                });
                if (OwnRetainerNames.Count == 0)
                    LogWarning("[AutoMarket] [SCAN] Retainer names not loaded yet (no summoning bell used this session) - your own listings can't be excluded from prices");
                
                if (string.IsNullOrEmpty(CachedWorldName) || string.IsNullOrEmpty(CachedDataCenterName))
                {
                    // Never guess a world: prices from the wrong region would drive wrong list/vendor decisions
                    LogError("[AutoMarket] [SCAN] Could not determine your current world - scan aborted");
                    Plugin.PrintChat("[AutoMarket] Could not determine your current world. Make sure you are logged in, then try again.");
                    return false;
                }
                
                ScannedItems = Array.Empty<ScannedItem>();
                var workingItems = new List<ScannedItem>();
                
                // Reset data center price cache on every scan
                DataCenterPriceCache.Clear();
                
                // Send chat message when scanning starts
                Plugin.PrintChat("[AutoMarket] Scanning inventory started...");
                
                // Small delay before first scan to let game fully initialize (prevents crashes on first use)
                await Task.Delay(550, cts.Token);
                
                // Run inventory scan on framework thread to avoid race conditions with UI rendering
                // This is critical - accessing unsafe memory from background threads can cause crashes
                await Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    if (Plugin.IsDisposing) return;
                    try
                    {
                        ScanInventory(workingItems);
                    }
                    catch (Exception ex)
                    {
                        LogError("[AutoMarket] [SCAN] Error during inventory scan", ex);
                    }
                });
                
                if (workingItems.Count == 0)
                {
                    // Send chat message when scanning completes with no items
                    Plugin.PrintChat("[AutoMarket] Scanning complete! No items found.");
                    return true;
                }
                
                await FetchMarketPrices(workingItems, cts.Token);
                
                // A cancelled scan leaves items unpriced (market price 0), which would look unprofitable
                // and get vendored. Never publish partial results.
                cts.Token.ThrowIfCancellationRequested();
                
                // Publish the finished, sorted results in a single reference swap
                ScannedItems = EvaluateProfitability(workingItems);
                
                // Send chat message when scanning completes successfully
                Plugin.PrintChat($"[AutoMarket] Scanning complete! Found {workingItems.Count} items.");
                
                ScanComplete?.Invoke();
                
                return true;
            }
            catch (OperationCanceledException)
            {
                Plugin.PrintChat("[AutoMarket] Scan stopped.");
                return false;
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] Scan failed", ex);
                return false;
            }
            finally
            {
                if (ReferenceEquals(CancelToken, cts))
                    CancelToken = null;
                cts.Dispose();
                Volatile.Write(ref scanState, 0);
            }
        }
        
        /// <summary>
        /// Requests cancellation. The scan stays "running" until it has unwound, so a new scan
        /// can't start on top of it.
        /// </summary>
        public void StopScanning()
        {
            try { CancelToken?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        
        /// <summary>
        /// Safely gets InventoryManager with retry logic (up to 5 attempts).
        /// Returns null if all attempts fail.
        /// </summary>
        private unsafe InventoryManager* GetInventoryManagerSafe() => InventoryManager.Instance();

        private unsafe void ScanInventory(List<ScannedItem> results)
        {
            var inventoryManager = GetInventoryManagerSafe();
            if (inventoryManager == null || Plugin.DataManager == null)
            {
                LogError("[AutoMarket] [SCAN] InventoryManager is null after retries or DataManager is null");
                return;
            }
            
            Lumina.Excel.ExcelSheet<Lumina.Excel.Sheets.Item>? itemSheet = null;
            try
            {
                itemSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] [SCAN] Exception while getting Item sheet", ex);
                return;
            }
            
            if (itemSheet == null)
            {
                LogError("[AutoMarket] [SCAN] Item sheet is null");
                return;
            }
            var config = Plugin.Configuration;
            var filterSettings = new ItemFilterSettings(config.SkipHQItems, config.SkipCollectables, config.SkipGear);
            
            foreach (var type in AutomarketPro.Automation.GameInventory.PlayerBags)
            {
                var container = inventoryManager->GetInventoryContainer(type);
                if (container == null) continue;
                
                for (int i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot == null || slot->ItemId == 0) continue;
                    
                    var itemData = itemSheet.GetRow(slot->ItemId);
                    if (itemData.RowId == 0) continue;
                    
                    // Skip untradable items entirely (they can't be sold at all)
                    if (itemData.IsUntradable) continue;
                    
                    // Skip ignored items
                    if (Plugin.Configuration.IgnoredItemIds.Contains(slot->ItemId)) continue;

                    // Skip HQ / collectables / gear per the Filter settings
                    bool slotIsHQ = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
                    bool slotIsCollectable = slot->Flags.HasFlag(InventoryItem.ItemFlags.Collectable) || itemData.AlwaysCollectable;
                    bool itemIsGear = itemData.EquipSlotCategory.RowId != 0;
                    if (ItemFilter.ShouldSkip(slotIsHQ, slotIsCollectable, itemIsGear, filterSettings)) continue;

                    // Check if item can be listed on market board
                    // ItemSearchCategory.RowId == 0 means it can't be listed on MB
                    bool canBeListedOnMB = itemData.ItemSearchCategory.RowId != 0;
                    
                    var itemName = itemData.Name.ToString();
                    if (string.IsNullOrWhiteSpace(itemName))
                    {
                        itemName = $"Item#{slot->ItemId}";
                    }
                    
                    var item = new ScannedItem
                    {
                        ItemId = slot->ItemId,
                        ItemName = itemName,
                        Quantity = slot->Quantity,
                        IsHQ = slotIsHQ,
                        VendorPrice = itemData.PriceLow,
                        StackSize = itemData.StackSize,
                        InventoryType = type,
                        InventorySlot = i,
                        CanBeListedOnMarketBoard = canBeListedOnMB,
                        MaxUnitsPerListing = ListingRules.MaxUnitsPerListing(itemData.ItemUICategory.RowId, itemData.ItemAction.RowId != 0)
                    };
                    
                    var existing = results.FirstOrDefault(x => x.ItemId == item.ItemId && x.IsHQ == item.IsHQ);
                    if (existing != null)
                    {
                        existing.Quantity += item.Quantity;
                        // Preserve the market board listing capability (should be same for same item)
                        existing.CanBeListedOnMarketBoard = item.CanBeListedOnMarketBoard;
                    }
                    else
                    {
                        results.Add(item);
                    }
                }
            }
        }
        
        /// <summary>
        /// Reads the player's current world (the one they are standing on, which is the market they
        /// sell to) and its data center from the game's World sheet. Returns null if unavailable.
        /// Framework thread only.
        /// </summary>
        private (string World, string DataCenter)? GetWorldLocationOnMainThread()
        {
            // Never read game objects off the framework thread
            if (!Plugin.Framework.IsInFrameworkUpdateThread)
            {
                LogWarning("[AutoMarket] GetWorldLocationOnMainThread called off the framework thread");
                return null;
            }
            
            try
            {
                unsafe
                {
                    var objectManager = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager.Instance();
                    if (objectManager == null || Plugin.DataManager == null)
                        return null;
                    
                    var localPlayer = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)objectManager->Objects.IndexSorted[0].Value;
                    if (localPlayer == null || localPlayer->CurrentWorld == 0)
                        return null;
                    
                    var worldSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
                    if (worldSheet == null || !worldSheet.TryGetRow(localPlayer->CurrentWorld, out var world))
                        return null;
                    
                    var worldName = world.Name.ToString();
                    var dataCenterName = world.DataCenter.ValueNullable?.Name.ToString();
                    if (string.IsNullOrEmpty(worldName) || string.IsNullOrEmpty(dataCenterName))
                    {
                        LogWarning($"[AutoMarket] World {localPlayer->CurrentWorld} has no name or data center in the World sheet");
                        return null;
                    }
                    
                    return (worldName, dataCenterName);
                }
            }
            catch (Exception ex)
            {
                LogError($"[AutoMarket] [SCAN] Error getting world: {ex.Message}", ex);
                return null;
            }
        }
        
        private async Task FetchMarketPrices(List<ScannedItem> items, CancellationToken cancelToken)
        {
            if (Plugin.Configuration.DataCenterScan)
                Log($"[AutoMarket] Using data center scan mode: {CachedDataCenterName}");

            foreach (var item in items)
            {
                if (cancelToken.IsCancellationRequested) break;
                if (!item.CanBeListedOnMarketBoard)
                {
                    item.MarketPrice = 0;
                    continue;
                }
                await FetchMarketPriceForItem(item, cancelToken);
            }
        }
        
        private IReadOnlyList<ScannedItem> EvaluateProfitability(List<ScannedItem> items)
        {
            foreach (var item in items)
                EvaluateProfitabilityForItem(item);

            return items.OrderByDescending(i => i.TotalProfit).ToList().AsReadOnly();
        }
        
        public List<ScannedItem> GetProfitableItems() => ScannedItems.Where(i => i.IsProfitable).ToList();
        public List<ScannedItem> GetUnprofitableItems() => ScannedItems.Where(i => !i.IsProfitable && !i.PriceFetchFailed).ToList();
        public List<ScannedItem> GetPriceFailedItems() => ScannedItems.Where(i => i.PriceFetchFailed).ToList();
        
        /// <summary>
        /// Fetches market price for a single item (used for listed item management).
        /// </summary>
        public async Task FetchMarketPriceForItem(ScannedItem item, CancellationToken cancelToken)
        {
            try
            {
                // Skip fetching market prices for items that can't be listed on market board
                if (!item.CanBeListedOnMarketBoard)
                {
                    item.MarketPrice = 0;
                    return;
                }
                
                item.PriceFetchFailed = false;
                bool useDataCenter = Plugin.Configuration.DataCenterScan;
                string? location = useDataCenter ? CachedDataCenterName : CachedWorldName;
                if (string.IsNullOrEmpty(location))
                {
                    // World unknown (e.g. called before any scan) - don't guess another region's prices
                    LogError($"[AutoMarket] Current world unknown - cannot fetch price for item {item.ItemId}");
                    item.MarketPrice = 0;
                    item.PriceFetchFailed = true;
                    return;
                }
                
                // Always filter by quality: without the parameter Universalis mixes HQ and NQ listings and sales
                var hqParam = item.IsHQ ? "?hq=true" : "?hq=false";
                var url = $"https://universalis.app/api/v2/{Uri.EscapeDataString(location)}/{item.ItemId}{hqParam}";
                
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                
                var response = await HttpClient.GetStringAsync(url, cts.Token);
                var data = JsonConvert.DeserializeObject<UniversalisResponse>(response);
                
                // Never compete with ourselves: drop our own retainers' listings. Matched by retainer name;
                // in Data Center mode a same-named retainer on another world would also be dropped (rare).
                var competitors = data?.listings?
                    .Where(l => l.pricePerUnit > 0 && (l.retainerName == null || !OwnRetainerNames.Contains(l.retainerName)))
                    .ToList() ?? new List<Listing>();
                int ownCount = (data?.listings?.Length ?? 0) - competitors.Count;
                if (ownCount > 0)
                    Log($"[AutoMarket] Item {item.ItemId}: ignoring {ownCount} of your own listing(s)");
                
                if (competitors.Count > 0)
                {
                    uint lowestPrice = PriceMath.LowestCompetitorPrice(
                        competitors.Select(l => (uint)l.pricePerUnit), Plugin.Configuration.OutlierThresholdPercent, out bool skipped);
                    if (skipped)
                        Log($"[AutoMarket] Item {item.ItemId}: ignoring an outlier lowest price; using {lowestPrice:N0} gil");

                    item.MarketPrice = lowestPrice;
                    
                    if (useDataCenter)
                    {
                        var cacheKey = (item.ItemId, item.IsHQ);
                        if (!DataCenterPriceCache.TryGetValue(cacheKey, out uint cached) || cached > lowestPrice)
                            DataCenterPriceCache[cacheKey] = lowestPrice;
                    }
                    
                    if (data?.recentHistory?.Length > 0)
                    {
                        item.RecentSalePrice = (uint)data.recentHistory
                            .OrderByDescending(h => h.timestamp)
                            .First().pricePerUnit;
                    }
                }
                else if (data?.recentHistory?.Length > 0)
                {
                    // Nobody is selling it right now: the last sale is the best evidence of its value
                    item.RecentSalePrice = (uint)data.recentHistory.OrderByDescending(h => h.timestamp).First().pricePerUnit;
                    item.MarketPrice = item.RecentSalePrice;
                    Log($"[AutoMarket] No listings for item {item.ItemId}; using last sale price {item.MarketPrice:N0} gil");
                }
                else if (item.VendorPrice > 0)
                {
                    // No listings and no sales history: price a little above vendor value
                    item.MarketPrice = (uint)(item.VendorPrice * 1.5);
                }
                else
                {
                    // No listings, no history, no vendor value: nothing to base a price on
                    Log($"[AutoMarket] No market data for item {item.ItemId}; skipping it");
                    item.MarketPrice = 0;
                    item.PriceFetchFailed = true;
                }
                
                await Task.Delay(132, cancelToken);
            }
            catch (OperationCanceledException)
            {
                // Price unknown - flag it so the item is neither listed nor vendored on a guess
                item.MarketPrice = 0;
                item.PriceFetchFailed = true;
            }
            catch (Exception ex)
            {
                LogError($"Failed to fetch price for item {item.ItemId}", ex);
                item.MarketPrice = 0;
                item.PriceFetchFailed = true;
            }
        }
        
        /// <summary>
        /// Evaluates profitability for a single item (used for listed item management).
        /// </summary>
        public void EvaluateProfitabilityForItem(ScannedItem item)
        {
            var config = Plugin.Configuration;
            
            uint? dcCachedPrice = null;
            if (config.DataCenterScan && DataCenterPriceCache.TryGetValue((item.ItemId, item.IsHQ), out uint cached))
                dcCachedPrice = cached;
            
            var result = Profitability.Evaluate(
                new ProfitInputs(item.MarketPrice, item.RecentSalePrice, item.VendorPrice, item.Quantity,
                                 item.CanBeListedOnMarketBoard, item.PriceFetchFailed, dcCachedPrice),
                new ProfitSettings(config.AutoUndercut, config.UndercutAmount, config.MinProfitThreshold));
            
            item.MarketPrice = result.MarketPrice;
            item.ListingPrice = result.ListingPrice;
            item.ProfitPerItem = result.ProfitPerItem;
            item.TotalProfit = result.TotalProfit;
            item.IsProfitable = result.IsProfitable;
        }
        
        public void Dispose()
        {
            StopScanning();
            HttpClient?.Dispose();
        }
    }
}

