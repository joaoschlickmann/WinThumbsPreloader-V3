#nullable enable
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Windows.Forms;
using Microsoft.Win32;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    [SupportedOSPlatform("windows")]
    internal static class StartupAndProtectionService
    {
        public const int SagesetNumber = 100;
        private const string ThumbnailCacheKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache";
        private const string ThumbnailCacheWow64Key = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache";
        private const string RunKeyName = "WinThumbsPreloader";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        /// <summary>
        /// Ensures Windows Automatic Maintenance (SilentCleanup) does not wipe the thumbnail cache,
        /// even after Windows Feature Updates reset VolumeCaches registry keys.
        /// </summary>
        public static void EnsureThumbnailCacheProtection()
        {
            try
            {
                using RegistryKey? hkcuKey = Registry.CurrentUser.CreateSubKey(ThumbnailCacheKey, writable: true);
                if (hkcuKey != null && (hkcuKey.GetValue("Autorun") is not int hkcuVal || hkcuVal != 0))
                {
                    hkcuKey.SetValue("Autorun", 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // Ignore if restricted in sandboxed environment
            }

            EnsureLocalMachineAutorunDisabled(ThumbnailCacheKey);
            EnsureLocalMachineAutorunDisabled(ThumbnailCacheWow64Key);
            WindowsOptimizer.EnsureStartupOptimizations();
            SyncStartupIfEnabledForCurrentExecutable();

            if (CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
            {
                CacheInventory.RemoveLegacyIconCacheFilesFromBackup(currentBackupPath);
            }
        }

        private static void SyncStartupIfEnabledForCurrentExecutable()
        {
            try
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    exePath = Application.ExecutablePath;
                if (string.IsNullOrWhiteSpace(exePath) ||
                    !Path.GetFileName(exePath).Equals("WinThumbsPreloader.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                if (runKey == null)
                    return;

                if (Settings.Default.StartWithWindows)
                {
                    string expectedValue = $"\"{exePath}\" -startminimized";
                    if (!string.Equals(runKey.GetValue(RunKeyName) as string, expectedValue, StringComparison.OrdinalIgnoreCase))
                    {
                        runKey.SetValue(RunKeyName, expectedValue);
                    }
                    EnsureStartupApprovedInWindows();
                }
                else
                {
                    if (runKey.GetValue(RunKeyName) != null)
                    {
                        runKey.DeleteValue(RunKeyName, false);
                    }
                }
            }
            catch
            {
                // Ignore if registry access is restricted
            }
        }

        private static void EnsureStartupApprovedInWindows()
        {
            try
            {
                using RegistryKey? approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
                if (approvedKey == null)
                    return;

                if (approvedKey.GetValue(RunKeyName) is byte[] existingBytes &&
                    existingBytes.Length > 0 &&
                    existingBytes[0] != 2 &&
                    existingBytes[0] != 6)
                {
                    byte[] enabledBytes = new byte[12];
                    enabledBytes[0] = 2;
                    approvedKey.SetValue(RunKeyName, enabledBytes, RegistryValueKind.Binary);
                }
            }
            catch
            {
                // Ignore if StartupApproved registry key is not accessible
            }
        }

        private static void EnsureLocalMachineAutorunDisabled(string subKeyPath)
        {
            try
            {
                using (RegistryKey? readKey = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false))
                {
                    if (readKey == null || (readKey.GetValue("Autorun") is int currentVal && currentVal == 0))
                        return;
                }

                using (RegistryKey? writeKey = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: true))
                {
                    writeKey?.SetValue("Autorun", 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // Standard user without elevation cannot write to HKLM; HKCU and installer handle non-elevated cases
            }
        }

        internal static bool TryConfigureDiskCleanupSageset(out string errorMessage)
        {
            errorMessage = string.Empty;
            WriteLine("Configuring disk cleanup sageset...", LoggingFrequency.DebugLogging);
            try
            {
                using RegistryKey? regKey = Registry.LocalMachine.OpenSubKey(ThumbnailCacheKey, writable: true);
                if (regKey != null)
                {
                    WriteLine("ThumbnailCacheKey: " + ThumbnailCacheKey, LoggingFrequency.DebugLogging);
                    WriteLine("SagesetNumber: " + SagesetNumber, LoggingFrequency.DebugLogging);
                    regKey.SetValue($"StateFlags{SagesetNumber:D4}", 2, RegistryValueKind.DWord);
                    return true;
                }

                throw new Exception("Failed to open registry key.");
            }
            catch (Exception e)
            {
                errorMessage = "Failed to configure disk cleanup. Retry as Admin.";
                WriteLine("Failed to configure disk cleanup: " + e.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        public static bool SetStartup(bool startWithWindows)
        {
            using RegistryKey? runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            if (runKey == null)
            {
                WriteLine("Failed to open registry key for startup: " + RunKeyPath, LoggingFrequency.GUILogging);
                return false;
            }

            if (startWithWindows)
            {
                WriteLine("Setting startup", LoggingFrequency.DebugLogging);
                try
                {
                    string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                    string executablePath = $"\"{exePath}\" -startminimized";
                    WriteLine("Executable Path: " + executablePath, LoggingFrequency.DebugLogging);
                    runKey.SetValue(RunKeyName, executablePath);
                    EnsureStartupApprovedInWindows();
                    return true;
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to set startup: " + ex.Message, LoggingFrequency.GUILogging);
                    return false;
                }
            }

            WriteLine("Removing startup", LoggingFrequency.DebugLogging);
            try
            {
                runKey.DeleteValue(RunKeyName, false);
                return true;
            }
            catch (Exception ex)
            {
                WriteLine("Failed to remove startup: " + ex.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }
    }
}
