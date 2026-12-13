#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public enum CacheOperationStatus
    {
        Success,
        PartialSuccess,
        Failure
    }

    public enum CacheOperationFailureReason
    {
        None,
        BackupPathNotConfigured,
        InvalidBackupPath,
        PermissionDenied,
        NoSourceFiles,
        NoFilesCopied,
        AlreadyInProgress,
        Unknown
    }

    public sealed class CacheOperationResult
    {
        public CacheOperationStatus Status { get; private set; }
        public CacheOperationFailureReason FailureReason { get; private set; }
        public string Message { get; private set; } = string.Empty;
        public Exception? Exception { get; private set; }

        public bool Succeeded => Status == CacheOperationStatus.Success;
        public bool PartiallySucceeded => Status == CacheOperationStatus.PartialSuccess;
        public bool Failed => Status == CacheOperationStatus.Failure;

        public static CacheOperationResult Complete(string message)
        {
            return new CacheOperationResult
            {
                Status = CacheOperationStatus.Success,
                FailureReason = CacheOperationFailureReason.None,
                Message = message
            };
        }

        public static CacheOperationResult Partial(CacheOperationFailureReason reason, string message, Exception? exception = null)
        {
            return new CacheOperationResult
            {
                Status = CacheOperationStatus.PartialSuccess,
                FailureReason = reason,
                Message = message,
                Exception = exception
            };
        }

        public static CacheOperationResult Fail(CacheOperationFailureReason reason, string message, Exception? exception = null)
        {
            return new CacheOperationResult
            {
                Status = CacheOperationStatus.Failure,
                FailureReason = reason,
                Message = message,
                Exception = exception
            };
        }
    }

    [SupportedOSPlatform("windows")]
    internal static class CacheBackupEngine
    {
        private static volatile bool _autoRestoreFailedUntilCacheGrows = false;
        internal static bool AutoRestoreFailedUntilCacheGrows
        {
            get => _autoRestoreFailedUntilCacheGrows;
            set => _autoRestoreFailedUntilCacheGrows = value;
        }

        public static async Task<CacheOperationStatus> BackupThumbsCacheAsync()
        {
            CacheOperationResult result = await BackupThumbsCacheDetailedAsync(null, CancellationToken.None).ConfigureAwait(false);
            return result.Status;
        }

        internal static async Task<CacheOperationResult> BackupThumbsCacheDetailedAsync(
            IProgress<int>? progress,
            CancellationToken cancellationToken = default,
            bool acquireLock = true)
        {
            if (!CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
            {
                return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected. Choose a backup folder before backing up.");
            }

            CacheMaintenanceLock.Lease? maintenanceLock = null;
            if (acquireLock)
            {
                CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                    currentBackupPath,
                    out maintenanceLock,
                    out Exception? lockException,
                    out string? lockError);

                if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    return MapMaintenanceLockFailure(lockStatus, lockException, lockError, "backup");
                }
            }

            try
            {
                return await Task.Run(() =>
                {
                    CacheOperationStatus result = CacheOperationStatus.Success;
                    bool allowPartial = Settings.Default.BackupRestoreClearSafety == "Allow Partial Copy";
                    bool sawPermissionFailure = false;

                    var movedOldBackupFileNames = new List<string>();
                    var newBackupFileNamesWritten = new List<string>();
                    string? tempPath = null;
                    string? restorePath = null;
                    bool swapCommitted = false;

                    try
                    {
                        if (!CacheBackupPathPolicy.TryEnsureWritableBackupFolder(currentBackupPath, out string writableMessage))
                        {
                            return CacheOperationResult.Fail(CacheOperationFailureReason.PermissionDenied, writableMessage);
                        }

                        string runSuffix = Guid.NewGuid().ToString("N")[..8];
                        tempPath = Path.Combine(currentBackupPath, $"_staging_{DateTime.Now:yyyyMMdd_HHmmss}_{runSuffix}");
                        restorePath = Path.Combine(currentBackupPath, $"_restore_{DateTime.Now:yyyyMMdd_HHmmss}_{runSuffix}");

                        var tempDirInfo = Directory.CreateDirectory(tempPath);
                        if ((tempDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || PathSecurity.HasReparsePointOrJunctionInPath(tempPath))
                            throw new IOException("Backup staging directory cannot be or traverse a reparse point.");

                        string[] sourceFiles = Directory.GetFiles(CacheInventory.ExplorerCacheDirectory, "thumbcache_*.db");

                        string[] existingFiles = Directory
                            .EnumerateFiles(currentBackupPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly)
                            .Where(static f => CacheInventory.IsThumbCacheDbFileName(Path.GetFileName(f)))
                            .ToArray();

                        if (sourceFiles.Length == 0)
                        {
                            DeleteDirectory(tempPath);
                            return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No Explorer thumbnail cache files were found to back up.");
                        }

                        int totalSteps = sourceFiles.Length + existingFiles.Length + sourceFiles.Length;
                        int completed = 0;

                        progress?.Report(0);

                        int copyFailures = 0;
                        int thumbCacheCopyFailures = 0;

                        // Copy thumbcache_*.db stream files before thumbcache_idx.db to minimize tear window
                        string[] orderedSourceFiles = sourceFiles
                            .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                            .ToArray();

                        foreach (string src in orderedSourceFiles)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                DeleteDirectory(tempPath);
                                return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Thumbnail cache backup cancelled.");
                            }

                            string fileName = Path.GetFileName(src);
                            string dest = Path.Combine(tempPath, fileName);

                            try
                            {
                                CopyFileSharedRead(src, dest);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to copy to staging: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (CacheBackupPathPolicy.IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                copyFailures++;
                                if (fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase))
                                    thumbCacheCopyFailures++;

                                if (!allowPartial)
                                {
                                    DeleteDirectory(tempPath);
                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to copy one or more cache files."
                                            : "Backup failed while copying cache files to the staging folder.",
                                        ex
                                    );
                                }
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        int totalFiles = sourceFiles.Length;
                        int successfulCopies = totalFiles - copyFailures;

                        if (allowPartial)
                        {
                            if (successfulCopies == 0 || thumbCacheCopyFailures > 0)
                            {
                                WriteLine(
                                    thumbCacheCopyFailures > 0
                                        ? "One or more thumbcache_*.db files could not be copied; aborting backup to prevent desynchronized cache backup."
                                        : "No files could be copied. Backup failed.",
                                    LoggingFrequency.GUILogging);

                                DeleteDirectory(tempPath);
                                DeleteDirectory(restorePath);

                                return CacheOperationResult.Fail(
                                    sawPermissionFailure
                                        ? CacheOperationFailureReason.PermissionDenied
                                        : CacheOperationFailureReason.NoFilesCopied,
                                    sawPermissionFailure
                                        ? "Backup failed because Windows denied permission to copy the cache files."
                                        : "Backup failed because a complete set of thumbnail cache files could not be copied."
                                );
                            }

                            if (copyFailures > 0)
                                result = CacheOperationStatus.PartialSuccess;
                        }

                        // Reconcile headers and index pointers in staged backup to eliminate any live-copy torn writes
                        ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(tempPath);

                        if (existingFiles.Length > 0)
                        {
                            var restoreDirInfo = Directory.CreateDirectory(restorePath);
                            if ((restoreDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || PathSecurity.HasReparsePointOrJunctionInPath(restorePath))
                                throw new IOException("Backup restore directory cannot be or traverse a reparse point.");
                        }

                        foreach (string oldFile in existingFiles)
                        {
                            string fileName = Path.GetFileName(oldFile);

                            try
                            {
                                File.Move(oldFile, Path.Combine(restorePath, fileName), true);
                                movedOldBackupFileNames.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to move old backup to restore folder: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (CacheBackupPathPolicy.IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                if (!allowPartial)
                                {
                                    RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);
                                    DeleteDirectory(tempPath);

                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to replace the old backup."
                                            : "Backup failed while moving the old backup into the restore folder.",
                                        ex
                                    );
                                }

                                result = CacheOperationStatus.PartialSuccess;
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        foreach (string tempCache in Directory.EnumerateFiles(tempPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly).Where(static f => CacheInventory.IsThumbCacheDbFileName(Path.GetFileName(f))))
                        {
                            string fileName = Path.GetFileName(tempCache);
                            string dest = Path.Combine(currentBackupPath, fileName);

                            try
                            {
                                File.Move(tempCache, dest, true);
                                newBackupFileNamesWritten.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed final move: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (CacheBackupPathPolicy.IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                if (!allowPartial)
                                {
                                    RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);
                                    DeleteDirectory(tempPath);

                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to write to the backup folder."
                                            : "Backup failed while moving staged files into the backup folder.",
                                        ex
                                    );
                                }

                                result = CacheOperationStatus.PartialSuccess;
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        // In partial mode, preserve any previous backup files that were not replaced in this pass
                        if (allowPartial && Directory.Exists(restorePath))
                        {
                            var writtenSet = new HashSet<string>(newBackupFileNamesWritten, StringComparer.OrdinalIgnoreCase);
                            foreach (string oldName in movedOldBackupFileNames)
                            {
                                if (!writtenSet.Contains(oldName) && CacheInventory.IsThumbCacheDbFileName(oldName))
                                {
                                    string restoreFile = Path.Combine(restorePath, oldName);
                                    string destFile = Path.Combine(currentBackupPath, oldName);
                                    try
                                    {
                                        if (File.Exists(restoreFile) && !File.Exists(destFile))
                                            File.Move(restoreFile, destFile, overwrite: false);
                                    }
                                    catch { }
                                }
                            }
                        }

                        swapCommitted = true;
                        DeleteDirectory(tempPath);
                        DeleteDirectory(restorePath);

                        progress?.Report(100);

                        if (result == CacheOperationStatus.PartialSuccess)
                        {
                            CacheBackupPathPolicy.SaveLastBackupDateTimeForFolder(currentBackupPath);
                            CacheBackupPathPolicy.NotifyBackupInfoChanged();
                            return CacheOperationResult.Partial(
                                sawPermissionFailure
                                    ? CacheOperationFailureReason.PermissionDenied
                                    : CacheOperationFailureReason.Unknown,
                                sawPermissionFailure
                                    ? "Thumbnail cache backup partially complete. Some files could not be copied because Windows denied permission."
                                    : "Thumbnail cache backup partially complete."
                            );
                        }

                        lock (CacheService.SettingsSync)
                        {
                            OrphanMaintenanceLock.ClearCompactionSuppression();
                            _autoRestoreFailedUntilCacheGrows = false;
                            if (Settings.Default.ResetRecognized)
                            {
                                Settings.Default.ResetRecognized = false;
                                Settings.Default.Save();
                            }
                            CacheResetDetector.ResetCacheResetFlags();
                        }

                        CacheBackupPathPolicy.SaveLastBackupDateTimeForFolder(currentBackupPath);
                        CacheBackupPathPolicy.NotifyBackupInfoChanged();
                        return CacheOperationResult.Complete("Thumbnail cache backup complete.");
                    }
                    catch (Exception ex)
                    {
                        CacheBackupPathPolicy.InvalidateBackupFolderStatusCache();
                        WriteLine("Backup exception: " + ex.Message, LoggingFrequency.GUILogging);

                        if (!swapCommitted &&
                            !string.IsNullOrEmpty(restorePath) &&
                            (movedOldBackupFileNames.Count > 0 || newBackupFileNamesWritten.Count > 0))
                        {
                            RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);
                        }

                        return CacheOperationResult.Fail(
                            CacheBackupPathPolicy.IsLikelyPermissionDenied(ex)
                                ? CacheOperationFailureReason.PermissionDenied
                                : CacheOperationFailureReason.Unknown,
                            CacheBackupPathPolicy.IsLikelyPermissionDenied(ex)
                                ? "Thumbnail cache backup failed because Windows denied permission to the backup folder. Choose a different folder or run as administrator."
                                : "Thumbnail cache backup failed: " + ex.Message,
                            ex
                        );
                    }
                    finally
                    {
                        if (!string.IsNullOrEmpty(tempPath))
                            DeleteDirectory(tempPath);
                        if (!string.IsNullOrEmpty(restorePath))
                            DeleteDirectory(restorePath);
                    }
                });
            }
            finally
            {
                maintenanceLock?.Dispose();
            }
        }

        private static CacheOperationResult MapMaintenanceLockFailure(
            CacheMaintenanceLock.AcquireStatus status,
            Exception? lockException,
            string? lockError,
            string operationNoun)
        {
            return status switch
            {
                CacheMaintenanceLock.AcquireStatus.AlreadyHeldByThisProcess =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.AlreadyInProgress,
                        $"Skipped: another cache or maintenance operation is already running in this process."),

                CacheMaintenanceLock.AcquireStatus.AlreadyHeldByAnotherProcess =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.AlreadyInProgress,
                        $"Skipped: another WinThumbsPreloader instance is already performing a {operationNoun} or maintenance operation."),

                CacheMaintenanceLock.AcquireStatus.PermissionDenied =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.PermissionDenied,
                        $"Operation failed because Windows denied permission to acquire the maintenance/backup lock. Choose a writable folder or run as administrator.",
                        lockException),

                CacheMaintenanceLock.AcquireStatus.InvalidPath =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.InvalidBackupPath,
                        "Operation failed because the selected backup folder path is invalid or unavailable.",
                        lockException),

                _ =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.Unknown,
                        lockError ?? ("Operation failed because the lock could not be acquired: " + (lockException?.Message ?? "Unknown lock error.")),
                        lockException)
            };
        }

        private static string? TryGetExistingBackupPathForLock()
        {
            if (CacheBackupPathPolicy.TryGetBackupPath(out string backupPath) && Directory.Exists(backupPath))
                return backupPath;
            return null;
        }

        private static void DeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path) && !PathSecurity.HasReparsePointOrJunctionInPath(path))
                    Directory.Delete(path, true);
            }
            catch { }
        }

        private static void RollbackBackup(string backupPath, string restorePath, IEnumerable<string> movedOldBackupFileNames, IEnumerable<string> newBackupFileNamesWritten)
        {
            WriteLine("Rolling back backup...", LoggingFrequency.GUILogging);

            try
            {
                Directory.CreateDirectory(backupPath);

                foreach (string fileName in newBackupFileNamesWritten)
                {
                    string backupFile = Path.Combine(backupPath, fileName);

                    try
                    {
                        if (File.Exists(backupFile))
                        {
                            File.Delete(backupFile);
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Rollback failed to delete new backup file: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }

                foreach (string fileName in movedOldBackupFileNames)
                {
                    string restoreFile = Path.Combine(restorePath, fileName);
                    string backupFile = Path.Combine(backupPath, fileName);

                    try
                    {
                        if (File.Exists(restoreFile))
                        {
                            File.Move(restoreFile, backupFile, overwrite: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Rollback failed to restore file: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("RollbackBackup exception: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static async Task<CacheOperationStatus> RunThumbnailDiskCleanupAsync()
        {
            return (await RunThumbnailDiskCleanupDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> RunThumbnailDiskCleanupDetailedAsync()
        {
            return await Task.Run(() =>
            {
                CacheMaintenanceLock.Lease? maintenanceLock = null;
                try
                {
                    CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                        TryGetExistingBackupPathForLock(),
                        out maintenanceLock,
                        out Exception? lockEx,
                        out string? lockErr);

                    if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        WriteLine($"Skipped Disk Cleanup: lock is not available ({lockStatus}).", LoggingFrequency.GUILogging);
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "disk cleanup");
                    }

                    WriteLine("Running disk cleanup...", LoggingFrequency.GUILogging);

                    var info = new ProcessStartInfo()
                    {
                        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cleanmgr.exe"),
                        Arguments = $"/sagerun:{StartupAndProtectionService.SagesetNumber}",
                        UseShellExecute = false
                    };

                    using (var p = Process.Start(info))
                    {
                        p?.WaitForExit();
                    }

                    WriteLine("Disk cleanup complete.", LoggingFrequency.GUILogging);
                    return CacheOperationResult.Complete("Explorer cache cleared via Disk Cleanup.");
                }
                catch (Exception ex)
                {
                    WriteLine("Disk cleanup failed: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Disk cleanup failed: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }

        internal static async Task<CacheOperationStatus> RestoreThumbsCacheAsync(IProgress<int>? progress, bool forceRestore)
        {
            return (await RestoreThumbsCacheDetailedAsync(progress, forceRestore).ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> RestoreThumbsCacheDetailedAsync(IProgress<int>? progress, bool forceRestore)
        {
            return await Task.Run(async () =>
            {
                WriteLine("Restoring thumbnail cache...", LoggingFrequency.GUILogging);

                if (!CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
                {
                    WriteLine("No backup folder selected.", LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected.");
                }

                CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                    currentBackupPath,
                    out CacheMaintenanceLock.Lease? maintenanceLock,
                    out Exception? lockEx,
                    out string? lockErr);
                if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    WriteLine($"Skipped restore: lock is not available ({lockStatus}).", LoggingFrequency.GUILogging);
                    return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "restore");
                }

                string targetExplorerPath = CacheInventory.ExplorerCacheDirectory;
                CacheOperationStatus result = CacheOperationStatus.Success;
                bool allowPartial = (Settings.Default.BackupRestoreClearSafety == "Allow Partial Copy");

                string baseLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(baseLocalAppData)) baseLocalAppData = Path.GetTempPath();
                string rollbackPath = Path.Combine(baseLocalAppData, "WinThumbsPreloader", "RestoreRollback_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N"));

                var restoredFileNames = new List<string>();

                try
                {
                    CacheInventory.RemoveLegacyIconCacheFilesFromBackup(currentBackupPath);

                    long backupSize = CacheInventory.BackupCacheSize();
                    if (backupSize == 0)
                    {
                        WriteLine("No backup found.", LoggingFrequency.GUILogging);
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found.");
                    }

                    string[] backupFiles = Directory.GetFiles(currentBackupPath, "thumbcache_*.db");
                    if (backupFiles.Length == 0)
                    {
                        WriteLine("No backup files found.", LoggingFrequency.GUILogging);
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found.");
                    }

                    // Sanitize backup directory headers and index pointers before restoring to Explorer
                    ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(currentBackupPath);

                    if (forceRestore)
                    {
                        await ExplorerShellController.CloseExplorerAsync();
                    }

                    // Always save a rollback snapshot of current Explorer cache using shared read access
                    var rollbackDirInfo = Directory.CreateDirectory(rollbackPath);
                    if ((rollbackDirInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Rollback directory cannot be a reparse point.");

                    if (Directory.Exists(targetExplorerPath))
                    {
                        foreach (string explorerFile in Directory.GetFiles(targetExplorerPath, "thumbcache_*.db"))
                        {
                            string fileName = Path.GetFileName(explorerFile);
                            string rollbackFile = Path.Combine(rollbackPath, fileName);

                            try
                            {
                                CopyFileSharedRead(explorerFile, rollbackFile);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to create restore rollback copy: " + ex.Message, LoggingFrequency.GUILogging);
                                if (!allowPartial)
                                {
                                    DeleteDirectory(rollbackPath);
                                    if (forceRestore)
                                    {
                                        await Task.Delay(1000);
                                        await ExplorerShellController.RestartExplorerAsync();
                                    }
                                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to snapshot current Explorer cache before restore.", ex);
                                }
                            }
                        }
                    }

                    // Ensure explorer cache folder exists
                    Directory.CreateDirectory(targetExplorerPath);

                    // Restore files: write thumbcache_*.db stream files first and thumbcache_idx.db last
                    string[] orderedBackupFiles = backupFiles
                        .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ToArray();

                    int totalFiles = orderedBackupFiles.Length;
                    int failureCount = 0;
                    int thumbCacheFailureCount = 0;

                    progress?.Report(0);

                    foreach (string file in orderedBackupFiles)
                    {
                        bool copied = false;
                        int retryCount = 0;
                        string fileName = Path.GetFileName(file);
                        string destination = Path.Combine(targetExplorerPath, fileName);

                        while (!copied && retryCount < 3)
                        {
                            try
                            {
                                if (forceRestore &&
                                    Settings.Default.ExplorerCloseFrequency == "On Every File" &&
                                    ExplorerShellController.IsExplorerRunningInSession(Process.GetCurrentProcess().SessionId))
                                {
                                    await ExplorerShellController.CloseExplorerAsync();
                                }

                                CopyFileToDestinationSharedReadWrite(file, destination);
                                copied = true;
                                restoredFileNames.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                retryCount++;
                                WriteLine($"Retry {retryCount} - Failed to copy {fileName}: {ex.Message}", LoggingFrequency.DebugLogging);
                                await Task.Delay(500);
                            }
                        }

                        if (!copied)
                        {
                            WriteLine($"Failed to restore {fileName} after 3 retries.", LoggingFrequency.GUILogging);
                            failureCount++;

                            bool isThumbCacheFile = fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase);
                            if (isThumbCacheFile)
                                thumbCacheFailureCount++;

                            // Never allow a partial thumbcache_*.db restore: a desynchronized thumbcache_idx.db / thumbcache_*.db
                            // set causes Windows thumbcache.dll to immediately reset all 14 cache files to 24 bytes.
                            if (!allowPartial || isThumbCacheFile)
                            {
                                RollbackRestore(targetExplorerPath, rollbackPath, restoredFileNames);

                                if (forceRestore)
                                {
                                    await Task.Delay(1000);
                                    await ExplorerShellController.RestartExplorerAsync();
                                }

                                DeleteDirectory(rollbackPath);
                                return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, $"Failed to restore {fileName}.");
                            }
                        }

                        long currentSize = CacheInventory.ExplorerCacheSize();
                        int progressPct = (int)((currentSize * 100) / backupSize);
                        progress?.Report(Math.Clamp(progressPct, 0, 100));
                    }

                    progress?.Report(100);

                    // Restart Explorer
                    if (forceRestore)
                    {
                        await Task.Delay(1000);
                        await ExplorerShellController.RestartExplorerAsync();
                        await Task.Delay(1500);
                    }

                    DeleteDirectory(rollbackPath);

                    // Set result based on failures
                    if (failureCount == totalFiles || thumbCacheFailureCount > 0)
                    {
                        result = CacheOperationStatus.Failure;
                    }
                    else if (failureCount > 0)
                    {
                        if (result != CacheOperationStatus.Failure)
                            result = CacheOperationStatus.PartialSuccess;
                    }
                    else
                    {
                        if (result != CacheOperationStatus.Failure && result != CacheOperationStatus.PartialSuccess)
                            result = CacheOperationStatus.Success;
                    }

                    WriteLine($"Restore complete. Status: {result}", LoggingFrequency.GUILogging);
                    return result switch
                    {
                        CacheOperationStatus.Success => CacheOperationResult.Complete("Thumbnail cache restore complete."),
                        CacheOperationStatus.PartialSuccess => CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Thumbnail cache restore partially complete."),
                        _ => CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Thumbnail cache restore failed.")
                    };
                }
                catch (Exception ex)
                {
                    WriteLine("Restore exception: " + ex.Message, LoggingFrequency.GUILogging);

                    RollbackRestore(targetExplorerPath, rollbackPath, restoredFileNames);

                    if (forceRestore)
                    {
                        try
                        {
                            await Task.Delay(1000);
                            await ExplorerShellController.RestartExplorerAsync();
                        }
                        catch { }
                    }

                    DeleteDirectory(rollbackPath);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Restore exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock.Dispose();
                }
            });
        }

        private static void RollbackRestore(string explorerPath, string rollbackPath, IEnumerable<string> restoredFileNames)
        {
            WriteLine("Rolling back restore...", LoggingFrequency.GUILogging);

            try
            {
                Directory.CreateDirectory(explorerPath);

                // Restore original Explorer cache files from rollback folder using shared ReadWrite
                if (Directory.Exists(rollbackPath))
                {
                    string[] rollbackFiles = Directory.GetFiles(rollbackPath, "thumbcache_*.db")
                        .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ToArray();

                    var rollbackFileNames = new HashSet<string?>(
                        rollbackFiles.Select(Path.GetFileName),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (string fileName in restoredFileNames)
                    {
                        if (!rollbackFileNames.Contains(fileName))
                        {
                            string explorerFile = Path.Combine(explorerPath, fileName);
                            try
                            {
                                if (File.Exists(explorerFile))
                                    File.Delete(explorerFile);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Rollback restore failed to delete restored file: " + ex.Message, LoggingFrequency.DebugLogging);
                            }
                        }
                    }

                    foreach (string rollbackFile in rollbackFiles)
                    {
                        string fileName = Path.GetFileName(rollbackFile);
                        string explorerFile = Path.Combine(explorerPath, fileName);

                        try
                        {
                            CopyFileToDestinationSharedReadWrite(rollbackFile, explorerFile);
                        }
                        catch (Exception ex)
                        {
                            WriteLine("Rollback restore failed to restore original file: " + ex.Message, LoggingFrequency.DebugLogging);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("RollbackRestore exception: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static void CopyFileSharedRead(string sourcePath, string destinationPath)
        {
            PathSecurity.EnsureSafeFileForRead(sourcePath);
            PathSecurity.EnsureSafeFileForWrite(destinationPath);

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourcePath);

            using (var srcStream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576,
                FileOptions.SequentialScan))
            using (var dstStream = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1048576))
            {
                srcStream.CopyTo(dstStream, 1048576);
                dstStream.Flush();
            }

            try
            {
                File.SetLastWriteTimeUtc(destinationPath, lastWriteUtc);
            }
            catch { }
        }

        public static void CopyFileToDestinationSharedReadWrite(string sourcePath, string destinationPath)
        {
            PathSecurity.EnsureSafeFileForRead(sourcePath);
            PathSecurity.EnsureSafeFileForWrite(destinationPath);

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourcePath);

            using (var srcStream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576,
                FileOptions.SequentialScan))
            using (var dstStream = new FileStream(
                destinationPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576))
            {
                dstStream.Position = 0;
                srcStream.CopyTo(dstStream, 1048576);
                long bytesCopied = dstStream.Position;
                if (dstStream.Length != bytesCopied)
                {
                    dstStream.SetLength(bytesCopied);
                }
                dstStream.Flush();
            }

            try
            {
                File.SetLastWriteTimeUtc(destinationPath, lastWriteUtc);
            }
            catch { }
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_MAXIMIZE = 3;

        internal static bool TryOpenBackupFolder(out string message)
        {
            message = string.Empty;
            WriteLine("Opening backup folder...", LoggingFrequency.GUILogging);

            if (!CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
            {
                message = "No backup folder selected.";
                return false;
            }

            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(currentBackupPath, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(currentBackupPath))
                {
                    message = "Backup folder cannot be or traverse a reparse point.";
                    return false;
                }

                var processes = Process.GetProcessesByName("explorer");

                bool backupFolderWindowFound = false;

                IntPtr foregroundWindow = GetForegroundWindow();

                try
                {
                    foreach (var process in processes)
                    {
                        if (process.MainWindowTitle == "Explorer Backup")
                        {
                            if (process.MainWindowHandle != foregroundWindow || IsIconic(process.MainWindowHandle))
                            {
                                ShowWindowAsync(process.MainWindowHandle, SW_MAXIMIZE);
                                SetForegroundWindow(process.MainWindowHandle);
                            }

                            backupFolderWindowFound = true;
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }

                if (!backupFolderWindowFound)
                {
                    if (!Directory.Exists(currentBackupPath))
                        Directory.CreateDirectory(currentBackupPath);

                    Process.Start(new ProcessStartInfo
                    {
                        FileName = currentBackupPath,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }

                message = "Backup folder opened.";
                return true;
            }
            catch (Exception ex)
            {
                WriteLine("Failed to open backup folder: " + ex.Message, LoggingFrequency.GUILogging);
                message = "Failed to open backup folder.";
                return false;
            }
        }

        public static async Task<CacheOperationStatus> ClearBackupCacheAsync()
        {
            return (await ClearBackupCacheDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> ClearBackupCacheDetailedAsync()
        {
            return await Task.Run(() =>
            {
                CacheMaintenanceLock.Lease? maintenanceLock = null;
                try
                {
                    if (!CacheBackupPathPolicy.TryGetBackupPath(out string currentBackupPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected.");

                    CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                        currentBackupPath,
                        out maintenanceLock,
                        out Exception? lockEx,
                        out string? lockErr);
                    if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "clear backup");
                    }

                    if (!Directory.Exists(currentBackupPath) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(currentBackupPath, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(currentBackupPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.InvalidBackupPath, "Backup folder is missing or unsafe.");

                    var files = Directory
                        .EnumerateFiles(currentBackupPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly)
                        .Where(static f => CacheInventory.IsThumbCacheDbFileName(Path.GetFileName(f)))
                        .ToArray();
                    int failed = 0;

                    foreach (var file in files)
                    {
                        try
                        {
                            if (PathSecurity.IsReparsePoint(file))
                            {
                                failed++;
                                WriteLine("Refusing to delete reparse-point backup file.", LoggingFrequency.DebugLogging);
                                continue;
                            }
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            WriteLine($"Failed to delete backup file: {ex.Message}", LoggingFrequency.DebugLogging);
                        }
                    }

                    if (files.Length == 0)
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found to clear.");

                    if (failed == 0)
                    {
                        CacheBackupPathPolicy.DeleteLastBackupDateTimeForFolder(currentBackupPath);
                        CacheBackupPathPolicy.NotifyBackupInfoChanged();
                        return CacheOperationResult.Complete("Backup cleared.");
                    }

                    if (failed < files.Length)
                    {
                        CacheBackupPathPolicy.DeleteLastBackupDateTimeForFolder(currentBackupPath);
                        CacheBackupPathPolicy.NotifyBackupInfoChanged();
                        return CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Backup partially cleared.");
                    }

                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to clear backup.");
                }
                catch (Exception ex)
                {
                    WriteLine("ClearBackupCacheAsync exception: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Clear backup exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }

        internal static bool TryOpenCacheFolder(out string message)
        {
            message = string.Empty;
            WriteLine("Opening cache folder...", LoggingFrequency.GUILogging);
            string targetExplorerPath = CacheInventory.ExplorerCacheDirectory;

            if (PathSecurity.HasReparsePointOrJunctionInPath(targetExplorerPath, rejectAnyLeafOrParentReparsePoint: true))
            {
                WriteLine("Refusing to open cache folder through a reparse point or junction.", LoggingFrequency.GUILogging);
                message = "Refusing to open cache folder through a reparse point or junction.";
                return false;
            }

            var processes = Process.GetProcessesByName("explorer");

            bool cacheFolderWindowFound = false;

            IntPtr foregroundWindow = GetForegroundWindow();

            try
            {
                foreach (var process in processes)
                {
                    if (process.MainWindowTitle == "Explorer")
                    {
                        if (process.MainWindowHandle != foregroundWindow || IsIconic(process.MainWindowHandle))
                        {
                            ShowWindowAsync(process.MainWindowHandle, SW_MAXIMIZE);
                            SetForegroundWindow(process.MainWindowHandle);
                        }
                        cacheFolderWindowFound = true;
                        break;
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }

            if (!cacheFolderWindowFound)
            {
                if (!Directory.Exists(targetExplorerPath))
                {
                    WriteLine("Cache folder not found", LoggingFrequency.GUILogging);
                    message = "Cache folder not found";
                    return false;
                }

                try
                {
                    using Process? started = Process.Start(new ProcessStartInfo
                    {
                        FileName = targetExplorerPath,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to open cache folder: " + ex.Message, LoggingFrequency.GUILogging);
                    message = "Failed to open cache folder";
                    return false;
                }
            }

            message = "Explorer cache opened.";
            return true;
        }

        public static async Task<CacheOperationStatus> ClearExplorerCacheAsync()
        {
            return (await ClearExplorerCacheDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> ClearExplorerCacheDetailedAsync()
        {
            return await Task.Run(() =>
            {
                CacheMaintenanceLock.Lease? maintenanceLock = null;
                try
                {
                    CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                        TryGetExistingBackupPathForLock(),
                        out maintenanceLock,
                        out Exception? lockEx,
                        out string? lockErr);
                    if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "clear cache");
                    }

                    string targetExplorerPath = CacheInventory.ExplorerCacheDirectory;
                    if (!Directory.Exists(targetExplorerPath) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(targetExplorerPath, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(targetExplorerPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Explorer cache folder is missing or unsafe.");

                    var files = Directory.GetFiles(targetExplorerPath, "thumbcache_*.db");
                    int failed = 0;

                    foreach (var file in files)
                    {
                        try
                        {
                            if (PathSecurity.IsReparsePoint(file))
                            {
                                failed++;
                                WriteLine("Refusing to delete reparse-point cache file.", LoggingFrequency.DebugLogging);
                                continue;
                            }
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            WriteLine($"Failed to delete explorer cache file: {ex.Message}", LoggingFrequency.DebugLogging);
                        }
                    }

                    if (files.Length == 0)
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No Explorer cache files found to clear.");

                    if (failed == 0)
                        return CacheOperationResult.Complete("Explorer cache cleared.");

                    if (failed < files.Length)
                        return CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Explorer cache partially cleared.");

                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to clear explorer cache.");
                }
                catch (Exception ex)
                {
                    WriteLine("ClearExplorerCacheAsync exception: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Clear Explorer cache exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }
    }
}
