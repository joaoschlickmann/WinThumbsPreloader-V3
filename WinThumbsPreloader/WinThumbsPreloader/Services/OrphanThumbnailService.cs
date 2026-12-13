#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Forms;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public enum OrphanCleanupMode
    {
        Compact = 0,
        LogicalOnly = 1
    }

    public enum FileProbeOutcome
    {
        Exists = 0,
        NotFound = 1,
        TransientError = 2
    }

    public sealed class FileProbeResult
    {
        public FileProbeOutcome Outcome { get; init; }
        public int Win32Error { get; init; }
        public long LastWriteUtcTicks { get; init; }
        public ulong? LiveCacheId { get; init; }
    }

    public interface IFileMetadataProbeSession : IDisposable
    {
        FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId);
    }

    public interface IFileMetadataProbe
    {
        FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId);
        IFileMetadataProbeSession BeginSession() => new PassthroughProbeSession(this);
    }

    internal sealed class PassthroughProbeSession : IFileMetadataProbeSession
    {
        private readonly IFileMetadataProbe _probe;
        public PassthroughProbeSession(IFileMetadataProbe probe) => _probe = probe;
        public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId) =>
            _probe.Probe(fullPath, expectDirectory, computeLiveCacheId);
        public void Dispose() { }
    }

    [SupportedOSPlatform("windows")]
    public sealed class WindowsFileMetadataProbe : IFileMetadataProbe
    {
        private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int FileAttributeRecallOnOpen = 0x00040000;
        private const int FileAttributeRecallOnDataAccess = 0x00400000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFileAttributesW(string lpFileName);

        public IFileMetadataProbeSession BeginSession() => new Session(this);

        public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId)
        {
            return ProbeCore(fullPath, expectDirectory, computeLiveCacheId, staWorker: null);
        }

        private FileProbeResult ProbeCore(
            string fullPath,
            bool expectDirectory,
            bool computeLiveCacheId,
            StaShellIdWorker? staWorker)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = 87 };
            }

            try
            {
                string win32Path = ToWin32ExtendedPath(fullPath);
                uint rawAttrs = GetFileAttributesW(win32Path);
                if (rawAttrs == INVALID_FILE_ATTRIBUTES)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_PATH_NOT_FOUND &&
                        PathSecurity.HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: false))
                    {
                        return new FileProbeResult
                        {
                            Outcome = FileProbeOutcome.TransientError,
                            Win32Error = err
                        };
                    }

                    if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
                    {
                        return new FileProbeResult
                        {
                            Outcome = FileProbeOutcome.NotFound,
                            Win32Error = err
                        };
                    }

                    // Any transient, access, sharing, network, or device error must fail closed
                    return new FileProbeResult
                    {
                        Outcome = FileProbeOutcome.TransientError,
                        Win32Error = err
                    };
                }

                FileAttributes attrs = (FileAttributes)rawAttrs;
                int attrBits = unchecked((int)rawAttrs);
                bool isCloudPlaceholder =
                    (attrs & FileAttributes.ReparsePoint) != 0 ||
                    (attrs & FileAttributes.Offline) != 0 ||
                    (attrBits & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0;

                long mtimeTicks;
                try
                {
                    mtimeTicks = (attrs & FileAttributes.Directory) != 0
                        ? Directory.GetLastWriteTimeUtc(win32Path).Ticks
                        : File.GetLastWriteTimeUtc(win32Path).Ticks;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return new FileProbeResult
                    {
                        Outcome = FileProbeOutcome.TransientError,
                        Win32Error = ex.HResult
                    };
                }

                ulong? liveId = null;
                if (computeLiveCacheId && !isCloudPlaceholder)
                {
                    liveId = staWorker != null
                        ? staWorker.QueryLiveCacheId(fullPath)
                        : TryReadLiveCacheIdOnSta(fullPath);
                }

                return new FileProbeResult
                {
                    Outcome = FileProbeOutcome.Exists,
                    LastWriteUtcTicks = mtimeTicks,
                    LiveCacheId = liveId
                };
            }
            catch (Exception ex)
            {
                return new FileProbeResult
                {
                    Outcome = FileProbeOutcome.TransientError,
                    Win32Error = ex.HResult
                };
            }
        }

        private static string ToWin32ExtendedPath(string fullPath)
        {
            if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                return fullPath;

            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
                return @"\\?\UNC\" + fullPath.Substring(2);

            return @"\\?\" + fullPath;
        }

        private static ulong? TryReadLiveCacheIdOnSta(string fullPath)
        {
            ulong result = 0;
            bool ok = false;
            bool allowSlow = !fullPath.StartsWith(@"\\", StringComparison.Ordinal);

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                ok = ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out result, allowSlowFallback: allowSlow);
                return ok && result != 0 ? result : null;
            }

            var t = new Thread(() =>
            {
                try
                {
                    ok = ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out result, allowSlowFallback: allowSlow);
                }
                finally
                {
                    ThumbnailPreloader.CleanupCurrentThreadComObjects();
                }
            })
            {
                IsBackground = true
            };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();

            return ok && result != 0 ? result : null;
        }

        internal sealed class Session : IFileMetadataProbeSession
        {
            private readonly WindowsFileMetadataProbe _owner;
            private readonly StaShellIdWorker _worker = new();

            internal int SpawnedStaThreadCount => _worker.SpawnedStaThreadCount;

            public Session(WindowsFileMetadataProbe owner) => _owner = owner;

            public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId) =>
                _owner.ProbeCore(fullPath, expectDirectory, computeLiveCacheId, _worker);

            public void Dispose() => _worker.Dispose();
        }

        private sealed class StaShellIdWorker : IDisposable
        {
            private sealed class RequestItem
            {
                public readonly string FullPath;
                public readonly bool AllowSlow;
                public readonly ManualResetEventSlim Done = new(false);
                public ulong? Result;

                public RequestItem(string fullPath, bool allowSlow)
                {
                    FullPath = fullPath;
                    AllowSlow = allowSlow;
                }
            }

            private readonly object _sync = new();
            private BlockingCollection<RequestItem>? _queue;
            private Thread? _staThread;
            private int _spawnedCount;
            private bool _disposed;

            public int SpawnedStaThreadCount => Volatile.Read(ref _spawnedCount);

            public ulong? QueryLiveCacheId(string fullPath)
            {
                bool allowSlow = !fullPath.StartsWith(@"\\", StringComparison.Ordinal);
                if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    return ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out ulong result, allowSlowFallback: allowSlow) && result != 0
                        ? result
                        : null;
                }

                BlockingCollection<RequestItem> queue = EnsureStarted();
                var req = new RequestItem(fullPath, allowSlow);
                try
                {
                    if (!queue.TryAdd(req))
                        return null;

                    req.Done.Wait();
                    return req.Result;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
                finally
                {
                    req.Done.Dispose();
                }
            }

            private BlockingCollection<RequestItem> EnsureStarted()
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_queue != null)
                        return _queue;

                    var q = new BlockingCollection<RequestItem>();
                    var thread = new Thread(() =>
                    {
                        using var shellSession = new ThumbnailIdResolver.ShellIdSession();
                        try
                        {
                            foreach (RequestItem req in q.GetConsumingEnumerable())
                            {
                                ulong? resolved = null;
                                try
                                {
                                    string? parentDir = Path.GetDirectoryName(req.FullPath);
                                    string? relName = Path.GetFileName(req.FullPath);
                                    bool ok = shellSession.TryGetThumbnailCacheIdFast(req.FullPath, parentDir, relName, out ulong val);
                                    if (!ok && req.AllowSlow)
                                    {
                                        ok = ThumbnailIdResolver.TryGetThumbnailCacheId(req.FullPath, out val, allowSlowFallback: true);
                                    }

                                    if (ok && val != 0)
                                        resolved = val;
                                }
                                catch
                                {
                                    resolved = null;
                                }
                                finally
                                {
                                    req.Result = resolved;
                                    try { req.Done.Set(); } catch { }
                                }
                            }
                        }
                        finally
                        {
                            ThumbnailPreloader.CleanupCurrentThreadComObjects();
                        }
                    })
                    {
                        IsBackground = true,
                        Name = "WTP-OrphanStaProbe"
                    };

                    thread.SetApartmentState(ApartmentState.STA);
                    _queue = q;
                    _staThread = thread;
                    Interlocked.Increment(ref _spawnedCount);
                    thread.Start();
                    return q;
                }
            }

            public void Dispose()
            {
                BlockingCollection<RequestItem>? queue;
                Thread? thread;
                lock (_sync)
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    queue = _queue;
                    thread = _staThread;
                    _queue = null;
                    _staThread = null;
                }

                if (queue != null)
                {
                    try { queue.CompleteAdding(); } catch { }
                    try { thread?.Join(2000); } catch { }
                    try { queue.Dispose(); } catch { }
                }
            }
        }
    }

    public sealed class OrphanCleanOptions
    {
        public OrphanCleanupMode Mode { get; init; } = OrphanCleanupMode.Compact;
        public bool IncludeUnattributedLegacy { get; init; } = false;
        public bool SyncBackupAfterClean { get; init; } = true;
    }

    public sealed class OrphanBucketSummary
    {
        public string Bucket { get; init; } = string.Empty;
        public long FileBytes { get; init; }
        public long AliveBytes { get; init; }
        public long ProtectedOfflineBytes { get; init; }
        public long ConfirmedOrphanBytes { get; init; }
        public long UnattributedLegacyBytes { get; init; }
        public long SlackBytes { get; init; }
        public long DefaultReclaimableBytes => ConfirmedOrphanBytes + SlackBytes;
    }

    public sealed record OrphanVolumeSummary
    {
        public string VolumeId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public VolumeKind Kind { get; init; }
        public VolumeProbeStatus Status { get; init; }
        public bool IsPinned { get; init; }
        public bool PromotedFailClosed { get; init; }
        public string? DriveLetter { get; init; }
        public string? UncRoot { get; init; }
        public int CatalogedEntriesCount { get; init; }
        public int ProtectedSlotsCount { get; init; }
        public int OrphanSlotsCount { get; init; }
        public string? ProtectionReason { get; init; }
    }

    public sealed record OrphanAnalysisReport
    {
        public bool Valid { get; init; }
        public string FailureReason { get; init; } = string.Empty;
        public long AnalyzedAtUtcTicks { get; init; }
        public long TotalCacheBytes { get; init; }
        public int ActiveEntriesCount { get; init; }
        public int AliveCount { get; init; }
        public long AliveBytes { get; init; }
        public int ProtectedOfflineCount { get; init; }
        public long ProtectedOfflineBytes { get; init; }
        public int ConfirmedOrphanCount { get; init; }
        public long ConfirmedOrphanBytes { get; init; }
        public int UnattributedLegacyCount { get; init; }
        public long UnattributedLegacyBytes { get; init; }
        public long InternalSlackBytes { get; init; }
        public long DefaultReclaimableBytes => ConfirmedOrphanBytes + InternalSlackBytes;
        public long WithLegacyReclaimableBytes => ConfirmedOrphanBytes + UnattributedLegacyBytes + InternalSlackBytes;
        public CatalogStatsSnapshot CatalogStats { get; init; } = new();
        public IReadOnlyList<OrphanBucketSummary> Buckets { get; init; } = Array.Empty<OrphanBucketSummary>();
        public IReadOnlyList<OrphanVolumeSummary> Volumes { get; init; } = Array.Empty<OrphanVolumeSummary>();
        public IReadOnlyList<ProtectedVolumeHint> OfflineHints { get; init; } = Array.Empty<ProtectedVolumeHint>();

        internal IReadOnlySet<ulong> ConfirmedOrphanHashes { get; init; } = new HashSet<ulong>();
        internal IReadOnlySet<ulong> UnattributedLegacyHashes { get; init; } = new HashSet<ulong>();
        internal IReadOnlySet<ulong> ProtectedOfflineHashes { get; init; } = new HashSet<ulong>();
    }

    public sealed class OrphanCleanResult
    {
        public bool Ok { get; init; }
        public bool Canceled { get; init; }
        public bool RolledBack { get; init; }
        public bool ExplorerWasRestarted { get; init; }
        public bool BackupSynced { get; init; }
        public OrphanCleanupMode Mode { get; init; }
        public bool IncludedUnattributedLegacy { get; init; }
        public int RemovedEntriesCount { get; init; }
        public int ProtectedEntriesPreservedCount { get; init; }
        public long BeforeBytes { get; init; }
        public long AfterBytes { get; init; }
        public long ReclaimedBytes => Math.Max(0L, BeforeBytes - AfterBytes);
        public string Message { get; init; } = string.Empty;
        public string? FailureReason { get; init; }
        public IReadOnlyList<LockingProcessInfo> LockingProcessesObserved { get; init; } = Array.Empty<LockingProcessInfo>();
    }

    public sealed record OrphanJobStatus
    {
        public string State { get; init; } = "idle"; // idle | analyzing | cleaning | indexing | completed | failed | canceled
        public string? JobKind { get; init; } // analyze | clean | catalog
        public int Percent { get; init; }
        public string Phase { get; init; } = string.Empty;
        public string? Message { get; init; }
        public bool Canceling { get; init; }
        public CatalogStatsSnapshot? CatalogStats { get; init; }
        public OrphanAnalysisReport? LastAnalysis { get; init; }
        public OrphanCleanResult? LastCleanResult { get; init; }
        public CatalogIndexResult? LastCatalogResult { get; init; }
    }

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

    /// <summary>
    /// Coordinates fail-closed 4-tier orphan thumbnail analysis, non-blocking background jobs,
    /// Restart Manager inspection, atomic <c>Compact</c>/<c>LogicalOnly</c> execution with rollback,
    /// catalog pruning, and backup synchronization.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class OrphanThumbnailService
    {
        private static int _maintenanceCounter;
        public static bool IsMaintenanceInProgress => Volatile.Read(ref _maintenanceCounter) > 0;
        public static bool IsMaintenanceActiveAnywhere(string? workDirectory = null) =>
            IsMaintenanceInProgress ||
            OrphanMaintenanceLock.IsHeldByThisProcess ||
            OrphanMaintenanceLock.IsLockHeldByAnotherProcess(workDirectory);

        private readonly string _explorerCacheDirectory;
        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;
        private readonly IFileMetadataProbe _fileProbe;
        private readonly string _stagingParentDirectory;
        private readonly string? _backupFolderOverride;
        private readonly Func<Task> _closeExplorerAsync;
        private readonly Func<Task> _restartExplorerAsync;
        private readonly Func<CancellationToken, Task<bool>>? _syncBackupAsync;
        private readonly Action _markMaintenanceCompletedAction;
        private readonly Action<string, string, IReadOnlyList<string>>? _swapFileHookForTesting;

        private readonly object _jobSync = new();
        private CancellationTokenSource? _activeJobCts;
        private OrphanJobStatus _currentStatus;

        public event Action<OrphanJobStatus>? StatusChanged;

        public OrphanThumbnailService()
            : this(
                CacheInventory.ExplorerCacheDirectory,
                new ThumbnailCatalogStore(),
                new VolumeIdentityService(),
                new WindowsFileMetadataProbe())
        {
        }

        internal OrphanThumbnailService(
            string explorerCacheDirectory,
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumeProvider,
            IFileMetadataProbe? fileProbe = null,
            string? stagingParentDirectory = null,
            string? backupFolderOverride = null,
            Func<Task>? closeExplorerAsync = null,
            Func<Task>? restartExplorerAsync = null,
            Func<CancellationToken, Task<bool>>? syncBackupAsync = null,
            Action? markMaintenanceCompletedAction = null,
            Action<string, string, IReadOnlyList<string>>? swapFileHookForTesting = null)
        {
            _explorerCacheDirectory = explorerCacheDirectory ?? throw new ArgumentNullException(nameof(explorerCacheDirectory));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _volumeProvider = volumeProvider ?? throw new ArgumentNullException(nameof(volumeProvider));
            _fileProbe = fileProbe ?? new WindowsFileMetadataProbe();
            _stagingParentDirectory = string.IsNullOrWhiteSpace(stagingParentDirectory)
                ? GetDefaultStagingParentDirectory()
                : stagingParentDirectory.Trim();
            _backupFolderOverride = backupFolderOverride;
            _closeExplorerAsync = closeExplorerAsync ?? ExplorerShellController.CloseExplorerAsync;
            _restartExplorerAsync = restartExplorerAsync ?? ExplorerShellController.RestartExplorerAsync;
            _syncBackupAsync = syncBackupAsync;
            _markMaintenanceCompletedAction = markMaintenanceCompletedAction ?? CacheService.MarkMaintenanceCompletedStatic;
            _swapFileHookForTesting = swapFileHookForTesting;

            _currentStatus = new OrphanJobStatus
            {
                State = "idle",
                Percent = 0,
                Phase = "Ready",
                CatalogStats = SafeReadCatalogStats()
            };
        }

        private static string GetDefaultStagingParentDirectory()
        {
            return OrphanMaintenanceLock.GetDefaultWorkDirectory();
        }

        public OrphanJobStatus GetCurrentStatus()
        {
            CatalogStatsSnapshot stats = SafeReadCatalogStats();
            lock (_jobSync)
            {
                return _currentStatus with { CatalogStats = stats };
            }
        }

        public bool SetVolumePinned(string volumeId, bool pinned)
        {
            bool changed = _store.SetVolumePinned(volumeId, pinned);
            if (!changed)
            {
                // If volume exists in live snapshot but hasn't had catalog entries yet, persist record so pin survives
                VolumeDescriptor? live = _volumeProvider.GetVolumesSnapshot()
                    .FirstOrDefault(v => string.Equals(v.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase));
                if (live != null)
                {
                    _store.EnsureVolumePinnedOrCreate(live, pinned);
                    changed = true;
                }
            }

            if (changed)
            {
                CatalogStatsSnapshot stats = SafeReadCatalogStats();
                EmitStatusUpdate(s => s with
                {
                    CatalogStats = stats,
                    LastAnalysis = UpdateAnalysisVolumePinState(s.LastAnalysis, volumeId, pinned)
                });
            }

            return changed;
        }

        private static OrphanAnalysisReport? UpdateAnalysisVolumePinState(
            OrphanAnalysisReport? analysis,
            string volumeId,
            bool pinned)
        {
            if (analysis == null || analysis.Volumes.Count == 0)
                return analysis;

            bool matched = false;
            var updatedVolumes = new List<OrphanVolumeSummary>(analysis.Volumes.Count);
            foreach (OrphanVolumeSummary vol in analysis.Volumes)
            {
                if (string.Equals(vol.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    string? nextReason = pinned
                        ? "Pinned (Always Protected)"
                        : (vol.Status == VolumeProbeStatus.Online && !vol.PromotedFailClosed
                            ? null
                            : (string.Equals(vol.ProtectionReason, "Pinned (Always Protected)", StringComparison.OrdinalIgnoreCase)
                                ? "Disconnected / Offline"
                                : vol.ProtectionReason));

                    updatedVolumes.Add(vol with
                    {
                        IsPinned = pinned,
                        ProtectionReason = nextReason
                    });
                }
                else
                {
                    updatedVolumes.Add(vol);
                }
            }

            return matched ? analysis with { Volumes = updatedVolumes } : analysis;
        }

        public void CancelActiveJob()
        {
            OrphanJobStatus? cancelingSnapshot = null;
            lock (_jobSync)
            {
                if (_activeJobCts == null)
                    return;

                _activeJobCts.Cancel();
                _currentStatus = _currentStatus with
                {
                    Phase = "Canceling active operation...",
                    Canceling = true
                };
                cancelingSnapshot = _currentStatus;
            }

            if (cancelingSnapshot != null)
            {
                SafeEmitStatus(cancelingSnapshot);
            }
        }

        public bool StartAnalyzeJob()
        {
            CancellationTokenSource? cts = TryStartJobSlot("analyzing", "analyze", "Inspecting thumbnail cache...");
            if (cts == null)
                return false;

            _ = Task.Run(async () =>
            {
                try
                {
                    var progress = new InlineProgress<(int Pct, string Phase)>(p =>
                        UpdateActiveJobProgress(cts, "analyzing", "analyze", p.Pct, p.Phase));

                    OrphanAnalysisReport report = await AnalyzeAsync(progress, cts.Token).ConfigureAwait(false);
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = report.Valid ? "completed" : "failed",
                        JobKind = "analyze",
                        Percent = 100,
                        Phase = report.Valid ? "Analysis complete" : "Analysis failed",
                        Message = report.Valid
                            ? $"Found {report.ConfirmedOrphanCount} confirmed orphans and {report.ProtectedOfflineCount} protected offline entries."
                            : report.FailureReason,
                        Canceling = false,
                        CatalogStats = stats,
                        LastAnalysis = report
                    });
                }
                catch (OperationCanceledException)
                {
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = "canceled",
                        JobKind = "analyze",
                        Percent = 0,
                        Phase = "Canceled",
                        Message = "Orphan analysis was canceled.",
                        Canceling = false,
                        CatalogStats = stats
                    });
                }
                catch (Exception ex)
                {
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = "failed",
                        JobKind = "analyze",
                        Percent = 0,
                        Phase = "Failed",
                        Message = ex.Message,
                        Canceling = false,
                        CatalogStats = stats
                    });
                }
            });

            return true;
        }

        public bool StartCleanJob(OrphanCleanOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            CancellationTokenSource? cts = TryStartJobSlot("cleaning", "clean", "Preparing cleanup...");
            if (cts == null)
                return false;

            _ = Task.Run(async () =>
            {
                try
                {
                    var progress = new InlineProgress<(int Pct, string Phase)>(p =>
                        UpdateActiveJobProgress(cts, "cleaning", "clean", p.Pct, p.Phase));

                    OrphanCleanResult cleanResult = await ExecuteCleanAsync(options, progress, cts.Token).ConfigureAwait(false);

                    // Refresh analysis automatically after cleanup
                    OrphanAnalysisReport? updatedReport = null;
                    if (cleanResult.Ok && !cts.IsCancellationRequested)
                    {
                        try { updatedReport = await AnalyzeAsync(cancellationToken: cts.Token).ConfigureAwait(false); }
                        catch { }
                    }

                    CatalogStatsSnapshot cleanStats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = cleanResult.Canceled ? "canceled" : (cleanResult.Ok ? "completed" : "failed"),
                        JobKind = "clean",
                        Percent = cleanResult.Ok ? 100 : 0,
                        Phase = cleanResult.Canceled ? "Canceled" : (cleanResult.Ok ? "Cleanup complete" : "Cleanup failed"),
                        Message = cleanResult.Ok ? cleanResult.Message : (cleanResult.FailureReason ?? cleanResult.Message),
                        Canceling = false,
                        CatalogStats = cleanStats,
                        LastAnalysis = updatedReport ?? s.LastAnalysis,
                        LastCleanResult = cleanResult
                    });
                }
                catch (OperationCanceledException)
                {
                    CatalogStatsSnapshot cleanStats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = "canceled",
                        JobKind = "clean",
                        Percent = 0,
                        Phase = "Canceled",
                        Message = "Orphan cleanup was canceled.",
                        Canceling = false,
                        CatalogStats = cleanStats
                    });
                }
                catch (Exception ex)
                {
                    CatalogStatsSnapshot cleanStats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = "failed",
                        JobKind = "clean",
                        Percent = 0,
                        Phase = "Failed",
                        Message = ex.Message,
                        Canceling = false,
                        CatalogStats = cleanStats,
                        LastCleanResult = new OrphanCleanResult
                        {
                            Ok = false,
                            FailureReason = ex.Message,
                            Mode = options.Mode
                        }
                    });
                }
            });

            return true;
        }

        public bool StartCatalogJob(IReadOnlyList<string>? roots = null)
        {
            CancellationTokenSource? cts = TryStartJobSlot("indexing", "catalog", "Scanning connected drives...");
            if (cts == null)
                return false;

            _ = Task.Run(async () =>
            {
                try
                {
                    var indexer = new ThumbnailCatalogIndexer(_store, _volumeProvider);
                    long lastStatsTickMs = Environment.TickCount64;
                    var idxProgress = new InlineProgress<CatalogIndexProgress>(p =>
                    {
                        int rootsTotal = Math.Max(1, p.RootsTotal);
                        int sliceSize = 90 / rootsTotal;
                        int basePct = 5 + (p.RootsCompleted * 90) / rootsTotal;
                        int intraPct = sliceSize > 1
                            ? (int)Math.Floor((sliceSize - 1) * (p.RootItemsProcessed / (p.RootItemsProcessed + 15000.0)))
                            : 0;
                        int pct = Math.Clamp(basePct + intraPct, 5, 95);

                        string rootLabel = string.IsNullOrWhiteSpace(p.CurrentRoot) ? "drives" : p.CurrentRoot.TrimEnd('\\');
                        string ratePart = p.ItemsPerSecond >= 1 ? $" • {Math.Round(p.ItemsPerSecond):N0}/s" : string.Empty;
                        string phaseText = $"Cataloging {rootLabel} ({p.ItemsCataloged:N0} indexed, {p.ItemsSkippedUnchanged:N0} unchanged{ratePart})...";

                        CatalogStatsSnapshot? refreshedStats = null;
                        long nowMs = Environment.TickCount64;
                        if (nowMs - Interlocked.Read(ref lastStatsTickMs) >= 2000)
                        {
                            Interlocked.Exchange(ref lastStatsTickMs, nowMs);
                            refreshedStats = SafeReadCatalogStats();
                        }

                        UpdateActiveJobProgress(cts, "indexing", "catalog", pct, phaseText, refreshedStats);
                    });

                    CatalogIndexResult idxRes = await indexer.CatalogRootsAsync(roots, idxProgress, cts.Token).ConfigureAwait(false);

                    OrphanAnalysisReport? report = null;
                    if (idxRes.Ok && !cts.IsCancellationRequested)
                    {
                        UpdateActiveJobProgress(cts, "analyzing", "catalog", 96, "Analyzing thumbnail cache...", SafeReadCatalogStats());
                        try { report = await AnalyzeAsync(cancellationToken: cts.Token).ConfigureAwait(false); }
                        catch { }
                    }

                    string skippedNote = idxRes.SkippedVirtualDrivesCount > 0
                        ? $" ({idxRes.SkippedVirtualDrivesCount} virtual/cloud drive(s) skipped)"
                        : string.Empty;

                    CatalogStatsSnapshot catalogStats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = idxRes.Canceled ? "canceled" : (idxRes.Ok ? "completed" : "failed"),
                        JobKind = "catalog",
                        Percent = idxRes.Ok ? 100 : 0,
                        Phase = idxRes.Canceled ? "Canceled" : (idxRes.Ok ? "Catalog complete" : "Catalog failed"),
                        Message = idxRes.Ok
                            ? $"Cataloged {idxRes.ItemsCataloged:N0} items ({idxRes.ItemsSkippedUnchanged:N0} unchanged) across {idxRes.VolumesUpdated} local volume(s) in {idxRes.ElapsedMs / 1000.0:F1}s{skippedNote}."
                            : idxRes.FailureReason,
                        Canceling = false,
                        CatalogStats = catalogStats,
                        LastAnalysis = report ?? s.LastAnalysis,
                        LastCatalogResult = idxRes
                    });
                }
                catch (Exception ex)
                {
                    CatalogStatsSnapshot catalogStats = SafeReadCatalogStats();
                    CompleteJobSlot(cts, s => s with
                    {
                        State = "failed",
                        JobKind = "catalog",
                        Percent = 0,
                        Phase = "Catalog failed",
                        Message = ex.Message,
                        Canceling = false,
                        CatalogStats = catalogStats,
                        LastCatalogResult = new CatalogIndexResult { Ok = false, FailureReason = ex.Message }
                    });
                }
            });

            return true;
        }

        public Task<OrphanAnalysisReport> AnalyzeAsync(
            IProgress<(int Pct, string Phase)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() => AnalyzeCore(progress, cancellationToken), cancellationToken);
        }

        private OrphanAnalysisReport AnalyzeCore(
            IProgress<(int Pct, string Phase)>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((5, "Inspecting Explorer thumbcache index..."));

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_explorerCacheDirectory, cancellationToken);
            if (!inv.Valid)
            {
                return new OrphanAnalysisReport
                {
                    Valid = false,
                    FailureReason = inv.FailureReason,
                    AnalyzedAtUtcTicks = DateTime.UtcNow.Ticks,
                    CatalogStats = SafeReadCatalogStats()
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((20, "Checking mounted and offline volumes..."));

            IReadOnlyList<VolumeDescriptor> liveVolumes = _volumeProvider.GetVolumesSnapshot(cancellationToken);
            IReadOnlyList<CatalogVolumeRecord> catalogVolumes = _store.GetAllVolumes();
            IReadOnlyList<ProtectedVolumeHint> offlineHints = _volumeProvider.GetProtectedOfflineHints(liveVolumes, cancellationToken);

            var liveById = liveVolumes.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
            var catalogVolById = catalogVolumes.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);

            var allVolumeIds = new HashSet<string>(liveById.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (string id in catalogVolById.Keys) allVolumeIds.Add(id);

            ulong[] activeHashes = inv.ActiveEntries.Select(e => e.Hash).Distinct().ToArray();
            progress?.Report((35, $"Matching {activeHashes.Length} active thumbnails against catalog..."));
            Dictionary<ulong, List<CatalogEntryRecord>> entriesByHash = _store.GetEntriesForHashes(activeHashes, cancellationToken);

            var promotedFailClosedVolumes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var probeCache = new Dictionary<(string VolumeId, string RelPath, bool ExpectDir, bool NeedLiveId), FileProbeResult>();
            var candidateOrphanVolumes = new Dictionary<string, VolumeDescriptor>(StringComparer.OrdinalIgnoreCase);
            var lastRevalidateTickByVol = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            bool RevalidateVolumeIfNeeded(VolumeDescriptor vol, bool forceImmediate)
            {
                long nowTick = Environment.TickCount64;
                if (!forceImmediate &&
                    lastRevalidateTickByVol.TryGetValue(vol.VolumeId, out long prevTick) &&
                    (nowTick - prevTick) < 250)
                {
                    return true;
                }

                lastRevalidateTickByVol[vol.VolumeId] = nowTick;
                return _volumeProvider.IsVolumeStillMountedAndMatching(vol);
            }

            // Pass 1: Probe every cataloged candidate residing on currently online, non-pinned volumes.
            // Any transient error or volume identity/mount loss promotes that entire volume to ProtectedOffline (fail-closed).
            int hashIdx = 0;
            int totalHashCount = Math.Max(1, entriesByHash.Count);

            using (IFileMetadataProbeSession probeSession = _fileProbe.BeginSession())
            {
                foreach (var kvp in entriesByHash)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hashIdx++;
                    if (hashIdx % 250 == 0)
                    {
                        int pct = 35 + (hashIdx * 40) / totalHashCount;
                        progress?.Report((Math.Clamp(pct, 35, 75), "Verifying cataloged files..."));
                    }

                    foreach (CatalogEntryRecord entry in kvp.Value)
                    {
                        if (promotedFailClosedVolumes.ContainsKey(entry.VolumeId))
                            continue;

                        catalogVolById.TryGetValue(entry.VolumeId, out CatalogVolumeRecord? catVol);
                        liveById.TryGetValue(entry.VolumeId, out VolumeDescriptor? liveVol);

                        if ((catVol != null && catVol.IsPinned) ||
                            liveVol == null ||
                            liveVol.Status != VolumeProbeStatus.Online)
                        {
                            continue;
                        }

                        string? fullPath = _volumeProvider.ResolveRelativePathOnMountedVolume(liveVol, entry.RelativePath);
                        if (fullPath == null)
                        {
                            promotedFailClosedVolumes[entry.VolumeId] = "Unable to safely map path onto mounted volume.";
                            continue;
                        }

                        var basicKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, false);
                        if (!probeCache.TryGetValue(basicKey, out FileProbeResult? basicProbe))
                        {
                            basicProbe = probeSession.Probe(fullPath, entry.IsDirectory, computeLiveCacheId: false);
                            probeCache[basicKey] = basicProbe;
                        }

                        if (basicProbe.Outcome == FileProbeOutcome.TransientError)
                        {
                            promotedFailClosedVolumes[entry.VolumeId] =
                                $"Fail-closed after error {basicProbe.Win32Error}: {FormatErrorDescription(basicProbe.Win32Error)}";
                            continue;
                        }

                        if (basicProbe.Outcome == FileProbeOutcome.NotFound)
                        {
                            candidateOrphanVolumes[entry.VolumeId] = liveVol;
                            if ((basicProbe.Win32Error == 2 || basicProbe.Win32Error == 3) &&
                                !RevalidateVolumeIfNeeded(liveVol, forceImmediate: basicProbe.Win32Error == 3))
                            {
                                promotedFailClosedVolumes[entry.VolumeId] =
                                    "Volume disconnected or changed identity during analysis; promoted fail-closed.";
                            }
                            continue;
                        }

                        // If file still exists and LastWriteTimeUtc changed since cataloged, query live PKEY_ThumbnailCacheId
                        if (basicProbe.Outcome == FileProbeOutcome.Exists &&
                            basicProbe.LastWriteUtcTicks != entry.LastWriteUtcTicks)
                        {
                            var liveIdKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, true);
                            if (!probeCache.TryGetValue(liveIdKey, out FileProbeResult? liveIdProbe))
                            {
                                liveIdProbe = probeSession.Probe(fullPath, entry.IsDirectory, computeLiveCacheId: true);
                                probeCache[liveIdKey] = liveIdProbe;
                            }

                            if (liveIdProbe.Outcome == FileProbeOutcome.TransientError)
                            {
                                promotedFailClosedVolumes[entry.VolumeId] =
                                    $"Fail-closed after property read error {liveIdProbe.Win32Error}.";
                            }
                            else if (liveIdProbe.Outcome == FileProbeOutcome.NotFound)
                            {
                                candidateOrphanVolumes[entry.VolumeId] = liveVol;
                                if (!RevalidateVolumeIfNeeded(liveVol, forceImmediate: true))
                                {
                                    promotedFailClosedVolumes[entry.VolumeId] =
                                        "Volume disconnected or changed identity during property verification; promoted fail-closed.";
                                }
                            }
                            else if (liveIdProbe.Outcome == FileProbeOutcome.Exists &&
                                     liveIdProbe.LiveCacheId.HasValue &&
                                     liveIdProbe.LiveCacheId.Value != 0 &&
                                     liveIdProbe.LiveCacheId.Value != kvp.Key)
                            {
                                candidateOrphanVolumes[entry.VolumeId] = liveVol;
                            }
                        }
                    }
                }
            }

            // Final end-of-Pass-1 identity check for every online volume that accumulated orphan candidates
            foreach (var candidateKvp in candidateOrphanVolumes)
            {
                if (promotedFailClosedVolumes.ContainsKey(candidateKvp.Key))
                    continue;

                if (!_volumeProvider.IsVolumeStillMountedAndMatching(candidateKvp.Value))
                {
                    promotedFailClosedVolumes[candidateKvp.Key] =
                        "Volume disconnected or changed identity before classification completed; promoted fail-closed.";
                }
            }

            progress?.Report((80, "Classifying orphans and calculating reclaimable bytes..."));

            int streamCount = ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length;
            long[] bucketAlive = new long[streamCount];
            long[] bucketProtected = new long[streamCount];
            long[] bucketOrphan = new long[streamCount];
            long[] bucketLegacy = new long[streamCount];

            var aliveHashes = new HashSet<ulong>();
            var protectedHashes = new HashSet<ulong>();
            var orphanHashes = new HashSet<ulong>();
            var legacyHashes = new HashSet<ulong>();

            int aliveCount = 0;
            int protectedCount = 0;
            int orphanCount = 0;
            int legacyCount = 0;
            long aliveBytes = 0;
            long protectedBytes = 0;
            long orphanBytes = 0;
            long legacyBytes = 0;

            var catalogCountPerVol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var protectedSlotsPerVol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var orphanSlotsPerVol = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var list in entriesByHash.Values)
            {
                foreach (var entry in list)
                {
                    catalogCountPerVol[entry.VolumeId] = catalogCountPerVol.GetValueOrDefault(entry.VolumeId) + 1;
                }
            }

            // Pass 2: Deterministic 4-tier classification of every active slot in thumbcache_idx.db
            foreach (ThumbCacheIndexSlotEntry slot in inv.ActiveEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long slotBytes = slot.TotalBlockBytes;

                if (!entriesByHash.TryGetValue(slot.Hash, out List<CatalogEntryRecord>? entryList) || entryList.Count == 0)
                {
                    legacyCount++;
                    legacyBytes += slotBytes;
                    legacyHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(bucketLegacy, slot);
                    continue;
                }

                bool hasAlive = false;
                bool hasProtected = false;

                foreach (CatalogEntryRecord entry in entryList)
                {
                    catalogVolById.TryGetValue(entry.VolumeId, out CatalogVolumeRecord? catVol);
                    liveById.TryGetValue(entry.VolumeId, out VolumeDescriptor? liveVol);

                    if ((catVol != null && catVol.IsPinned) ||
                        liveVol == null ||
                        liveVol.Status != VolumeProbeStatus.Online ||
                        promotedFailClosedVolumes.ContainsKey(entry.VolumeId))
                    {
                        hasProtected = true;
                        continue;
                    }

                    var basicKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, false);
                    if (!probeCache.TryGetValue(basicKey, out FileProbeResult? basicProbe) ||
                        basicProbe.Outcome == FileProbeOutcome.TransientError)
                    {
                        hasProtected = true;
                        continue;
                    }

                    if (basicProbe.Outcome == FileProbeOutcome.NotFound)
                    {
                        continue; // Candidate missing on online verified volume
                    }

                    // Outcome == Exists
                    if (basicProbe.LastWriteUtcTicks == entry.LastWriteUtcTicks)
                    {
                        hasAlive = true;
                        break;
                    }

                    // Modified file: check live PKEY_ThumbnailCacheId
                    var liveIdKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, true);
                    if (probeCache.TryGetValue(liveIdKey, out FileProbeResult? liveIdProbe))
                    {
                        if (liveIdProbe.Outcome == FileProbeOutcome.TransientError)
                        {
                            hasProtected = true;
                        }
                        else if (liveIdProbe.Outcome == FileProbeOutcome.Exists)
                        {
                            if (!liveIdProbe.LiveCacheId.HasValue || liveIdProbe.LiveCacheId.Value == 0)
                            {
                                // Property read inconclusive on an existing file -> fail closed (keep alive)
                                hasAlive = true;
                                break;
                            }

                            if (liveIdProbe.LiveCacheId.Value == slot.Hash)
                            {
                                hasAlive = true;
                                break;
                            }
                            // Else LiveCacheId changed after file edit -> this hash is stale for this path
                        }
                    }
                    else
                    {
                        hasAlive = true;
                        break;
                    }
                }

                if (hasAlive)
                {
                    aliveCount++;
                    aliveBytes += slotBytes;
                    aliveHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(bucketAlive, slot);
                }
                else if (hasProtected)
                {
                    protectedCount++;
                    protectedBytes += slotBytes;
                    protectedHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(bucketProtected, slot);

                    foreach (string volId in entryList.Select(e => e.VolumeId).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        protectedSlotsPerVol[volId] = protectedSlotsPerVol.GetValueOrDefault(volId) + 1;
                    }
                }
                else
                {
                    orphanCount++;
                    orphanBytes += slotBytes;
                    orphanHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(bucketOrphan, slot);

                    foreach (string volId in entryList.Select(e => e.VolumeId).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        orphanSlotsPerVol[volId] = orphanSlotsPerVol.GetValueOrDefault(volId) + 1;
                    }
                }
            }

            long totalSlackBytes = 0;
            var bucketSummaries = new List<OrphanBucketSummary>(inv.Streams.Count);
            for (int s = 0; s < inv.Streams.Count && s < streamCount; s++)
            {
                ThumbCacheStreamInventory st = inv.Streams[s];
                long slack = st.Exists ? st.ReclaimableSlackBytes : 0;
                totalSlackBytes += slack;

                bucketSummaries.Add(new OrphanBucketSummary
                {
                    Bucket = st.Name,
                    FileBytes = st.FileBytes,
                    AliveBytes = bucketAlive[s],
                    ProtectedOfflineBytes = bucketProtected[s],
                    ConfirmedOrphanBytes = bucketOrphan[s],
                    UnattributedLegacyBytes = bucketLegacy[s],
                    SlackBytes = slack
                });
            }

            var volumeSummaries = new List<OrphanVolumeSummary>(allVolumeIds.Count);
            foreach (string volId in allVolumeIds.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
            {
                liveById.TryGetValue(volId, out VolumeDescriptor? liveVol);
                catalogVolById.TryGetValue(volId, out CatalogVolumeRecord? catVol);
                promotedFailClosedVolumes.TryGetValue(volId, out string? failClosedReason);

                bool isPinned = catVol?.IsPinned ?? false;
                bool promoted = failClosedReason != null;
                VolumeKind kind = liveVol?.Kind ?? catVol?.Kind ?? VolumeKind.Unknown;
                VolumeProbeStatus status = promoted
                    ? VolumeProbeStatus.OfflineError
                    : (liveVol?.Status ?? VolumeProbeStatus.OfflineDisconnected);

                string displayName = liveVol?.UncRoot
                    ?? catVol?.UncRoot
                    ?? liveVol?.Label
                    ?? catVol?.Label
                    ?? (liveVol?.DriveLetter != null ? $"{liveVol.DriveLetter} ({liveVol.VolumeGuid})" : null)
                    ?? (catVol?.LastMountLetter != null ? $"{catVol.LastMountLetter} (last seen)" : null)
                    ?? volId;

                string? protReason = isPinned
                    ? "Pinned (Always Protected)"
                    : (failClosedReason ?? (status != VolumeProbeStatus.Online ? (liveVol?.ErrorReason ?? "Disconnected / Offline") : null));

                volumeSummaries.Add(new OrphanVolumeSummary
                {
                    VolumeId = volId,
                    DisplayName = displayName,
                    Kind = kind,
                    Status = status,
                    IsPinned = isPinned,
                    PromotedFailClosed = promoted,
                    DriveLetter = liveVol?.DriveLetter ?? catVol?.LastMountLetter,
                    UncRoot = liveVol?.UncRoot ?? catVol?.UncRoot,
                    CatalogedEntriesCount = catalogCountPerVol.GetValueOrDefault(volId),
                    ProtectedSlotsCount = protectedSlotsPerVol.GetValueOrDefault(volId),
                    OrphanSlotsCount = orphanSlotsPerVol.GetValueOrDefault(volId),
                    ProtectionReason = protReason
                });
            }

            progress?.Report((100, "Analysis complete"));

            return new OrphanAnalysisReport
            {
                Valid = true,
                AnalyzedAtUtcTicks = DateTime.UtcNow.Ticks,
                TotalCacheBytes = inv.TotalCacheBytes,
                ActiveEntriesCount = inv.ActiveEntriesCount,
                AliveCount = aliveCount,
                AliveBytes = aliveBytes,
                ProtectedOfflineCount = protectedCount,
                ProtectedOfflineBytes = protectedBytes,
                ConfirmedOrphanCount = orphanCount,
                ConfirmedOrphanBytes = orphanBytes,
                UnattributedLegacyCount = legacyCount,
                UnattributedLegacyBytes = legacyBytes,
                InternalSlackBytes = totalSlackBytes,
                CatalogStats = SafeReadCatalogStats(),
                Buckets = bucketSummaries,
                Volumes = volumeSummaries,
                OfflineHints = offlineHints,
                ConfirmedOrphanHashes = orphanHashes,
                UnattributedLegacyHashes = legacyHashes,
                ProtectedOfflineHashes = protectedHashes
            };
        }

        public async Task<OrphanCleanResult> ExecuteCleanAsync(
            OrphanCleanOptions options,
            IProgress<(int Pct, string Phase)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (string.IsNullOrWhiteSpace(_explorerCacheDirectory) ||
                !Directory.Exists(_explorerCacheDirectory) ||
                PathSecurity.HasReparsePointOrJunctionInPath(_explorerCacheDirectory))
            {
                return new OrphanCleanResult
                {
                    Ok = false,
                    Mode = options.Mode,
                    IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    FailureReason = "Explorer thumbnail cache directory is missing or failed reparse-point safety checks."
                };
            }

            Interlocked.Increment(ref _maintenanceCounter);
            CacheMaintenanceLock.Lease? maintenanceLock = null;
            string? resolvedBackupFolder = TryResolveBackupFolderPath();
            bool explorerClosed = false;
            bool explorerRestarted = false;
            string? stagingDir = null;
            string? rollbackDir = null;

            try
            {
                CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                    resolvedBackupFolder,
                    out maintenanceLock,
                    out _,
                    out string? lockErr,
                    _stagingParentDirectory);

                if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    return new OrphanCleanResult
                    {
                        Ok = false,
                        Mode = options.Mode,
                        IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        FailureReason = lockErr ?? "Another backup, restore, or orphan maintenance operation is already in progress."
                    };
                }

                progress?.Report((10, "Running safety analysis before cleanup..."));
                OrphanAnalysisReport analysis = await AnalyzeAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (!analysis.Valid)
                {
                    return new OrphanCleanResult
                    {
                        Ok = false,
                        Mode = options.Mode,
                        IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        FailureReason = analysis.FailureReason
                    };
                }

                var hashesToRemove = new HashSet<ulong>(analysis.ConfirmedOrphanHashes);
                if (options.IncludeUnattributedLegacy)
                {
                    foreach (ulong h in analysis.UnattributedLegacyHashes)
                        hashesToRemove.Add(h);
                }

                // Never remove any hash belonging to a protected offline/pinned volume under any condition
                foreach (ulong protectedHash in analysis.ProtectedOfflineHashes)
                {
                    hashesToRemove.Remove(protectedHash);
                }

                bool hasCompactableSlack = options.Mode == OrphanCleanupMode.Compact && analysis.InternalSlackBytes >= 4096;
                if (hashesToRemove.Count == 0 && !hasCompactableSlack)
                {
                    return new OrphanCleanResult
                    {
                        Ok = true,
                        Mode = options.Mode,
                        IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        RemovedEntriesCount = 0,
                        ProtectedEntriesPreservedCount = analysis.ProtectedOfflineCount,
                        BeforeBytes = analysis.TotalCacheBytes,
                        AfterBytes = analysis.TotalCacheBytes,
                        Message = "No confirmed orphan thumbnails or significant slack require cleanup."
                    };
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Re-verify all online volumes contributing confirmed orphans right before staging
                IReadOnlyList<VolumeDescriptor> liveBeforeClean = _volumeProvider.GetVolumesSnapshot(cancellationToken);
                var liveVolsById = liveBeforeClean.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
                var orphanContributingVols = new List<VolumeDescriptor>();
                foreach (OrphanVolumeSummary vs in analysis.Volumes)
                {
                    if (vs.OrphanSlotsCount <= 0)
                        continue;

                    if (!liveVolsById.TryGetValue(vs.VolumeId, out VolumeDescriptor? liveVol) ||
                        liveVol.Status != VolumeProbeStatus.Online ||
                        !_volumeProvider.IsVolumeStillMountedAndMatching(liveVol))
                    {
                        return new OrphanCleanResult
                        {
                            Ok = false,
                            Mode = options.Mode,
                            IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                            BeforeBytes = analysis.TotalCacheBytes,
                            FailureReason = $"Volume '{vs.DisplayName}' disconnected or changed identity before cleanup; aborted fail-closed."
                        };
                    }
                    orphanContributingVols.Add(liveVol);
                }

                string runId = Guid.NewGuid().ToString("N");
                if (PathSecurity.HasReparsePointOrJunctionInPath(_stagingParentDirectory))
                {
                    return new OrphanCleanResult
                    {
                        Ok = false,
                        Mode = options.Mode,
                        FailureReason = "Staging parent directory traverses a reparse point or junction."
                    };
                }

                Directory.CreateDirectory(_stagingParentDirectory);
                stagingDir = Path.Combine(_stagingParentDirectory, "stage_" + runId);
                rollbackDir = Path.Combine(_stagingParentDirectory, "rollback_" + runId);
                Directory.CreateDirectory(stagingDir);
                Directory.CreateDirectory(rollbackDir);

                if (options.Mode == OrphanCleanupMode.Compact)
                {
                    // Stop Explorer BEFORE snapshot/compaction so live thumbcache handles cannot tear CMMM blocks mid-copy
                    progress?.Report((20, "Stopping Explorer and releasing thumbcache handles..."));
                    explorerClosed = true;
                    await _closeExplorerAsync().ConfigureAwait(false);

                    foreach (VolumeDescriptor vol in orphanContributingVols)
                    {
                        if (!_volumeProvider.IsVolumeStillMountedAndMatching(vol))
                        {
                            return new OrphanCleanResult
                            {
                                Ok = false,
                                ExplorerWasRestarted = true,
                                Mode = options.Mode,
                                IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                                BeforeBytes = analysis.TotalCacheBytes,
                                FailureReason = $"Volume '{vol.Label ?? vol.DriveLetter ?? vol.VolumeId}' disconnected before compaction; aborted fail-closed."
                            };
                        }
                    }
                }

                progress?.Report((25, options.Mode == OrphanCleanupMode.Compact
                    ? "Staging compacted thumbcache files..."
                    : "Staging logically evicted thumbcache files..."));

                var codecProgress = new InlineProgress<int>(pct =>
                    progress?.Report((25 + (pct * 30) / 100, "Writing cleaned cache files...")));

                Dictionary<string, (long Length, DateTime LastWriteUtc)>? preStageFingerprints =
                    options.Mode == OrphanCleanupMode.LogicalOnly && !explorerClosed
                        ? CaptureThumbCacheFingerprints(_explorerCacheDirectory)
                        : null;

                if (!TryStageValidateAndSnapshot(
                        options,
                        analysis.TotalCacheBytes,
                        explorerClosed,
                        hashesToRemove,
                        stagingDir,
                        rollbackDir,
                        codecProgress,
                        progress,
                        cancellationToken,
                        out ThumbCacheCompactResult stageRes,
                        out List<string> stagedFileNames,
                        out List<string> rollbackFileNames,
                        out OrphanCleanResult? stageFailureResult))
                {
                    return stageFailureResult!;
                }

                // Re-verify online orphan volumes immediately prior to committing swap
                if (!VerifyOrphanContributingVolumesMounted(orphanContributingVols, options, explorerClosed, analysis.TotalCacheBytes, "right before swap", out OrphanCleanResult? volumeDisconnectResult))
                {
                    return volumeDisconnectResult!;
                }

                if (preStageFingerprints != null &&
                    !ThumbCacheFingerprintsMatch(preStageFingerprints, CaptureThumbCacheFingerprints(_explorerCacheDirectory)))
                {
                    // Live thumbcache_*.db mutated during live staging: close Explorer cleanly and re-stage so we never swap stale files.
                    progress?.Report((74, "Cache changed during live eviction; closing Explorer to re-stage..."));
                    explorerClosed = true;
                    await _closeExplorerAsync().ConfigureAwait(false);
                    RecreateCleanWorkDirectory(stagingDir);
                    RecreateCleanWorkDirectory(rollbackDir);

                    if (!TryStageValidateAndSnapshot(
                            options,
                            analysis.TotalCacheBytes,
                            explorerClosed,
                            hashesToRemove,
                            stagingDir,
                            rollbackDir,
                            codecProgress,
                            progress,
                            cancellationToken,
                            out stageRes,
                            out stagedFileNames,
                            out rollbackFileNames,
                            out stageFailureResult))
                    {
                        return stageFailureResult!;
                    }

                    if (!VerifyOrphanContributingVolumesMounted(orphanContributingVols, options, explorerClosed, analysis.TotalCacheBytes, "after live mutation re-stage", out volumeDisconnectResult))
                    {
                        return volumeDisconnectResult!;
                    }
                }

                // Query Restart Manager to identify processes holding thumbcache handles
                string[] targetExplorerPaths = stagedFileNames
                    .Select(n => Path.Combine(_explorerCacheDirectory, n))
                    .Where(File.Exists)
                    .ToArray();

                IReadOnlyList<LockingProcessInfo> lockers = RestartManagerHelper.GetLockingProcesses(targetExplorerPaths);

                progress?.Report((78, "Swapping cleaned cache into Explorer..."));
                bool swapSucceeded = false;
                bool rolledBack = false;
                string? swapError = null;

                if (!TrySwapStagedFiles(stagingDir, _explorerCacheDirectory, stagedFileNames, out List<string> partiallyWrittenFiles, out Exception? swapEx))
                {
                    if ((swapEx is IOException || swapEx is UnauthorizedAccessException) &&
                        options.Mode == OrphanCleanupMode.LogicalOnly &&
                        !explorerClosed)
                    {
                        // Live LogicalOnly hit active handle/mapped-file lock: stop Explorer cleanly first, restore only
                        // partially overwritten target files (preserving any concurrent writes flushed before exit), then re-stage.
                        progress?.Report((75, "Releasing Explorer locks and re-staging logical eviction..."));
                        explorerClosed = true;
                        await _closeExplorerAsync().ConfigureAwait(false);
                        if (partiallyWrittenFiles.Count > 0)
                        {
                            RestoreRollbackFiles(rollbackDir, _explorerCacheDirectory, partiallyWrittenFiles);
                        }
                        RecreateCleanWorkDirectory(stagingDir);
                        RecreateCleanWorkDirectory(rollbackDir);

                        if (!TryStageValidateAndSnapshot(
                                options,
                                analysis.TotalCacheBytes,
                                explorerClosed,
                                hashesToRemove,
                                stagingDir,
                                rollbackDir,
                                codecProgress,
                                progress,
                                cancellationToken,
                                out stageRes,
                                out stagedFileNames,
                                out rollbackFileNames,
                                out stageFailureResult))
                        {
                            return stageFailureResult!;
                        }

                        if (!VerifyOrphanContributingVolumesMounted(orphanContributingVols, options, explorerClosed, analysis.TotalCacheBytes, "after Explorer close re-stage", out volumeDisconnectResult))
                        {
                            return volumeDisconnectResult!;
                        }

                        if (TrySwapStagedFiles(stagingDir, _explorerCacheDirectory, stagedFileNames, out _, out Exception? retryEx))
                        {
                            swapSucceeded = true;
                        }
                        else
                        {
                            swapError = retryEx?.Message;
                            rolledBack = RestoreRollbackFiles(rollbackDir, _explorerCacheDirectory, rollbackFileNames);
                        }
                    }
                    else
                    {
                        swapError = swapEx?.Message;
                        rolledBack = RestoreRollbackFiles(rollbackDir, _explorerCacheDirectory, rollbackFileNames);
                    }
                }
                else
                {
                    swapSucceeded = true;
                }

                if (explorerClosed && !explorerRestarted)
                {
                    explorerRestarted = true;
                    progress?.Report((86, "Restarting Windows Explorer..."));
                    try { await _restartExplorerAsync().ConfigureAwait(false); } catch { }
                }

                if (!swapSucceeded)
                {
                    return new OrphanCleanResult
                    {
                        Ok = false,
                        RolledBack = rolledBack,
                        ExplorerWasRestarted = explorerClosed,
                        Mode = options.Mode,
                        IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        BeforeBytes = analysis.TotalCacheBytes,
                        AfterBytes = CacheInventory.SumDbFilesSize(_explorerCacheDirectory, out _),
                        FailureReason = swapError ?? "Failed to swap compacted cache files.",
                        LockingProcessesObserved = lockers
                    };
                }

                // Prune removed hashes from SQLite catalog (never removes protected offline entries)
                if (hashesToRemove.Count > 0)
                {
                    try
                    {
                        _store.RemoveEntriesByHashes(hashesToRemove, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Post-swap catalog prune warning: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }

                bool backupSynced = false;
                if (options.SyncBackupAfterClean && !string.IsNullOrWhiteSpace(resolvedBackupFolder))
                {
                    progress?.Report((92, "Syncing cache backup..."));
                    try
                    {
                        backupSynced = await TrySyncBackupAsync(resolvedBackupFolder, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Post-cleanup backup sync warning: " + ex.Message, LoggingFrequency.DebugLogging);
                        backupSynced = false;
                    }
                }

                if (backupSynced || string.IsNullOrWhiteSpace(resolvedBackupFolder))
                {
                    OrphanMaintenanceLock.ClearCompactionSuppression(_stagingParentDirectory);
                    try { _markMaintenanceCompletedAction(); } catch { }
                }
                else
                {
                    OrphanMaintenanceLock.RecordCompactionWithoutBackupSync(_stagingParentDirectory);
                    if (_syncBackupAsync == null)
                    {
                        try { CacheService.MarkMaintenanceCompletedStatic(syncedBackup: false, _stagingParentDirectory); } catch { }
                    }
                }

                if (maintenanceLock != null)
                {
                    maintenanceLock.Dispose();
                    maintenanceLock = null;
                }

                long afterBytes = CacheInventory.SumDbFilesSize(_explorerCacheDirectory, out _);
                progress?.Report((100, "Cleanup complete"));

                return new OrphanCleanResult
                {
                    Ok = true,
                    ExplorerWasRestarted = explorerClosed,
                    BackupSynced = backupSynced,
                    Mode = options.Mode,
                    IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    RemovedEntriesCount = stageRes.RemovedSlotsCount,
                    ProtectedEntriesPreservedCount = analysis.ProtectedOfflineCount,
                    BeforeBytes = analysis.TotalCacheBytes,
                    AfterBytes = afterBytes,
                    Message = $"Removed {stageRes.RemovedSlotsCount} orphaned entries ({CacheService.FormatByteSizeInvariant(Math.Max(0, analysis.TotalCacheBytes - afterBytes))} reclaimed) while preserving {analysis.ProtectedOfflineCount} protected offline entries.",
                    LockingProcessesObserved = lockers
                };
            }
            catch (OperationCanceledException)
            {
                if (explorerClosed && !explorerRestarted)
                {
                    explorerRestarted = true;
                    try { await _restartExplorerAsync().ConfigureAwait(false); } catch { }
                }
                return new OrphanCleanResult
                {
                    Ok = false,
                    Canceled = true,
                    ExplorerWasRestarted = explorerClosed,
                    Mode = options.Mode,
                    IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    FailureReason = "Orphan cleanup was canceled."
                };
            }
            finally
            {
                if (explorerClosed && !explorerRestarted)
                {
                    explorerRestarted = true;
                    try { await _restartExplorerAsync().ConfigureAwait(false); } catch { }
                }

                if (maintenanceLock != null)
                {
                    try { maintenanceLock.Dispose(); } catch { }
                }

                TryDeleteDirectorySafe(stagingDir);
                TryDeleteDirectorySafe(rollbackDir);
                Interlocked.Decrement(ref _maintenanceCounter);
            }
        }

        private bool TryStageValidateAndSnapshot(
            OrphanCleanOptions options,
            long beforeBytes,
            bool explorerClosed,
            IReadOnlySet<ulong> hashesToRemove,
            string stagingDir,
            string rollbackDir,
            IProgress<int> codecProgress,
            IProgress<(int Percent, string Phase)>? progress,
            CancellationToken cancellationToken,
            out ThumbCacheCompactResult stageRes,
            out List<string> stagedFileNames,
            out List<string> rollbackFileNames,
            out OrphanCleanResult? failureResult)
        {
            stageRes = options.Mode == OrphanCleanupMode.Compact
                ? ThumbCacheBinaryCodec.CompactDirectory(_explorerCacheDirectory, stagingDir, hashesToRemove, codecProgress, cancellationToken)
                : ThumbCacheBinaryCodec.LogicalEvictInStaging(_explorerCacheDirectory, stagingDir, hashesToRemove, codecProgress, cancellationToken);

            if (!stageRes.Ok)
            {
                stagedFileNames = new List<string>();
                rollbackFileNames = new List<string>();
                failureResult = new OrphanCleanResult
                {
                    Ok = false,
                    ExplorerWasRestarted = explorerClosed,
                    Mode = options.Mode,
                    IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    BeforeBytes = beforeBytes,
                    FailureReason = stageRes.FailureReason
                };
                return false;
            }

            ThumbCacheInventory stagedValidation = ThumbCacheBinaryCodec.InspectDirectory(
                stagingDir,
                strictBlockWalk: true,
                cancellationToken);
            if (!stagedValidation.Valid)
            {
                stagedFileNames = new List<string>();
                rollbackFileNames = new List<string>();
                failureResult = new OrphanCleanResult
                {
                    Ok = false,
                    ExplorerWasRestarted = explorerClosed,
                    Mode = options.Mode,
                    IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    BeforeBytes = beforeBytes,
                    FailureReason = "Staged output failed structural validation: " + stagedValidation.FailureReason
                };
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            progress?.Report((60, "Creating rollback snapshot..."));
            stagedFileNames = stageRes.ModifiedFileNames.Count > 0
                ? OrderThumbCacheFileNamesIdxLast(stageRes.ModifiedFileNames.Where(n => File.Exists(Path.Combine(stagingDir, n))))
                : OrderThumbCacheFileNamesIdxLast(Directory.GetFiles(stagingDir, "thumbcache_*.db").Select(Path.GetFileName)!);

            rollbackFileNames = OrderThumbCacheFileNamesIdxLast(SnapshotExistingThumbCacheFiles(_explorerCacheDirectory, rollbackDir));
            failureResult = null;
            return true;
        }

        private bool VerifyOrphanContributingVolumesMounted(
            IReadOnlyList<VolumeDescriptor> orphanContributingVols,
            OrphanCleanOptions options,
            bool explorerClosed,
            long beforeBytes,
            string stageContext,
            out OrphanCleanResult? failureResult)
        {
            foreach (VolumeDescriptor vol in orphanContributingVols)
            {
                if (!_volumeProvider.IsVolumeStillMountedAndMatching(vol))
                {
                    failureResult = new OrphanCleanResult
                    {
                        Ok = false,
                        ExplorerWasRestarted = explorerClosed,
                        Mode = options.Mode,
                        IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        BeforeBytes = beforeBytes,
                        FailureReason = $"Volume '{vol.Label ?? vol.DriveLetter ?? vol.VolumeId}' disconnected {stageContext}; aborted fail-closed."
                    };
                    return false;
                }
            }

            failureResult = null;
            return true;
        }

        private static Dictionary<string, (long Length, DateTime LastWriteUtc)> CaptureThumbCacheFingerprints(string directory)
        {
            var map = new Dictionary<string, (long Length, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return map;

            try
            {
                foreach (string filePath in Directory.GetFiles(directory, "thumbcache_*.db"))
                {
                    if (PathSecurity.IsReparsePoint(filePath))
                        continue;

                    string? name = Path.GetFileName(filePath);
                    if (string.IsNullOrEmpty(name))
                        continue;

                    var fi = new FileInfo(filePath);
                    if (fi.Exists)
                        map[name] = (fi.Length, fi.LastWriteTimeUtc);
                }
            }
            catch
            {
                // Best-effort fingerprint snapshot; mismatch will safely trigger re-stage under closed Explorer.
            }

            return map;
        }

        private static bool ThumbCacheFingerprintsMatch(
            Dictionary<string, (long Length, DateTime LastWriteUtc)> before,
            Dictionary<string, (long Length, DateTime LastWriteUtc)> after)
        {
            if (before.Count != after.Count)
                return false;

            foreach (var kvp in before)
            {
                if (!after.TryGetValue(kvp.Key, out var current))
                    return false;

                if (current.Length != kvp.Value.Length || current.LastWriteUtc != kvp.Value.LastWriteUtc)
                    return false;
            }

            return true;
        }

        private static void RecreateCleanWorkDirectory(string dir)
        {
            TryDeleteDirectorySafe(dir);
            Directory.CreateDirectory(dir);
        }

        private bool TrySwapStagedFiles(
            string stagingDir,
            string targetDir,
            IReadOnlyList<string> fileNames,
            out List<string> modifiedFiles,
            out Exception? error)
        {
            modifiedFiles = new List<string>();
            error = null;

            if (_swapFileHookForTesting != null)
            {
                Dictionary<string, (long Length, DateTime LastWriteUtc)> beforeHook = CaptureThumbCacheFingerprints(targetDir);
                try
                {
                    _swapFileHookForTesting(stagingDir, targetDir, fileNames);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex;
                    Dictionary<string, (long Length, DateTime LastWriteUtc)> afterHook = CaptureThumbCacheFingerprints(targetDir);
                    foreach (string name in fileNames)
                    {
                        bool existedBefore = beforeHook.TryGetValue(name, out var prev);
                        bool existsAfter = afterHook.TryGetValue(name, out var curr);
                        if (existedBefore != existsAfter || (existedBefore && (prev.Length != curr.Length || prev.LastWriteUtc != curr.LastWriteUtc)))
                        {
                            modifiedFiles.Add(name);
                        }
                    }
                    return false;
                }
            }

            try
            {
                foreach (string fileName in fileNames)
                {
                    string src = Path.Combine(stagingDir, fileName);
                    string dst = Path.Combine(targetDir, fileName);
                    PathSecurity.EnsureSafeFileForWrite(dst);
                    CacheBackupEngine.CopyFileToDestinationSharedReadWrite(src, dst);
                    modifiedFiles.Add(fileName);
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                return false;
            }
        }

        private static List<string> SnapshotExistingThumbCacheFiles(string sourceDir, string rollbackDir)
        {
            var backedUp = new List<string>();
            foreach (string filePath in Directory.GetFiles(sourceDir, "thumbcache_*.db"))
            {
                string? name = Path.GetFileName(filePath);
                if (string.IsNullOrEmpty(name) || PathSecurity.IsReparsePoint(filePath))
                    continue;

                string dst = Path.Combine(rollbackDir, name);
                CacheBackupEngine.CopyFileSharedRead(filePath, dst);
                backedUp.Add(name);
            }
            return backedUp;
        }

        private static bool RestoreRollbackFiles(string rollbackDir, string targetDir, IReadOnlyList<string> fileNames)
        {
            bool allSucceeded = true;
            foreach (string name in fileNames)
            {
                string src = Path.Combine(rollbackDir, name);
                string dst = Path.Combine(targetDir, name);
                if (!File.Exists(src))
                    continue;

                try
                {
                    PathSecurity.EnsureSafeFileForWrite(dst);
                    CacheBackupEngine.CopyFileToDestinationSharedReadWrite(src, dst);
                }
                catch (Exception ex)
                {
                    allSucceeded = false;
                    WriteLine($"Failed to restore rollback file '{name}': {ex.Message}", LoggingFrequency.DebugLogging);
                }
            }
            return allSucceeded;
        }

        private static List<string> OrderThumbCacheFileNamesIdxLast(IEnumerable<string> fileNames)
        {
            return fileNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => string.Equals(n, "thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string FormatErrorDescription(int code)
        {
            if ((code & unchecked((int)0x80000000)) != 0)
            {
                return Marshal.GetExceptionForHR(code)?.Message ?? $"HRESULT 0x{code:X8}";
            }
            return new Win32Exception(code).Message;
        }

        private sealed class InlineProgress<T> : IProgress<T>
        {
            private readonly Action<T> _handler;
            public InlineProgress(Action<T> handler) => _handler = handler;
            public void Report(T value) => _handler(value);
        }

        private string? TryResolveBackupFolderPath()
        {
            if (!string.IsNullOrWhiteSpace(_backupFolderOverride))
                return _backupFolderOverride;

            return CacheBackupPathPolicy.TryGetBackupPath(out string path) ? path : null;
        }

        private async Task<bool> TrySyncBackupAsync(string backupFolder, CancellationToken cancellationToken)
        {
            if (_syncBackupAsync != null)
            {
                return await _syncBackupAsync(cancellationToken).ConfigureAwait(false);
            }

            try
            {
                // Only sync automatically if an existing backup snapshot is already stored there
                bool hasExistingBackup = Directory.Exists(backupFolder) &&
                    Directory.EnumerateFiles(backupFolder, "thumbcache_*.db").Any();
                if (!hasExistingBackup)
                    return false;

                CacheOperationResult res = await CacheBackupEngine.BackupThumbsCacheDetailedAsync(
                    new Progress<int>(),
                    cancellationToken,
                    acquireLock: false).ConfigureAwait(false);
                return res.Succeeded;
            }
            catch (Exception ex)
            {
                WriteLine("Post-cleanup backup sync failed: " + ex.Message, LoggingFrequency.DebugLogging);
                return false;
            }
        }

        private static void AddSlotBytesToBucket(long[] bucketTotals, ThumbCacheIndexSlotEntry slot)
        {
            int count = Math.Min(bucketTotals.Length, slot.StreamBlockSizes.Length);
            for (int s = 0; s < count; s++)
            {
                bucketTotals[s] += slot.StreamBlockSizes[s];
            }
        }

        private CatalogStatsSnapshot SafeReadCatalogStats()
        {
            try { return _store.GetCatalogStats(); }
            catch { return new CatalogStatsSnapshot { DatabasePath = _store.DatabasePath }; }
        }

        private CancellationTokenSource? TryStartJobSlot(string state, string jobKind, string phase)
        {
            CatalogStatsSnapshot stats = SafeReadCatalogStats();
            CancellationTokenSource cts;
            OrphanJobStatus snapshot;
            lock (_jobSync)
            {
                if (_activeJobCts != null)
                    return null;

                cts = new CancellationTokenSource();
                _activeJobCts = cts;
                _currentStatus = _currentStatus with
                {
                    State = state,
                    JobKind = jobKind,
                    Percent = 5,
                    Phase = phase,
                    Canceling = false,
                    CatalogStats = stats
                };
                snapshot = _currentStatus;
            }

            SafeEmitStatus(snapshot);
            return cts;
        }

        private void UpdateActiveJobProgress(
            CancellationTokenSource cts,
            string state,
            string jobKind,
            int pct,
            string phase,
            CatalogStatsSnapshot? refreshedStats = null)
        {
            OrphanJobStatus snapshot;
            lock (_jobSync)
            {
                if (!ReferenceEquals(_activeJobCts, cts) || cts.IsCancellationRequested)
                    return;

                _currentStatus = _currentStatus with
                {
                    State = state,
                    JobKind = jobKind,
                    Percent = Math.Clamp(pct, 0, 99),
                    Phase = phase,
                    Canceling = false,
                    CatalogStats = refreshedStats ?? _currentStatus.CatalogStats
                };
                snapshot = _currentStatus;
            }

            SafeEmitStatus(snapshot);
        }

        private void CompleteJobSlot(CancellationTokenSource cts, Func<OrphanJobStatus, OrphanJobStatus> updater)
        {
            OrphanJobStatus snapshot;
            lock (_jobSync)
            {
                if (ReferenceEquals(_activeJobCts, cts))
                {
                    _activeJobCts = null;
                }
                _currentStatus = updater(_currentStatus);
                snapshot = _currentStatus;
            }

            cts.Dispose();
            SafeEmitStatus(snapshot);
        }

        private void EmitStatusUpdate(Func<OrphanJobStatus, OrphanJobStatus> updater)
        {
            OrphanJobStatus snapshot;
            lock (_jobSync)
            {
                _currentStatus = updater(_currentStatus);
                snapshot = _currentStatus;
            }
            SafeEmitStatus(snapshot);
        }

        private void SafeEmitStatus(OrphanJobStatus snapshot)
        {
            Delegate[]? handlers = StatusChanged?.GetInvocationList();
            if (handlers == null)
                return;

            foreach (Delegate del in handlers)
            {
                try
                {
                    ((Action<OrphanJobStatus>)del)(snapshot);
                }
                catch (Exception ex)
                {
                    WriteLine("OrphanThumbnailService StatusChanged subscriber exception: " + ex.Message, LoggingFrequency.DebugLogging);
                }
            }
        }

        private static void TryDeleteDirectorySafe(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (Directory.Exists(path) && !PathSecurity.HasReparsePointOrJunctionInPath(path))
                    Directory.Delete(path, recursive: true);
            }
            catch { }
        }
    }
}
