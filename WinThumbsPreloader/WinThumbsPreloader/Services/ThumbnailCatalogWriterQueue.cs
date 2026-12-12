#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services
{
    public readonly record struct CatalogObservation(
        string FullPath,
        ulong CacheHash,
        bool IsDirectory,
        long LastWriteUtcTicks,
        long EnqueuedSeq = 0);

    /// <summary>
    /// Bounded asynchronous writer queue that batches passive thumbnail cache observations
    /// from the high-throughput preloader into SQLite WAL without stalling STA COM workers.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ThumbnailCatalogWriterQueue : IDisposable
    {
        public const int DefaultCapacity = 8192;
        public const int DefaultBatchSize = 500;
        public const int DefaultCoalesceWindowMs = 500;
        private const int SessionIdleDisposeMs = 2000;

        private readonly record struct QueueCommand(
            CatalogObservation Observation,
            bool HasObservation,
            TaskCompletionSource<bool>? FlushBarrier);

        private static readonly Lazy<ThumbnailCatalogWriterQueue> LazyDefault =
            new Lazy<ThumbnailCatalogWriterQueue>(() => new ThumbnailCatalogWriterQueue(
                new ThumbnailCatalogStore(),
                new VolumeIdentityService()));

        public static ThumbnailCatalogWriterQueue Default => LazyDefault.Value;

        public static void TryDisposeDefault()
        {
            if (LazyDefault.IsValueCreated)
            {
                try { LazyDefault.Value.Dispose(); } catch { }
            }
        }

        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;
        private readonly int _capacity;
        private readonly int _coalesceWindowMs;
        private readonly Channel<QueueCommand> _channel;
        private readonly object _volumeCacheSync = new();
        private readonly object _lifecycleSync = new();
        private readonly Task _consumerTask;

        private IReadOnlyList<VolumeDescriptor>? _cachedSnapshot;
        private long _cachedSnapshotTickMs;
        private int _queuedObservations;
        private long _committedBatchCount;
        private int _disposed;

        internal long CommittedBatchCount => Volatile.Read(ref _committedBatchCount);

        public ThumbnailCatalogWriterQueue(
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumeProvider,
            int capacity = DefaultCapacity)
            : this(store, volumeProvider, capacity, DefaultCoalesceWindowMs)
        {
        }

        internal ThumbnailCatalogWriterQueue(
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumeProvider,
            int capacity,
            int coalesceWindowMs)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _volumeProvider = volumeProvider ?? throw new ArgumentNullException(nameof(volumeProvider));
            _capacity = Math.Max(64, capacity);
            _coalesceWindowMs = Math.Clamp(coalesceWindowMs, 10, 5000);
            _channel = Channel.CreateUnbounded<QueueCommand>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            _consumerTask = Task.Run(ConsumeLoopAsync);
        }

        public void Enqueue(string fullPath, ulong cacheHash, bool isDirectory, long lastWriteUtcTicks)
        {
            if (Volatile.Read(ref _disposed) != 0 ||
                cacheHash == 0 ||
                string.IsNullOrWhiteSpace(fullPath))
            {
                return;
            }

            if (Volatile.Read(ref _queuedObservations) >= _capacity)
                return;

            lock (_lifecycleSync)
            {
                if (_disposed != 0)
                    return;

                if (_channel.Writer.TryWrite(new QueueCommand(
                    new CatalogObservation(fullPath, cacheHash, isDirectory, lastWriteUtcTicks),
                    HasObservation: true,
                    FlushBarrier: null)))
                {
                    Interlocked.Increment(ref _queuedObservations);
                }
            }
        }

        public async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var barrier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool written = false;

            lock (_lifecycleSync)
            {
                if (_disposed != 0)
                    return;

                written = _channel.Writer.TryWrite(new QueueCommand(default, HasObservation: false, FlushBarrier: barrier));
            }

            if (!written)
                return;

            if (cancellationToken.CanBeCanceled)
                await barrier.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            else
                await barrier.Task.ConfigureAwait(false);
        }

        public void InvalidateVolumeCache()
        {
            lock (_volumeCacheSync)
            {
                _cachedSnapshot = null;
                _cachedSnapshotTickMs = 0;
            }
        }

        private async Task ConsumeLoopAsync()
        {
            var batch = new List<CatalogObservation>(DefaultBatchSize);
            var barriers = new List<TaskCompletionSource<bool>>();
            ThumbnailCatalogStore.BulkUpsertSession? session = null;

            void CommitAndReleaseBarriers()
            {
                try
                {
                    if (batch.Count > 0)
                    {
                        FlushBatch(batch, ref session, CancellationToken.None);
                        batch.Clear();
                    }
                }
                finally
                {
                    if (barriers.Count > 0)
                    {
                        foreach (TaskCompletionSource<bool> barrier in barriers)
                        {
                            barrier.TrySetResult(true);
                        }
                        barriers.Clear();
                    }
                }
            }

            try
            {
                while (true)
                {
                    batch.Clear();
                    barriers.Clear();

                    if (!_channel.Reader.TryRead(out QueueCommand first))
                    {
                        bool hasMore;
                        if (session != null)
                        {
                            using var idleCts = new CancellationTokenSource(SessionIdleDisposeMs);
                            try
                            {
                                hasMore = await _channel.Reader.WaitToReadAsync(idleCts.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                DisposeSessionSafe(ref session);
                                continue;
                            }
                        }
                        else
                        {
                            hasMore = await _channel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false);
                        }

                        if (!hasMore)
                            break;

                        if (!_channel.Reader.TryRead(out first))
                            continue;
                    }

                    if (first.FlushBarrier != null)
                    {
                        barriers.Add(first.FlushBarrier);
                        while (_channel.Reader.TryRead(out QueueCommand extra))
                        {
                            if (extra.FlushBarrier != null)
                            {
                                barriers.Add(extra.FlushBarrier);
                            }
                            else if (extra.HasObservation)
                            {
                                Interlocked.Decrement(ref _queuedObservations);
                                batch.Add(extra.Observation);
                                if (batch.Count >= DefaultBatchSize)
                                    break;
                            }
                        }

                        CommitAndReleaseBarriers();
                        continue;
                    }

                    if (!first.HasObservation)
                        continue;

                    Interlocked.Decrement(ref _queuedObservations);
                    batch.Add(first.Observation);

                    long deadlineTick = Environment.TickCount64 + _coalesceWindowMs;
                    while (batch.Count < DefaultBatchSize && barriers.Count == 0)
                    {
                        while (batch.Count < DefaultBatchSize && _channel.Reader.TryRead(out QueueCommand next))
                        {
                            if (next.FlushBarrier != null)
                            {
                                barriers.Add(next.FlushBarrier);
                                break;
                            }

                            if (next.HasObservation)
                            {
                                Interlocked.Decrement(ref _queuedObservations);
                                batch.Add(next.Observation);
                            }
                        }

                        if (batch.Count >= DefaultBatchSize || barriers.Count > 0)
                            break;

                        long remainingMs = deadlineTick - Environment.TickCount64;
                        if (remainingMs <= 0)
                            break;

                        using var coalesceCts = new CancellationTokenSource((int)remainingMs);
                        try
                        {
                            bool hasMoreInWindow = await _channel.Reader.WaitToReadAsync(coalesceCts.Token).ConfigureAwait(false);
                            if (!hasMoreInWindow)
                                break;
                        }
                        catch (OperationCanceledException)
                        {
                            // Coalescing window elapsed cleanly
                            break;
                        }
                    }

                    CommitAndReleaseBarriers();
                }
            }
            catch (Exception ex)
            {
                Logger.WriteLine("ThumbnailCatalogWriterQueue background loop error: " + ex.Message, Logger.LoggingFrequency.DebugLogging);
            }
            finally
            {
                try
                {
                    while (_channel.Reader.TryRead(out QueueCommand leftover))
                    {
                        if (leftover.FlushBarrier != null)
                        {
                            barriers.Add(leftover.FlushBarrier);
                        }
                        else if (leftover.HasObservation)
                        {
                            Interlocked.Decrement(ref _queuedObservations);
                            batch.Add(leftover.Observation);
                            if (batch.Count >= DefaultBatchSize)
                            {
                                CommitAndReleaseBarriers();
                            }
                        }
                    }

                    CommitAndReleaseBarriers();
                }
                catch { }
                finally
                {
                    foreach (TaskCompletionSource<bool> barrier in barriers)
                    {
                        barrier.TrySetResult(true);
                    }
                    barriers.Clear();
                    DisposeSessionSafe(ref session);
                }
            }
        }

        private void FlushBatch(
            List<CatalogObservation> batch,
            ref ThumbnailCatalogStore.BulkUpsertSession? session,
            CancellationToken cancellationToken)
        {
            if (batch.Count == 0)
                return;

            IReadOnlyList<VolumeDescriptor> snapshot = GetOrRefreshVolumeSnapshot(cancellationToken);
            var uniqueVolumes = new Dictionary<string, VolumeDescriptor>(StringComparer.OrdinalIgnoreCase);
            var upserts = new Dictionary<(ulong Hash, string VolumeId, string RelPath), CatalogEntryUpsert>();
            long nowTicks = DateTime.UtcNow.Ticks;

            foreach (CatalogObservation obs in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? pathForVolume = ThumbnailCatalogIndexer.TryResolveCatalogPathForVolume(obs.FullPath);
                if (pathForVolume == null)
                    continue;

                ResolvedVolumePath? resolved = _volumeProvider.ResolvePathToVolume(pathForVolume, snapshot);
                if (resolved == null || string.IsNullOrWhiteSpace(resolved.Volume.VolumeId))
                    continue;

                VolumeDescriptor vol = resolved.Volume;
                uniqueVolumes.TryAdd(vol.VolumeId, vol);

                long writeTicks = obs.LastWriteUtcTicks;
                if (writeTicks <= 0)
                {
                    writeTicks = TryReadLastWriteUtcTicks(obs.FullPath, obs.IsDirectory);
                }

                var key = (obs.CacheHash, vol.VolumeId, resolved.RelativePath);
                upserts[key] = new CatalogEntryUpsert
                {
                    CacheHash = obs.CacheHash,
                    VolumeId = vol.VolumeId,
                    RelativePath = resolved.RelativePath,
                    IsDirectory = obs.IsDirectory,
                    LastWriteUtcTicks = writeTicks,
                    LastSeenUtcTicks = nowTicks
                };
            }

            if (upserts.Count > 0)
            {
                try
                {
                    session ??= _store.BeginBulkUpsertSession();
                    session.CommitBatch(uniqueVolumes.Values.ToArray(), upserts.Values.ToArray(), cancellationToken: cancellationToken);
                    Interlocked.Increment(ref _committedBatchCount);
                }
                catch (OperationCanceledException)
                {
                    DisposeSessionSafe(ref session);
                    throw;
                }
                catch (Exception ex)
                {
                    DisposeSessionSafe(ref session);
                    Logger.WriteLine("ThumbnailCatalogWriterQueue batch commit failed: " + ex.Message, Logger.LoggingFrequency.DebugLogging);
                }
            }
        }

        private static void DisposeSessionSafe(ref ThumbnailCatalogStore.BulkUpsertSession? session)
        {
            if (session == null)
                return;

            try { session.Dispose(); } catch { }
            session = null;
        }

        private IReadOnlyList<VolumeDescriptor> GetOrRefreshVolumeSnapshot(CancellationToken cancellationToken)
        {
            long now = Environment.TickCount64;
            lock (_volumeCacheSync)
            {
                if (_cachedSnapshot != null && (now - _cachedSnapshotTickMs) < 15000)
                    return _cachedSnapshot;
            }

            IReadOnlyList<VolumeDescriptor> fresh = _volumeProvider.GetVolumesSnapshot(cancellationToken);
            lock (_volumeCacheSync)
            {
                _cachedSnapshot = fresh;
                _cachedSnapshotTickMs = Environment.TickCount64;
            }
            return fresh;
        }

        private static long TryReadLastWriteUtcTicks(string fullPath, bool isDirectory)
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

        public void Dispose()
        {
            lock (_lifecycleSync)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                _channel.Writer.TryComplete();
            }

            try
            {
                _consumerTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch { }
        }
    }
}
