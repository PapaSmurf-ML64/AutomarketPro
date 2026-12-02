using System;
using System.Collections.Generic;
using Dalamud.Configuration;
using Dalamud.Plugin;

namespace AutomarketPro.Core
{
    [Serializable]
    public class Configuration : IPluginConfiguration
    {
        public int Version { get; set; } = 1;
        
        // Market settings
        public int UndercutAmount { get; set; } = 1;
        public int MinProfitThreshold { get; set; } = 100;
        public bool AutoUndercut { get; set; } = true;
        public int OutlierThresholdPercent { get; set; } = 50;
        
        // Automation settings
        public int ActionDelay { get; set; } = 300;
        public int RetainerDelay { get; set; } = 1200;
        public bool ListOnlyMode { get; set; } = false;
        public bool VendorOnlyMode { get; set; } = false;
        
        // Filter settings
        public bool SkipHQItems { get; set; } = false;
        public bool SkipCollectables { get; set; } = true;
        public bool SkipGear { get; set; } = false;
        
        // Scanning settings
        public bool DataCenterScan { get; set; } = false;
        
        // Listed item management settings
        public bool ManageListedItems { get; set; } = false;
        
        // Ignored items (item IDs that should be excluded from processing)
        public HashSet<uint> IgnoredItemIds { get; set; } = new HashSet<uint>();

        // Clear feature — retainer IDs to SKIP when clearing (opt-out, all cleared by default).
        // Keyed by ID so an exclusion follows the retainer when the retainer list is reordered.
        public HashSet<ulong> ClearExcludedRetainerIds { get; set; } = new HashSet<ulong>();

        // Old format: list positions. Kept only so existing configs load; converted to IDs by
        // MigrateClearExclusions the first time the retainers are known.
        public HashSet<int> ClearExcludedRetainers { get; set; } = new HashSet<int>();

        // Clear feature — when true, withdrawn items go to retainer's bag instead of player's inventory
        public bool ClearReturnToRetainerInventory { get; set; } = false;
        
        // Reprice settings
        public bool AutoRepriceEnabled { get; set; } = false;
        public int AutoRepriceMinDelayMinutes { get; set; } = 1;
        public int AutoRepriceMaxDelayMinutes { get; set; } = 5;

        // Debug settings
        public bool DebugLogsEnabled { get; set; } = false;
        
        [NonSerialized]
        public IDalamudPluginInterface? pluginInterface;

        public void Initialize(IDalamudPluginInterface pluginInterface)
        {
            this.pluginInterface = pluginInterface;
        }
        
        public void Save()
        {
            pluginInterface?.SavePluginConfig(this);
        }
        
        // Allowed ranges for the numeric settings: the UI clamps to these and Sanitize() enforces them
        // on load, so a hand-edited or old config can't feed a negative delay or undercut to automation.
        public static readonly (int Min, int Max) UndercutRange = (0, 10000);
        public static readonly (int Min, int Max) OutlierRange = (0, 100);
        public static readonly (int Min, int Max) MinProfitRange = (0, 100000);
        public static readonly (int Min, int Max) ActionDelayRange = (100, 5000);
        public static readonly (int Min, int Max) RetainerDelayRange = (500, 10000);
        public static readonly (int Min, int Max) RepriceDelayRange = (1, 60);

        /// <summary>Clamps every numeric setting into its allowed range. Returns true if anything changed.</summary>
        public bool Sanitize()
        {
            static int Clamp(int v, (int Min, int Max) r) => Math.Clamp(v, r.Min, r.Max);
            var before = (UndercutAmount, OutlierThresholdPercent, MinProfitThreshold, ActionDelay, RetainerDelay,
                          AutoRepriceMinDelayMinutes, AutoRepriceMaxDelayMinutes, ListOnlyMode, VendorOnlyMode);
            UndercutAmount = Clamp(UndercutAmount, UndercutRange);
            OutlierThresholdPercent = Clamp(OutlierThresholdPercent, OutlierRange);
            MinProfitThreshold = Clamp(MinProfitThreshold, MinProfitRange);
            ActionDelay = Clamp(ActionDelay, ActionDelayRange);
            RetainerDelay = Clamp(RetainerDelay, RetainerDelayRange);
            AutoRepriceMinDelayMinutes = Clamp(AutoRepriceMinDelayMinutes, RepriceDelayRange);
            AutoRepriceMaxDelayMinutes = Clamp(AutoRepriceMaxDelayMinutes, RepriceDelayRange);
            if (AutoRepriceMaxDelayMinutes < AutoRepriceMinDelayMinutes)
                AutoRepriceMaxDelayMinutes = AutoRepriceMinDelayMinutes;
            if (ListOnlyMode && VendorOnlyMode)
                VendorOnlyMode = false; // mutually exclusive
            var after = (UndercutAmount, OutlierThresholdPercent, MinProfitThreshold, ActionDelay, RetainerDelay,
                         AutoRepriceMinDelayMinutes, AutoRepriceMaxDelayMinutes, ListOnlyMode, VendorOnlyMode);
            return before != after;
        }

        /// <summary>
        /// Converts old position-based clear exclusions to retainer IDs, using the retainers' current
        /// list order. Returns true if anything was converted (the caller saves).
        /// </summary>
        public bool MigrateClearExclusions(IReadOnlyList<ulong> retainerIdsInListOrder)
        {
            if (ClearExcludedRetainers.Count == 0 || retainerIdsInListOrder.Count == 0)
                return false;
            foreach (var index in ClearExcludedRetainers)
                if (index >= 0 && index < retainerIdsInListOrder.Count)
                    ClearExcludedRetainerIds.Add(retainerIdsInListOrder[index]);
            ClearExcludedRetainers.Clear();
            return true;
        }

        public void ResetToDefaults()
        {
            UndercutAmount = 1;
            MinProfitThreshold = 100;
            AutoUndercut = true;
            OutlierThresholdPercent = 50;
            ActionDelay = 300;
            RetainerDelay = 1200;
            ListOnlyMode = false;
            VendorOnlyMode = false;
            SkipHQItems = false;
            SkipCollectables = true;
            SkipGear = false;
            DataCenterScan = false;
            ManageListedItems = false;
            AutoRepriceEnabled = false;
            AutoRepriceMinDelayMinutes = 1;
            AutoRepriceMaxDelayMinutes = 5;
            DebugLogsEnabled = false;
            ClearReturnToRetainerInventory = false;
            ClearExcludedRetainers.Clear();
            ClearExcludedRetainerIds.Clear();
            // IgnoredItemIds is deliberately kept: it's the user's item list, not a setting
        }
    }
}

