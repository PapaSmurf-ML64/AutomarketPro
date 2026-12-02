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
                    try
                    {
                        result = action();
                    }
                    catch (System.AccessViolationException ex)
                    {
                        LogError?.Invoke("Access violation in UI operation", ex);
                        result = false;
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
                    try
                    {
                        result = func();
                    }
                    catch (System.AccessViolationException ex)
                    {
                        LogError?.Invoke("Access violation in UI operation", ex);
                        result = fallback;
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
                    try
                    {
                        action();
                    }
                    catch (System.AccessViolationException ex)
                    {
                        LogError?.Invoke("Access violation in UI operation", ex);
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
