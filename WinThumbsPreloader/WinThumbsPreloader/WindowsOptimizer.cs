#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;

namespace WinThumbsPreloader
{
    /// <summary>
    /// Centralized Windows OS &amp; Explorer optimization engine for WinThumbsPreloader.
    /// Manages Thumbnail Cache protection, SMB/Network thumbnail policies, Explorer ShellBag/IconCache
    /// performance tuning, Portable Context Menu registration, and UAC-aware hybrid elevation.
    /// </summary>
    public static partial class WindowsOptimizer
    {
        private sealed record RegistryValueRule(
            RegistryHiveTarget Hive, string SubKey, string ValueName, RegistryValueKind Kind,
            object? EnabledValue, object? DisabledValue = null);

        private const string ThumbnailCacheVolumeKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache";
        private const string ExplorerAdvancedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        private const string ExplorerCurrentVersionKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer";
        private const string PoliciesExplorerKey = @"Software\Policies\Microsoft\Windows\Explorer";
        private const string CurrentVersionPoliciesExplorerKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        private const string AllFoldersShellBagKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\Bags\AllFolders\Shell";
        private const string BagMruDefaultKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell";

        private static readonly string[] ContextMenuTargetClasses =
        [
            @"Software\Classes\Directory\shell\WinThumbsPreloader",
            @"Software\Classes\Directory\Background\shell\WinThumbsPreloader",
            @"Software\Classes\Drive\shell\WinThumbsPreloader"
        ];

        private static readonly RegistryValueRule[] NetworkThumbsRules =
        [
            new(RegistryHiveTarget.User, PoliciesExplorerKey, "DisableThumbsDBOnNetworkFolders", RegistryValueKind.DWord, 1),
            new(RegistryHiveTarget.User, ExplorerAdvancedKey, "DisableThumbsDBOnNetworkFolders", RegistryValueKind.DWord, 1),
            new(RegistryHiveTarget.Machine, PoliciesExplorerKey, "DisableThumbsDBOnNetworkFolders", RegistryValueKind.DWord, 1)
        ];

        private static readonly RegistryValueRule[] ForceThumbnailPreviewRules =
        [
            new(RegistryHiveTarget.User, ExplorerAdvancedKey, "IconsOnly", RegistryValueKind.DWord, 0),
            new(RegistryHiveTarget.User, CurrentVersionPoliciesExplorerKey, "DisableThumbnailCache", RegistryValueKind.DWord, 0),
            new(RegistryHiveTarget.User, CurrentVersionPoliciesExplorerKey, "NoThumbnailCache", RegistryValueKind.DWord, 0),
            new(RegistryHiveTarget.User, CurrentVersionPoliciesExplorerKey, "DisableThumbnails", RegistryValueKind.DWord, 0),
            new(RegistryHiveTarget.User, PoliciesExplorerKey, "DisableThumbnailCache", RegistryValueKind.DWord, 0),
            new(RegistryHiveTarget.User, PoliciesExplorerKey, "NoThumbnailCache", RegistryValueKind.DWord, 0)
        ];

        private static readonly RegistryValueRule[] FolderDiscoveryRules =
        [
            new(RegistryHiveTarget.User, AllFoldersShellBagKey, "FolderType", RegistryValueKind.String, "NotSpecified")
        ];

        private static readonly RegistryValueRule[] BagMruRules =
        [
            new(RegistryHiveTarget.User, BagMruDefaultKey, "BagMRU Size", RegistryValueKind.DWord, 20000),
            new(RegistryHiveTarget.User, @"Software\Microsoft\Windows\Shell", "BagMRU Size", RegistryValueKind.DWord, 20000),
            new(RegistryHiveTarget.User, @"Software\Microsoft\Windows\ShellNoRoam", "BagMRU Size", RegistryValueKind.DWord, 20000)
        ];

        private static readonly RegistryValueRule[][] AllUserToggleRuleGroups =
            [NetworkThumbsRules, ForceThumbnailPreviewRules, FolderDiscoveryRules, BagMruRules];

