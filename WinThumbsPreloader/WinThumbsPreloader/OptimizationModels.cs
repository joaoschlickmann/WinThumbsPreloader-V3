#nullable enable
using System;
using Microsoft.Win32;
using WinThumbsPreloader.Properties;

namespace WinThumbsPreloader
{
    public static partial class WindowsOptimizer
    {
        public enum OptimizationState
        {
            Default = 0,
            PartiallyOptimized = 1,
            Optimized = 2
        }

        public sealed class OptimizationProfile
        {
            public bool EnforceOnStartup { get; set; } = true;
            public bool PreventThumbCacheCleanup { get; set; } = true;
            public bool ClearDiskCleanupFlags { get; set; }
            public bool DisableSilentCleanupTask { get; set; }
            public bool DisableNetworkThumbsDb { get; set; }
            public bool ForceThumbnailPreviews { get; set; }
            public bool DisableFolderTypeDiscovery { get; set; }
            public bool ExpandBagMruSize { get; set; }
            public bool ExpandIconCache { get; set; }
            public int IconCacheSizeKb { get; set; } = 8192;

            public static OptimizationProfile CreateRecommended()
            {
                return new OptimizationProfile
                {
                    EnforceOnStartup = true,
                    PreventThumbCacheCleanup = true,
                    ClearDiskCleanupFlags = true,
                    DisableSilentCleanupTask = false,
                    DisableNetworkThumbsDb = true,
                    ForceThumbnailPreviews = true,
                    DisableFolderTypeDiscovery = true,
                    ExpandBagMruSize = true,
                    ExpandIconCache = true,
                    IconCacheSizeKb = 8192
                };
            }

            public static OptimizationProfile LoadFromSettings()
            {
                int sizeKb = Settings.Default.OptimizeIconCacheSizeKb;
                if (sizeKb < 1024)
                    sizeKb = 8192;

                return new OptimizationProfile
                {
                    EnforceOnStartup = Settings.Default.EnforceWindowsOptimizationsOnStartup,
                    PreventThumbCacheCleanup = Settings.Default.OptimizePreventThumbCacheCleanup,
                    ClearDiskCleanupFlags = Settings.Default.OptimizeClearDiskCleanupFlags,
                    DisableSilentCleanupTask = Settings.Default.OptimizeDisableSilentCleanupTask,
                    DisableNetworkThumbsDb = Settings.Default.OptimizeDisableNetworkThumbsDb,
                    ForceThumbnailPreviews = Settings.Default.OptimizeForceThumbnailPreviews,
                    DisableFolderTypeDiscovery = Settings.Default.OptimizeDisableFolderTypeDiscovery,
                    ExpandBagMruSize = Settings.Default.OptimizeExpandBagMruSize,
                    ExpandIconCache = Settings.Default.OptimizeExpandIconCache,
                    IconCacheSizeKb = sizeKb
                };
            }

            public void SaveToSettings()
            {
                Settings.Default.EnforceWindowsOptimizationsOnStartup = EnforceOnStartup;
                Settings.Default.OptimizePreventThumbCacheCleanup = PreventThumbCacheCleanup;
                Settings.Default.OptimizeClearDiskCleanupFlags = ClearDiskCleanupFlags;
                Settings.Default.OptimizeDisableSilentCleanupTask = DisableSilentCleanupTask;
                Settings.Default.OptimizeDisableNetworkThumbsDb = DisableNetworkThumbsDb;
                Settings.Default.OptimizeForceThumbnailPreviews = ForceThumbnailPreviews;
                Settings.Default.OptimizeDisableFolderTypeDiscovery = DisableFolderTypeDiscovery;
                Settings.Default.OptimizeExpandBagMruSize = ExpandBagMruSize;
                Settings.Default.OptimizeExpandIconCache = ExpandIconCache;
                Settings.Default.OptimizeIconCacheSizeKb = IconCacheSizeKb;
                Settings.Default.Save();
            }

            public int ToBitMask()
            {
                int mask = 0;
                if (EnforceOnStartup) mask |= 1 << 0;
                if (PreventThumbCacheCleanup) mask |= 1 << 1;
                if (ClearDiskCleanupFlags) mask |= 1 << 2;
                if (DisableSilentCleanupTask) mask |= 1 << 3;
                if (DisableNetworkThumbsDb) mask |= 1 << 4;
                if (ForceThumbnailPreviews) mask |= 1 << 5;
                if (DisableFolderTypeDiscovery) mask |= 1 << 6;
                if (ExpandBagMruSize) mask |= 1 << 7;
                if (ExpandIconCache) mask |= 1 << 8;
                return mask;
            }

