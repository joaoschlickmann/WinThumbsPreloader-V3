#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    [SupportedOSPlatform("windows")]
    internal static class OrphanMaintenanceLock
    {
        private const string LockFileName = ".orphan_maintenance.lock";
        private const string CompactionMarkerFileName = "last-orphan-compaction.txt";
        private const uint ErrorSharingViolation = 0x80070020;
        private const uint ErrorLockViolation = 0x80070021;

        private static int _activeLeaseCount;
        internal static string? WorkDirectoryOverride { get; set; }
        public static bool IsHeldByThisProcess => Volatile.Read(ref _activeLeaseCount) > 0;

        public static string GetDefaultWorkDirectory()
        {
            if (!string.IsNullOrWhiteSpace(WorkDirectoryOverride))
                return WorkDirectoryOverride;

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();
            return Path.Combine(localAppData, "WinThumbsPreloader", "Work");
        }

        public static bool TryAcquireLease(string workDirectory, out IDisposable? lease, out string? errorMessage)
        {
            lease = null;
            if (!TryAcquire(workDirectory, out FileStream? handle, out errorMessage) || handle == null)
                return false;

            Interlocked.Increment(ref _activeLeaseCount);
            lease = new MaintenanceLease(handle);
            return true;
        }

        private sealed class MaintenanceLease : IDisposable
        {
            private FileStream? _handle;

            public MaintenanceLease(FileStream handle) => _handle = handle;

            public void Dispose()
            {
                FileStream? h = Interlocked.Exchange(ref _handle, null);
                if (h == null)
                    return;

                try { h.Dispose(); }
                finally { Interlocked.Decrement(ref _activeLeaseCount); }
            }
        }

        public static bool TryAcquire(string workDirectory, out FileStream? handle, out string? errorMessage)
        {
            handle = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(workDirectory))
            {
                errorMessage = "Work directory path is missing.";
                return false;
            }

            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(workDirectory, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(workDirectory))
                {
                    errorMessage = "Work directory traverses a reparse point or junction.";
                    return false;
                }

                DirectoryInfo dirInfo = Directory.CreateDirectory(workDirectory);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    errorMessage = "Work directory cannot be a reparse point.";
                    return false;
                }

                string lockPath = Path.Combine(workDirectory, LockFileName);
                if (PathSecurity.IsReparsePoint(lockPath))
                {
                    errorMessage = "Maintenance lock file cannot be a reparse point.";
                    return false;
                }

                handle = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.DeleteOnClose);
                return true;
            }
            catch (IOException ex) when (IsSharingOrLockViolation(ex))
            {
                errorMessage = "Another backup, restore, or orphan maintenance operation is already in progress.";
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = "Failed to acquire maintenance lock: " + ex.Message;
                return false;
            }
        }

        public static bool IsLockHeldByAnotherProcess(string? workDirectory = null)
        {
            string dir = string.IsNullOrWhiteSpace(workDirectory)
                ? GetDefaultWorkDirectory()
                : workDirectory;

            if (!Directory.Exists(dir))
                return false;

            string lockPath = Path.Combine(dir, LockFileName);
            if (!File.Exists(lockPath))
                return false;

            if (PathSecurity.IsReparsePoint(lockPath) ||
                PathSecurity.HasReparsePointOrJunctionInPath(dir, rejectAnyLeafOrParentReparsePoint: false))
            {
                return false;
            }

            try
            {
                using var probe = new FileStream(
                    lockPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096);
                return false;
            }
            catch (IOException ex) when (IsSharingOrLockViolation(ex))
            {
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void RecordCompactionWithoutBackupSync(string? workDirectory = null)
        {
            string dir = string.IsNullOrWhiteSpace(workDirectory)
                ? GetDefaultWorkDirectory()
                : workDirectory;

            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(dir, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(dir))
                {
                    return;
                }

                DirectoryInfo di = Directory.CreateDirectory(dir);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0)
                    return;

                string markerPath = Path.Combine(dir, CompactionMarkerFileName);
                PathSecurity.EnsureSafeFileForWrite(markerPath);
                File.WriteAllText(markerPath, DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                WriteLine("Failed to write orphan compaction marker: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static void ClearCompactionSuppression(string? workDirectory = null)
        {
            string dir = string.IsNullOrWhiteSpace(workDirectory)
                ? GetDefaultWorkDirectory()
                : workDirectory;

            try
            {
                string markerPath = Path.Combine(dir, CompactionMarkerFileName);
                if (File.Exists(markerPath) &&
                    !PathSecurity.IsReparsePoint(markerPath) &&
                    !PathSecurity.HasReparsePointOrJunctionInPath(dir, rejectAnyLeafOrParentReparsePoint: false))
                {
                    File.Delete(markerPath);
                }
            }
            catch { }
        }

        public static bool ShouldSuppressFalseResetAfterCompaction(
            string? backupFolderPath,
            long explorerCacheBytes,
            string? workDirectory = null)
        {
            // A true Windows 0x80041221 / SilentCleanup wipe reduces cache files to 24-byte empty DBs (< 2 KB).
            if (explorerCacheBytes < 2048)
                return false;

            string dir = string.IsNullOrWhiteSpace(workDirectory)
                ? GetDefaultWorkDirectory()
                : workDirectory;

            try
            {
                string markerPath = Path.Combine(dir, CompactionMarkerFileName);
                if (!File.Exists(markerPath) ||
                    PathSecurity.IsReparsePoint(markerPath) ||
                    PathSecurity.HasReparsePointOrJunctionInPath(markerPath, rejectAnyLeafOrParentReparsePoint: false))
                {
                    return false;
                }

                PathSecurity.EnsureSafeFileForRead(markerPath);
                string raw = File.ReadAllText(markerPath).Trim();
                if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long compactedUtcTicks) ||
                    compactedUtcTicks <= 0)
                {
                    return false;
                }

                long latestBackupTicks = 0;
                if (!string.IsNullOrWhiteSpace(backupFolderPath) &&
                    Directory.Exists(backupFolderPath) &&
                    !PathSecurity.HasReparsePointOrJunctionInPath(backupFolderPath, rejectAnyLeafOrParentReparsePoint: false))
                {
                    string idxPath = Path.Combine(backupFolderPath, "thumbcache_idx.db");
                    if (File.Exists(idxPath) && !PathSecurity.IsReparsePoint(idxPath))
                    {
                        latestBackupTicks = Math.Max(latestBackupTicks, File.GetLastWriteTimeUtc(idxPath).Ticks);
                    }

                    try
                    {
                        DateTimeOffset? metaDate = CacheBackupPathPolicy.GetLastBackupDateTimeForFolder(backupFolderPath);
                        if (metaDate.HasValue)
                        {
                            latestBackupTicks = Math.Max(latestBackupTicks, metaDate.Value.UtcDateTime.Ticks);
                        }
                    }
                    catch { }
                }

                return latestBackupTicks == 0 || compactedUtcTicks >= latestBackupTicks;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSharingOrLockViolation(IOException ex)
        {
            uint hr = unchecked((uint)ex.HResult);
            return hr == ErrorSharingViolation || hr == ErrorLockViolation;
        }
    }
}