        public static bool IsCurrentProcessElevated() =>
            global::WinThumbsPreloader.RegistryHiveScope.IsCurrentProcessElevated();

        /// <summary>
        /// Called at application startup to enforce user-configured Windows optimizations
        /// and legacy backup sanitization without prompting for UAC.
        /// </summary>
        public static void EnsureStartupOptimizations(global::WinThumbsPreloader.RegistryHiveScope? scope = null)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            try
            {
                OptimizationProfile profile = OptimizationProfile.LoadFromSettings();
                if (profile.EnforceOnStartup)
                    ApplyOptimizations(profile, activeScope, broadcastShellChange: false);
                else if (profile.PreventThumbCacheCleanup)
                    ApplyAcrossUserAndMachine(activeScope, ThumbnailCacheVolumeKey, "Autorun", RegistryValueKind.DWord, 0, 0, out _, out _);
            }
            catch { }
        }

        /// <summary>
        /// Inspects the live Windows Registry and Scheduled Task state to report which optimizations
        /// are active, partially active (HKCU only), or at Windows defaults.
        /// </summary>
        public static WindowsOptimizationStatusReport InspectSystemState(global::WinThumbsPreloader.RegistryHiveScope? scope = null)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;

            bool userAutorunDisabled = activeScope.ReadDword(RegistryHiveTarget.User, ThumbnailCacheVolumeKey, "Autorun") == 0;
            bool machineAutorunDisabled = activeScope.ReadDword(RegistryHiveTarget.Machine, ThumbnailCacheVolumeKey, "Autorun") == 0;
            bool hasUserFlags = activeScope.HasNonZeroDwordPrefix(RegistryHiveTarget.User, ThumbnailCacheVolumeKey, "StateFlags");
            bool hasMachineFlags = activeScope.HasNonZeroDwordPrefix(RegistryHiveTarget.Machine, ThumbnailCacheVolumeKey, "StateFlags")
                                || activeScope.HasNonZeroDwordPrefix(RegistryHiveTarget.MachineWow6432, ThumbnailCacheVolumeKey, "StateFlags");
            bool netThumbs = activeScope.ReadDword(RegistryHiveTarget.User, PoliciesExplorerKey, "DisableThumbsDBOnNetworkFolders") == 1
                          || activeScope.ReadDword(RegistryHiveTarget.User, ExplorerAdvancedKey, "DisableThumbsDBOnNetworkFolders") == 1;
            bool forcePreviews = activeScope.ReadDword(RegistryHiveTarget.User, ExplorerAdvancedKey, "IconsOnly") == 0
                              && activeScope.ReadDword(RegistryHiveTarget.User, CurrentVersionPoliciesExplorerKey, "DisableThumbnailCache") == 0;
            string? folderType = activeScope.ReadString(RegistryHiveTarget.User, AllFoldersShellBagKey, "FolderType");
            int? bagMruSize = activeScope.ReadDword(RegistryHiveTarget.User, BagMruDefaultKey, "BagMRU Size");
            int? machineIconCache = activeScope.ReadIntString(RegistryHiveTarget.Machine, ExplorerCurrentVersionKey, "Max Cached Icons");
            int? userIconCache = activeScope.ReadIntString(RegistryHiveTarget.User, ExplorerCurrentVersionKey, "Max Cached Icons");
            bool userMenu = activeScope.KeyExists(RegistryHiveTarget.User, ContextMenuTargetClasses[0]);
            bool machineMenu = activeScope.KeyExists(RegistryHiveTarget.Machine, ContextMenuTargetClasses[0]);