            public static OptimizationProfile FromBitMask(int mask, int iconCacheSizeKb)
            {
                int clampedKb = iconCacheSizeKb <= 0
                    ? 8192
                    : Math.Clamp(iconCacheSizeKb, 1024, 65536);

                return new OptimizationProfile
                {
                    EnforceOnStartup = (mask & (1 << 0)) != 0,
                    PreventThumbCacheCleanup = (mask & (1 << 1)) != 0,
                    ClearDiskCleanupFlags = (mask & (1 << 2)) != 0,
                    DisableSilentCleanupTask = (mask & (1 << 3)) != 0,
                    DisableNetworkThumbsDb = (mask & (1 << 4)) != 0,
                    ForceThumbnailPreviews = (mask & (1 << 5)) != 0,
                    DisableFolderTypeDiscovery = (mask & (1 << 6)) != 0,
                    ExpandBagMruSize = (mask & (1 << 7)) != 0,
                    ExpandIconCache = (mask & (1 << 8)) != 0,
                    IconCacheSizeKb = clampedKb
                };
            }

            public string BuildElevatedCliArguments()
            {
                int clampedKb = Math.Clamp(IconCacheSizeKb < 1024 ? 8192 : IconCacheSizeKb, 1024, 65536);
                return $"-apply-optimizations -profile-mask:0x{ToBitMask():X4} -icon-cache-kb:{clampedKb}";
            }
        }

        public sealed class WindowsOptimizationStatusReport
        {
            public bool IsProcessElevated { get; init; }
            public OptimizationState PreventThumbCacheCleanup { get; init; }
            public OptimizationState ClearDiskCleanupFlags { get; init; }
            public OptimizationState DisableSilentCleanupTask { get; init; }
            public OptimizationState DisableNetworkThumbsDb { get; init; }
            public OptimizationState ForceThumbnailPreviews { get; init; }
            public OptimizationState DisableFolderTypeDiscovery { get; init; }
            public OptimizationState ExpandBagMruSize { get; init; }
            public OptimizationState ExpandIconCache { get; init; }
            public int CurrentIconCacheSizeKb { get; init; } = 500;
            public bool ExplorerContextMenuRegistered { get; init; }
            public bool ExplorerContextMenuSystemWide { get; init; }

            public bool NeedsElevationForProfile(OptimizationProfile profile)
            {
                if (profile == null)
                    return false;

                if (profile.PreventThumbCacheCleanup && PreventThumbCacheCleanup != OptimizationState.Optimized)
                    return true;
                if (profile.DisableSilentCleanupTask && DisableSilentCleanupTask != OptimizationState.Optimized)
                    return true;
                if (profile.ExpandIconCache && ExpandIconCache != OptimizationState.Optimized)
                    return true;

                return false;
            }
        }

        public sealed class ApplyOptimizationResult
        {
            public int UserTweaksApplied { get; set; }
            public int MachineTweaksApplied { get; set; }
            public bool RequiresElevationForFullCoverage { get; set; }
        }

        /// <summary>
        /// Backward-compatible nested wrapper around <see cref="WinThumbsPreloader.RegistryHiveScope"/>
        /// that wires TaskScheduler SilentCleanup callbacks for system-default calls.
        /// </summary>
        public sealed class RegistryHiveScope : global::WinThumbsPreloader.RegistryHiveScope
        {
            private RegistryHiveScope(
                global::WinThumbsPreloader.RegistryHiveScope template,
                Func<bool>? querySilentCleanupDisabled = null,
                Func<bool, bool>? setSilentCleanupDisabled = null)
                : base(template, querySilentCleanupDisabled, setSilentCleanupDisabled)
            {
            }

            public new static RegistryHiveScope SystemDefault => new(
                CreateSystemDefault(),
                QuerySystemSilentCleanupTaskDisabled,
                SetSystemSilentCleanupTaskDisabled);

            public new static RegistryHiveScope CreateIsolatedForTesting(
                RegistryKey rootKey,
                string baseSubKeyPath,
                bool simulateMachineWritable,
                Func<bool>? querySilentCleanupDisabled = null,
                Func<bool, bool>? setSilentCleanupDisabled = null) => new(
                    global::WinThumbsPreloader.RegistryHiveScope.CreateIsolatedForTesting(
                        rootKey,
                        baseSubKeyPath,
                        simulateMachineWritable,
                        querySilentCleanupDisabled,
                        setSilentCleanupDisabled));
        }
    }
}
