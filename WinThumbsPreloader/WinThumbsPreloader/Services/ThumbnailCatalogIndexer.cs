#nullable enable
using System;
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
        public int RootsTotal { get; init; }
        public int RootsCompleted { get; init; }
        public long ItemsScanned { get; init; }
        public long ItemsCataloged { get; init; }
        public string CurrentPath { get; init; } = string.Empty;
    }

    public sealed class CatalogIndexResult
    {
        public bool Ok { get; init; }
        public bool Canceled { get; init; }
        public long ItemsScanned { get; init; }
        public long ItemsCataloged { get; init; }
        public int VolumesUpdated { get; init; }
        public long ElapsedMs { get; init; }
        public string? FailureReason { get; init; }
    }

    /// <summary>
    /// Fast, read-only metadata-only connected drive indexer that populates <see cref="ThumbnailCatalogStore"/>
    /// using <see cref="DirectoryScanner"/> and <see cref="ThumbnailIdResolver"/> without generating thumbnails
    /// or hydrating cloud-only placeholders.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ThumbnailCatalogIndexer
    {
        private const int FileAttributeRecallOnOpen = 0x00040000;
        private const int FileAttributeRecallOnDataAccess = 0x00400000;
        private const int BatchCommitSize = 250;

        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;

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
            return snapshot
                .Where(v => v.Status == VolumeProbeStatus.Online &&
                            (v.Kind == VolumeKind.FixedLocal || v.Kind == VolumeKind.ExternalRemovable) &&
                            !string.IsNullOrWhiteSpace(v.CurrentMountRoot))
                .Select(v => v.CurrentMountRoot!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        public async Task<CatalogIndexResult> CatalogRootsAsync(
            IReadOnlyList<string>? roots = null,
            IProgress<CatalogIndexProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            long totalScanned = 0;
            long totalCataloged = 0;
            var touchedVolumes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                IReadOnlyList<string> targetRoots = roots != null && roots.Count > 0
                    ? roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                    : GetDefaultConnectedLocalRoots(cancellationToken);

                if (targetRoots.Count == 0)
                {
                    return new CatalogIndexResult
                    {
                        Ok = true,
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }

                IReadOnlyList<VolumeDescriptor> snapshot = _volumeProvider.GetVolumesSnapshot(cancellationToken);
                for (int r = 0; r < targetRoots.Count; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string root = targetRoots[r].Trim();

                    if (!Directory.Exists(root) || PathSecurity.HasReparsePointOrJunctionInPath(root))
                    {
                        progress?.Report(new CatalogIndexProgress
                        {
                            Phase = "Indexing",
                            RootsTotal = targetRoots.Count,
                            RootsCompleted = r + 1,
                            ItemsScanned = totalScanned,
                            ItemsCataloged = totalCataloged,
                            CurrentPath = root
                        });
                        continue;
                    }

                    bool isDriveRoot = IsDriveRootPath(root);
                    var channel = Channel.CreateBounded<ScannedItem>(new BoundedChannelOptions(2048)
                    {
                        SingleWriter = false,
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.Wait
                    });

                    var scanner = new DirectoryScanner(
                        root,
                        includeNestedDirectories: true,
                        multiThreaded: false,
                        threadCount: 1);

                    using var cancelReg = cancellationToken.Register(() => scanner.cancelled = true);

                    Task scanTask = Task.Run(() =>
                    {
                        try
                        {
                            scanner.ScanToChannel(channel.Writer, cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            // Expected on cancellation
                        }
                        finally
                        {
                            channel.Writer.TryComplete();
                        }
                    }, cancellationToken);

                    (long rootScanned, long rootCataloged) = await ProcessScannedChannelOnStaAsync(
                        root,
                        isDriveRoot,
                        r,
                        targetRoots.Count,
                        totalScanned,
                        totalCataloged,
                        channel,
                        snapshot,
                        touchedVolumes,
                        () => scanner.cancelled = true,
                        progress,
                        cancellationToken).ConfigureAwait(false);

                    totalScanned += rootScanned;
                    totalCataloged += rootCataloged;

                    await scanTask.ConfigureAwait(false);

                    progress?.Report(new CatalogIndexProgress
                    {
                        Phase = "Indexing",
                        RootsTotal = targetRoots.Count,
                        RootsCompleted = r + 1,
                        ItemsScanned = totalScanned,
                        ItemsCataloged = totalCataloged,
                        CurrentPath = root
                    });
                }

                // Update last-indexed timestamp even if zero new items needed writes
                _store.UpsertVolumesAndEntriesBatch(
                    Array.Empty<VolumeDescriptor>(),
                    Array.Empty<CatalogEntryUpsert>(),
                    recordLastIndexedUtcTicks: DateTime.UtcNow.Ticks,
                    cancellationToken: cancellationToken);

                return new CatalogIndexResult
                {
                    Ok = true,
                    ItemsScanned = totalScanned,
                    ItemsCataloged = totalCataloged,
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
                    VolumesUpdated = touchedVolumes.Count,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    FailureReason = ex.Message
                };
            }
        }

        private Task<(long Scanned, long Cataloged)> ProcessScannedChannelOnStaAsync(
            string root,
            bool isDriveRoot,
            int rootIndex,
            int rootsTotal,
            long priorScanned,
            long priorCataloged,
            Channel<ScannedItem> channel,
            IReadOnlyList<VolumeDescriptor> snapshot,
            HashSet<string> touchedVolumes,
            Action abortScanner,
            IProgress<CatalogIndexProgress>? progress,
            CancellationToken cancellationToken)
        {
            ChannelReader<ScannedItem> reader = channel.Reader;
            var tcs = new TaskCompletionSource<(long Scanned, long Cataloged)>(TaskCreationOptions.RunContinuationsAsynchronously);

            var staThread = new Thread(() =>
            {
                long rootScanned = 0;
                long rootCataloged = 0;
                int comCounter = 0;
                var uniqueVolumes = new Dictionary<string, VolumeDescriptor>(StringComparer.OrdinalIgnoreCase);
                var pendingUpserts = new Dictionary<(ulong Hash, string VolumeId, string RelPath), CatalogEntryUpsert>();

                try
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        bool hasMore = reader.WaitToReadAsync(cancellationToken).AsTask().GetAwaiter().GetResult();
                        if (!hasMore)
                            break;

                        while (reader.TryRead(out ScannedItem item))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            rootScanned++;

                            if (ShouldSkipPath(item.FullPath, isDriveRoot))
                                continue;

                            if (TryGetCloudPlaceholderOrReparse(item.FullPath, out bool shouldSkip) && shouldSkip)
                                continue;

                            string? pathForVolume = TryResolveCatalogPathForVolume(item.FullPath);
                            if (pathForVolume == null)
                                continue;

                            if (!ThumbnailIdResolver.TryGetThumbnailCacheId(item.FullPath, out ulong cacheHash, allowSlowFallback: true) ||
                                cacheHash == 0)
                            {
                                continue;
                            }

                            comCounter++;
                            if (comCounter % 200 == 0)
                            {
                                ThumbnailPreloader.CleanupCurrentThreadComObjects();
                            }

                            ResolvedVolumePath? resolved = _volumeProvider.ResolvePathToVolume(pathForVolume, snapshot);
                            if (resolved == null || string.IsNullOrWhiteSpace(resolved.Volume.VolumeId))
                                continue;

                            VolumeDescriptor vol = resolved.Volume;
                            uniqueVolumes.TryAdd(vol.VolumeId, vol);
                            touchedVolumes.Add(vol.VolumeId);

                            long writeTicks = ReadLastWriteUtcTicks(item.FullPath, item.IsDirectory);
                            long nowTicks = DateTime.UtcNow.Ticks;

                            pendingUpserts[(cacheHash, vol.VolumeId, resolved.RelativePath)] = new CatalogEntryUpsert
                            {
                                CacheHash = cacheHash,
                                VolumeId = vol.VolumeId,
                                RelativePath = resolved.RelativePath,
                                IsDirectory = item.IsDirectory,
                                LastWriteUtcTicks = writeTicks,
                                LastSeenUtcTicks = nowTicks
                            };
                            rootCataloged++;

                            if (pendingUpserts.Count >= BatchCommitSize)
                            {
                                _store.UpsertVolumesAndEntriesBatch(
                                    uniqueVolumes.Values.ToArray(),
                                    pendingUpserts.Values.ToArray(),
                                    cancellationToken: cancellationToken);
                                pendingUpserts.Clear();

                                progress?.Report(new CatalogIndexProgress
                                {
                                    Phase = "Indexing",
                                    RootsTotal = rootsTotal,
                                    RootsCompleted = rootIndex,
                                    ItemsScanned = priorScanned + rootScanned,
                                    ItemsCataloged = priorCataloged + rootCataloged,
                                    CurrentPath = item.FullPath
                                });
                            }
                        }
                    }

                    if (pendingUpserts.Count > 0 || uniqueVolumes.Count > 0)
                    {
                        _store.UpsertVolumesAndEntriesBatch(
                            uniqueVolumes.Values.ToArray(),
                            pendingUpserts.Values.ToArray(),
                            cancellationToken: cancellationToken);
                    }

                    tcs.TrySetResult((rootScanned, rootCataloged));
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    try { abortScanner(); } catch { }
                    channel.Writer.TryComplete();
                    ThumbnailPreloader.CleanupCurrentThreadComObjects();
                }
            })
            {
                IsBackground = true,
                Name = "WTP-CatalogIndexer-STA"
            };

            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();

            return tcs.Task;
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
            if (!isDriveRoot)
                return false;

            if (fullPath.IndexOf(@"\$Recycle.Bin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullPath.IndexOf(@"\System Volume Information", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullPath.IndexOf(@"\Microsoft\Windows\Explorer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                fullPath.IndexOf(@"\WinSxS\", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }

            string? root = Path.GetPathRoot(fullPath);
            if (!string.IsNullOrEmpty(root))
            {
                string winDir = Path.Combine(root, "Windows");
                if (fullPath.StartsWith(winDir + "\\", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fullPath, winDir, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetCloudPlaceholderOrReparse(string fullPath, out bool shouldSkip)
        {
            shouldSkip = false;
            try
            {
                FileAttributes attrs = File.GetAttributes(fullPath);
                int raw = (int)attrs;
                if ((attrs & FileAttributes.ReparsePoint) != 0 ||
                    (attrs & FileAttributes.Offline) != 0 ||
                    (raw & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0)
                {
                    shouldSkip = true;
                }
                return true;
            }
            catch
            {
                shouldSkip = true;
                return false;
            }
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