            return new WindowsOptimizationStatusReport
            {
                IsProcessElevated = activeScope.MachineWritable,
                PreventThumbCacheCleanup = ToState(userAutorunDisabled && machineAutorunDisabled, userAutorunDisabled || machineAutorunDisabled),
                ClearDiskCleanupFlags = ToState(!hasUserFlags && !hasMachineFlags, !hasUserFlags),
                DisableSilentCleanupTask = ToState(activeScope.QuerySilentCleanupDisabled()),
                DisableNetworkThumbsDb = ToState(netThumbs),
                ForceThumbnailPreviews = ToState(forcePreviews),
                DisableFolderTypeDiscovery = ToState(string.Equals(folderType, "NotSpecified", StringComparison.OrdinalIgnoreCase)),
                ExpandBagMruSize = ToState(bagMruSize.HasValue && bagMruSize.Value >= 10000),
                ExpandIconCache = ToState(machineIconCache >= 4096, userIconCache >= 4096),
                CurrentIconCacheSizeKb = machineIconCache ?? userIconCache ?? 500,
                ExplorerContextMenuRegistered = userMenu || machineMenu,
                ExplorerContextMenuSystemWide = machineMenu
            };
        }

        /// <summary>
        /// Applies the desired optimization profile to HKCU immediately and to HKLM/TaskScheduler
        /// when permissions allow. Returns whether elevation is needed for full coverage.
        /// </summary>
        public static ApplyOptimizationResult ApplyOptimizations(
            OptimizationProfile profile,
            global::WinThumbsPreloader.RegistryHiveScope? scope = null,
            bool broadcastShellChange = true)
        {
            ArgumentNullException.ThrowIfNull(profile);
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            var result = new ApplyOptimizationResult();

            ApplyAcrossUserAndMachine(
                activeScope, ThumbnailCacheVolumeKey, "Autorun", RegistryValueKind.DWord,
                profile.PreventThumbCacheCleanup ? 0 : null, profile.PreventThumbCacheCleanup ? 0 : 3,
                out bool userApplied, out bool machineApplied);
            if (userApplied) result.UserTweaksApplied++;
            if (machineApplied) result.MachineTweaksApplied++;
            if (profile.PreventThumbCacheCleanup && !machineApplied)
                result.RequiresElevationForFullCoverage = true;

            if (profile.ClearDiskCleanupFlags)
            {
                if (activeScope.ZeroDwordsByPrefix(RegistryHiveTarget.User, ThumbnailCacheVolumeKey, "StateFlags"))
                    result.UserTweaksApplied++;
                if (activeScope.ZeroDwordsByPrefix(RegistryHiveTarget.Machine, ThumbnailCacheVolumeKey, "StateFlags") ||
                    activeScope.ZeroDwordsByPrefix(RegistryHiveTarget.MachineWow6432, ThumbnailCacheVolumeKey, "StateFlags"))
                    result.MachineTweaksApplied++;
            }

            if (profile.DisableSilentCleanupTask)
            {
                if (activeScope.SetSilentCleanupDisabled(true))
                    result.MachineTweaksApplied++;
                else
                    result.RequiresElevationForFullCoverage = true;
            }
            else if (activeScope.MachineWritable && activeScope.QuerySilentCleanupDisabled())
            {
                activeScope.SetSilentCleanupDisabled(false);
            }

            bool[] toggleFlags =
                [profile.DisableNetworkThumbsDb, profile.ForceThumbnailPreviews, profile.DisableFolderTypeDiscovery, profile.ExpandBagMruSize];
            for (int i = 0; i < AllUserToggleRuleGroups.Length; i++)
            {
                ApplyRegistryRules(activeScope, toggleFlags[i], AllUserToggleRuleGroups[i]);
                result.UserTweaksApplied++;
            }

            object? iconSizeValue = profile.ExpandIconCache
                ? Math.Clamp(profile.IconCacheSizeKb, 1024, 65536).ToString() : null;
            ApplyAcrossUserAndMachine(
                activeScope, ExplorerCurrentVersionKey, "Max Cached Icons", RegistryValueKind.String,
                iconSizeValue, iconSizeValue, out bool iconUser, out bool iconMachine);
            if (iconUser) result.UserTweaksApplied++;
            if (iconMachine) result.MachineTweaksApplied++;
            if (profile.ExpandIconCache && !iconMachine)
                result.RequiresElevationForFullCoverage = true;

            if (broadcastShellChange)
                BroadcastShellSettingsChange();

            return result;
        }

        /// <summary>
        /// Reverts all optimization tweaks managed by WinThumbsPreloader back to standard Windows 10/11 defaults.
        /// </summary>
        public static void RestoreWindowsDefaults(global::WinThumbsPreloader.RegistryHiveScope? scope = null, bool broadcastShellChange = true)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            ApplyAcrossUserAndMachine(
                activeScope, ThumbnailCacheVolumeKey, "Autorun", RegistryValueKind.DWord, null, 3, out _, out _);

            try { activeScope.SetSilentCleanupDisabled(false); } catch { }

            foreach (RegistryValueRule[] ruleGroup in AllUserToggleRuleGroups)
                ApplyRegistryRules(activeScope, enable: false, ruleGroup);

            ApplyAcrossUserAndMachine(
                activeScope, ExplorerCurrentVersionKey, "Max Cached Icons", RegistryValueKind.String, null, null, out _, out _);

            if (broadcastShellChange)
                BroadcastShellSettingsChange();
        }

        /// <summary>
        /// Registers the WinThumbsPreloader cascading context menu for Directories, Directory Backgrounds, and Drives.
        /// Works in both Portable mode (HKCU\Software\Classes) and Administrator mode (HKLM\Software\Classes).
        /// </summary>
        public static bool RegisterExplorerContextMenu(string? executablePath = null, global::WinThumbsPreloader.RegistryHiveScope? scope = null)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            string exePath = string.IsNullOrWhiteSpace(executablePath) ? Application.ExecutablePath : executablePath;

            bool anyRegistered = false;
            foreach (string classPath in ContextMenuTargetClasses)
            {
                if (WriteContextMenuTree(sub => activeScope.OpenUserKey(sub, writable: true), classPath, exePath))
                    anyRegistered = true;

                if (activeScope.MachineWritable &&
                    WriteContextMenuTree(sub => activeScope.OpenMachineKey(sub, writable: true), classPath, exePath))
                    anyRegistered = true;
            }

            if (anyRegistered && scope == null)
                BroadcastShellSettingsChange();

            return anyRegistered;
        }

        /// <summary>
        /// Removes the WinThumbsPreloader cascading context menu from both HKCU and HKLM Classes.
        /// </summary>
        public static bool UnregisterExplorerContextMenu(global::WinThumbsPreloader.RegistryHiveScope? scope = null)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            bool anyRemoved = false;

            foreach (string classPath in ContextMenuTargetClasses)
            {
                try { activeScope.DeleteUserSubKeyTree(classPath); anyRemoved = true; } catch { }
                if (activeScope.MachineWritable)
                {
                    try { activeScope.DeleteMachineSubKeyTree(classPath); anyRemoved = true; } catch { }
                }
            }

            if (anyRemoved && scope == null)
                BroadcastShellSettingsChange();

            return anyRemoved;
        }

        public static bool IsExplorerContextMenuRegistered(global::WinThumbsPreloader.RegistryHiveScope? scope = null)
        {
            global::WinThumbsPreloader.RegistryHiveScope activeScope = scope ?? RegistryHiveScope.SystemDefault;
            return activeScope.KeyExists(RegistryHiveTarget.User, ContextMenuTargetClasses[0]) ||
                   activeScope.KeyExists(RegistryHiveTarget.Machine, ContextMenuTargetClasses[0]);
        }

        /// <summary>
        /// Deletes only icon cache database files (iconcache_*.db and legacy IconCache.db) without touching
        /// any thumbcache_*.db files, then optionally invokes ie4uinit.exe to refresh Windows icons live.
        /// </summary>
        public static int ClearIconCacheFilesOnly(string? explorerCacheDirectory = null, bool invokeIe4uinit = true)
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string explorerDir = string.IsNullOrWhiteSpace(explorerCacheDirectory)
                ? Path.Combine(localAppData, "Microsoft", "Windows", "Explorer")
                : explorerCacheDirectory;

            if (PathSecurity.HasReparsePointOrJunctionInPath(explorerDir))
                return 0;

            int deletedCount = 0;
            if (Directory.Exists(explorerDir))
            {
                try
                {
                    foreach (string file in Directory.GetFiles(explorerDir, "iconcache_*.db", SearchOption.TopDirectoryOnly))
                    {
                        if (TryDeleteFileForce(file))
                            deletedCount++;
                    }
                }
                catch { }
            }

            try
            {
                DirectoryInfo? parent = Directory.GetParent(explorerDir)?.Parent?.Parent;
                string candidateRoot = (parent != null && Directory.Exists(parent.FullName)) ? parent.FullName : localAppData;
                if (!PathSecurity.HasReparsePointOrJunctionInPath(candidateRoot))
                {
                    string legacyIconCache = Path.Combine(candidateRoot, "IconCache.db");
                    if (File.Exists(legacyIconCache) && TryDeleteFileForce(legacyIconCache))
                        deletedCount++;
                }
            }
            catch { }

            if (invokeIe4uinit)
                TryRunIe4uinit();

            return deletedCount;
        }

        /// <summary>
        /// Cleanly restarts Windows Explorer so registry tweaks (ShellBags, IconCache, Policies) take immediate effect.
        /// </summary>
        public static bool RestartExplorerCleanly() =>
            WinThumbsPreloader.Services.ExplorerShellController.RestartExplorerCleanly();

        /// <summary>
        /// Spawns an elevated helper instance of WinThumbsPreloader with the specified CLI flag
        /// (e.g., "-apply-optimizations" or "-restore-defaults") to write HKLM and Scheduled Task settings.
        /// </summary>
        public static bool RunElevatedHelper(string cliFlag)
        {
            if (string.IsNullOrWhiteSpace(cliFlag))
                return false;

            string trimmedArgs = cliFlag.Trim();
            bool allowed = trimmedArgs.Equals("-restore-defaults", StringComparison.OrdinalIgnoreCase) ||
                           trimmedArgs.Equals("-apply-optimizations", StringComparison.OrdinalIgnoreCase) ||
                           trimmedArgs.StartsWith("-apply-optimizations ", StringComparison.OrdinalIgnoreCase) ||
                           trimmedArgs.Equals("-uninstall-codecs", StringComparison.OrdinalIgnoreCase) ||
                           trimmedArgs.StartsWith("-apply-codecs ", StringComparison.OrdinalIgnoreCase);

            if (!allowed || trimmedArgs.IndexOfAny(['"', '\'', '&', '|', ';', '\r', '\n']) >= 0)
                return false;

            try
            {
                using Process? proc = Process.Start(new ProcessStartInfo
                {
                    FileName = Application.ExecutablePath,
                    Arguments = trimmedArgs,
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });

                if (proc == null)
                    return false;

                proc.WaitForExit(15000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        public static void BroadcastShellSettingsChange() =>
            global::WinThumbsPreloader.RegistryHiveScope.BroadcastShellSettingsChange();

        private static OptimizationState ToState(bool optimized, bool partial = false) =>
            optimized ? OptimizationState.Optimized : (partial ? OptimizationState.PartiallyOptimized : OptimizationState.Default);

        private static bool TryWriteOrDeleteValue(
            global::WinThumbsPreloader.RegistryHiveScope scope, RegistryHiveTarget hive,
            string subKey, string valueName, object? value, RegistryValueKind kind)
        {
            try
            {
                using RegistryKey? key = scope.OpenTargetKey(hive, subKey, writable: true);
                if (key == null) return false;
                if (value != null) key.SetValue(valueName, value, kind);
                else key.DeleteValue(valueName, throwOnMissingValue: false);
                return true;
            }
            catch { return false; }
        }

        private static void ApplyRegistryRules(global::WinThumbsPreloader.RegistryHiveScope scope, bool enable, RegistryValueRule[] rules)
        {
            foreach (RegistryValueRule rule in rules)
                TryWriteOrDeleteValue(scope, rule.Hive, rule.SubKey, rule.ValueName, enable ? rule.EnabledValue : rule.DisabledValue, rule.Kind);
        }

        private static void ApplyAcrossUserAndMachine(
            global::WinThumbsPreloader.RegistryHiveScope scope, string subKey, string valueName,
            RegistryValueKind kind, object? userValue, object? machineValue,
            out bool userApplied, out bool machineApplied)
        {
            userApplied = TryWriteOrDeleteValue(scope, RegistryHiveTarget.User, subKey, valueName, userValue, kind);
            machineApplied = TryWriteOrDeleteValue(scope, RegistryHiveTarget.Machine, subKey, valueName, machineValue, kind);
            TryWriteOrDeleteValue(scope, RegistryHiveTarget.MachineWow6432, subKey, valueName, machineValue, kind);
        }

        private static bool WriteContextMenuTree(Func<string, RegistryKey?> updateKey, string baseMenuPath, string exePath)
        {
            try
            {
                using (var root = updateKey(baseMenuPath))
                {
                    if (root == null)
                        return false;

                    root.SetValue("MUIVerb", "WinThumbsPreloader", RegistryValueKind.String);
                    root.SetValue("Icon", $"\"{exePath}\"", RegistryValueKind.String);
                    root.SetValue("SubCommands", "", RegistryValueKind.String);
                }

                (string subKey, string title, string args)[] commands =
                [
                    ("command1", "Preload Thumbnails", $"\"{exePath}\" \"%V\""),
                    ("command2", "Preload Thumbnails (Bulk)", $"\"{exePath}\" -b"),
                    ("command3", "Preload Thumbnails Silently", $"\"{exePath}\" -s \"%V\""),
                    ("command4", "Preload Thumbnails Recursively", $"\"{exePath}\" -r \"%V\""),
                    ("command5", "Preload Thumbnails Recursively And Silently", $"\"{exePath}\" -r -s \"%V\"")
                ];

                foreach (var (subKey, title, args) in commands)
                {
                    string cmdRootPath = $@"{baseMenuPath}\shell\{subKey}";
                    using (var cmdKey = updateKey(cmdRootPath))
                        cmdKey?.SetValue("", title, RegistryValueKind.String);

                    using (var execKey = updateKey($@"{cmdRootPath}\command"))
                        execKey?.SetValue("", args, RegistryValueKind.String);
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool QuerySystemSilentCleanupTaskDisabled()
        {
            try
            {
                using var ts = new TaskService();
                using var task = ts.GetTask(@"\Microsoft\Windows\DiskCleanup\SilentCleanup");
                return task != null && !task.Enabled;
            }
            catch
            {
                return false;
            }
        }

        internal static bool SetSystemSilentCleanupTaskDisabled(bool disable)
        {
            if (!IsCurrentProcessElevated())
                return false;

            try
            {
                using var ts = new TaskService();
                using var task = ts.GetTask(@"\Microsoft\Windows\DiskCleanup\SilentCleanup");
                if (task == null)
                    return false;

                bool desiredEnabled = !disable;
                if (task.Enabled == desiredEnabled)
                    return true;

                task.Enabled = desiredEnabled;
                return task.Enabled == desiredEnabled;
            }
            catch
            {
                return false;
            }
        }

        private static void TryRunIe4uinit()
        {
            try
            {
                string ie4uinitPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "ie4uinit.exe");
                if (!File.Exists(ie4uinitPath))
                    return;

                using Process? p = Process.Start(new ProcessStartInfo
                {
                    FileName = ie4uinitPath,
                    Arguments = "-show",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
                p?.WaitForExit(3000);
            }
            catch { }
        }

        private static bool TryDeleteFileForce(string filePath)
        {
            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(filePath))
                    return false;

                File.SetAttributes(filePath, FileAttributes.Normal);
                File.Delete(filePath);
                return !File.Exists(filePath);
            }
            catch
            {
                return false;
            }
        }
    }
}
