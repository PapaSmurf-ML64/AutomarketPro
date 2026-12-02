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
    // The RetainerSell price window and Compare Prices, shared by listing and repricing
    public partial class ItemListing
    {
        /// <summary>Clicks "Compare Prices" in RetainerSell. Framework thread via RunOnFrameworkThreadAsync.</summary>
        private Task<bool> ClickComparePricesAsync()
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon("RetainerSell", out var retainerSell, requireVisible: true)) return false;
                    ECommons.Automation.Callback.Fire(retainerSell, true, 4);
                    return true;
                }
            }, false);
        }

        /// <summary>
        /// Opens Compare Prices for the item in the open RetainerSell window and returns the lowest
        /// (outlier-filtered) price, or 0 if none could be read after two attempts.
        /// </summary>
        private async Task<uint> ComparePricesAsync(bool? isHQ, CancellationToken token)
        {
            for (int attempt = 0; attempt < 2 && !token.IsCancellationRequested; attempt++)
            {
                if (attempt > 0)
                    await Task.Delay(198, token);

                // A stale ItemSearchResult from a previous item must be closed first
                if (await CloseAddonIfOpenAsync("ItemSearchResult", requireReady: true))
                    await Task.Delay(220, token);

                // Settle delay: firing Compare Prices while RetainerSell's text nodes are still
                // initialising crashes MacroDecoder.ReadExpression on the next render frame.
                await Task.Delay(66, token);

                if (!await ClickComparePricesAsync())
                {
                    LogError?.Invoke($"[AutoMarket] RetainerSell not ready for Compare Price attempt {attempt + 1}", null);
                    continue;
                }

                await Task.Delay(330, token);
                uint price = await GetLowestPriceFromComparePrices(isHQ, token);
                if (price > 0)
                    return price;
                if (lastCompareHadListings)
                    return 0; // listings loaded but none of this quality: retrying won't change that
            }
            return 0;
        }

        /// <summary>
        /// Sets price (and quantity, if more than 1) in the open RetainerSell window and confirms it.
        /// Returns false if the window or its fields aren't available.
        /// </summary>
        private Task<bool> ConfirmRetainerSellPriceAsync(uint price, int quantity)
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon<FFXIVClientStructs.FFXIV.Client.UI.AddonRetainerSell>("RetainerSell", out var retainerSell))
                    {
                        LogError?.Invoke("[AutoMarket] RetainerSell addon not found or not ready when trying to set price", null);
                        return false;
                    }

                    if (TryGetReadyAddon("ItemSearchResult", out var itemSearch))
                        itemSearch->Close(true);

                    if (retainerSell->AskingPrice == null || (quantity > 1 && retainerSell->Quantity == null))
                    {
                        LogError?.Invoke("[AutoMarket] RetainerSell price/quantity fields are null", null);
                        return false;
                    }

                    retainerSell->AskingPrice->SetValue((int)price);
                    if (quantity > 1)
                        retainerSell->Quantity->SetValue(quantity);

                    var ui = &retainerSell->AtkUnitBase;
                    ECommons.Automation.Callback.Fire(ui, true, 0);
                    ui->Close(true);
                    return true;
                }
            }, false);
        }

        
        // Set by GetLowestPriceFromComparePrices: true when the result window loaded (even if no listing matched)
        private bool lastCompareHadListings;

        /// <param name="isHQ">Only consider listings of this quality (null = all).</param>
        public async Task<uint> GetLowestPriceFromComparePrices(bool? isHQ, CancellationToken token)
        {
            Log?.Invoke("[AutoMarket] Waiting for ItemSearchResult window and prices...");

            // Give the game time to open ItemSearchResult and fully populate its text nodes before
            // we start reading them. Reading partially-initialised nodes can leave the SeString macro
            // state in a way that causes MacroDecoder.ReadExpression to crash on the next render frame.
            await Task.Delay(330, token);
            if (token.IsCancellationRequested) return 0;

            // Single polling loop: on each tick, jump to the framework thread and attempt to get the
            // addon + parse all prices in one atomic read. This avoids storing raw pointers across
            // awaits (which crash when the game frees the addon between iterations).
            List<uint>? parsedPrices = null;
            for (int attempts = 0; attempts < 80 && !token.IsCancellationRequested; attempts++)
            {
                await Task.Delay(66, token);
                if (token.IsCancellationRequested) break;

                List<uint>? frameResult = null;
                await RunOnFrameworkThreadAsync(() =>
                {
                    unsafe
                    {
                        try
                        {
                            if (!TryGetReadyAddon("ItemSearchResult", out var addon))
                                return;

                            ECommons.UIHelpers.AddonMasterImplementations.AddonMaster.ItemSearchResult? itemSearch;
                            try { itemSearch = new ECommons.UIHelpers.AddonMasterImplementations.AddonMaster.ItemSearchResult((nint)addon); }
                            catch { return; }

                            if (itemSearch?.Entries == null || itemSearch.Entries.Length == 0)
                                return;

                            Log?.Invoke($"[AutoMarket] ItemSearchResult has {itemSearch.Entries.Length} entries, parsing prices...");

                            var prices = new List<uint>();
                            int parsedAny = 0;
                            var ownRetainers = GameRetainers.Names();
                            for (int i = 0; i < itemSearch.Entries.Length; i++)
                            {
                                try
                                {
                                    var entry = itemSearch.Entries[i];
                                    var hqIcon = entry.HQImageNode;
                                    bool entryIsHQ = hqIcon != null && hqIcon->AtkResNode.IsVisible();
                                    AtkTextNode* priceTextNode = null;
                                    try { priceTextNode = entry.PriceTextNode; } catch { continue; }
                                    if (priceTextNode == null) continue;

                                    var nodeTextPtr = &priceTextNode->NodeText;
                                    if (nodeTextPtr == null) continue;

                                    var seString = ECommons.GenericHelpers.ReadSeString(nodeTextPtr);
                                    var priceText = seString.TextValue;
                                    if (string.IsNullOrEmpty(priceText)) continue;

                                    var cleanPrice = priceText.Replace(",", "").Replace(" ", "").Trim();
                                    var match = System.Text.RegularExpressions.Regex.Match(cleanPrice, @"(\d+)");
                                    if (match.Success && uint.TryParse(match.Groups[1].Value, out uint price))
                                    {
                                        parsedAny++;
                                        bool qualityMatches = isHQ == null || entryIsHQ == isHQ.Value;
                                        string seller = ReadRetainerName(entry);
                                        bool ours = seller.Length > 0 && ownRetainers.Contains(seller);
                                        string note = ours ? " - your listing, ignored" : qualityMatches ? "" : " - other quality, ignored";
                                        Log?.Invoke($"[AutoMarket]   Entry {i} price: {price:N0} gil{(entryIsHQ ? " (HQ)" : "")} [{seller}]{note}");
                                        if (qualityMatches && !ours)
                                            prices.Add(price);
                                    }
                                }
                                catch { }
                            }

                            // Once any entry has loaded, the result is final even if no listing has our
                            // quality - otherwise we'd poll until timeout.
                            if (parsedAny > 0)
                                frameResult = prices;
                        }
                        catch (Exception ex)
                        {
                            LogError?.Invoke($"[AutoMarket] Error reading ItemSearchResult prices: {ex.Message}", ex);
                        }
                    }
                });

                if (frameResult != null)
                {
                    parsedPrices = frameResult;
                    break;
                }
            }

            if (token.IsCancellationRequested) return 0;

            lastCompareHadListings = parsedPrices != null;

            if (parsedPrices == null)
            {
                LogError?.Invoke("[AutoMarket] ItemSearchResult did not appear or contained no parseable prices", null);
                return 0;
            }

            if (parsedPrices.Count == 0)
            {
                Log?.Invoke($"[AutoMarket] No other sellers' {(isHQ == true ? "HQ" : "NQ")} listings on the board to compare against");
                return 0;
            }

            uint lowestPrice = AutomarketPro.Core.PriceMath.LowestCompetitorPrice(
                parsedPrices, Plugin.Configuration.OutlierThresholdPercent, out bool skippedOutlier);
            if (skippedOutlier)
                Log?.Invoke($"[AutoMarket] Ignoring an outlier lowest price; using {lowestPrice:N0} gil");

            Log?.Invoke($"[AutoMarket] Found lowest price: {lowestPrice:N0} gil (parsed {parsedPrices.Count} entries)");
            return lowestPrice;
        }

        
        /// <summary>Retainer name shown on a Compare Prices row ("" if it can't be read). Framework thread only.</summary>
        private static unsafe string ReadRetainerName(ECommons.UIHelpers.AddonMasterImplementations.AddonMaster.ItemSearchResult.Entry entry)
        {
            try
            {
                var node = entry.RetainerTextNode;
                if (node == null) return "";
                return ECommons.GenericHelpers.ReadSeString(&node->NodeText).TextValue.Trim();
            }
            catch
            {
                return "";
            }
        }

        /// <summary>
        /// Closes ItemSearchResult and cancels the open RetainerSell window without changing the price.
        /// </summary>
        private async Task CancelRetainerSellAsync(CancellationToken token)
        {
            await RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (TryGetReadyAddon("ItemSearchResult", out var itemSearch))
                        itemSearch->Close(true);

                    if (TryGetReadyAddon("RetainerSell", out var retainerSell))
                    {
                        ECommons.Automation.Callback.Fire(retainerSell, true, 1);
                        retainerSell->Close(true);
                    }
                }
            });
            
            await Task.Delay(220, token);
        }

        
        /// <summary>
        /// Sets price in RetainerSell window (reused from existing listing logic).
        /// </summary>
        private async Task<bool> SetPriceInRetainerSell(uint price, int quantity, CancellationToken token)
        {
            if (!await WaitForAddonAsync("RetainerSell", 30, 66, token, requireVisible: false))
            {
                LogError?.Invoke("[AutoMarket] RetainerSell addon not found or not ready when trying to set price", null);
                return false;
            }

            if (!await ConfirmRetainerSellPriceAsync(price, quantity))
                return false;

            await Task.Delay(330, token);
            return true;
        }
    }
}
