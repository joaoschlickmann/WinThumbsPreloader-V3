#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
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

        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;
        private readonly OrphanAnalyzer _analyzer;
        private readonly OrphanCacheSwapper _cacheSwapper;
        private readonly object _jobSync = new();
        private CancellationTokenSource? _activeJobCts;
        private OrphanJobStatus _currentStatus;

        public event Action<OrphanJobStatus>? StatusChanged;

        public OrphanThumbnailService()
            : this(CacheInventory.ExplorerCacheDirectory, new ThumbnailCatalogStore(), new VolumeIdentityService(), new WindowsFileMetadataProbe())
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
            string cacheDir = explorerCacheDirectory ?? throw new ArgumentNullException(nameof(explorerCacheDirectory));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _volumeProvider = volumeProvider ?? throw new ArgumentNullException(nameof(volumeProvider));
            IFileMetadataProbe resolvedProbe = fileProbe ?? new WindowsFileMetadataProbe();
            string resolvedStagingParent = string.IsNullOrWhiteSpace(stagingParentDirectory)
                ? OrphanMaintenanceLock.GetDefaultWorkDirectory()
                : stagingParentDirectory.Trim();

            _analyzer = new OrphanAnalyzer(cacheDir, _store, _volumeProvider, resolvedProbe);
            _cacheSwapper = new OrphanCacheSwapper(
                cacheDir, _store, _volumeProvider, resolvedStagingParent, backupFolderOverride,
                closeExplorerAsync ?? ExplorerShellController.CloseExplorerAsync,
                restartExplorerAsync ?? ExplorerShellController.RestartExplorerAsync,
                syncBackupAsync, markMaintenanceCompletedAction ?? CacheService.MarkMaintenanceCompletedStatic,
                swapFileHookForTesting, ct => AnalyzeAsync(cancellationToken: ct),
                () => Interlocked.Increment(ref _maintenanceCounter),
                () => Interlocked.Decrement(ref _maintenanceCounter));

            _currentStatus = new OrphanJobStatus { State = "idle", Percent = 0, Phase = "Ready", CatalogStats = SafeReadCatalogStats() };
        }

        public OrphanJobStatus GetCurrentStatus()
        {
            CatalogStatsSnapshot stats = SafeReadCatalogStats();
            lock (_jobSync) { return _currentStatus with { CatalogStats = stats }; }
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
                UpdateStatus(s => s with
                {
                    CatalogStats = stats,
                    LastAnalysis = OrphanAnalyzer.UpdateAnalysisVolumePinState(s.LastAnalysis, volumeId, pinned)
                });
            }

            return changed;
        }

        public void CancelActiveJob()
        {
            OrphanJobStatus? cancelingSnapshot = null;
            lock (_jobSync)
            {
                if (_activeJobCts == null)
                    return;

                _activeJobCts.Cancel();
                _currentStatus = _currentStatus with { Phase = "Canceling active operation...", Canceling = true };
                cancelingSnapshot = _currentStatus;
            }

            if (cancelingSnapshot != null)
                SafeEmitStatus(cancelingSnapshot);
        }

        public bool StartAnalyzeJob() =>
            StartBackgroundJob(
                "analyzing", "analyze", "Inspecting thumbnail cache...",
                async cts =>
                {
                    var progress = new InlineProgress<(int Pct, string Phase)>(p => UpdateActiveJobProgress(cts, "analyzing", "analyze", p.Pct, p.Phase));
                    OrphanAnalysisReport report = await AnalyzeAsync(progress, cts.Token).ConfigureAwait(false);
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    return s => s with
                    {
                        State = report.Valid ? "completed" : "failed", JobKind = "analyze", Percent = 100,
                        Phase = report.Valid ? "Analysis complete" : "Analysis failed",
                        Message = report.Valid
                            ? $"Found {report.ConfirmedOrphanCount} confirmed orphans and {report.ProtectedOfflineCount} protected offline entries."
                            : report.FailureReason,
                        Canceling = false, CatalogStats = stats, LastAnalysis = report
                    };
                },
                canceledMessage: "Orphan analysis was canceled.");

        public bool StartCleanJob(OrphanCleanOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            return StartBackgroundJob(
                "cleaning", "clean", "Preparing cleanup...",
                async cts =>
                {
                    var progress = new InlineProgress<(int Pct, string Phase)>(p => UpdateActiveJobProgress(cts, "cleaning", "clean", p.Pct, p.Phase));
                    OrphanCleanResult cleanResult = await ExecuteCleanAsync(options, progress, cts.Token).ConfigureAwait(false);

                    // Refresh analysis automatically after cleanup
                    OrphanAnalysisReport? updatedReport = null;
                    if (cleanResult.Ok && !cts.IsCancellationRequested)
                    {
                        try { updatedReport = await AnalyzeAsync(cancellationToken: cts.Token).ConfigureAwait(false); } catch { }
                    }

                    CatalogStatsSnapshot cleanStats = SafeReadCatalogStats();
                    return s => s with
                    {
                        State = cleanResult.Canceled ? "canceled" : (cleanResult.Ok ? "completed" : "failed"),
                        JobKind = "clean", Percent = cleanResult.Ok ? 100 : 0,
                        Phase = cleanResult.Canceled ? "Canceled" : (cleanResult.Ok ? "Cleanup complete" : "Cleanup failed"),
                        Message = cleanResult.Ok ? cleanResult.Message : (cleanResult.FailureReason ?? cleanResult.Message),
                        Canceling = false, CatalogStats = cleanStats, LastAnalysis = updatedReport ?? s.LastAnalysis, LastCleanResult = cleanResult
                    };
                },
                canceledMessage: "Orphan cleanup was canceled.",
                failureUpdater: (ex, s, stats) => BuildTerminalFailure(s, "clean", "Failed", ex.Message, stats) with
                {
                    LastCleanResult = new OrphanCleanResult { Ok = false, FailureReason = ex.Message, Mode = options.Mode }
                });
        }

        public bool StartCatalogJob(IReadOnlyList<string>? roots = null) =>
            StartBackgroundJob(
                "indexing", "catalog", "Scanning connected drives...",
                async cts =>
                {
                    var indexer = new ThumbnailCatalogIndexer(_store, _volumeProvider);
                    long lastStatsTickMs = Environment.TickCount64;
                    var idxProgress = new InlineProgress<CatalogIndexProgress>(p =>
                    {
                        int rootsTotal = Math.Max(1, p.RootsTotal);
                        int sliceSize = 90 / rootsTotal;
                        int basePct = 5 + (p.RootsCompleted * 90) / rootsTotal;
                        int intraPct = sliceSize > 1 ? (int)Math.Floor((sliceSize - 1) * (p.RootItemsProcessed / (p.RootItemsProcessed + 15000.0))) : 0;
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
                        try { report = await AnalyzeAsync(cancellationToken: cts.Token).ConfigureAwait(false); } catch { }
                    }

                    string skippedNote = idxRes.SkippedVirtualDrivesCount > 0 ? $" ({idxRes.SkippedVirtualDrivesCount} virtual/cloud drive(s) skipped)" : string.Empty;
                    CatalogStatsSnapshot catalogStats = SafeReadCatalogStats();
                    return s => s with
                    {
                        State = idxRes.Canceled ? "canceled" : (idxRes.Ok ? "completed" : "failed"),
                        JobKind = "catalog", Percent = idxRes.Ok ? 100 : 0,
                        Phase = idxRes.Canceled ? "Canceled" : (idxRes.Ok ? "Catalog complete" : "Catalog failed"),
                        Message = idxRes.Ok
                            ? $"Cataloged {idxRes.ItemsCataloged:N0} items ({idxRes.ItemsSkippedUnchanged:N0} unchanged) across {idxRes.VolumesUpdated} local volume(s) in {idxRes.ElapsedMs / 1000.0:F1}s{skippedNote}."
                            : idxRes.FailureReason,
                        Canceling = false, CatalogStats = catalogStats, LastAnalysis = report ?? s.LastAnalysis, LastCatalogResult = idxRes
                    };
                },
                canceledMessage: null,
                failureUpdater: (ex, s, stats) => BuildTerminalFailure(s, "catalog", "Catalog failed", ex.Message, stats) with
                {
                    LastCatalogResult = new CatalogIndexResult { Ok = false, FailureReason = ex.Message }
                });

        public Task<OrphanAnalysisReport> AnalyzeAsync(
            IProgress<(int Pct, string Phase)>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.Run(() => _analyzer.Analyze(progress, cancellationToken), cancellationToken);

        public Task<OrphanCleanResult> ExecuteCleanAsync(
            OrphanCleanOptions options,
            IProgress<(int Pct, string Phase)>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            return _cacheSwapper.ExecuteCleanAsync(options, progress, cancellationToken);
        }

        private bool StartBackgroundJob(
            string state,
            string jobKind,
            string initialPhase,
            Func<CancellationTokenSource, Task<Func<OrphanJobStatus, OrphanJobStatus>>> runAsync,
            string? canceledMessage,
            Func<Exception, OrphanJobStatus, CatalogStatsSnapshot, OrphanJobStatus>? failureUpdater = null)
        {
            CancellationTokenSource? cts = TryStartJobSlot(state, jobKind, initialPhase);
            if (cts == null)
                return false;

            _ = Task.Run(async () =>
            {
                try
                {
                    Func<OrphanJobStatus, OrphanJobStatus> completionUpdater = await runAsync(cts).ConfigureAwait(false);
                    UpdateStatus(completionUpdater, cts);
                }
                catch (OperationCanceledException) when (canceledMessage != null)
                {
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    UpdateStatus(s => s with
                    {
                        State = "canceled", JobKind = jobKind, Percent = 0, Phase = "Canceled",
                        Message = canceledMessage, Canceling = false, CatalogStats = stats
                    }, cts);
                }
                catch (Exception ex)
                {
                    CatalogStatsSnapshot stats = SafeReadCatalogStats();
                    UpdateStatus(s => failureUpdater != null
                        ? failureUpdater(ex, s, stats)
                        : BuildTerminalFailure(s, jobKind, "Failed", ex.Message, stats), cts);
                }
            });

            return true;
        }

        private static OrphanJobStatus BuildTerminalFailure(
            OrphanJobStatus current,
            string jobKind,
            string phase,
            string message,
            CatalogStatsSnapshot stats) =>
            current with
            {
                State = "failed", JobKind = jobKind, Percent = 0, Phase = phase,
                Message = message, Canceling = false, CatalogStats = stats
            };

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
                    State = state, JobKind = jobKind, Percent = 5, Phase = phase, Canceling = false, CatalogStats = stats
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
                    State = state, JobKind = jobKind, Percent = Math.Clamp(pct, 0, 99),
                    Phase = phase, Canceling = false, CatalogStats = refreshedStats ?? _currentStatus.CatalogStats
                };
                snapshot = _currentStatus;
            }

            SafeEmitStatus(snapshot);
        }

        private void UpdateStatus(Func<OrphanJobStatus, OrphanJobStatus> updater, CancellationTokenSource? ctsToComplete = null)
        {
            OrphanJobStatus snapshot;
            lock (_jobSync)
            {
                if (ctsToComplete != null && ReferenceEquals(_activeJobCts, ctsToComplete))
                    _activeJobCts = null;

                _currentStatus = updater(_currentStatus);
                snapshot = _currentStatus;
            }

            ctsToComplete?.Dispose();
            SafeEmitStatus(snapshot);
        }

        private void SafeEmitStatus(OrphanJobStatus snapshot)
        {
            Delegate[]? handlers = StatusChanged?.GetInvocationList();
            if (handlers == null)
                return;

            foreach (Delegate del in handlers)
            {
                try { ((Action<OrphanJobStatus>)del)(snapshot); }
                catch (Exception ex) { WriteLine("OrphanThumbnailService StatusChanged subscriber exception: " + ex.Message, LoggingFrequency.DebugLogging); }
            }
        }
    }
}
