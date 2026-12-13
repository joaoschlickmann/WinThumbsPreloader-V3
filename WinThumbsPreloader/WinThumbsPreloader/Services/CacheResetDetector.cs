#nullable enable
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    [SupportedOSPlatform("windows")]
    internal static class CacheResetDetector
    {
        private static volatile bool _recognizedLogged = false;
        private static volatile bool _cacheResetLogged = false;
        private static int _cacheResetCheckInProgress = 0;

        public static bool IsCacheResetCheckInProgress =>
            Volatile.Read(ref _cacheResetCheckInProgress) != 0;

        public static void ResetCacheResetFlags()
        {
            _recognizedLogged = false;
            _cacheResetLogged = false;
        }

        internal static async Task<(bool Detected, bool TriggeredAlert, bool Restored, bool RestoreSucceeded)> DetectCacheResetCoreAsync(
            bool checkResetRecognized,
            bool autoRestore,
            bool logOnly = false)
        {
            if (OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                return (false, false, false, false);

            if (!CacheBackupPathPolicy.TryGetBackupPath(out string configuredBackupCheck) ||
                !Directory.Exists(configuredBackupCheck) ||
                (CacheInventory.BackupCacheSizeNullable() ?? 0) <= 0)
            {
                return (false, false, false, false);
            }

            bool currentResetRecognized;
            lock (CacheService.SettingsSync)
            {
                currentResetRecognized = Settings.Default.ResetRecognized;
            }

            if (checkResetRecognized && currentResetRecognized)
            {
                if (!_recognizedLogged)
                {
                    WriteLine("Cache reset already recognized, skipping check", LoggingFrequency.DebugLogging);
                    _recognizedLogged = true;
                }
                return (false, false, false, false);
            }

            if (Interlocked.CompareExchange(ref _cacheResetCheckInProgress, 1, 0) != 0)
                return (false, false, false, false);

            try
            {
                bool isReset = await Task.Run(() =>
                    !OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                    !CacheBackupLock.IsHeldByThisProcess &&
                    Settings.Default.ThumbsResetAlert &&
                    !CacheInventory.CompareThumbsCacheSize());

                if (!isReset || OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                    return (false, false, false, false);

                string? backupPath = CacheBackupPathPolicy.TryGetBackupPath(out string configuredBackup) ? configuredBackup : null;
                long explorerBytes = CacheInventory.ExplorerCacheSize();
                if (OrphanMaintenanceLock.ShouldSuppressFalseResetAfterCompaction(backupPath, explorerBytes))
                    return (false, false, false, false);

                if (!_cacheResetLogged)
                {
                    WriteLine("WARNING: Cache Reset Detected", LoggingFrequency.DebugLogging);
                    _cacheResetLogged = true;
                }

                lock (CacheService.SettingsSync)
                {
                    currentResetRecognized = Settings.Default.ResetRecognized;
                }

                if (logOnly || currentResetRecognized)
                    return (true, false, false, false);

                if (checkResetRecognized)
                {
                    lock (CacheService.SettingsSync)
                    {
                        Settings.Default.ResetRecognized = true;
                        Settings.Default.Save();
                    }
                    WriteLine("cacheResetRecognized set to true", LoggingFrequency.DebugLogging);
                }

                if (!autoRestore || OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                    return (true, true, false, false);

                CacheOperationStatus restoreResult = await CacheBackupEngine.RestoreThumbsCacheAsync(null, forceRestore: true);
                bool restoredOk = restoreResult != CacheOperationStatus.Failure && CacheInventory.CompareThumbsCacheSize();
                if (restoredOk)
                {
                    lock (CacheService.SettingsSync)
                    {
                        OrphanMaintenanceLock.ClearCompactionSuppression();
                        Settings.Default.ResetRecognized = false;
                        Settings.Default.Save();
                        ResetCacheResetFlags();
                    }
                    WriteLine("Explorer cache successfully restored", LoggingFrequency.DebugLogging);
                }
                else
                {
                    WriteLine("Failed to restore Explorer cache", LoggingFrequency.DebugLogging);
                }

                return (true, true, true, restoredOk);
            }
            finally
            {
                Interlocked.Exchange(ref _cacheResetCheckInProgress, 0);
            }
        }
    }
}
