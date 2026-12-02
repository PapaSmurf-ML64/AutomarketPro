using System;
using System.Collections.Generic;
using RetainerManager = FFXIVClientStructs.FFXIV.Client.Game.RetainerManager;

namespace AutomarketPro.Automation
{
    /// <summary>The player's retainers, read from RetainerManager.</summary>
    public static class GameRetainers
    {
        public readonly record struct Info(ulong Id, string Name);

        /// <summary>
        /// Retainers in RetainerList (display) order. Empty until the game has loaded retainer data,
        /// which happens the first time a summoning bell is used in a session. Framework thread only.
        /// </summary>
        public static unsafe List<Info> InDisplayOrder()
        {
            var list = new List<Info>();
            var manager = RetainerManager.Instance();
            if (manager == null) return list;
            for (uint i = 0; i < 10; i++)
            {
                var retainer = manager->GetRetainerBySortedIndex(i);
                if (retainer == null || retainer->RetainerId == 0) break;
                list.Add(new Info(retainer->RetainerId, retainer->NameString));
            }
            return list;
        }

        /// <summary>Names of the player's retainers, for recognising their own market listings. Framework thread only.</summary>
        public static HashSet<string> Names()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in InDisplayOrder())
                if (!string.IsNullOrEmpty(r.Name)) names.Add(r.Name);
            return names;
        }
    }
}
