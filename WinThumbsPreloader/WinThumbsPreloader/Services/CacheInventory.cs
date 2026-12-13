#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.Versioning;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    [SupportedOSPlatform("windows")]
    internal static class CacheInventory
    {
        // Soft ceiling per individual thumbcache_*.db file (~1.6 GB) to prevent hitting Windows' 32-bit offset limit (~2 GB)
        public const long SingleDbSoftLimitBytes = 1_600L * 1024 * 1024;

        private static readonly EnumerationOptions DbSizeEnumerationOptions = new()
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        internal static readonly string DefaultExplorerCacheDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\Windows\Explorer");

        internal static string? ExplorerCacheDirectoryOverride { get; set; }

        internal static string ExplorerCacheDirectory =>
            string.IsNullOrWhiteSpace(ExplorerCacheDirectoryOverride)
                ? DefaultExplorerCacheDirectory
                : ExplorerCacheDirectoryOverride;

        internal static bool IsThumbCacheDbFileName(ReadOnlySpan<char> fileName)
        {
            return fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) &&
                   fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
        }

        internal static void RemoveLegacyIconCacheFilesFromBackup(string backupDirectory)
        {
            if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
                return;

            try
            {
                string normalizedBackup = CacheBackupPathPolicy.NormalizeFolderPath(backupDirectory);
                string normalizedExplorer = CacheBackupPathPolicy.NormalizeFolderPath(DefaultExplorerCacheDirectory);
                if (string.Equals(normalizedBackup, normalizedExplorer, StringComparison.OrdinalIgnoreCase))
                    return;

                foreach (string iconCacheFile in Directory.EnumerateFiles(backupDirectory, "iconcache_*.db", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        File.Delete(iconCacheFile);
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Failed to delete legacy iconcache file from backup: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to enumerate legacy iconcache files in backup: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        internal static long SumDbFilesSize(string directoryPath, out long maxSingleDbBytes)
        {
            var sizes = new FileSystemEnumerable<long>(
                directoryPath,
                static (ref FileSystemEntry entry) => entry.Length,
                DbSizeEnumerationOptions)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && IsThumbCacheDbFileName(entry.FileName)
            };

            long total = 0;
            long maxSingle = 0;
            foreach (long len in sizes)
            {
                total += len;
                if (len > maxSingle)
                    maxSingle = len;
            }

            maxSingleDbBytes = maxSingle;
            return total;
        }

        public static void GetExplorerCacheStats(out long totalBytes, out long maxSingleDbBytes)
        {
            totalBytes = 0;
            maxSingleDbBytes = 0;
            try
            {
                totalBytes = SumDbFilesSize(ExplorerCacheDirectory, out maxSingleDbBytes);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get explorer cache stats: " + e.Message, LoggingFrequency.GUILogging);
            }
        }

        public static long GetExplorerDbFileSize(uint size)
        {
            return GetExplorerDbFileSizeByName(size.ToString());
        }

        internal static long GetExplorerDbFileSizeByName(string streamName)
        {
            if (string.IsNullOrWhiteSpace(streamName))
                return 0;

            try
            {
                string dbPath = Path.Combine(ExplorerCacheDirectory, $"thumbcache_{streamName}.db");
                var info = new FileInfo(dbPath);
                return info.Exists ? info.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static long ExplorerCacheSize()
        {
            long explorerCacheSize = 0;
            try
            {
                explorerCacheSize = SumDbFilesSize(ExplorerCacheDirectory, out _);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get explorer cache size: " + e.Message, LoggingFrequency.GUILogging);
            }
            return explorerCacheSize;
        }

        public static long? BackupCacheSizeNullable()
        {
            if (!CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
                return null;

            long backupCacheSize = 0;

            if (!Directory.Exists(currentBackupPath))
                return 0;

            try
            {
                backupCacheSize = SumDbFilesSize(currentBackupPath, out _);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get backup cache size: " + e.Message, LoggingFrequency.GUILogging);
            }

            return backupCacheSize;
        }

        public static long BackupCacheSize()
        {
            return BackupCacheSizeNullable() ?? 0;
        }

        internal static Dictionary<string, long> GetExplorerBucketSizesSinglePass(out long totalBytes)
        {
            var sizesByStream = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            totalBytes = 0;

            string targetDir = ExplorerCacheDirectory;
            if (string.IsNullOrWhiteSpace(targetDir) || !Directory.Exists(targetDir))
                return sizesByStream;

            try
            {
                var entries = new FileSystemEnumerable<(string Name, long Length)>(
                    targetDir,
                    static (ref FileSystemEntry entry) =>
                        (entry.FileName.ToString(), entry.Length),
                    DbSizeEnumerationOptions)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                        !entry.IsDirectory &&
                        (entry.Attributes & FileAttributes.ReparsePoint) == 0 &&
                        IsThumbCacheDbFileName(entry.FileName)
                };

                foreach (var (name, len) in entries)
                {
                    totalBytes += len;
                    const string prefix = "thumbcache_";
                    const string suffix = ".db";
                    if (name.Length > prefix.Length + suffix.Length &&
                        name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    {
                        string bucket = name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length);
                        sizesByStream[bucket] = len;
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to enumerate explorer cache buckets: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            return sizesByStream;
        }

        private static volatile bool _resetLogged = false;

        public static bool CompareThumbsCacheSize()
        {
            long? backupCacheSizeNullable = BackupCacheSizeNullable();

            if (!backupCacheSizeNullable.HasValue)
            {
                _resetLogged = false;
                return false;
            }

            long backupCacheSize = backupCacheSizeNullable.Value;
            long explorerCacheSize = ExplorerCacheSize();

            bool isCacheSizeLargerThanBackup = false;

            if (explorerCacheSize >= backupCacheSize)
            {
                isCacheSizeLargerThanBackup = true;
                _resetLogged = false;
                if (!CacheBackupLock.IsHeldByThisProcess &&
                    !OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                    !CacheResetDetector.IsCacheResetCheckInProgress)
                {
                    lock (CacheService.SettingsSync)
                    {
                        CacheBackupEngine.AutoRestoreFailedUntilCacheGrows = false;
                        OrphanMaintenanceLock.ClearCompactionSuppression();
                        if (Settings.Default.ResetRecognized)
                        {
                            Settings.Default.ResetRecognized = false;
                            Settings.Default.Save();
                        }
                        CacheResetDetector.ResetCacheResetFlags();
                    }
                }
            }
            else if (explorerCacheSize < backupCacheSize)
            {
                isCacheSizeLargerThanBackup = false;

                if (!_resetLogged)
                {
                    WriteLine("Backup Cache Size: " + backupCacheSize, LoggingFrequency.DebugLogging);
                    WriteLine("Explorer Cache Size: " + explorerCacheSize, LoggingFrequency.DebugLogging);
                    WriteLine("Cache Size Larger Than Backup: " + isCacheSizeLargerThanBackup, LoggingFrequency.DebugLogging);
                    _resetLogged = true;
                }
            }

            return isCacheSizeLargerThanBackup;
        }
    }
}
