#nullable enable
using System;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Canonical lock coordinator enforcing the single acquisition order
    /// <c>OrphanMaintenanceLock -> CacheBackupLock</c> across all cache and backup mutators,
    /// releasing locks in reverse order (<c>CacheBackupLock -> OrphanMaintenanceLock</c>).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class CacheMaintenanceLock
    {
        internal enum AcquireStatus
        {
            Acquired,
            AlreadyHeldByThisProcess,
            AlreadyHeldByAnotherProcess,
            PermissionDenied,
            InvalidPath,
            Failed
        }

        internal sealed class Lease : IDisposable
        {
            private IDisposable? _orphanLease;
            private int _holdsBackupLock;

            internal Lease(IDisposable orphanLease, bool holdsBackupLock)
            {
                _orphanLease = orphanLease ?? throw new ArgumentNullException(nameof(orphanLease));
                _holdsBackupLock = holdsBackupLock ? 1 : 0;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _holdsBackupLock, 0) != 0)
                {
                    CacheBackupLock.Release();
                }

                IDisposable? orphan = Interlocked.Exchange(ref _orphanLease, null);
                orphan?.Dispose();
            }
        }

        public static bool IsHeldByThisProcess =>
            OrphanMaintenanceLock.IsHeldByThisProcess || CacheBackupLock.IsHeldByThisProcess;

        public static AcquireStatus TryAcquire(
            string? backupFolderPath,
            out Lease? lease,
            out Exception? exception,
            out string? errorMessage,
            string? workDirectory = null)
        {
            lease = null;
            exception = null;
            errorMessage = null;

            string effectiveWorkDir = string.IsNullOrWhiteSpace(workDirectory)
                ? OrphanMaintenanceLock.GetDefaultWorkDirectory()
                : workDirectory;

            if (!OrphanMaintenanceLock.TryAcquireLease(effectiveWorkDir, out IDisposable? orphanLease, out string? orphanErr) ||
                orphanLease == null)
            {
                if (OrphanMaintenanceLock.IsHeldByThisProcess || CacheBackupLock.IsHeldByThisProcess)
                {
                    errorMessage = "Another cache, backup, restore, or orphan maintenance operation is already running in this process.";
                    return AcquireStatus.AlreadyHeldByThisProcess;
                }

                errorMessage = orphanErr ?? "Another cache, backup, restore, or orphan maintenance operation is already in progress.";
                return AcquireStatus.AlreadyHeldByAnotherProcess;
            }

            if (!string.IsNullOrWhiteSpace(backupFolderPath))
            {
                CacheBackupLock.AcquireResult backupRes = CacheBackupLock.TryAcquire(backupFolderPath, out Exception? backupEx);
                if (backupRes != CacheBackupLock.AcquireResult.Acquired)
                {
                    orphanLease.Dispose();
                    exception = backupEx;
                    errorMessage = backupRes switch
                    {
                        CacheBackupLock.AcquireResult.AlreadyHeldByThisProcess =>
                            "Another cache, backup, restore, or orphan maintenance operation is already running in this process.",
                        CacheBackupLock.AcquireResult.AlreadyHeldByAnotherProcess =>
                            "Another WinThumbsPreloader instance is already modifying the thumbnail cache backup.",
                        CacheBackupLock.AcquireResult.PermissionDenied =>
                            backupEx?.Message ?? "Windows denied permission to create or open the backup lock file.",
                        CacheBackupLock.AcquireResult.InvalidPath =>
                            backupEx?.Message ?? "Backup lock folder path is invalid or unavailable.",
                        _ =>
                            backupEx?.Message ?? "Failed to acquire backup lock."
                    };

                    return backupRes switch
                    {
                        CacheBackupLock.AcquireResult.AlreadyHeldByThisProcess => AcquireStatus.AlreadyHeldByThisProcess,
                        CacheBackupLock.AcquireResult.AlreadyHeldByAnotherProcess => AcquireStatus.AlreadyHeldByAnotherProcess,
                        CacheBackupLock.AcquireResult.PermissionDenied => AcquireStatus.PermissionDenied,
                        CacheBackupLock.AcquireResult.InvalidPath => AcquireStatus.InvalidPath,
                        _ => AcquireStatus.Failed
                    };
                }

                lease = new Lease(orphanLease, holdsBackupLock: true);
                return AcquireStatus.Acquired;
            }

            if (CacheBackupLock.IsHeldByThisProcess)
            {
                orphanLease.Dispose();
                errorMessage = "A backup or restore operation is already running in this process.";
                return AcquireStatus.AlreadyHeldByThisProcess;
            }

            lease = new Lease(orphanLease, holdsBackupLock: false);
            return AcquireStatus.Acquired;
        }
    }
}
