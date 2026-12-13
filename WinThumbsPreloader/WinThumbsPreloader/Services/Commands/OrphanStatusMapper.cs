#nullable enable
using System;
using System.Linq;
using System.Runtime.Versioning;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Maps <see cref="OrphanJobStatus"/> domain models to camelCase WebView2 IPC DTOs.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class OrphanStatusMapper
    {
        public static object Map(OrphanJobStatus status)
        {
            CatalogStatsSnapshot? stats = status.CatalogStats;
            OrphanAnalysisReport? analysis = status.LastAnalysis;
            OrphanCleanResult? clean = status.LastCleanResult;
            CatalogIndexResult? catalog = status.LastCatalogResult;

            return new
            {
                state = status.State,
                jobKind = status.JobKind,
                percent = status.Percent,
                phase = status.Phase,
                message = status.Message,
                canceling = status.Canceling,
                catalogStats = stats == null ? null : new
                {
                    databasePath = stats.DatabasePath,
                    totalEntries = stats.TotalEntries,
                    distinctHashes = stats.DistinctHashes,
                    volumeCount = stats.VolumeCount,
                    pinnedVolumeCount = stats.PinnedVolumeCount,
                    databaseBytes = stats.DatabaseBytes,
                    databaseSizeFormatted = CacheService.FormatByteSizeInvariant(stats.DatabaseBytes),
                    lastIndexedIso = stats.LastIndexedUtcTicks > 0
                        ? new DateTime(stats.LastIndexedUtcTicks, DateTimeKind.Utc).ToString("O")
                        : null
                },
                lastAnalysis = analysis == null ? null : new
                {
                    valid = analysis.Valid,
                    failureReason = analysis.FailureReason,
                    analyzedAtIso = analysis.AnalyzedAtUtcTicks > 0
                        ? new DateTime(analysis.AnalyzedAtUtcTicks, DateTimeKind.Utc).ToString("O")
                        : null,
                    totalCacheBytes = analysis.TotalCacheBytes,
                    totalCacheFormatted = CacheService.FormatByteSizeInvariant(analysis.TotalCacheBytes),
                    activeEntriesCount = analysis.ActiveEntriesCount,
                    aliveCount = analysis.AliveCount,
                    aliveBytes = analysis.AliveBytes,
                    aliveFormatted = CacheService.FormatByteSizeInvariant(analysis.AliveBytes),
                    protectedOfflineCount = analysis.ProtectedOfflineCount,
                    protectedOfflineBytes = analysis.ProtectedOfflineBytes,
                    protectedOfflineFormatted = CacheService.FormatByteSizeInvariant(analysis.ProtectedOfflineBytes),
                    confirmedOrphanCount = analysis.ConfirmedOrphanCount,
                    confirmedOrphanBytes = analysis.ConfirmedOrphanBytes,
                    confirmedOrphanFormatted = CacheService.FormatByteSizeInvariant(analysis.ConfirmedOrphanBytes),
                    unattributedLegacyCount = analysis.UnattributedLegacyCount,
                    unattributedLegacyBytes = analysis.UnattributedLegacyBytes,
                    unattributedLegacyFormatted = CacheService.FormatByteSizeInvariant(analysis.UnattributedLegacyBytes),
                    internalSlackBytes = analysis.InternalSlackBytes,
                    internalSlackFormatted = CacheService.FormatByteSizeInvariant(analysis.InternalSlackBytes),
                    defaultReclaimableBytes = analysis.DefaultReclaimableBytes,
                    defaultReclaimableFormatted = CacheService.FormatByteSizeInvariant(analysis.DefaultReclaimableBytes),
                    withLegacyReclaimableBytes = analysis.WithLegacyReclaimableBytes,
                    withLegacyReclaimableFormatted = CacheService.FormatByteSizeInvariant(analysis.WithLegacyReclaimableBytes),
                    buckets = analysis.Buckets.Select(b => new
                    {
                        bucket = b.Bucket,
                        fileBytes = b.FileBytes,
                        fileFormatted = CacheService.FormatByteSizeInvariant(b.FileBytes),
                        aliveBytes = b.AliveBytes,
                        protectedOfflineBytes = b.ProtectedOfflineBytes,
                        confirmedOrphanBytes = b.ConfirmedOrphanBytes,
                        unattributedLegacyBytes = b.UnattributedLegacyBytes,
                        slackBytes = b.SlackBytes,
                        defaultReclaimableBytes = b.DefaultReclaimableBytes,
                        defaultReclaimableFormatted = CacheService.FormatByteSizeInvariant(b.DefaultReclaimableBytes)
                    }).ToArray(),
                    volumes = analysis.Volumes.Select(v => new
                    {
                        volumeId = v.VolumeId,
                        displayName = v.DisplayName,
                        kind = v.Kind.ToString(),
                        status = v.Status.ToString(),
                        isPinned = v.IsPinned,
                        promotedFailClosed = v.PromotedFailClosed,
                        driveLetter = v.DriveLetter,
                        uncRoot = v.UncRoot,
                        catalogedEntriesCount = v.CatalogedEntriesCount,
                        protectedSlotsCount = v.ProtectedSlotsCount,
                        orphanSlotsCount = v.OrphanSlotsCount,
                        protectionReason = v.ProtectionReason
                    }).ToArray(),
                    offlineHints = analysis.OfflineHints.Select(h => new
                    {
                        volumeId = h.VolumeId,
                        displayName = h.DisplayName,
                        kind = h.Kind.ToString(),
                        status = h.Status.ToString(),
                        driveLetter = h.DriveLetter,
                        uncRoot = h.UncRoot,
                        sourceHint = h.SourceHint,
                        errorReason = h.ErrorReason
                    }).ToArray()
                },
                lastCleanResult = clean == null ? null : new
                {
                    ok = clean.Ok,
                    canceled = clean.Canceled,
                    rolledBack = clean.RolledBack,
                    explorerWasRestarted = clean.ExplorerWasRestarted,
                    backupSynced = clean.BackupSynced,
                    mode = clean.Mode == OrphanCleanupMode.LogicalOnly ? "logicalOnly" : "compact",
                    includedUnattributedLegacy = clean.IncludedUnattributedLegacy,
                    removedEntriesCount = clean.RemovedEntriesCount,
                    protectedEntriesPreservedCount = clean.ProtectedEntriesPreservedCount,
                    beforeBytes = clean.BeforeBytes,
                    beforeFormatted = CacheService.FormatByteSizeInvariant(clean.BeforeBytes),
                    afterBytes = clean.AfterBytes,
                    afterFormatted = CacheService.FormatByteSizeInvariant(clean.AfterBytes),
                    reclaimedBytes = clean.ReclaimedBytes,
                    reclaimedFormatted = CacheService.FormatByteSizeInvariant(clean.ReclaimedBytes),
                    message = clean.Message,
                    failureReason = clean.FailureReason,
                    lockingProcessesObserved = clean.LockingProcessesObserved.Select(l => new
                    {
                        processId = l.ProcessId,
                        appName = l.AppName,
                        serviceName = l.ServiceName,
                        appType = l.AppType.ToString(),
                        isRestartable = l.IsRestartable
                    }).ToArray()
                },
                lastCatalogResult = catalog == null ? null : new
                {
                    ok = catalog.Ok,
                    canceled = catalog.Canceled,
                    itemsScanned = catalog.ItemsScanned,
                    itemsCataloged = catalog.ItemsCataloged,
                    itemsSkippedUnchanged = catalog.ItemsSkippedUnchanged,
                    skippedVirtualDrivesCount = catalog.SkippedVirtualDrivesCount,
                    volumesUpdated = catalog.VolumesUpdated,
                    elapsedMs = catalog.ElapsedMs,
                    failureReason = catalog.FailureReason
                }
            };
        }
    }
}
