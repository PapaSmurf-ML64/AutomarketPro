using System;
using System.Threading.Tasks;

namespace AutomarketPro.Automation
{
    public abstract class AutomationBase
    {
        protected readonly AutomarketProPlugin Plugin;

        public Action<string>? Log { get; set; }
        public Action<string, Exception?>? LogError { get; set; }

        protected AutomationBase(AutomarketProPlugin plugin)
        {
            Plugin = plugin;
        }

        protected async Task<bool> RunOnFrameworkThreadAsync(Func<bool> action)
        {
            try
            {
                bool result = false;
                await Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    if (Plugin.IsDisposing) return; // plugin unloading: don't touch the game
                    try
                    {
                        result = action();
                    }
                    catch (Exception ex)
                    {
                        LogError?.Invoke("Error in UI operation", ex);
                        result = false;
                    }
                });
                return result;
            }
            catch (Exception ex)
            {
                LogError?.Invoke("Error running on framework thread", ex);
                return false;
            }
        }

        /// <summary>
        /// Runs a function on the framework thread and returns its value, or <paramref name="fallback"/>
        /// if it throws. Use this for every read of game memory or addons from async code.
        /// </summary>
        protected async Task<T> RunOnFrameworkThreadAsync<T>(Func<T> func, T fallback)
        {
            try
            {
                T result = fallback;
                await Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    if (Plugin.IsDisposing) return; // plugin unloading: don't touch the game
                    try
                    {
                        result = func();
                    }
                    catch (Exception ex)
                    {
                        LogError?.Invoke("Error in UI operation", ex);
                        result = fallback;
                    }
                });
                return result;
            }
            catch (Exception ex)
            {
                LogError?.Invoke("Error running on framework thread", ex);
                return fallback;
            }
        }

        /// <summary>
        /// Synchronous bridge for public sync APIs: runs inline when already on the framework thread,
        /// otherwise blocks the calling (non-framework) thread until the framework thread has run it.
        /// </summary>
        protected T RunOnFrameworkThreadSync<T>(Func<T> func, T fallback)
        {
            if (Plugin.IsDisposing)
                return fallback;
            try
            {
                if (Plugin.Framework.IsInFrameworkUpdateThread)
                    return func();
                return Plugin.Framework.RunOnFrameworkThread(func).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                LogError?.Invoke("Error running on framework thread", ex);
                return fallback;
            }
        }

        /// <summary>
        /// Gets an addon by name if it exists and is ready (and visible, if requested). Framework thread only.
        /// This is the one place the find / null-check / ready-check pattern lives.
        /// </summary>
        protected unsafe bool TryGetReadyAddon(string name, out FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* addon, bool requireVisible = false)
        {
            if (ECommons.GenericHelpers.TryGetAddonByName(name, out addon)
                && addon != null
                && ECommons.GenericHelpers.IsAddonReady(addon)
                && (!requireVisible || addon->IsVisible))
                return true;

            addon = null;
            return false;
        }

        /// <summary>
        /// Typed variant of <see cref="TryGetReadyAddon(string, out FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase*, bool)"/>
        /// for addon structs that begin with an AtkUnitBase (AddonRetainerSell, AddonContextMenu, ...).
        /// </summary>
        protected unsafe bool TryGetReadyAddon<T>(string name, out T* addon, bool requireVisible = false) where T : unmanaged
        {
            if (TryGetReadyAddon(name, out FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase* baseAddon, requireVisible))
            {
                addon = (T*)baseAddon;
                return true;
            }
            addon = null;
            return false;
        }

        /// <summary>
        /// Gets a retainer by its position in the RetainerList window (the order the player sees and the
        /// index the list's click callback uses). This is NOT the order of RetainerManager.Retainers: the
        /// game keeps a separate display order, so indexing the raw array can hit a different retainer.
        /// Returns null if there is no retainer at that position. Framework thread only.
        /// </summary>
        protected unsafe FFXIVClientStructs.FFXIV.Client.Game.RetainerManager.Retainer* GetRetainerByDisplayIndex(int displayIndex)
        {
            AssertFrameworkThread(nameof(GetRetainerByDisplayIndex));
            var retainerManager = FFXIVClientStructs.FFXIV.Client.Game.RetainerManager.Instance();
            if (retainerManager == null || displayIndex < 0)
                return null;
            var retainer = retainerManager->GetRetainerBySortedIndex((uint)displayIndex);
            return retainer != null && retainer->RetainerId != 0 ? retainer : null;
        }

        /// <summary>
        /// Logs (in debug mode) when game memory is touched off the framework thread, to catch regressions.
        /// </summary>
        protected void AssertFrameworkThread(string caller)
        {
            if (!Plugin.Framework.IsInFrameworkUpdateThread)
                LogError?.Invoke($"[AutoMarket] {caller} accessed game memory off the framework thread", null);
        }

        protected async Task RunOnFrameworkThreadAsync(Action action)
        {
            try
            {
                await Plugin.Framework.RunOnFrameworkThread(() =>
                {
                    if (Plugin.IsDisposing) return; // plugin unloading: don't touch the game
                    try
                    {
                        action();
                    }
                    catch (Exception ex)
                    {
                        LogError?.Invoke("Error in UI operation", ex);
                    }
                });
            }
            catch (Exception ex)
            {
                LogError?.Invoke("Error running on framework thread", ex);
            }
        }
    }
}
