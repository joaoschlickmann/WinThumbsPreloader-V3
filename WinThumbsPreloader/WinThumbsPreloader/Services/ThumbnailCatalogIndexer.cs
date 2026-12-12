#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services
{
    public sealed class CatalogIndexProgress
    {
        public string Phase { get; init; } = "Scanning";
        public string CurrentRoot { get; init; } = string.Empty;
        public int RootsTotal { get; init; }
        public int RootsCompleted { get; init; }
        public long RootItemsProcessed { get; init; }
        public long ItemsScanned { get; init; }
        public long ItemsCataloged { get; init; }
        public long ItemsSkippedUnchanged { get; init; }
        public int SkippedVirtualDrivesCount { get; init; }
        public double ItemsPerSecond { get; init; }
        public string CurrentPath { get; init; } = string.Empty;
    }

    public sealed class CatalogIndexResult
    {
        public bool Ok { get; init; }
        public bool Canceled { get; init; }
        public long ItemsScanned { get; init; }
        public long ItemsCataloged { get; init; }
        public long ItemsSkippedUnchanged { get; init; }
        public int SkippedVirtualDrivesCount { get; init; }
        public int VolumesUpdated { get; init; }
        public long ElapsedMs { get; init; }
        public string? FailureReason { get; init; }
    }

    /// <summary>
    /// Fast, read-only metadata-only connected drive indexer that populates <see cref="ThumbnailCatalogStore"/>
    /// using parallel <see cref="DirectoryScanner"/> traversal, STA <see cref="ThumbnailIdResolver.ShellIdSession"/>
    /// workers, unchanged-file timestamp pruning, and a persistent bulk SQLite WAL session without generating
    /// thumbnails or hydrating cloud-only placeholders.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ThumbnailCatalogIndexer
    {
        private const int FileAttributeRecallOnOpen = 0x00040000;
        private const int FileAttributeRecallOnDataAccess = 0x00400000;
        private const int BulkBatchCommitSize = 2000;
        private const long ProgressThrottleMs = 250;

        private static readonly HashSet<string> AlwaysPrunedLeafDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "node_modules",
            ".git",
            ".vs",
            "__pycache__",
            ".nuget",
            "WinSxS",
            "$Recycle.Bin",
            "System Volume Information"
        };

        private static readonly string[] DriveRootSystemPrefixes =
        {
            "Windows",
            "Program Files",
            "Program Files (x86)",
            "ProgramData",
            "Recovery",
            "PerfLogs",
            "MSOCache",
            "Config.Msi"
        };

        private static readonly string[] DriveRootAppDataSubpaths =
        {
            @"\AppData\Local\Temp",
            @"\AppData\Local\Packages",
            @"\AppData\Local\Microsoft\Windows\Explorer",
            @"\AppData\Local\Microsoft\Windows\INetCache",
            @"\AppData\Local\CrashDumps",
            @"\AppData\Local\NuGet",
            @"\AppData\Local\npm-cache",
            @"\AppData\Local\Programs"
        };

        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;

        private readonly record struct QueuedCatalogWrite(VolumeDescriptor Volume, CatalogEntryUpsert Entry);

        public ThumbnailCatalogIndexer(
            ThumbnailCatalogStore? store = null,
            IVolumeIdentityProvider? volumeProvider = null)
        {
            _store = store ?? new ThumbnailCatalogStore();
            _volumeProvider = volumeProvider ?? new VolumeIdentityService();
        }

        public IReadOnlyList<string> GetDefaultConnectedLocalRoots(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<VolumeDescriptor> snapshot = _volumeProvider.GetVolumesSnapshot(cancellationToken);
            return SelectDefaultConnectedLocalRoots(snapshot, out _);
        }

        private static IReadOnlyList<string> SelectDefaultConnectedLocalRoots(
            IReadOnlyList<VolumeDescriptor> snapshot,
            out int skippedVirtualCount)
        {
            skippedVirtualCount = 0;
            var roots = new List<string>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (VolumeDescriptor v in snapshot)
            {
                if (v.Status != VolumeProbeStatus.Online ||
                    (v.Kind != VolumeKind.FixedLocal && v.Kind != VolumeKind.ExternalRemovable) ||
                    string.IsNullOrWhiteSpace(v.CurrentMountRoot))
                {
                    continue;
                }

                if (v.IsVirtualOrCloudDrive)
                {
                    skippedVirtualCount++;
                    continue;
                }

                if (seenRoots.Add(v.CurrentMountRoot))
                {
                    roots.Add(v.CurrentMountRoot);
                }
            }

            return roots.ToArray();
        }

        public async Task<CatalogIndexResult> CatalogRootsAsync(
            IReadOnlyList<string>? roots = null,
            IProgress<CatalogIndexProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            long totalScanned = 0;
            long totalCataloged = 0;
            long totalSkippedUnchanged = 0;
            int skippedVirtualDrives = 0;
            var touchedVolumes = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<VolumeDescriptor> snapshot = _volumeProvider.GetVolumesSnapshot(cancellationToken);
                IReadOnlyList<string> targetRoots;
                if (roots != null && roots.Count > 0)
                {
                    targetRoots = roots
                        .Where(r => !string.IsNullOrWhiteSpace(r))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                else
                {
                    targetRoots = SelectDefaultConnectedLocalRoots(snapshot, out skippedVirtualDrives);
                }

                if (targetRoots.Count == 0)
                {
                    return new CatalogIndexResult
                    {
                        Ok = true,
                        SkippedVirtualDrivesCount = skippedVirtualDrives,
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }

                var canonicalDirCache = new ConcurrentDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                var timestampsByVolume = new ConcurrentDictionary<string, Lazy<Dictionary<string, long>>>(StringComparer.OrdinalIgnoreCase);

                Dictionary<string, long> GetExistingTimestampsForVolume(string volumeId)
                {
                    Lazy<Dictionary<string, long>> lazyMap = timestampsByVolume.GetOrAdd(
                        volumeId,
                        id => new Lazy<Dictionary<string, long>>(
                            () => _store.GetIndexedFileTimestampsForVolume(id, cancellationToken),
                            LazyThreadSafetyMode.ExecutionAndPublication));
                    return lazyMap.Value;
                }

                using ThumbnailCatalogStore.BulkUpsertSession upsertSession = _store.BeginBulkUpsertSession();

                for (int r = 0; r < targetRoots.Count; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string root = targetRoots[r].Trim();

                    if (!Directory.Exists(root) || PathSecurity.HasReparsePointOrJunctionInPath(root))
                    {
                        progress?.Report(new CatalogIndexProgress
                        {
                            Phase = "Indexing",
                            CurrentRoot = root,
                            RootsTotal = targetRoots.Count,
                            RootsCompleted = r + 1,
                            RootItemsProcessed = 0,
                            ItemsScanned = totalScanned,
                            ItemsCataloged = totalCataloged,
                            ItemsSkippedUnchanged = totalSkippedUnchanged,
                            SkippedVirtualDrivesCount = skippedVirtualDrives,
                            ItemsPerSecond = ComputeRate(totalScanned, sw),
                            CurrentPath = root
                        });
                        continue;
                    }

                    bool isDriveRoot = IsDriveRootPath(root);
                    var resolvedDirCache = new ConcurrentDictionary<string, Lazy<(VolumeDescriptor Volume, string ParentRelativePath)?>>(
                        StringComparer.OrdinalIgnoreCase);

                    // Pre-warm timestamp index for the primary root volume before scanning
                    string? rootCanonical = canonicalDirCache.GetOrAdd(root, static p => TryResolveCatalogPathForVolume(p));
                    if (!string.IsNullOrWhiteSpace(rootCanonical))
                    {
                        var rootEntry = resolvedDirCache.GetOrAdd(
                            rootCanonical,
                            dir => new Lazy<(VolumeDescriptor Volume, string ParentRelativePath)?>(() =>
                            {
                                ResolvedVolumePath? rVol = _volumeProvider.ResolvePathToVolume(dir, snapshot);
                                return rVol != null && !string.IsNullOrWhiteSpace(rVol.Volume.VolumeId)
                                    ? (rVol.Volume, rVol.RelativePath.TrimEnd('\\'))
                                    : null;
                            }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;

                        if (rootEntry.HasValue)
                        {
                            _ = GetExistingTimestampsForVolume(rootEntry.Value.Volume.VolumeId);
                        }
                    }

                    var scanChannel = Channel.CreateBounded<ScannedItem>(new BoundedChannelOptions(4096)
                    {
                        SingleWriter = false,
                        SingleReader = false,
                        FullMode = BoundedChannelFullMode.Wait
                    });

                    var writeChannel = Channel.CreateBounded<QueuedCatalogWrite>(new BoundedChannelOptions(16384)
                    {
                        SingleWriter = false,
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.Wait
                    });

                    int scannerThreads = Math.Clamp(Environment.ProcessorCount / 2, 2, 6);
                    var scanner = new DirectoryScanner(
                        root,
                        includeNestedDirectories: true,
                        multiThreaded: true,
                        threadCount: scannerThreads,
                        directoryPrunePredicate: dirPath => ShouldPruneDirectory(dirPath, isDriveRoot));

                    using var rootCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    using var cancelReg = rootCts.Token.Register(() => scanner.cancelled = true);

                    Task scanTask = Task.Run(() =>
                    {
                        try
                        {
                            scanner.ScanToChannel(scanChannel.Writer, rootCts.Token);
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected on cancellation
                        }
                        finally
                        {
                            scanChannel.Writer.TryComplete();
                        }
                    }, CancellationToken.None);

                    long rootScanned = 0;
                    long rootCataloged = 0;
                    long rootSkippedUnchanged = 0;
                    long lastReportTickMs = Environment.TickCount64 - ProgressThrottleMs;
                    string? latestReportedPath = root;

                    void ReportProgressIfDue(bool force = false)
                    {
                        if (progress == null)
                            return;

                        long nowMs = Environment.TickCount64;
                        long prevMs = Interlocked.Read(ref lastReportTickMs);
                        if (!force && nowMs - prevMs < ProgressThrottleMs)
                            return;

                        if (force || Interlocked.CompareExchange(ref lastReportTickMs, nowMs, prevMs) == prevMs)
                        {
                            long curScanned = Interlocked.Read(ref rootScanned);
                            long curCataloged = Interlocked.Read(ref rootCataloged);
                            long curSkipped = Interlocked.Read(ref rootSkippedUnchanged);
                            long aggScanned = totalScanned + curScanned;
                            long aggCataloged = totalCataloged + curCataloged;
                            long aggSkipped = totalSkippedUnchanged + curSkipped;

                            progress.Report(new CatalogIndexProgress
                            {
                                Phase = "Indexing",
                                CurrentRoot = root,
                                RootsTotal = targetRoots.Count,
                                RootsCompleted = r,
                                RootItemsProcessed = curScanned,
                                ItemsScanned = aggScanned,
                                ItemsCataloged = aggCataloged,
                                ItemsSkippedUnchanged = aggSkipped,
                                SkippedVirtualDrivesCount = skippedVirtualDrives,
                                ItemsPerSecond = ComputeRate(aggScanned, sw),
                                CurrentPath = Volatile.Read(ref latestReportedPath) ?? root
                            });
                        }
                    }

                    ReportProgressIfDue(force: true);

                    int workerCount = Math.Clamp(Environment.ProcessorCount, 2, 8);
                    int activeWorkers = workerCount;
                    var workerTasks = new Task[workerCount];

                    for (int w = 0; w < workerCount; w++)
                    {
                        int workerIndex = w;
                        workerTasks[w] = StartCatalogWorkerStaTask(
                            workerIndex,
                            isDriveRoot,
                            scanChannel.Reader,
                            writeChannel.Writer,
                            snapshot,
                            canonicalDirCache,
                            resolvedDirCache,
                            GetExistingTimestampsForVolume,
                            touchedVolumes,
                            itemPath =>
                            {
                                Interlocked.Increment(ref rootScanned);
                                Volatile.Write(ref latestReportedPath, itemPath);
                                ReportProgressIfDue();
                            },
                            () =>
                            {
                                Interlocked.Increment(ref rootSkippedUnchanged);
                                ReportProgressIfDue();
                            },
                            () =>
                            {
                                Interlocked.Increment(ref rootCataloged);
                                ReportProgressIfDue();
                            },
                            () =>
                            {
                                try { scanner.cancelled = true; } catch { }
                                try { rootCts.Cancel(); } catch { }
                            },
                            () =>
                            {
                                if (Interlocked.Decrement(ref activeWorkers) == 0)
                                {
                                    writeChannel.Writer.TryComplete();
                                }
                            },
                            rootCts.Token);
                    }

                    Task writerTask = RunBulkWriterAsync(
                        writeChannel.Reader,
                        upsertSession,
                        onFaultOrExit: () =>
                        {
                            try { scanner.cancelled = true; } catch { }
                            writeChannel.Writer.TryComplete();
                            try { rootCts.Cancel(); } catch { }
                        },
                        rootCts.Token);

                    Exception? stageFailure = null;
                    try
                    {
                        await Task.WhenAll(workerTasks).ConfigureAwait(false);
                        await scanTask.ConfigureAwait(false);
                        await writerTask.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        if (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                            stageFailure = ex;
                    }
                    finally
                    {
                        try { rootCts.Cancel(); } catch { }
                        try { scanner.cancelled = true; } catch { }
                        scanChannel.Writer.TryComplete();
                        writeChannel.Writer.TryComplete();

                        // Drain scan, all STA workers, and writer before leaving scope or disposing native sqlite3* upsertSession.
                        try { await Task.WhenAll(workerTasks).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (stageFailure is null or OperationCanceledException)
                                stageFailure = ex;
                        }
                        catch { }

                        try { await scanTask.ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (stageFailure is null or OperationCanceledException)
                                stageFailure = ex;
                        }
                        catch { }

                        try { await writerTask.ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (stageFailure is null or OperationCanceledException)
                                stageFailure = ex;
                        }
                        catch { }

                        foreach (Task wt in workerTasks)
                        {
                            if (wt.IsFaulted && wt.Exception?.InnerException != null)
                            {
                                if (stageFailure is null or OperationCanceledException)
                                    stageFailure = wt.Exception.InnerException;
                                break;
                            }
                        }

                        if (writerTask.IsFaulted && writerTask.Exception?.InnerException != null && stageFailure is null or OperationCanceledException)
                            stageFailure = writerTask.Exception.InnerException;

                        if (scanTask.IsFaulted && scanTask.Exception?.InnerException != null && stageFailure is null or OperationCanceledException)
                            stageFailure = scanTask.Exception.InnerException;

                        totalScanned += Interlocked.Read(ref rootScanned);
                        totalCataloged += Interlocked.Read(ref rootCataloged);
                        totalSkippedUnchanged += Interlocked.Read(ref rootSkippedUnchanged);
                    }

                    if (cancellationToken.IsCancellationRequested)
                        cancellationToken.ThrowIfCancellationRequested();

                    if (stageFailure != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stageFailure).Throw();

                    progress?.Report(new CatalogIndexProgress
                    {
                        Phase = "Indexing",
                        CurrentRoot = root,
                        RootsTotal = targetRoots.Count,
                        RootsCompleted = r + 1,
                        RootItemsProcessed = Interlocked.Read(ref rootScanned),
                        ItemsScanned = totalScanned,
                        ItemsCataloged = totalCataloged,
                        ItemsSkippedUnchanged = totalSkippedUnchanged,
                        SkippedVirtualDrivesCount = skippedVirtualDrives,
                        ItemsPerSecond = ComputeRate(totalScanned, sw),
                        CurrentPath = root
                    });
                }

                // Update last-indexed timestamp even if zero new items needed writes
                upsertSession.CommitBatch(
                    Array.Empty<VolumeDescriptor>(),
                    Array.Empty<CatalogEntryUpsert>(),
                    recordLastIndexedUtcTicks: DateTime.UtcNow.Ticks,
                    cancellationToken: cancellationToken);

                return new CatalogIndexResult
                {
                    Ok = true,
                    ItemsScanned = totalScanned,
                    ItemsCataloged = totalCataloged,
                    ItemsSkippedUnchanged = totalSkippedUnchanged,
                    SkippedVirtualDrivesCount = skippedVirtualDrives,
                    VolumesUpdated = touchedVolumes.Count,
                    ElapsedMs = sw.ElapsedMilliseconds
                };
            }
            catch (OperationCanceledException)
            {
                return new CatalogIndexResult
                {
                    Ok = false,
                    Canceled = true,
                    ItemsScanned = totalScanned,
                    ItemsCataloged = totalCataloged,
                    ItemsSkippedUnchanged = totalSkippedUnchanged,
                    SkippedVirtualDrivesCount = skippedVirtualDrives,
                    VolumesUpdated = touchedVolumes.Count,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FailureReason = "Catalog indexing was canceled."
                };
            }
            catch (Exception ex)
            {
                return new CatalogIndexResult
                {
                    Ok = false,
                    ItemsScanned = totalScanned,
                    ItemsCataloged = totalCataloged,
                    ItemsSkippedUnchanged = totalSkippedUnchanged,
                    SkippedVirtualDrivesCount = skippedVirtualDrives,
                    VolumesUpdated = touchedVolumes.Count,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FailureReason = ex.Message
                };
            }
        }

        private Task StartCatalogWorkerStaTask(
            int workerIndex,
            bool isDriveRoot,
            ChannelReader<ScannedItem> scanReader,
            ChannelWriter<QueuedCatalogWrite> writeWriter,
            IReadOnlyList<VolumeDescriptor> snapshot,
            ConcurrentDictionary<string, string?> canonicalDirCache,
            ConcurrentDictionary<string, Lazy<(VolumeDescriptor Volume, string ParentRelativePath)?>> resolvedDirCache,
            Func<string, Dictionary<string, long>> getExistingTimestampsForVolume,
            ConcurrentDictionary<string, byte> touchedVolumes,
            Action<string> onScannedItem,
            Action onSkippedUnchanged,
            Action onCatalogedItem,
            Action abortScanner,
            Action onWorkerFinished,
            CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var staThread = new Thread(() =>
            {
                using var shellSession = new ThumbnailIdResolver.ShellIdSession();

                try
                {
                    bool stopWorker = false;
                    while (!stopWorker)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        bool hasMore = scanReader.WaitToReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
                        if (!hasMore)
                            break;

                        while (scanReader.TryRead(out ScannedItem item))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            onScannedItem(item.FullPath);

                            if (ShouldSkipPath(item.FullPath, isDriveRoot))
                                continue;

                            if (HasCloudPlaceholderOrReparseAttribute(item.Attributes))
                                continue;

                            VolumeDescriptor? vol;
                            string relativePath;

                            (VolumeDescriptor Volume, string ParentRelativePath)? ResolveDirectoryCached(string canonicalDir)
                            {
                                return resolvedDirCache.GetOrAdd(
                                    canonicalDir,
                                    dir => new Lazy<(VolumeDescriptor Volume, string ParentRelativePath)?>(() =>
                                    {
                                        ResolvedVolumePath? resolvedDir = _volumeProvider.ResolvePathToVolume(dir, snapshot);
                                        if (resolvedDir == null || string.IsNullOrWhiteSpace(resolvedDir.Volume.VolumeId))
                                            return null;

                                        return (resolvedDir.Volume, resolvedDir.RelativePath.TrimEnd('\\'));
                                    }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;
                            }

                            if (item.IsDirectory)
                            {
                                string? pathForVolume = canonicalDirCache.GetOrAdd(
                                    item.FullPath,
                                    static p => TryResolveCatalogPathForVolume(p));
                                if (string.IsNullOrWhiteSpace(pathForVolume))
                                    continue;

                                var resolvedDir = ResolveDirectoryCached(pathForVolume);
                                if (resolvedDir == null)
                                    continue;

                                vol = resolvedDir.Value.Volume;
                                relativePath = resolvedDir.Value.ParentRelativePath;
                            }
                            else
                            {
                                string? parentDir = !string.IsNullOrEmpty(item.ParentDirectory)
                                    ? item.ParentDirectory
                                    : Path.GetDirectoryName(item.FullPath);
                                string? canonicalParent = !string.IsNullOrEmpty(parentDir)
                                    ? canonicalDirCache.GetOrAdd(parentDir, static p => TryResolveCatalogPathForVolume(p))
                                    : null;

                                if (string.IsNullOrWhiteSpace(canonicalParent))
                                    continue;

                                var cachedDir = ResolveDirectoryCached(canonicalParent);
                                if (cachedDir == null)
                                    continue;

                                vol = cachedDir.Value.Volume;
                                string leaf = !string.IsNullOrEmpty(item.RelativeName)
                                    ? item.RelativeName
                                    : Path.GetFileName(item.FullPath);
                                if (string.IsNullOrEmpty(leaf))
                                    continue;

                                string parentRel = cachedDir.Value.ParentRelativePath;
                                relativePath = string.IsNullOrEmpty(parentRel) ? leaf : $"{parentRel}\\{leaf}";
                            }

                            long writeTicks = item.LastWriteUtcTicks > 0
                                ? item.LastWriteUtcTicks
                                : ReadLastWriteUtcTicks(item.FullPath, item.IsDirectory);

                            if (!item.IsDirectory)
                            {
                                Dictionary<string, long> existing = getExistingTimestampsForVolume(vol.VolumeId);
                                if (existing.TryGetValue(relativePath, out long prevTicks) && prevTicks == writeTicks)
                                {
                                    touchedVolumes.TryAdd(vol.VolumeId, 0);
                                    onSkippedUnchanged();
                                    continue;
                                }
                            }

                            if (!shellSession.TryGetThumbnailCacheIdFast(
                                item.FullPath,
                                item.ParentDirectory,
                                item.RelativeName,
                                out ulong cacheHash) || cacheHash == 0)
                            {
                                continue;
                            }

                            touchedVolumes.TryAdd(vol.VolumeId, 0);
                            var entry = new CatalogEntryUpsert
                            {
                                CacheHash = cacheHash,
                                VolumeId = vol.VolumeId,
                                RelativePath = relativePath,
                                IsDirectory = item.IsDirectory,
                                LastWriteUtcTicks = writeTicks,
                                LastSeenUtcTicks = DateTime.UtcNow.Ticks
                            };

                            if (!TryEnqueueWrite(writeWriter, new QueuedCatalogWrite(vol, entry), cancellationToken))
                            {
                                stopWorker = true;
                                break;
                            }

                            onCatalogedItem();
                        }
                    }

                    tcs.TrySetResult();
                }
                catch (OperationCanceledException oce)
                {
                    try { abortScanner(); } catch { }
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    try { abortScanner(); } catch { }
                    tcs.TrySetException(ex);
                }
                finally
                {
                    onWorkerFinished();
                    ThumbnailPreloader.CleanupCurrentThreadComObjects();
                }
            })
            {
                IsBackground = true,
                Name = $"WTP-CatalogWorker-{workerIndex}"
            };

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            return tcs.Task;
        }

        private static async Task RunBulkWriterAsync(
            ChannelReader<QueuedCatalogWrite> writeReader,
            ThumbnailCatalogStore.BulkUpsertSession upsertSession,
            Action onFaultOrExit,
            CancellationToken cancellationToken)
        {
            var batchVolumes = new List<VolumeDescriptor>();
            var batchEntries = new List<CatalogEntryUpsert>(BulkBatchCommitSize);
            var persistedVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void FlushBatch(bool allowWhenCanceled)
            {
                if (batchEntries.Count == 0 && batchVolumes.Count == 0)
                    return;

                upsertSession.CommitBatch(
                    batchVolumes,
                    batchEntries,
                    cancellationToken: allowWhenCanceled ? CancellationToken.None : cancellationToken);

                batchVolumes.Clear();
                batchEntries.Clear();
            }

            try
            {
                while (await writeReader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (writeReader.TryRead(out QueuedCatalogWrite queued))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (persistedVolumes.Add(queued.Volume.VolumeId))
                            batchVolumes.Add(queued.Volume);

                        batchEntries.Add(queued.Entry);

                        if (batchEntries.Count >= BulkBatchCommitSize)
                        {
                            FlushBatch(allowWhenCanceled: false);
                        }
                    }
                }

                FlushBatch(allowWhenCanceled: false);
            }
            catch
            {
                onFaultOrExit();
                throw;
            }
        }

        private static bool TryEnqueueWrite(
            ChannelWriter<QueuedCatalogWrite> writer,
            QueuedCatalogWrite item,
            CancellationToken cancellationToken)
        {
            if (writer.TryWrite(item))
                return true;

            while (!cancellationToken.IsCancellationRequested)
            {
                ValueTask<bool> waitTask = writer.WaitToWriteAsync(cancellationToken);
                bool canWrite = waitTask.IsCompletedSuccessfully
                    ? waitTask.Result
                    : waitTask.AsTask().GetAwaiter().GetResult();

                if (!canWrite)
                    return false;

                if (writer.TryWrite(item))
                    return true;
            }

            return false;
        }

        private static double ComputeRate(long itemsScanned, Stopwatch sw)
        {
            double secs = sw.Elapsed.TotalSeconds;
            return secs > 0.05 ? itemsScanned / secs : 0.0;
        }

        internal static bool ShouldPruneDirectory(string dirPath, bool isDriveRoot)
        {
            if (string.IsNullOrWhiteSpace(dirPath))
                return true;

            string trimmed = dirPath.TrimEnd('\\', '/');
            if (trimmed.Length == 0)
                return false;

            string leaf = Path.GetFileName(trimmed);
            if (!string.IsNullOrEmpty(leaf) && AlwaysPrunedLeafDirectoryNames.Contains(leaf))
                return true;

            if (!isDriveRoot)
                return false;

            string? root = Path.GetPathRoot(trimmed);
            if (!string.IsNullOrEmpty(root) && trimmed.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                string relFromRoot = trimmed.Substring(root.Length).TrimStart('\\');
                foreach (string sysPrefix in DriveRootSystemPrefixes)
                {
                    if (string.Equals(relFromRoot, sysPrefix, StringComparison.OrdinalIgnoreCase) ||
                        relFromRoot.StartsWith(sysPrefix + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }

            foreach (string appDataSuffix in DriveRootAppDataSubpaths)
            {
                if (trimmed.EndsWith(appDataSuffix, StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Contains(appDataSuffix + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static string? TryResolveCatalogPathForVolume(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return null;

            if (!PathSecurity.HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: false))
                return fullPath;

            if (!PathSecurity.TryGetCanonicalPathKey(fullPath, out string? canonical) ||
                string.IsNullOrWhiteSpace(canonical))
            {
                return null;
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(canonical, rejectAnyLeafOrParentReparsePoint: false))
                return null;

            return canonical;
        }

        private static bool IsDriveRootPath(string path)
        {
            try
            {
                string full = Path.GetFullPath(path).TrimEnd('\\') + "\\";
                string? root = Path.GetPathRoot(full);
                return !string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool ShouldSkipPath(string fullPath, bool isDriveRoot)
        {
            if (fullPath.IndexOf(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullPath.IndexOf(@"\System Volume Information", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            if (!isDriveRoot)
                return false;

            if (fullPath.IndexOf(@"\Microsoft\Windows\Explorer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullPath.IndexOf(@"\WinSxS\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            return ShouldPruneDirectory(fullPath, isDriveRoot: true);
        }

        private static bool HasCloudPlaceholderOrReparseAttribute(FileAttributes attrs)
        {
            int raw = (int)attrs;
            return (attrs & FileAttributes.ReparsePoint) != 0 ||
                   (attrs & FileAttributes.Offline) != 0 ||
                   (raw & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0;
        }

        private static long ReadLastWriteUtcTicks(string fullPath, bool isDirectory)
        {
            try
            {
                return isDirectory
                    ? Directory.GetLastWriteTimeUtc(fullPath).Ticks
                    : File.GetLastWriteTimeUtc(fullPath).Ticks;
            }
            catch
            {
                return 0;
            }
        }
    }
}
