using System;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Objects.Enums;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace AutomarketPro.Automation
{
    /// <summary>
    /// Opens the retainer list from a nearby summoning bell, and closes it when a cycle is done.
    /// </summary>
    public class SummoningBell : AutomationBase
    {
        // EObjName rows named "summoning bell" (city, inn, housing and apartment bells)
        private static readonly uint[] BellIds =
            { 2000072, 2000401, 2000403, 2000439, 2000441, 2000661, 2001271, 2001358, 2006565, 2010284 };

        // Interaction range in yalms, measured to the bell's centre
        private const float InteractRange = 4.5f;

        public SummoningBell(AutomarketProPlugin plugin) : base(plugin) { }

        private Task<bool> IsRetainerListOpenAsync()
            => RunOnFrameworkThreadAsync(() => { unsafe { return TryGetReadyAddon("RetainerList", out _); } }, false);

        /// <summary>
        /// Makes sure the retainer list is open: uses it if already open, otherwise interacts with a
        /// summoning bell in range. Returns false (after telling the player why) if that isn't possible.
        /// </summary>
        public async Task<bool> EnsureRetainerListOpen(CancellationToken token)
        {
            if (await IsRetainerListOpenAsync())
                return true;

            var (found, distance, interacted) = await RunOnFrameworkThreadAsync(InteractWithNearestBell, (false, 0f, false));
            if (!found)
            {
                Fail("No summoning bell nearby. Stand next to a summoning bell (or open it) and start again.");
                return false;
            }
            if (!interacted)
            {
                Fail($"The nearest summoning bell is {distance:0.0} yalms away. Move within {InteractRange:0.#} yalms and start again.");
                return false;
            }

            Log?.Invoke($"[AutoMarket] Opened summoning bell ({distance:0.0} yalms away), waiting for the retainer list");
            // Any Talk dialogue in between is advanced by the plugin's Tick handler
            for (int i = 0; i < 75 && !token.IsCancellationRequested; i++)
            {
                await Task.Delay(100, token);
                if (await IsRetainerListOpenAsync())
                {
                    await Task.Delay(300, token); // let the list finish populating
                    return true;
                }
            }

            token.ThrowIfCancellationRequested();
            Fail("The summoning bell didn't open the retainer list.");
            return false;
        }

        /// <summary>Closes the retainer list, returning the player to normal play. Run after a cycle completes.</summary>
        public async Task CloseRetainerList(CancellationToken token)
        {
            bool closed = await RunOnFrameworkThreadAsync(() =>
            {
                unsafe
                {
                    if (!TryGetReadyAddon("RetainerList", out var list)) return false;
                    list->Close(true);
                    return true;
                }
            }, false);
            if (closed)
            {
                Log?.Invoke("[AutoMarket] Closed the retainer list");
                await Task.Delay(300, token);
            }
        }

        /// <summary>Finds the closest bell and interacts with it if in range. Framework thread only.</summary>
        private (bool Found, float Distance, bool Interacted) InteractWithNearestBell()
        {
            AssertFrameworkThread(nameof(InteractWithNearestBell));
            var player = Svc.Objects.LocalPlayer;
            if (player == null)
                return (false, 0f, false);

            var bell = Svc.Objects
                .Where(o => (o.ObjectKind == ObjectKind.EventObj || o.ObjectKind == ObjectKind.HousingEventObject)
                            && (BellIds.Contains(o.BaseId) || o.Name.TextValue.Equals(BellName, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(o => Vector3.Distance(player.Position, o.Position))
                .FirstOrDefault();
            if (bell == null)
                return (false, 0f, false);

            float distance = Vector3.Distance(player.Position, bell.Position);
            if (distance > InteractRange)
                return (true, distance, false);

            unsafe
            {
                Svc.Targets.Target = bell;
                TargetSystem.Instance()->InteractWithObject((GameObjectStruct*)bell.Address, true);
            }
            return (true, distance, true);
        }

        // Localized bell name from the game data, for bells whose object id isn't in BellIds
        private string BellName =>
            Plugin.DataManager?.GetExcelSheet<Lumina.Excel.Sheets.EObjName>()?.TryGetRow(2000401, out var row) == true
                ? row.Singular.ToString() : "summoning bell";

        private void Fail(string message)
        {
            LogError?.Invoke($"[AutoMarket] {message}", null);
            Plugin.PrintChat($"[AutoMarket] {message}");
        }
    }
}
