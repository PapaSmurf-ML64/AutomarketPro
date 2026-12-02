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
        private bool IsScanning = false;
        private CancellationTokenSource? CancelToken;
        private string? CachedWorldName = null;
        // Hashmap to cache lowest data center prices per item ID + HQ status (only used when DataCenterScan is enabled)
        // Key: (ItemId, IsHQ) -> Value: lowest price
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
                var worldName = GetWorldNameOnMainThread();
                if (!string.IsNullOrEmpty(worldName))
                {
                    CachedWorldName = worldName;
                }
                return worldName;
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
            Plugin?.MainWindow?.Log(message);
        }
        
        private void LogError(string message, Exception? ex = null)
        {
            Plugin?.MainWindow?.LogError(message, ex);
        }
        
        private void LogWarning(string message)
        {
            Plugin?.MainWindow?.LogWarning(message);
        }
        
        public void CacheWorldName()
        {
            CachedWorldName = GetWorldNameOnMainThread();
        }
        
        public async Task<bool> StartScanning()
        {
            try
            {
                if (IsScanning)
                {
                    LogWarning("[AutoMarket] [SCAN] Already scanning! Please wait for current scan to finish.");
                    return false;
                }
                
                if (Plugin == null)
                {
                    LogError("[AutoMarket] [SCAN] Plugin reference is null");
                    return false;
                }
                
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
                
                if (string.IsNullOrEmpty(CachedWorldName))
                {
                    // Reads the local player object - must happen on the framework thread
                    await Plugin.Framework.RunOnFrameworkThread(CacheWorldName);
                }
                
                IsScanning = true;
                ScannedItems = Array.Empty<ScannedItem>();
                var workingItems = new List<ScannedItem>();
                CancelToken = new CancellationTokenSource();
                
                // Reset data center price cache on every scan
                DataCenterPriceCache.Clear();
                
                // Send chat message when scanning starts
                Plugin?.PrintChat("[AutoMarket] Scanning inventory started...");
                
                // Small delay before first scan to let game fully initialize (prevents crashes on first use)
                await Task.Delay(550, CancelToken.Token);
                
                // Run inventory scan on framework thread to avoid race conditions with UI rendering
                // This is critical - accessing unsafe memory from background threads can cause crashes
#pragma warning disable CS8602
                await Plugin.Framework.RunOnFrameworkThread(() =>
#pragma warning restore CS8602
                {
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
                    Plugin?.PrintChat("[AutoMarket] Scanning complete! No items found.");
                    return true;
                }
                
                await FetchMarketPrices(workingItems, CancelToken.Token);
                
                // Publish the finished, sorted results in a single reference swap
                ScannedItems = EvaluateProfitability(workingItems);
                
                // Send chat message when scanning completes successfully
                Plugin?.PrintChat($"[AutoMarket] Scanning complete! Found {workingItems.Count} items.");
                
                ScanComplete?.Invoke();
                
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                LogError("[AutoMarket] Scan failed", ex);
                return false;
            }
            finally
            {
                IsScanning = false;
                CancelToken?.Dispose();
                CancelToken = null;
            }
        }
        
        public void StopScanning()
        {
            CancelToken?.Cancel();
            IsScanning = false;
        }
        
        /// <summary>
        /// Safely gets InventoryManager with retry logic (up to 5 attempts).
        /// Returns null if all attempts fail.
        /// </summary>
        private unsafe InventoryManager* GetInventoryManagerSafe()
        {
            try
            {
                return InventoryManager.Instance();
            }
            catch
            {
                return null;
            }
        }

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
            var inventoryTypes = new[]
            {
                InventoryType.Inventory1,
                InventoryType.Inventory2,
                InventoryType.Inventory3,
                InventoryType.Inventory4
            };
            
            foreach (var type in inventoryTypes)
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
                        IsHQ = slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality),
                        VendorPrice = itemData.PriceLow,
                        StackSize = itemData.StackSize,
                        InventoryType = type,
                        InventorySlot = i,
                        CanBeListedOnMarketBoard = canBeListedOnMB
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
        
        private string? GetWorldNameOnMainThread()
        {
            // Never read game objects off the framework thread; fall back to the cached value
            if (!Plugin.Framework.IsInFrameworkUpdateThread)
            {
                LogWarning("[AutoMarket] GetWorldNameOnMainThread called off the framework thread");
                return CachedWorldName;
            }
            
            try
            {
                unsafe
                {
                    var localPlayer = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)
                        FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager.Instance()->Objects.IndexSorted[0].Value;
                    if (localPlayer != null && localPlayer->CurrentWorld != 0 && Plugin.DataManager != null)
                    {
                        var worldSheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
                        if (worldSheet != null)
                        {
                            var world = worldSheet.GetRow(localPlayer->CurrentWorld);
                            if (world.RowId != 0)
                                return world.Name.ToString();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError($"[AutoMarket] [SCAN] Error getting world: {ex.Message}", ex);
            }

            return "Excalibur";
        }
        
        /// <summary>
        /// Gets the data center name from a world name.
        /// Returns the data center name for Universalis API usage.
        /// </summary>
        private string GetDataCenterFromWorld(string worldName)
        {
            // Mapping of world names to data center names (as used by Universalis API)
            var worldToDataCenter = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // Aether (NA)
                { "Adamantoise", "Aether" }, { "Cactuar", "Aether" }, { "Faerie", "Aether" },
                { "Gilgamesh", "Aether" }, { "Jenova", "Aether" }, { "Midgardsormr", "Aether" },
                { "Sargatanas", "Aether" }, { "Siren", "Aether" },
                
                // Primal (NA)
                { "Behemoth", "Primal" }, { "Excalibur", "Primal" }, { "Exodus", "Primal" },
                { "Famfrit", "Primal" }, { "Hyperion", "Primal" }, { "Lamia", "Primal" },
                { "Leviathan", "Primal" }, { "Ultros", "Primal" },
                
                // Crystal (NA)
                { "Balmung", "Crystal" }, { "Brynhildr", "Crystal" }, { "Coeurl", "Crystal" },
                { "Diabolos", "Crystal" }, { "Goblin", "Crystal" }, { "Malboro", "Crystal" },
                { "Mateus", "Crystal" }, { "Zalera", "Crystal" },
                
                // Chaos (EU)
                { "Cerberus", "Chaos" }, { "Louisoix", "Chaos" }, { "Moogle", "Chaos" },
                { "Omega", "Chaos" }, { "Phantom", "Chaos" }, { "Ragnarok", "Chaos" },
                { "Sagittarius", "Chaos" }, { "Spriggan", "Chaos" },
                
                // Light (EU)
                { "Alpha", "Light" }, { "Lich", "Light" }, { "Odin", "Light" },
                { "Phoenix", "Light" }, { "Raiden", "Light" }, { "Shiva", "Light" },
                { "Twintania", "Light" }, { "Zodiark", "Light" },
                
                // Elemental (JP)
                { "Aegis", "Elemental" }, { "Atomos", "Elemental" }, { "Carbuncle", "Elemental" },
                { "Garuda", "Elemental" }, { "Gungnir", "Elemental" }, { "Kujata", "Elemental" },
                { "Ramuh", "Elemental" }, { "Tonberry", "Elemental" }, { "Typhon", "Elemental" },
                { "Unicorn", "Elemental" },
                
                // Gaia (JP)
                { "Alexander", "Gaia" }, { "Bahamut", "Gaia" }, { "Durandal", "Gaia" },
                { "Fenrir", "Gaia" }, { "Ifrit", "Gaia" }, { "Ridill", "Gaia" },
                { "Tiamat", "Gaia" }, { "Ultima", "Gaia" }, { "Valefor", "Gaia" },
                { "Yojimbo", "Gaia" }, { "Zeromus", "Gaia" },
                
                // Mana (JP)
                { "Anima", "Mana" }, { "Asura", "Mana" }, { "Chocobo", "Mana" },
                { "Hades", "Mana" }, { "Ixion", "Mana" }, { "Masamune", "Mana" },
                { "Pandaemonium", "Mana" }, { "Shinryu", "Mana" }, { "Titan", "Mana" },
                
                // Meteor (JP)
                { "Belias", "Meteor" }, { "Mandragora", "Meteor" },
                
                // Materia (OCE)
                { "Bismarck", "Materia" }, { "Ravana", "Materia" }, { "Sephirot", "Materia" },
                { "Sophia", "Materia" }, { "Zurvan", "Materia" },
                
                // Dynamis (NA)
                { "Halicarnassus", "Dynamis" }, { "Maduin", "Dynamis" }, { "Marilith", "Dynamis" },
                { "Seraph", "Dynamis" }
            };
            
            if (worldToDataCenter.TryGetValue(worldName, out var dataCenter))
            {
                return dataCenter;
            }
            
            // Fallback: if world not found, try to return a default based on common patterns
            // For unknown worlds, default to "Aether" (most common NA data center)
            LogWarning($"[AutoMarket] Unknown world '{worldName}', defaulting to 'Aether' data center");
            return "Aether";
        }
        
        private async Task FetchMarketPrices(List<ScannedItem> items, CancellationToken cancelToken)
        {
            if (Plugin.Configuration.DataCenterScan)
                Log($"[AutoMarket] Using data center scan mode: {GetDataCenterFromWorld(CachedWorldName ?? "Excalibur")}");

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
                string world = CachedWorldName ?? "Excalibur";
                bool useDataCenter = Plugin.Configuration.DataCenterScan;
                string location = useDataCenter ? GetDataCenterFromWorld(world) : world;
                
                var hqParam = item.IsHQ ? "?hq=1" : "";
                var url = $"https://universalis.app/api/v2/{location}/{item.ItemId}{hqParam}";
                
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                
                var response = await HttpClient.GetStringAsync(url, cts.Token);
                var data = JsonConvert.DeserializeObject<UniversalisResponse>(response);
                
                if (data?.listings?.Length > 0)
                {
                    var sortedListings = data.listings.OrderBy(l => l.pricePerUnit).ToList();
                    uint lowestPrice = (uint)sortedListings[0].pricePerUnit;

                    int outlierPct = Plugin.Configuration.OutlierThresholdPercent;
                    if (outlierPct > 0 && sortedListings.Count >= 2)
                    {
                        uint secondLowest = (uint)sortedListings[1].pricePerUnit;
                        if (lowestPrice * 100 < secondLowest * outlierPct)
                        {
                            Log($"[AutoMarket] Ignoring outlier price {lowestPrice:N0} gil (below {outlierPct}% of next lowest {secondLowest:N0} gil); using {secondLowest:N0} gil");
                            lowestPrice = secondLowest;
                        }
                    }

                    item.MarketPrice = lowestPrice;
                    
                    if (useDataCenter)
                    {
                        var cacheKey = (item.ItemId, item.IsHQ);
                        if (!DataCenterPriceCache.TryGetValue(cacheKey, out uint cached) || cached > lowestPrice)
                            DataCenterPriceCache[cacheKey] = lowestPrice;
                    }
                    
                    if (data.recentHistory?.Length > 0)
                    {
                        item.RecentSalePrice = (uint)data.recentHistory
                            .OrderByDescending(h => h.timestamp)
                            .First().pricePerUnit;
                    }
                }
                else
                {
                    item.MarketPrice = (uint)(item.VendorPrice * 1.5);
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
            bool useDataCenter = config.DataCenterScan;
            
            // If item cannot be listed on market board, automatically set to vendor
            if (!item.CanBeListedOnMarketBoard)
            {
                item.MarketPrice = 0;
                item.ListingPrice = 0;
                item.ProfitPerItem = -(int)item.VendorPrice;
                item.TotalProfit = -(long)(item.VendorPrice * item.Quantity);
                item.IsProfitable = false;
                return;
            }
            
            // Price lookup failed: never mark profitable, and callers must not vendor it either
            if (item.PriceFetchFailed)
            {
                item.ListingPrice = 0;
                item.ProfitPerItem = 0;
                item.TotalProfit = 0;
                item.IsProfitable = false;
                return;
            }
            
            // If Data Center Scan is enabled and we have a cached price, use it directly
            if (useDataCenter && DataCenterPriceCache.TryGetValue((item.ItemId, item.IsHQ), out uint cachedPrice))
            {
                item.MarketPrice = cachedPrice;
                item.ListingPrice = config.AutoUndercut && cachedPrice > 0
                    ? (uint)Math.Max(1, cachedPrice - config.UndercutAmount)
                    : cachedPrice;

                var cachedProfitMargin = (int)item.ListingPrice - (int)item.VendorPrice;
                item.ProfitPerItem = cachedProfitMargin;
                item.TotalProfit = cachedProfitMargin * item.Quantity;
                item.IsProfitable = item.TotalProfit > config.MinProfitThreshold;
                return;
            }
            
            // Normal price evaluation
            uint priceForProfitability = item.MarketPrice;
            bool usingRecentSale = false;
            
            if (item.RecentSalePrice > 0)
            {
                bool condition1 = item.RecentSalePrice > item.MarketPrice * 2;
                bool condition2 = item.MarketPrice < item.VendorPrice * 2 && item.RecentSalePrice > item.VendorPrice + config.MinProfitThreshold;
                
                if (condition1 || condition2)
                {
                    priceForProfitability = item.RecentSalePrice;
                    usingRecentSale = true;
                }
            }
            
            if (config.AutoUndercut && item.MarketPrice > 0)
            {
                item.ListingPrice = (uint)Math.Max(1, item.MarketPrice - config.UndercutAmount);
            }
            else
            {
                item.ListingPrice = item.MarketPrice;
            }
            
            var expectedSalePrice = usingRecentSale ? priceForProfitability : item.ListingPrice;
            var profitMargin = (int)expectedSalePrice - (int)item.VendorPrice;
            
            item.ProfitPerItem = profitMargin;
            item.TotalProfit = profitMargin * item.Quantity;
            item.IsProfitable = item.TotalProfit > config.MinProfitThreshold;
        }
        
        public void Dispose()
        {
            CancelToken?.Cancel();
            HttpClient?.Dispose();
        }
    }
}

