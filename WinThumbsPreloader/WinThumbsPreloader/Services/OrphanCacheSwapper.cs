#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Executes atomic thumbnail cache staging, structural validation, rollback snapshots,
    /// Restart Manager inspection, live-mutation Explorer fallback, catalog pruning, and backup sync.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class OrphanCacheSwapper(
        string explorerCacheDirectory,
        ThumbnailCatalogStore store,
        IVolumeIdentityProvider volumeProvider,
        string stagingParentDirectory,
        string? backupFolderOverride,
        Func<Task> closeExplorerAsync,
        Func<Task> restartExplorerAsync,
        Func<CancellationToken, Task<bool>>? syncBackupAsync,
        Action markMaintenanceCompletedAction,
        Action<string, string, IReadOnlyList<string>>? swapFileHookForTesting,
        Func<CancellationToken, Task<OrphanAnalysisReport>> analyzeAsync,
        Action enterMaintenance,
        Action exitMaintenance)
    {
        private sealed class StagingContext
        {
            public required OrphanCleanOptions Options { get; init; }
            public required long BeforeBytes { get; init; }
            public required HashSet<ulong> HashesToRemove { get; init; }
            public required string StagingDir { get; init; }
            public required string RollbackDir { get; init; }
            public required IProgress<int> CodecProgress { get; init; }
            public required IProgress<(int Pct, string Phase)>? Progress { get; init; }
            public required List<VolumeDescriptor> OrphanContributingVols { get; init; }
            public bool ExplorerClosed { get; set; }
            public ThumbCacheCompactResult StageRes { get; set; } = new();
            public List<string> StagedFileNames { get; set; } = new();
            public List<string> RollbackFileNames { get; set; } = new();
        }

        public async Task<OrphanCleanResult> ExecuteCleanAsync(
            OrphanCleanOptions options,
            IProgress<(int Pct, string Phase)>? progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(explorerCacheDirectory) ||
                !Directory.Exists(explorerCacheDirectory) ||
                PathSecurity.HasReparsePointOrJunctionInPath(explorerCacheDirectory))
            {
                return BuildFailedResult(options, false, 0,
                    "Explorer thumbnail cache directory is missing or failed reparse-point safety checks.");
            }

            enterMaintenance();
            CacheMaintenanceLock.Lease? maintenanceLock = null;
            string? resolvedBackupFolder = TryResolveBackupFolderPath();
            bool explorerClosed = false;
            bool explorerRestarted = false;
            string? stagingDir = null;
            string? rollbackDir = null;

            try
            {
                CacheMaintenanceLock.AcquireStatus lockStatus = CacheMaintenanceLock.TryAcquire(
                    resolvedBackupFolder, out maintenanceLock, out _, out string? lockErr, stagingParentDirectory);

                if (lockStatus != CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    return BuildFailedResult(options, false, 0,
                        lockErr ?? "Another backup, restore, or orphan maintenance operation is already in progress.");
                }

                progress?.Report((10, "Running safety analysis before cleanup..."));
                OrphanAnalysisReport analysis = await analyzeAsync(cancellationToken).ConfigureAwait(false);
                if (!analysis.Valid)
                    return BuildFailedResult(options, false, 0, analysis.FailureReason);

                HashSet<ulong> hashesToRemove = SelectHashesToRemove(analysis, options);
                bool hasCompactableSlack = options.Mode == OrphanCleanupMode.Compact && analysis.InternalSlackBytes >= 4096;
                if (hashesToRemove.Count == 0 && !hasCompactableSlack)
                {
                    return new OrphanCleanResult
                    {
                        Ok = true, Mode = options.Mode, IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        RemovedEntriesCount = 0, ProtectedEntriesPreservedCount = analysis.ProtectedOfflineCount,
                        BeforeBytes = analysis.TotalCacheBytes, AfterBytes = analysis.TotalCacheBytes,
                        Message = "No confirmed orphan thumbnails or significant slack require cleanup."
                    };
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!TryCollectMountedOrphanVolumes(analysis, options, out List<VolumeDescriptor> orphanContributingVols, out OrphanCleanResult? volFail))
                    return volFail!;

                if (PathSecurity.HasReparsePointOrJunctionInPath(stagingParentDirectory))
                    return BuildFailedResult(options, false, 0, "Staging parent directory traverses a reparse point or junction.");

                string runId = Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(stagingParentDirectory);
                stagingDir = Path.Combine(stagingParentDirectory, "stage_" + runId);
                rollbackDir = Path.Combine(stagingParentDirectory, "rollback_" + runId);
                Directory.CreateDirectory(stagingDir);
                Directory.CreateDirectory(rollbackDir);

                var ctx = new StagingContext
                {
                    Options = options, BeforeBytes = analysis.TotalCacheBytes, HashesToRemove = hashesToRemove,
                    StagingDir = stagingDir, RollbackDir = rollbackDir, Progress = progress, OrphanContributingVols = orphanContributingVols,
                    CodecProgress = new InlineProgress<int>(pct => progress?.Report((25 + (pct * 30) / 100, "Writing cleaned cache files...")))
                };

                if (options.Mode == OrphanCleanupMode.Compact)
                {
                    // Stop Explorer BEFORE snapshot/compaction so live thumbcache handles cannot tear CMMM blocks mid-copy
                    progress?.Report((20, "Stopping Explorer and releasing thumbcache handles..."));
                    explorerClosed = true;
                    ctx.ExplorerClosed = true;
                    await closeExplorerAsync().ConfigureAwait(false);

                    if (!VerifyOrphanContributingVolumesMounted(ctx, "before compaction", out OrphanCleanResult? compactDisconnect))
                        return compactDisconnect!;
                }

                progress?.Report((25, options.Mode == OrphanCleanupMode.Compact
                    ? "Staging compacted thumbcache files..."
                    : "Staging logically evicted thumbcache files..."));

                Dictionary<string, (long Length, DateTime LastWriteUtc)>? preStageFingerprints =
                    options.Mode == OrphanCleanupMode.LogicalOnly && !explorerClosed
                        ? CaptureThumbCacheFingerprints(explorerCacheDirectory)
                        : null;

                if (!TryStageValidateAndSnapshot(ctx, cancellationToken, out OrphanCleanResult? stageFail))
                    return stageFail!;

                if (!VerifyOrphanContributingVolumesMounted(ctx, "right before swap", out OrphanCleanResult? preSwapDisconnect))
                    return preSwapDisconnect!;

                if (preStageFingerprints != null &&
                    !ThumbCacheFingerprintsMatch(preStageFingerprints, CaptureThumbCacheFingerprints(explorerCacheDirectory)))
                {
                    // Live thumbcache_*.db mutated during live staging: close Explorer cleanly and re-stage so we never swap stale files.
                    explorerClosed = true;
                    OrphanCleanResult? restageFail = await CloseExplorerAndRestageAsync(
                        ctx, 74, "Cache changed during live eviction; closing Explorer to re-stage...",
                        "after live mutation re-stage", partiallyWrittenFiles: null, cancellationToken).ConfigureAwait(false);
                    if (restageFail != null)
                        return restageFail;
                }

                string[] targetExplorerPaths = ctx.StagedFileNames
                    .Select(n => Path.Combine(explorerCacheDirectory, n)).Where(File.Exists).ToArray();
                IReadOnlyList<LockingProcessInfo> lockers = RestartManagerHelper.GetLockingProcesses(targetExplorerPaths);

                (bool swapSucceeded, bool rolledBack, string? swapError, OrphanCleanResult? abortResult) =
                    await ExecuteSwapWithLiveRetryAsync(ctx, cancellationToken).ConfigureAwait(false);
                explorerClosed = ctx.ExplorerClosed;
                if (abortResult != null)
                    return abortResult;

                if (explorerClosed && !explorerRestarted)
                {
                    explorerRestarted = true;
                    progress?.Report((86, "Restarting Windows Explorer..."));
                    try { await restartExplorerAsync().ConfigureAwait(false); } catch { }
                }

                if (!swapSucceeded)
                {
                    return new OrphanCleanResult
                    {
                        Ok = false, RolledBack = rolledBack, ExplorerWasRestarted = explorerClosed,
                        Mode = options.Mode, IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                        BeforeBytes = analysis.TotalCacheBytes, AfterBytes = CacheInventory.SumDbFilesSize(explorerCacheDirectory, out _),
                        FailureReason = swapError ?? "Failed to swap compacted cache files.", LockingProcessesObserved = lockers
                    };
                }

                bool backupSynced = await PostSwapFinalizeAsync(options, hashesToRemove, resolvedBackupFolder, progress).ConfigureAwait(false);
                maintenanceLock.Dispose();
                maintenanceLock = null;

                long afterBytes = CacheInventory.SumDbFilesSize(explorerCacheDirectory, out _);
                progress?.Report((100, "Cleanup complete"));

                return new OrphanCleanResult
                {
                    Ok = true, ExplorerWasRestarted = explorerClosed, BackupSynced = backupSynced,
                    Mode = options.Mode, IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    RemovedEntriesCount = ctx.StageRes.RemovedSlotsCount, ProtectedEntriesPreservedCount = analysis.ProtectedOfflineCount,
                    BeforeBytes = analysis.TotalCacheBytes, AfterBytes = afterBytes,
                    Message = $"Removed {ctx.StageRes.RemovedSlotsCount} orphaned entries ({CacheService.FormatByteSizeInvariant(Math.Max(0, analysis.TotalCacheBytes - afterBytes))} reclaimed) while preserving {analysis.ProtectedOfflineCount} protected offline entries.",
                    LockingProcessesObserved = lockers
                };
            }
            catch (OperationCanceledException)
            {
                return new OrphanCleanResult
                {
                    Ok = false, Canceled = true, ExplorerWasRestarted = explorerClosed,
                    Mode = options.Mode, IncludedUnattributedLegacy = options.IncludeUnattributedLegacy,
                    FailureReason = "Orphan cleanup was canceled."
                };
            }
            finally
            {
                if (explorerClosed && !explorerRestarted)
                {
                    explorerRestarted = true;
                    try { await restartExplorerAsync().ConfigureAwait(false); } catch { }
                }

                try { maintenanceLock?.Dispose(); } catch { }
                TryDeleteDirectorySafe(stagingDir);
                TryDeleteDirectorySafe(rollbackDir);
                exitMaintenance();
            }
        }

        private async Task<(bool Succeeded, bool RolledBack, string? Error, OrphanCleanResult? AbortResult)> ExecuteSwapWithLiveRetryAsync(
            StagingContext ctx,
            CancellationToken cancellationToken)
        {
            ctx.Progress?.Report((78, "Swapping cleaned cache into Explorer..."));
            if (TrySwapStagedFiles(ctx.StagingDir, explorerCacheDirectory, ctx.StagedFileNames, out List<string> partiallyWrittenFiles, out Exception? swapEx))
                return (true, false, null, null);

            if ((swapEx is IOException || swapEx is UnauthorizedAccessException) &&
                ctx.Options.Mode == OrphanCleanupMode.LogicalOnly &&
                !ctx.ExplorerClosed)
            {
                OrphanCleanResult? retryStageFail = await CloseExplorerAndRestageAsync(
                    ctx, 75, "Releasing Explorer locks and re-staging logical eviction...",
                    "after Explorer close re-stage", partiallyWrittenFiles, cancellationToken).ConfigureAwait(false);
                if (retryStageFail != null)
                    return (false, false, null, retryStageFail);

                if (TrySwapStagedFiles(ctx.StagingDir, explorerCacheDirectory, ctx.StagedFileNames, out _, out Exception? retryEx))
                    return (true, false, null, null);

                bool rolledBackRetry = RestoreRollbackFiles(ctx.RollbackDir, explorerCacheDirectory, ctx.RollbackFileNames);
                return (false, rolledBackRetry, retryEx?.Message, null);
            }

            bool rolledBack = RestoreRollbackFiles(ctx.RollbackDir, explorerCacheDirectory, ctx.RollbackFileNames);
            return (false, rolledBack, swapEx?.Message, null);
        }

        private async Task<OrphanCleanResult?> CloseExplorerAndRestageAsync(
            StagingContext ctx,
            int progressPct,
            string progressPhase,
            string verifyContext,
            List<string>? partiallyWrittenFiles,
            CancellationToken cancellationToken)
        {
            ctx.Progress?.Report((progressPct, progressPhase));
            ctx.ExplorerClosed = true;
            await closeExplorerAsync().ConfigureAwait(false);

            if (partiallyWrittenFiles != null && partiallyWrittenFiles.Count > 0)
                RestoreRollbackFiles(ctx.RollbackDir, explorerCacheDirectory, partiallyWrittenFiles);

            RecreateCleanWorkDirectory(ctx.StagingDir);
            RecreateCleanWorkDirectory(ctx.RollbackDir);

            if (!TryStageValidateAndSnapshot(ctx, cancellationToken, out OrphanCleanResult? stageFail))
                return stageFail;

            if (!VerifyOrphanContributingVolumesMounted(ctx, verifyContext, out OrphanCleanResult? disconnectFail))
                return disconnectFail;

            return null;
        }

        private async Task<bool> PostSwapFinalizeAsync(
            OrphanCleanOptions options,
            HashSet<ulong> hashesToRemove,
            string? resolvedBackupFolder,
            IProgress<(int Pct, string Phase)>? progress)
        {
            if (hashesToRemove.Count > 0)
            {
                try { store.RemoveEntriesByHashes(hashesToRemove, CancellationToken.None); }
                catch (Exception ex) { WriteLine("Post-swap catalog prune warning: " + ex.Message, LoggingFrequency.DebugLogging); }
            }

            bool backupSynced = false;
            if (options.SyncBackupAfterClean && !string.IsNullOrWhiteSpace(resolvedBackupFolder))
            {
                progress?.Report((92, "Syncing cache backup..."));
                backupSynced = await TrySyncBackupAsync(resolvedBackupFolder, CancellationToken.None).ConfigureAwait(false);
            }

            if (backupSynced || string.IsNullOrWhiteSpace(resolvedBackupFolder))
            {
                OrphanMaintenanceLock.ClearCompactionSuppression(stagingParentDirectory);
                try { markMaintenanceCompletedAction(); } catch { }
            }
            else
            {
                OrphanMaintenanceLock.RecordCompactionWithoutBackupSync(stagingParentDirectory);
                if (syncBackupAsync == null)
                {
                    try { CacheService.MarkMaintenanceCompletedStatic(syncedBackup: false, stagingParentDirectory); } catch { }
                }
            }

            return backupSynced;
        }

        private async Task<bool> TrySyncBackupAsync(string backupFolder, CancellationToken cancellationToken)
        {
            try
            {
                if (syncBackupAsync != null)
                    return await syncBackupAsync(cancellationToken).ConfigureAwait(false);

                // Only sync automatically if an existing backup snapshot is already stored there
                bool hasExistingBackup = Directory.Exists(backupFolder) &&
                    Directory.EnumerateFiles(backupFolder, "thumbcache_*.db").Any();
                if (!hasExistingBackup)
                    return false;

                CacheOperationResult res = await CacheBackupEngine.BackupThumbsCacheDetailedAsync(
                    new Progress<int>(), cancellationToken, acquireLock: false).ConfigureAwait(false);
                return res.Succeeded;
            }
            catch (Exception ex)
            {
                WriteLine("Post-cleanup backup sync failed: " + ex.Message, LoggingFrequency.DebugLogging);
                return false;
            }
        }

        private static HashSet<ulong> SelectHashesToRemove(OrphanAnalysisReport analysis, OrphanCleanOptions options)
        {
            var hashes = new HashSet<ulong>(analysis.ConfirmedOrphanHashes);
            if (options.IncludeUnattributedLegacy)
                hashes.UnionWith(analysis.UnattributedLegacyHashes);

            // Never remove any hash belonging to a protected offline/pinned volume under any condition
            hashes.ExceptWith(analysis.ProtectedOfflineHashes);
            return hashes;
        }

        private bool TryCollectMountedOrphanVolumes(
            OrphanAnalysisReport analysis,
            OrphanCleanOptions options,
            out List<VolumeDescriptor> orphanContributingVols,
            out OrphanCleanResult? failureResult)
        {
            IReadOnlyList<VolumeDescriptor> liveBeforeClean = volumeProvider.GetVolumesSnapshot(CancellationToken.None);
            var liveVolsById = liveBeforeClean.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
            orphanContributingVols = new List<VolumeDescriptor>();

            foreach (OrphanVolumeSummary vs in analysis.Volumes)
            {
                if (vs.OrphanSlotsCount <= 0)
                    continue;

                if (!liveVolsById.TryGetValue(vs.VolumeId, out VolumeDescriptor? liveVol) ||
                    liveVol.Status != VolumeProbeStatus.Online ||
                    !volumeProvider.IsVolumeStillMountedAndMatching(liveVol))
                {
                    failureResult = BuildFailedResult(options, false, analysis.TotalCacheBytes,
                        $"Volume '{vs.DisplayName}' disconnected or changed identity before cleanup; aborted fail-closed.");
                    return false;
                }
                orphanContributingVols.Add(liveVol);
            }

            failureResult = null;
            return true;
        }

        private bool TryStageValidateAndSnapshot(
            StagingContext ctx,
            CancellationToken cancellationToken,
            out OrphanCleanResult? failureResult)
        {
            ThumbCacheCompactResult res = ctx.Options.Mode == OrphanCleanupMode.Compact
                ? ThumbCacheBinaryCodec.CompactDirectory(explorerCacheDirectory, ctx.StagingDir, ctx.HashesToRemove, ctx.CodecProgress, cancellationToken)
                : ThumbCacheBinaryCodec.LogicalEvictInStaging(explorerCacheDirectory, ctx.StagingDir, ctx.HashesToRemove, ctx.CodecProgress, cancellationToken);

            ctx.StageRes = res;
            if (!res.Ok)
            {
                ctx.StagedFileNames.Clear();
                ctx.RollbackFileNames.Clear();
                failureResult = BuildFailedResult(ctx.Options, ctx.ExplorerClosed, ctx.BeforeBytes, res.FailureReason);
                return false;
            }

            ThumbCacheInventory stagedValidation = ThumbCacheBinaryCodec.InspectDirectory(ctx.StagingDir, strictBlockWalk: true, cancellationToken);
            if (!stagedValidation.Valid)
            {
                ctx.StagedFileNames.Clear();
                ctx.RollbackFileNames.Clear();
                failureResult = BuildFailedResult(ctx.Options, ctx.ExplorerClosed, ctx.BeforeBytes,
                    "Staged output failed structural validation: " + stagedValidation.FailureReason);
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();

            ctx.Progress?.Report((60, "Creating rollback snapshot..."));
            ctx.StagedFileNames = res.ModifiedFileNames.Count > 0
                ? OrderThumbCacheFileNamesIdxLast(res.ModifiedFileNames.Where(n => File.Exists(Path.Combine(ctx.StagingDir, n))))
                : OrderThumbCacheFileNamesIdxLast(Directory.GetFiles(ctx.StagingDir, "thumbcache_*.db").Select(Path.GetFileName)!);

            ctx.RollbackFileNames = OrderThumbCacheFileNamesIdxLast(SnapshotExistingThumbCacheFiles(explorerCacheDirectory, ctx.RollbackDir));
            failureResult = null;
            return true;
        }

        private bool VerifyOrphanContributingVolumesMounted(StagingContext ctx, string stageContext, out OrphanCleanResult? failureResult)
        {
            foreach (VolumeDescriptor vol in ctx.OrphanContributingVols)
            {
                if (!volumeProvider.IsVolumeStillMountedAndMatching(vol))
                {
                    failureResult = BuildFailedResult(ctx.Options, ctx.ExplorerClosed, ctx.BeforeBytes,
                        $"Volume '{vol.Label ?? vol.DriveLetter ?? vol.VolumeId}' disconnected {stageContext}; aborted fail-closed.");
                    return false;
                }
            }

            failureResult = null;
            return true;
        }

        private static OrphanCleanResult BuildFailedResult(OrphanCleanOptions options, bool explorerWasRestarted, long beforeBytes, string? failureReason) =>
            new()
            {
                Ok = false, ExplorerWasRestarted = explorerWasRestarted, Mode = options.Mode,
                IncludedUnattributedLegacy = options.IncludeUnattributedLegacy, BeforeBytes = beforeBytes, FailureReason = failureReason
            };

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
                    var fi = string.IsNullOrEmpty(name) ? null : new FileInfo(filePath);
                    if (fi is { Exists: true })
                        map[name!] = (fi.Length, fi.LastWriteTimeUtc);
                }
            }
            catch { }

            return map;
        }

        private static bool ThumbCacheFingerprintsMatch(
            Dictionary<string, (long Length, DateTime LastWriteUtc)> before,
            Dictionary<string, (long Length, DateTime LastWriteUtc)> after) =>
            before.Count == after.Count &&
            before.All(kvp => after.TryGetValue(kvp.Key, out var current) &&
                current.Length == kvp.Value.Length && current.LastWriteUtc == kvp.Value.LastWriteUtc);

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

            if (swapFileHookForTesting != null)
            {
                Dictionary<string, (long Length, DateTime LastWriteUtc)> beforeHook = CaptureThumbCacheFingerprints(targetDir);
                try
                {
                    swapFileHookForTesting(stagingDir, targetDir, fileNames);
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
                            modifiedFiles.Add(name);
                    }
                    return false;
                }
            }

            try
            {
                foreach (string fileName in fileNames)
                {
                    string dst = Path.Combine(targetDir, fileName);
                    PathSecurity.EnsureSafeFileForWrite(dst);
                    CacheBackupEngine.CopyFileToDestinationSharedReadWrite(Path.Combine(stagingDir, fileName), dst);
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

                CacheBackupEngine.CopyFileSharedRead(filePath, Path.Combine(rollbackDir, name));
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

        private static List<string> OrderThumbCacheFileNamesIdxLast(IEnumerable<string> fileNames) =>
            fileNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => string.Equals(n, "thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

        private string? TryResolveBackupFolderPath() =>
            !string.IsNullOrWhiteSpace(backupFolderOverride)
                ? backupFolderOverride
                : (CacheBackupPathPolicy.TryGetBackupPath(out string path) ? path : null);

        private static void TryDeleteDirectorySafe(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try { if (Directory.Exists(path) && !PathSecurity.HasReparsePointOrJunctionInPath(path)) Directory.Delete(path, recursive: true); }
            catch { }
        }
    }
}
