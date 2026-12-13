#nullable enable
using System;
using System.Collections.Generic;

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

    internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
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
}
