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
    /// <summary>
    /// Retainer market automation. This file holds shared state and game/UI helpers; the work is split across
    /// ItemListing.Selling (list and vendor inventory items), ItemListing.Pricing (the RetainerSell price window
    /// and Compare Prices) and ItemListing.Listings (reprice and withdraw existing listings).
    /// </summary>
    public partial class ItemListing : AutomationBase
    {
        // Pause hook (set by RetainerAutomation). Awaited between listings so Pause works in reprice and clear.
        public Func<CancellationToken, Task>? WaitIfPaused { get; set; }

        // Tracks listings made this retainer session. Set to the retainer's initial listing count
        // by RetainerAutomation before listing begins, then incremented per successful batch here.
        // Game memory (MarketItemCount) does not update mid-session, so we must track locally.
        public int SessionListingCount { get; set; } = 0;

        public ItemListing(AutomarketPro.AutomarketProPlugin plugin) : base(plugin) { }

        // Game-memory accessors: framework thread only (call inside RunOnFrameworkThreadAsync)

        private unsafe InventoryManager* GetInventoryManagerSafe()
        {
            AssertFrameworkThread(nameof(GetInventoryManagerSafe));
            return InventoryManager.Instance();
        }

        private unsafe AgentInventoryContext* GetAgentInventoryContextSafe()
        {
            AssertFrameworkThread(nameof(GetAgentInventoryContextSafe));
            return AgentInventoryContext.Instance();
        }

        private unsafe FFXIVClientStructs.FFXIV.Client.Game.InventoryContainer* GetInventoryContainerSafe(InventoryType inventoryType)
        {
            var inventoryManager = GetInventoryManagerSafe();
            return inventoryManager == null ? null : inventoryManager->GetInventoryContainer(inventoryType);
        }

        private unsafe FFXIVClientStructs.FFXIV.Client.Game.InventoryItem* GetInventorySlotSafe(InventoryType inventoryType, int slot)
        {
            var container = GetInventoryContainerSafe(inventoryType);
            if (container == null || slot < 0 || slot >= container->Size) return null;
            return container->GetInventorySlot(slot);
        }

        /// <summary>
        /// Returns the quantity of <paramref name="itemId"/> in the given slot (0 if empty or a different item).
        /// Reads on the framework thread.
        /// </summary>
        private Task<int> GetSlotQuantityAsync(uint itemId, bool isHQ, InventoryType inventoryType, int slot)
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    var slotItem = GetInventorySlotSafe(inventoryType, slot);
                    return slotItem != null && slotItem->ItemId == itemId && IsHQ(slotItem) == isHQ ? (int)slotItem->Quantity : 0;
                }
            }, 0);
        }

        private Task<(InventoryType type, int slot)> FindNextStackOfItemAsync(ScannedItem item, InventoryType afterType, int afterSlot)
            => RunOnFrameworkThreadAsync(() => FindNextStackOfItem(item, afterType, afterSlot), (InventoryType.Inventory1, -1));

        /// <summary>
        /// Returns true if the named addon exists, is ready and visible. Checked on the framework thread.
        /// </summary>
        private Task<bool> IsAddonVisibleAsync(string addonName, bool requireVisible = true)
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    return TryGetReadyAddon(addonName, out _, requireVisible);
                }
            }, false);
        }

        /// <summary>
        /// Polls (on the framework thread) until the named addon is ready and visible.
        /// </summary>
        private async Task<bool> WaitForAddonAsync(string addonName, int attempts, int delayMs, CancellationToken token, bool requireVisible = true)
        {
            for (int i = 0; i < attempts && !token.IsCancellationRequested; i++)
            {
                await Task.Delay(delayMs, token);
                if (await IsAddonVisibleAsync(addonName, requireVisible)) return true;
            }
            return false;
        }

        /// <summary>
        /// Closes the named addon if it is open. Returns true if it was closed. Runs on the framework thread.
        /// </summary>
        private Task<bool> CloseAddonIfOpenAsync(string addonName, bool requireReady = false)
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    AtkUnitBase* addon;
                    bool found = requireReady
                        ? TryGetReadyAddon(addonName, out addon)
                        : ECommons.GenericHelpers.TryGetAddonByName(addonName, out addon) && addon != null;
                    if (!found) return false;
                    addon->Close(true);
                    return true;
                }
            }, false);
        }

        /// <summary>
        /// Clicks "Yes" on a visible SelectYesno dialog. Returns true if one was clicked. Runs on the framework thread.
        /// </summary>
        private Task<bool> ClickSelectYesnoIfVisibleAsync()
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (TryGetReadyAddon("SelectYesno", out var yesnoAddon, requireVisible: true))
                    {
                        ECommons.Automation.Callback.Fire(yesnoAddon, true, 0);
                        return true;
                    }
                    return false;
                }
            }, false);
        }

        /// <summary>
        /// Reads the market listing count for the retainer at RetainerList position <paramref name="retainerIndex"/>.
        /// </summary>
        private Task<int> ReadRetainerMarketItemCountAsync(int retainerIndex)
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    var retainer = GetRetainerByDisplayIndex(retainerIndex);
                    return retainer == null ? 0 : (int)retainer->MarketItemCount;
                }
            }, 0);
        }

        
        /// <summary>
        /// Closes the context menu if one is open and ready. Returns true if it was closed.
        /// </summary>
        private Task<bool> CloseExistingContextMenu()
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon("ContextMenu", out var menu)) return false;
                    menu->Close(true);
                    return true;
                }
            }, false);
        }

        /// <summary>
        /// True when the retainer's sell list or sell window is open, i.e. inventory context menus will
        /// offer the retainer actions.
        /// </summary>
        private Task<bool> IsRetainerUIReady()
        {
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    return TryGetReadyAddon("RetainerSellList", out _, requireVisible: true)
                        || TryGetReadyAddon("RetainerSell", out _, requireVisible: true);
                }
            }, false);
        }

        private static readonly InventoryType[] PlayerInventories =
        {
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4,
        };

        /// <summary>
        /// Finds a stack of <paramref name="itemId"/> in the player's bags, in bag order. With
        /// <paramref name="afterType"/> set, only slots after (afterType, afterSlot) are searched.
        /// Returns slot -1 if none. Framework thread only.
        /// </summary>
        private static unsafe bool IsHQ(FFXIVClientStructs.FFXIV.Client.Game.InventoryItem* slotItem)
            => slotItem->Flags.HasFlag(FFXIVClientStructs.FFXIV.Client.Game.InventoryItem.ItemFlags.HighQuality);

        private unsafe (InventoryType type, int slot) FindStackOfItem(uint itemId, bool isHQ, InventoryType? afterType = null, int afterSlot = -1)
        {
            bool searching = afterType == null;
            foreach (var type in PlayerInventories)
            {
                int startSlot = 0;
                if (!searching)
                {
                    if (type != afterType) continue; // haven't reached the starting bag yet
                    searching = true;
                    startSlot = afterSlot + 1;
                }

                var container = GetInventoryContainerSafe(type);
                if (container == null) continue;

                for (int slot = startSlot; slot < container->Size; slot++)
                {
                    var slotItem = container->GetInventorySlot(slot);
                    if (slotItem != null && slotItem->ItemId == itemId && slotItem->Quantity > 0 && IsHQ(slotItem) == isHQ)
                        return (type, slot);
                }
            }
            return (InventoryType.Inventory1, -1);
        }

        private unsafe (InventoryType type, int slot) FindNextStackOfItem(ScannedItem item, InventoryType afterType, int afterSlot)
            => FindStackOfItem(item.ItemId, item.IsHQ, afterType, afterSlot);

        /// <summary>
        /// Finds a named entry in the current context menu, verifies the retainer UI is ready, and fires it.
        /// </summary>
        private async Task<bool> ClickNamedContextMenuEntry(
            string primaryText,
            string[] fallbackTexts,
            uint addonSheetRow,
            CancellationToken token)
        {
            try
            {
                if (!await IsRetainerUIReady())
                {
                    LogError?.Invoke($"[AutoMarket] Retainer UI not ready when clicking '{primaryText}'", null);
                    return false;
                }

                string localizedText = GetAddonText(addonSheetRow, primaryText);
                bool clicked = await ClickContextMenuEntryAsync(primaryText, text =>
                    text.Equals(localizedText, StringComparison.OrdinalIgnoreCase)
                    || text.Equals(primaryText, StringComparison.OrdinalIgnoreCase)
                    || fallbackTexts.Any(f => text.Contains(f, StringComparison.OrdinalIgnoreCase)), token);
                if (!clicked) return false;

                await Task.Delay(198, token);
                return true;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error clicking '{primaryText}': {ex.Message}", null);
                return false;
            }
        }

        
        public async Task<bool> CloseRetainerWindow(bool weVendored, CancellationToken token)
        {
            try
            {
                // Cancel RetainerSell if open (framework thread)
                bool cancelledSell = await RunOnFrameworkThreadAsync(() =>
                {
                    unsafe
                    {
                        if (ECommons.GenericHelpers.TryGetAddonByName("RetainerSell", out AtkUnitBase* sellAddon) && sellAddon != null)
                        {
                            new ECommons.UIHelpers.AddonMasterImplementations.AddonMaster.RetainerSell((nint)sellAddon).Cancel();
                            return true;
                        }
                        return false;
                    }
                }, false);
                if (cancelledSell)
                    await Task.Delay(550, token);
                
                // Close SelectString if still open
                if (await CloseAddonIfOpenAsync("SelectString"))
                    await Task.Delay(550, token);
                
                // Handle confirmation dialog that appears when leaving retainer after vendoring
                if (weVendored)
                    await HandleRetainerLeaveConfirmation(token);
                
                return true;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error closing retainer window: {ex.Message}", ex);
                return false;
            }
        }

        
        /// <summary>
        /// Closes the retainer UI windows to return to RetainerList (retainer selection).
        /// Closes RetainerSellList and SelectString, but keeps RetainerList open for next retainer selection.
        /// </summary>
        public async Task<bool> CloseRetainerList(bool weVendored, CancellationToken token)
        {
            try
            {
                // Close RetainerSellList (the inventory/market board view)
                if (await CloseAddonIfOpenAsync("RetainerSellList"))
                    await Task.Delay(550, token);
                
                // Close SelectString if it's still open
                if (await CloseAddonIfOpenAsync("SelectString"))
                    await Task.Delay(550, token);
                
                // Handle confirmation dialog that appears when leaving retainer after vendoring
                if (weVendored)
                    await HandleRetainerLeaveConfirmation(token);
                
                // Wait for RetainerList to be ready again (needed to select the next retainer)
                if (!await IsAddonVisibleAsync("RetainerList", requireVisible: false))
                    await WaitForAddonAsync("RetainerList", 30, 66, token, requireVisible: false);
                
                return true;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error closing retainer windows: {ex.Message}", ex);
                return false;
            }
        }

        
        /// <summary>
        /// Handles the confirmation dialog that appears when leaving a retainer after vendoring items.
        /// The dialog says "Your retainer will be unable to process item buyback..." and requires clicking "Yes".
        /// </summary>
        private async Task<bool> HandleRetainerLeaveConfirmation(CancellationToken token)
        {
            try
            {
                // Wait a bit for the dialog to appear after closing the retainer window
                await Task.Delay(330, token);
                
                bool confirmationClicked = false;
                
                // Wait for the dialog to appear (up to ~1.3 seconds)
                for (int attempts = 0; attempts < 20 && !confirmationClicked; attempts++)
                {
                    await Task.Delay(66, token);
                    confirmationClicked = await ClickSelectYesnoIfVisibleAsync();
                }
                
                if (confirmationClicked)
                {
                    await Task.Delay(330, token); // Wait for dialog to close
                    Log?.Invoke("[AutoMarket] Confirmed leaving retainer");
                }
                
                return confirmationClicked;
            }
            catch (Exception ex)
            {
                LogError?.Invoke($"[AutoMarket] Error handling retainer leave confirmation: {ex.Message}", ex);
                return false;
            }
        }

        
        private string GetAddonText(uint row, string fallback)
        {
            var sheet = Plugin.DataManager?.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
            if (sheet == null || !sheet.TryGetRow(row, out var addonRow)) return fallback;
            var text = addonRow.Text.ToString();
            return string.IsNullOrEmpty(text) ? fallback : text;
        }

        
        /// <summary>
        /// Snapshot of the open ContextMenu's entries, read on the framework thread.
        /// Returns null while the menu is not open/ready.
        /// </summary>
        private Task<List<(int Index, bool Enabled, string Text)>?> ReadContextMenuEntriesAsync()
        {
            return RunOnFrameworkThreadAsync<List<(int Index, bool Enabled, string Text)>?>(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon("ContextMenu", out var addon))
                        return null;

                    var menu = new ECommons.UIHelpers.AddonMasterImplementations.AddonMaster.ContextMenu((nint)addon);
                    var entries = menu.Entries;
                    if (entries == null) return null;

                    var result = new List<(int, bool, string)>(entries.Length);
                    foreach (var entry in entries)
                    {
                        // Skip an entry whose text node can't be read rather than failing the whole menu
                        try { result.Add((entry.Index, entry.Enabled, entry.Text ?? string.Empty)); }
                        catch (Exception) { }
                    }
                    return result;
                }
            }, null);
        }

        
        /// <summary>
        /// Waits for the context menu, finds the first enabled entry matching <paramref name="matches"/>, and fires it.
        /// All addon access happens on the framework thread.
        /// </summary>
        private async Task<bool> ClickContextMenuEntryAsync(string label, Func<string, bool> matches, CancellationToken token)
        {
            List<(int Index, bool Enabled, string Text)>? entries = null;
            for (int attempts = 0; attempts < 30 && !token.IsCancellationRequested; attempts++)
            {
                await Task.Delay(66, token);
                entries = await ReadContextMenuEntriesAsync();
                if (entries != null) break;
            }

            if (entries == null)
            {
                LogError?.Invoke($"[AutoMarket] Context menu not found when clicking '{label}'", null);
                return false;
            }

            int foundIndex = -1;
            foreach (var entry in entries)
            {
                if (entry.Enabled && !string.IsNullOrEmpty(entry.Text) && matches(entry.Text))
                {
                    foundIndex = entry.Index;
                    break;
                }
            }

            if (foundIndex < 0)
            {
                LogError?.Invoke($"[AutoMarket] Could not find '{label}' in context menu", null);
                return false;
            }

            if (!await FireContextMenuEntry(foundIndex))
            {
                LogError?.Invoke($"[AutoMarket] Failed to fire context menu for '{label}'", null);
                return false;
            }
            return true;
        }

        /// <summary>
        /// Fires the context menu callback for the entry at the given index.
        /// Runs on the framework thread — game UI calls must never happen on the task thread.
        /// </summary>
        private Task<bool> FireContextMenuEntry(int entryIndex)
        {
            var capturedIndex = entryIndex;
            return RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon("ContextMenu", out var atk))
                        return false;
                    // Heap-allocated to avoid stackalloc lifetime issues across thread boundary
                    var values = new AtkValue[3];
                    values[0] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    values[1] = new AtkValue { Type = AtkValueType.Int, Int = capturedIndex };
                    values[2] = new AtkValue { Type = AtkValueType.Int, Int = 0 };
                    fixed (AtkValue* valuesPtr = values)
                    {
                        atk->FireCallback(3, valuesPtr, true);
                    }
                    return true;
                }
            });
        }

        private static readonly InventoryType[] RetainerBags =
        {
            InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
            InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
            InventoryType.RetainerPage7,
        };

        /// <summary>Counts empty slots across the given containers. Framework thread only.</summary>
        private unsafe int CountFreeSlots(InventoryType[] containers)
        {
            int free = 0;
            foreach (var type in containers)
            {
                var container = GetInventoryContainerSafe(type);
                if (container == null) continue;
                for (int i = 0; i < container->Size; i++)
                {
                    var slot = container->GetInventorySlot(i);
                    if (slot == null || slot->ItemId == 0) free++;
                }
            }
            return free;
        }
    }
}
