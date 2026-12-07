#nullable enable
using System;
using System.Collections.Concurrent;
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
        long EnqueuedSeq);

    /// <summary>
    /// Bounded asynchronous writer queue that batches passive thumbnail cache observations
    /// from the high-throughput preloader into SQLite WAL without stalling STA COM workers.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class ThumbnailCatalogWriterQueue : IDisposable
    {
        public const int DefaultCapacity = 8192;
        public const int DefaultBatchSize = 500;
        private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(500);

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
        private readonly Channel<CatalogObservation> _channel;
        private readonly ConcurrentQueue<(long TargetSeq, TaskCompletionSource Waiter)> _flushWaiters = new();
        private readonly SemaphoreSlim _wakeSignal = new(0, 1);
        private readonly object _volumeCacheSync = new();
        private readonly CancellationTokenSource _disposeCts = new();
        private readonly Task _consumerTask;

        private IReadOnlyList<VolumeDescriptor>? _cachedSnapshot;
        private long _cachedSnapshotTickMs;
        private long _enqueuedSeq;
        private long _committedSeq;
        private int _inFlightEnqueues;
        private int _disposed;

        public ThumbnailCatalogWriterQueue(
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumeProvider,
            int capacity = DefaultCapacity)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _volumeProvider = volumeProvider ?? throw new ArgumentNullException(nameof(volumeProvider));
            _channel = Channel.CreateBounded<CatalogObservation>(new BoundedChannelOptions(Math.Max(64, capacity))
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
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

            Interlocked.Increment(ref _inFlightEnqueues);
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                long seq = Interlocked.Increment(ref _enqueuedSeq);
                _channel.Writer.TryWrite(new CatalogObservation(fullPath, cacheHash, isDirectory, lastWriteUtcTicks, seq));
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightEnqueues);
            }
        }

        public async Task FlushAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            long targetSeq = Interlocked.Read(ref _enqueuedSeq);
            if (Interlocked.Read(ref _committedSeq) >= targetSeq &&
                _channel.Reader.Count == 0 &&
                Volatile.Read(ref _inFlightEnqueues) == 0)
            {
                return;
            }

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _flushWaiters.Enqueue((targetSeq, tcs));
            TryPulseWakeSignal();

            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
            using var reg = linked.Token.Register(() => tcs.TrySetCanceled(linked.Token));

            await tcs.Task.ConfigureAwait(false);
        }

        private void TryPulseWakeSignal()
        {
            if (_wakeSignal.CurrentCount == 0)
            {
                try { _wakeSignal.Release(); } catch (SemaphoreFullException) { }
            }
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
            bool batchCommitted = true;
            CancellationToken ct = _disposeCts.Token;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    batch.Clear();
                    batchCommitted = true;

                    if (!_channel.Reader.TryRead(out CatalogObservation first))
                    {
                        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        Task waitReadTask = _channel.Reader.WaitToReadAsync(waitCts.Token).AsTask();
                        Task waitWakeTask = _wakeSignal.WaitAsync(waitCts.Token);

                        await Task.WhenAny(waitReadTask, waitWakeTask).ConfigureAwait(false);
                        waitCts.Cancel();

                        if (ct.IsCancellationRequested)
                            break;

                        if (!_channel.Reader.TryRead(out first))
                        {
                            if (_channel.Reader.Count == 0 && Volatile.Read(ref _inFlightEnqueues) == 0)
                            {
                                long curSeq = Interlocked.Read(ref _enqueuedSeq);
                                Interlocked.Exchange(ref _committedSeq, curSeq);
                                CompleteEligibleWaiters(curSeq);
                            }
                            continue;
                        }
                    }

                    batchCommitted = false;
                    batch.Add(first);
                    long deadlineTick = Environment.TickCount64 + (long)FlushInterval.TotalMilliseconds;

                    while (batch.Count < DefaultBatchSize && Environment.TickCount64 < deadlineTick)
                    {
                        if (_channel.Reader.TryRead(out CatalogObservation next))
                        {
                            batch.Add(next);
                        }
                        else
                        {
                            break;
                        }
                    }

                    FlushBatch(batch, CancellationToken.None);
                    batchCommitted = true;

                    long maxSeqInBatch = batch[batch.Count - 1].EnqueuedSeq;
                    if (_channel.Reader.Count == 0 && Volatile.Read(ref _inFlightEnqueues) == 0)
                    {
                        long curSeq = Interlocked.Read(ref _enqueuedSeq);
                        maxSeqInBatch = Math.Max(maxSeqInBatch, curSeq);
                    }
                    Interlocked.Exchange(ref _committedSeq, maxSeqInBatch);
                    CompleteEligibleWaiters(maxSeqInBatch);
                }
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown
            }
            catch (Exception ex)
            {
                Logger.WriteLine("ThumbnailCatalogWriterQueue background loop error: " + ex.Message, Logger.LoggingFrequency.DebugLogging);
            }
            finally
            {
                // Drain remaining buffered and any dequeued-but-uncommitted observations on shutdown
                try
                {
                    if (!batchCommitted && batch.Count > 0)
                    {
                        FlushBatch(batch, CancellationToken.None);
                    }

                    batch.Clear();
                    while (_channel.Reader.TryRead(out CatalogObservation leftover))
                    {
                        batch.Add(leftover);
                        if (batch.Count >= DefaultBatchSize)
                        {
                            FlushBatch(batch, CancellationToken.None);
                            batch.Clear();
                        }
                    }
                    if (batch.Count > 0)
                    {
                        FlushBatch(batch, CancellationToken.None);
                    }
                }
                catch { }

                long finalSeq = Interlocked.Read(ref _enqueuedSeq);
                Interlocked.Exchange(ref _committedSeq, finalSeq);
                CompleteEligibleWaiters(finalSeq);
            }
        }

        private void FlushBatch(List<CatalogObservation> batch, CancellationToken cancellationToken)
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
                    _store.UpsertVolumesAndEntriesBatch(uniqueVolumes.Values.ToArray(), upserts.Values.ToArray(), cancellationToken: cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Logger.WriteLine("ThumbnailCatalogWriterQueue batch commit failed: " + ex.Message, Logger.LoggingFrequency.DebugLogging);
                }
            }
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

        private void CompleteEligibleWaiters(long committedSeq)
        {
            var deferred = new List<(long TargetSeq, TaskCompletionSource Waiter)>();
            while (_flushWaiters.TryDequeue(out var item))
            {
                if (item.TargetSeq <= committedSeq)
                {
                    item.Waiter.TrySetResult();
                }
                else
                {
                    deferred.Add(item);
                }
            }

            foreach (var d in deferred)
            {
                _flushWaiters.Enqueue(d);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _channel.Writer.TryComplete();
            _disposeCts.Cancel();
            try
            {
                _consumerTask.Wait(TimeSpan.FromSeconds(5));
            }
            catch { }
            _disposeCts.Dispose();
            _wakeSignal.Dispose();
        }
    }
}
