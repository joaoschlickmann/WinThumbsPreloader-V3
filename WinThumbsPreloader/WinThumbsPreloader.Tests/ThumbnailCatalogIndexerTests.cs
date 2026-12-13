using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Services;
using Xunit;
using Xunit.Abstractions;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class ThumbnailCatalogIndexerTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _dbPath;
        private readonly string _presetsOverride;
        private readonly ITestOutputHelper _output;
        private readonly bool _originalEnablePassiveCatalogCapture;

        public ThumbnailCatalogIndexerTests(ITestOutputHelper output)
        {
            _output = output;
            _originalEnablePassiveCatalogCapture = ThumbnailPreloader.EnablePassiveCatalogCapture;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_IndexerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _dbPath = Path.Combine(_tempDir, "catalog.db");
            _presetsOverride = Path.Combine(_tempDir, "presets.json");
            File.WriteAllText(_presetsOverride, "[]");
        }

        public void Dispose()
        {
            ThumbnailPreloader.EnablePassiveCatalogCapture = _originalEnablePassiveCatalogCapture;
            ThumbnailPreloader.CatalogWriterQueueOverride = null;
            try
            {
                if (File.Exists(_dbPath))
                {
                    new ThumbnailCatalogStore(_dbPath).CheckpointTruncate();
                }
            }
            catch { }

            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private static void CreateSamplePng(string path)
        {
            using var bmp = new Bitmap(64, 64);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.DeepSkyBlue);
                g.FillEllipse(Brushes.Gold, 10, 10, 44, 44);
            }
            bmp.Save(path, ImageFormat.Png);
        }

        [Fact]
        public async Task CatalogRootsAsync_IndexesFilesAndMatchesThumbnailIdResolver()
        {
            string mediaRoot = Path.Combine(_tempDir, "MediaRoot");
            string subDir = Path.Combine(mediaRoot, "Vacation");
            Directory.CreateDirectory(subDir);

            string img1 = Path.Combine(mediaRoot, "photo_a.png");
            string img2 = Path.Combine(subDir, "photo_b.png");
            CreateSamplePng(img1);
            CreateSamplePng(img2);

            ulong expectedHash1 = 0;
            ulong expectedHash2 = 0;

            var sta = new Thread(() =>
            {
                Assert.True(ThumbnailIdResolver.TryGetThumbnailCacheId(img1, out expectedHash1));
                Assert.True(ThumbnailIdResolver.TryGetThumbnailCacheId(img2, out expectedHash2));
                ThumbnailPreloader.CleanupCurrentThreadComObjects();
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();

            Assert.NotEqual(0UL, expectedHash1);
            Assert.NotEqual(0UL, expectedHash2);

            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var indexer = new ThumbnailCatalogIndexer(store, volProvider);

            CatalogIndexResult res = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(res.Ok, res.FailureReason);
            Assert.False(res.Canceled);
            Assert.True(res.ItemsCataloged >= 2);
            Assert.True(res.VolumesUpdated >= 1);

            Dictionary<ulong, List<CatalogEntryRecord>> fetched = store.GetEntriesForHashes(new[] { expectedHash1, expectedHash2 });
            Assert.True(fetched.ContainsKey(expectedHash1));
            Assert.True(fetched.ContainsKey(expectedHash2));

            _output.WriteLine($"Cataloged {res.ItemsCataloged} entries in {res.ElapsedMs}ms; hash1=0x{expectedHash1:X16}, hash2=0x{expectedHash2:X16}");
        }

        [Fact]
        [Trait("Category", "LiveHostCacheSpike")]
        public async Task PassivePreloaderCapture_WritesEntriesViaWriterQueueAndFlush()
        {
            string mediaRoot = Path.Combine(_tempDir, "PassiveRoot");
            Directory.CreateDirectory(mediaRoot);
            string img = Path.Combine(mediaRoot, "passive_sample.png");
            CreateSamplePng(img);

            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            using var queue = new ThumbnailCatalogWriterQueue(store, volProvider);

            ThumbnailPreloader.CatalogWriterQueueOverride = queue;
            ThumbnailPreloader.EnablePassiveCatalogCapture = true;

            ulong expectedHash = 0;
            var staDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sta = new Thread(() =>
            {
                try
                {
                    Assert.True(ThumbnailIdResolver.TryGetThumbnailCacheId(img, out expectedHash));
                    ThumbnailPreloader.PreloadThumbnail(img, new uint[] { 256 });
                    staDone.TrySetResult();
                }
                catch (Exception ex)
                {
                    staDone.TrySetException(ex);
                }
                finally
                {
                    ThumbnailPreloader.CleanupCurrentThreadComObjects();
                }
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();

            await staDone.Task;
            await queue.FlushAsync();

            Assert.NotEqual(0UL, expectedHash);
            Dictionary<ulong, List<CatalogEntryRecord>> entries = store.GetEntriesForHashes(new[] { expectedHash });
            Assert.True(entries.ContainsKey(expectedHash), $"Expected passive preloader capture to record hash 0x{expectedHash:X16}.");
        }

        [Fact]
        public async Task CatalogRootsAsync_HonorsCancellationAndRefusesJunctionRoot()
        {
            string targetRoot = Path.Combine(_tempDir, "JunctionTarget");
            string junctionRoot = Path.Combine(_tempDir, "JunctionLink");
            Directory.CreateDirectory(targetRoot);
            CreateSamplePng(Path.Combine(targetRoot, "pic.png"));

            using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionRoot}\" \"{targetRoot}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }))
            {
                Assert.NotNull(proc);
                try
                {
                    Assert.True(proc!.WaitForExit(10000));
                    Assert.Equal(0, proc.ExitCode);
                }
                finally
                {
                    if (!proc!.HasExited)
                    {
                        try
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(2000);
                        }
                        catch { }
                    }
                }
            }

            try
            {
                var store = new ThumbnailCatalogStore(_dbPath);
                var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
                var indexer = new ThumbnailCatalogIndexer(store, volProvider);

                // Junction root must be skipped safely without cataloging entries
                CatalogIndexResult junctionRes = await indexer.CatalogRootsAsync(new[] { junctionRoot });
                Assert.True(junctionRes.Ok);
                Assert.Equal(0, junctionRes.ItemsCataloged);
                Assert.Equal(0, store.GetCatalogStats().TotalEntries);

                // Pre-canceled token must abort cleanly
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                CatalogIndexResult canceledRes = await indexer.CatalogRootsAsync(new[] { targetRoot }, cancellationToken: cts.Token);
                Assert.False(canceledRes.Ok);
                Assert.True(canceledRes.Canceled);
            }
            finally
            {
                try { if (Directory.Exists(junctionRoot)) Directory.Delete(junctionRoot, false); } catch { }
            }
        }

        [Fact]
        public async Task WriterQueue_FlushAsyncAndShutdownDispose_CommitAllQueuedObservations()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);

            string sample1 = Path.Combine(_tempDir, "flush1.png");
            string sample2 = Path.Combine(_tempDir, "flush2.png");
            CreateSamplePng(sample1);
            CreateSamplePng(sample2);

            const ulong h1 = 0xAA11223344556677UL;
            const ulong h2 = 0xBB11223344556677UL;

            using (var queue = new ThumbnailCatalogWriterQueue(store, volProvider))
            {
                queue.Enqueue(sample1, h1, isDirectory: false, File.GetLastWriteTimeUtc(sample1).Ticks);
                await queue.FlushAsync();

                Dictionary<ulong, List<CatalogEntryRecord>> afterFlush = store.GetEntriesForHashes(new[] { h1 });
                Assert.True(afterFlush.ContainsKey(h1), "FlushAsync must wait until prior observation is committed to SQLite.");

                queue.Enqueue(sample2, h2, isDirectory: false, File.GetLastWriteTimeUtc(sample2).Ticks);
                // Dispose immediately without calling FlushAsync — shutdown drain must still commit h2!
            }

            Dictionary<ulong, List<CatalogEntryRecord>> afterDispose = store.GetEntriesForHashes(new[] { h1, h2 });
            Assert.True(afterDispose.ContainsKey(h1));
            Assert.True(afterDispose.ContainsKey(h2), "WriterQueue Dispose must commit remaining queued/dequeued items before exit.");
        }

        [Fact]
        public void GetDefaultConnectedLocalRoots_SkipsVirtualOrCloudDrivesWhileKeepingPhysicalDisks()
        {
            var fakeProvider = new FakeVolumeProvider(new[]
            {
                new VolumeDescriptor { VolumeId = @"vol:\\?\Volume{1}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\", IsVirtualOrCloudDrive = false },
                new VolumeDescriptor { VolumeId = @"vol:\\?\Volume{2}\", Kind = VolumeKind.ExternalRemovable, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"E:\", IsVirtualOrCloudDrive = false },
                new VolumeDescriptor { VolumeId = @"vol:\\?\Volume{3}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"G:\", IsVirtualOrCloudDrive = true },
                new VolumeDescriptor { VolumeId = @"unc:\\nas\photos", Kind = VolumeKind.NetworkShare, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"\\nas\photos", IsVirtualOrCloudDrive = false }
            });

            var indexer = new ThumbnailCatalogIndexer(new ThumbnailCatalogStore(_dbPath), fakeProvider);
            IReadOnlyList<string> roots = indexer.GetDefaultConnectedLocalRoots();

            Assert.Equal(2, roots.Count);
            Assert.Contains(@"C:\", roots, StringComparer.OrdinalIgnoreCase);
            Assert.Contains(@"E:\", roots, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"G:\", roots, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void ShouldPruneDirectory_EnforcesDriveRootAndLeafPruningWithoutAffectingExplicitTempSubdirs()
        {
            Assert.True(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\project\node_modules", isDriveRoot: false));
            Assert.True(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"D:\repo\.git", isDriveRoot: false));

            // System & cache paths are pruned on full-drive scans
            Assert.True(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\Windows", isDriveRoot: true));
            Assert.True(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\Program Files\App", isDriveRoot: true));
            Assert.True(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\Users\alice\AppData\Local\Temp", isDriveRoot: true));

            // Explicit test or user folders living inside AppData\Local\Temp must not be pruned when targeted directly
            Assert.False(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\Users\alice\AppData\Local\Temp\MyPhotos", isDriveRoot: false));
            Assert.False(ThumbnailCatalogIndexer.ShouldPruneDirectory(@"C:\Users\alice\Pictures", isDriveRoot: true));
        }

        [Fact]
        public async Task CatalogRootsAsync_ReindexingUnchangedFiles_SkipsDuplicatesAndReportsUnchangedCount()
        {
            string mediaRoot = Path.Combine(_tempDir, "ReindexRoot");
            Directory.CreateDirectory(mediaRoot);
            for (int i = 0; i < 6; i++)
            {
                CreateSamplePng(Path.Combine(mediaRoot, $"item_{i}.png"));
            }

            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var indexer = new ThumbnailCatalogIndexer(store, volProvider);

            CatalogIndexResult first = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(first.Ok, first.FailureReason);
            Assert.True(first.ItemsCataloged >= 6);
            Assert.Equal(0, first.ItemsSkippedUnchanged);

            long countAfterFirst = store.GetCatalogStats().TotalEntries;

            CatalogIndexResult second = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(second.Ok, second.FailureReason);
            Assert.True(second.ItemsSkippedUnchanged >= 6, $"Expected >= 6 unchanged skips, got {second.ItemsSkippedUnchanged}");
            Assert.Equal(countAfterFirst, store.GetCatalogStats().TotalEntries);
        }

        [Fact]
        public void ShellIdSession_ProducesIdenticalHashesToPropertyStoreResolver()
        {
            string mediaRoot = Path.Combine(_tempDir, "ShellSessionRoot");
            Directory.CreateDirectory(mediaRoot);
            string[] files =
            {
                Path.Combine(mediaRoot, "a.png"),
                Path.Combine(mediaRoot, "b.png"),
                Path.Combine(mediaRoot, "c.png")
            };
            foreach (string f in files)
                CreateSamplePng(f);

            var sta = new Thread(() =>
            {
                using var session = new ThumbnailIdResolver.ShellIdSession();
                foreach (string f in files)
                {
                    Assert.True(ThumbnailIdResolver.TryGetThumbnailCacheId(f, out ulong legacyHash, allowSlowFallback: false));
                    Assert.True(session.TryGetThumbnailCacheIdFast(f, mediaRoot, Path.GetFileName(f), out ulong fastHash));
                    Assert.NotEqual(0UL, fastHash);
                    Assert.Equal(legacyHash, fastHash);
                }
                ThumbnailPreloader.CleanupCurrentThreadComObjects();
            });
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
            sta.Join();
        }

        [Fact]
        public async Task ShellIdSession_ConstructedOnMtaThread_ThrowsInvalidOperationException()
        {
            await Task.Run(() =>
            {
                Assert.NotEqual(ApartmentState.STA, Thread.CurrentThread.GetApartmentState());
                Assert.Throws<InvalidOperationException>(() =>
                {
                    using var _ = new ThumbnailIdResolver.ShellIdSession();
                });
            });
        }

        [Fact]
        public async Task OrphanThumbnailService_CancelActiveJob_ImmediatelyMarksCancelingAndStopsIndexing()
        {
            string mediaRoot = Path.Combine(_tempDir, "CancelRoot");
            Directory.CreateDirectory(mediaRoot);
            for (int i = 0; i < 16; i++)
            {
                CreateSamplePng(Path.Combine(mediaRoot, $"sample_{i:D3}.png"));
            }

            string cacheDir = Path.Combine(_tempDir, "Cache");
            Directory.CreateDirectory(cacheDir);

            var store = new ThumbnailCatalogStore(_dbPath);
            var innerVolProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            using var enteredIndexingGate = new ManualResetEventSlim(false);
            using var releaseBarrier = new ManualResetEventSlim(false);
            var barrierVolProvider = new BarrierResolveVolumeProvider(innerVolProvider, enteredIndexingGate, releaseBarrier);
            var svc = new OrphanThumbnailService(cacheDir, store, barrierVolProvider);

            var statuses = new List<OrphanJobStatus>();
            var sync = new object();
            var terminalTcs = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

            svc.StatusChanged += s =>
            {
                lock (sync)
                {
                    statuses.Add(s);
                }
                if (s.State == "canceled" || s.State == "completed" || s.State == "failed")
                {
                    terminalTcs.TrySetResult(s);
                }
            };

            Assert.True(svc.StartCatalogJob(new[] { mediaRoot }));
            Assert.True(enteredIndexingGate.Wait(TimeSpan.FromSeconds(5)), "Catalog job never reached ResolvePathToVolume barrier.");

            svc.CancelActiveJob();

            lock (sync)
            {
                Assert.Contains(statuses, s => s.Canceling);
            }

            releaseBarrier.Set();

            OrphanJobStatus finalStatus = await terminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("canceled", finalStatus.State);
            Assert.False(finalStatus.Canceling);
        }

        [Fact]
        public async Task CatalogRootsAsync_RepeatedConcurrentCancellations_ExitCleanlyWithoutObjectDisposed()
        {
            string mediaRoot = Path.Combine(_tempDir, "CancelStressRoot");
            Directory.CreateDirectory(mediaRoot);
            for (int i = 0; i < 60; i++)
            {
                CreateSamplePng(Path.Combine(mediaRoot, $"stress_{i:D3}.png"));
            }

            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var indexer = new ThumbnailCatalogIndexer(store, volProvider);

            for (int round = 0; round < 6; round++)
            {
                using var cts = new CancellationTokenSource();
                var progress = new Progress<CatalogIndexProgress>(_ =>
                {
                    if (!cts.IsCancellationRequested)
                        cts.Cancel();
                });

                CatalogIndexResult res = await indexer.CatalogRootsAsync(new[] { mediaRoot }, progress, cts.Token);
                // Must exit cleanly (either canceled or finished before cancel fired) and never fail with ObjectDisposedException/SQLite crash
                Assert.True(res.Ok || res.Canceled, $"Round {round} failed unexpectedly: {res.FailureReason}");
            }
        }

        [Fact]
        public async Task CatalogRootsAsync_AfterFileEdit_SkipsEditedFileDeterministicallyOnThirdPass()
        {
            string mediaRoot = Path.Combine(_tempDir, "EditSkipRoot");
            Directory.CreateDirectory(mediaRoot);
            string filePath = Path.Combine(mediaRoot, "editable.png");
            CreateSamplePng(filePath);

            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var indexer = new ThumbnailCatalogIndexer(store, volProvider);

            CatalogIndexResult pass1 = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(pass1.Ok, pass1.FailureReason);
            Assert.True(pass1.ItemsCataloged >= 1);

            // Modify file timestamp + content so a second hash/timestamp row exists for the same relative_path
            DateTime laterUtc = File.GetLastWriteTimeUtc(filePath).AddSeconds(10);
            File.SetLastWriteTimeUtc(filePath, laterUtc);

            CatalogIndexResult pass2 = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(pass2.Ok, pass2.FailureReason);
            Assert.Equal(1, pass2.ItemsCataloged);

            // Insert an even older hash row explicitly to prove non-order-dependent MAX(last_write_utc_ticks)
            ulong realHash = 0;
            Exception? staEx = null;
            var staThread = new System.Threading.Thread(() =>
            {
                try
                {
                    Assert.True(ThumbnailIdResolver.TryGetThumbnailCacheId(filePath, out realHash, allowSlowFallback: true));
                }
                catch (Exception ex)
                {
                    staEx = ex;
                }
            });
            staThread.SetApartmentState(System.Threading.ApartmentState.STA);
            staThread.Start();
            staThread.Join();
            Assert.Null(staEx);

            CatalogVolumeRecord vol = Assert.Single(store.GetAllVolumes());
            string relPath = store.GetEntriesForHashes(new[] { realHash })[realHash][0].RelativePath;
            store.UpsertVolumesAndEntriesBatch(Array.Empty<VolumeDescriptor>(), new[]
            {
                new CatalogEntryUpsert
                {
                    CacheHash = 0xDEADBEEF00001234UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = relPath,
                    IsDirectory = false,
                    LastWriteUtcTicks = laterUtc.Ticks - TimeSpan.FromMinutes(5).Ticks,
                    LastSeenUtcTicks = laterUtc.Ticks - TimeSpan.FromMinutes(5).Ticks
                }
            });

            CatalogIndexResult pass3 = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(pass3.Ok, pass3.FailureReason);
            Assert.Equal(1, pass3.ItemsSkippedUnchanged);
            Assert.Equal(0, pass3.ItemsCataloged);
        }

        [Fact]
        public async Task CatalogRootsAsync_WhenWorkerFaultsMidIndexing_PropagatesErrorAndDrainsCleanly()
        {
            string mediaRoot = Path.Combine(_tempDir, "WorkerFaultRoot");
            Directory.CreateDirectory(mediaRoot);
            for (int d = 0; d < 4; d++)
            {
                string subDir = Path.Combine(mediaRoot, $"dir_{d}");
                Directory.CreateDirectory(subDir);
                for (int i = 0; i < 10; i++)
                {
                    CreateSamplePng(Path.Combine(subDir, $"fault_{d}_{i:D2}.png"));
                }
            }

            var store = new ThumbnailCatalogStore(_dbPath);
            var realProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var faultingProvider = new FaultAfterNResolvesVolumeProvider(realProvider, faultAfterCalls: 3);
            var indexer = new ThumbnailCatalogIndexer(store, faultingProvider);

            CatalogIndexResult res = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.False(res.Ok);
            Assert.False(res.Canceled);
            Assert.Contains("Simulated worker resolve fault", res.FailureReason ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CatalogRootsAsync_CachesVolumeResolutionPerCanonicalParentDirectory()
        {
            string mediaRoot = Path.Combine(_tempDir, "CacheDirRoot");
            string subA = Path.Combine(mediaRoot, "DirA");
            string subB = Path.Combine(mediaRoot, "DirB");
            Directory.CreateDirectory(subA);
            Directory.CreateDirectory(subB);

            for (int i = 0; i < 12; i++)
            {
                CreateSamplePng(Path.Combine(subA, $"a_{i:D2}.png"));
                CreateSamplePng(Path.Combine(subB, $"b_{i:D2}.png"));
            }

            var store = new ThumbnailCatalogStore(_dbPath);
            var realProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            var countingProvider = new CountingResolveVolumeProvider(realProvider);
            var indexer = new ThumbnailCatalogIndexer(store, countingProvider);

            CatalogIndexResult res = await indexer.CatalogRootsAsync(new[] { mediaRoot });
            Assert.True(res.Ok, res.FailureReason);
            Assert.True(res.ItemsCataloged >= 24);
            // At most 1 root pre-warm + DirA + DirB + any directory items (3-4 resolves total vs 24+ per-file calls)
            Assert.True(countingProvider.ResolveCalls <= 4,
                $"Expected per-directory cached volume resolution (<= 4 calls), got {countingProvider.ResolveCalls}.");
        }

        [Fact]
        public async Task WriterQueue_CoalescesStaggeredObservationsIntoSingleBatchAndRespectsFifoFlush()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);

            string p1 = Path.Combine(_tempDir, "coal1.png");
            string p2 = Path.Combine(_tempDir, "coal2.png");
            string p3 = Path.Combine(_tempDir, "coal3.png");
            CreateSamplePng(p1);
            CreateSamplePng(p2);
            CreateSamplePng(p3);

            long t1 = File.GetLastWriteTimeUtc(p1).Ticks;
            using var queue = new ThumbnailCatalogWriterQueue(store, volProvider, ThumbnailCatalogWriterQueue.DefaultCapacity, coalesceWindowMs: 400);

            queue.Enqueue(p1, 0xCC01010101010101UL, isDirectory: false, t1);
            await Task.Delay(35);
            queue.Enqueue(p2, 0xCC02020202020202UL, isDirectory: false, t1);
            await Task.Delay(35);
            queue.Enqueue(p3, 0xCC03030303030303UL, isDirectory: false, t1);

            await queue.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, queue.CommittedBatchCount);
            Dictionary<ulong, List<CatalogEntryRecord>> entries = store.GetEntriesForHashes(
                new[] { 0xCC01010101010101UL, 0xCC02020202020202UL, 0xCC03030303030303UL });
            Assert.Equal(3, entries.Count);
        }

        [Fact]
        public async Task WriterQueue_ConcurrentFlushAndDispose_DoesNotThrowObjectDisposedException()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            string sample = Path.Combine(_tempDir, "race.png");
            CreateSamplePng(sample);
            long t0 = File.GetLastWriteTimeUtc(sample).Ticks;

            for (int round = 0; round < 10; round++)
            {
                var queue = new ThumbnailCatalogWriterQueue(store, volProvider, ThumbnailCatalogWriterQueue.DefaultCapacity, coalesceWindowMs: 50);
                for (int i = 0; i < 10; i++)
                    queue.Enqueue(sample, 0xDD00000000000000UL + (ulong)(round * 10 + i), isDirectory: false, t0);

                Task flushTask = Task.Run(() => queue.FlushAsync());
                Task disposeTask = Task.Run(() => queue.Dispose());
                await Task.WhenAll(flushTask, disposeTask).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        [Fact]
        public async Task WriterQueue_OverflowDropsExcessAboveCapacityAndStaysAliveForSubsequentWrites()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var realProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            using var firstBatchEntered = new ManualResetEventSlim(false);
            using var allowCommitGate = new ManualResetEventSlim(false);
            var blockingProvider = new SnapshotGateVolumeProvider(realProvider, firstBatchEntered, allowCommitGate);

            string sample = Path.Combine(_tempDir, "overflow.png");
            CreateSamplePng(sample);
            long t0 = File.GetLastWriteTimeUtc(sample).Ticks;

            using var queue = new ThumbnailCatalogWriterQueue(store, blockingProvider, capacity: 64, coalesceWindowMs: 10);

            // Trigger batch 1 so consumer blocks inside FlushBatch -> GetVolumesSnapshot
            const ulong triggerHash = 0xEE00000000000001UL;
            queue.Enqueue(sample, triggerHash, isDirectory: false, t0);
            Assert.True(firstBatchEntered.Wait(TimeSpan.FromSeconds(5)), "WriterQueue did not start first batch flush in time.");

            // Flood beyond capacity=64 while consumer is blocked: Enqueue must never block or throw, and drops above 64
            const int floodCount = 150;
            for (int i = 0; i < floodCount; i++)
            {
                queue.Enqueue(sample, 0xEE00000000010000UL + (ulong)i, isDirectory: false, t0);
            }

            allowCommitGate.Set();
            await queue.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));

            long committedAfterFlood = store.GetCatalogStats().TotalEntries;
            Assert.True(committedAfterFlood >= 1 && committedAfterFlood <= 65,
                $"Expected bounded entries in [1, 65] after capacity=64 overflow, got {committedAfterFlood}.");

            // Queue must remain healthy and accept new writes after overflow recovery
            const ulong postOverflowHash = 0xEE00000000099999UL;
            queue.Enqueue(sample, postOverflowHash, isDirectory: false, t0);
            await queue.FlushAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(store.GetEntriesForHashes(new[] { postOverflowHash }).ContainsKey(postOverflowHash));
        }

        [Fact]
        public async Task WriterQueue_FlushAsync_SupportsConcurrentBarriersCancellationAndPostDisposeNoOp()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var realProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            using var snapshotEntered = new ManualResetEventSlim(false);
            using var releaseSnapshot = new ManualResetEventSlim(false);
            var gatingProvider = new SnapshotGateVolumeProvider(realProvider, snapshotEntered, releaseSnapshot);

            string sample = Path.Combine(_tempDir, "barrier.png");
            CreateSamplePng(sample);
            long t0 = File.GetLastWriteTimeUtc(sample).Ticks;

            var queue = new ThumbnailCatalogWriterQueue(store, gatingProvider, capacity: 128, coalesceWindowMs: 20);
            try
            {
                queue.Enqueue(sample, 0xEF00000000000001UL, isDirectory: false, t0);
                Assert.True(snapshotEntered.Wait(TimeSpan.FromSeconds(5)));

                // Canceled FlushAsync fails cleanly with OperationCanceledException without breaking the queue
                using var flushCts = new CancellationTokenSource();
                Task canceledFlush = queue.FlushAsync(flushCts.Token);
                flushCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledFlush.WaitAsync(TimeSpan.FromSeconds(5)));

                // Multiple concurrent FlushAsync barriers release once commit unblocks
                queue.Enqueue(sample, 0xEF00000000000002UL, isDirectory: false, t0);
                Task b1 = queue.FlushAsync();
                Task b2 = queue.FlushAsync();
                releaseSnapshot.Set();
                await Task.WhenAll(b1, b2).WaitAsync(TimeSpan.FromSeconds(5));

                var stored = store.GetEntriesForHashes(new[] { 0xEF00000000000001UL, 0xEF00000000000002UL });
                Assert.Equal(2, stored.Count);
            }
            finally
            {
                releaseSnapshot.Set();
                queue.Dispose();
                queue.Dispose(); // idempotent
            }

            // Post-Dispose FlushAsync and Enqueue must be safe no-ops
            queue.Enqueue(sample, 0xEF00000000000003UL, isDirectory: false, t0);
            await queue.FlushAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(store.GetEntriesForHashes(new[] { 0xEF00000000000003UL }).ContainsKey(0xEF00000000000003UL));
        }

        [Fact]
        public async Task WriterQueue_ConcurrentEnqueueFlushAndDispose_CompletesWithoutExceptions()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var volProvider = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: _presetsOverride);
            string sample = Path.Combine(_tempDir, "enqueue_dispose_race.png");
            CreateSamplePng(sample);
            long t0 = File.GetLastWriteTimeUtc(sample).Ticks;

            for (int round = 0; round < 10; round++)
            {
                var queue = new ThumbnailCatalogWriterQueue(store, volProvider, capacity: 64, coalesceWindowMs: 15);
                using var startGate = new ManualResetEventSlim(false);
                int r = round;

                Task writer1 = Task.Run(() =>
                {
                    startGate.Wait();
                    for (int i = 0; i < 40; i++)
                        queue.Enqueue(sample, 0xFA00000000000000UL + (ulong)(r * 100 + i), isDirectory: false, t0);
                });
                Task writer2 = Task.Run(() =>
                {
                    startGate.Wait();
                    for (int i = 40; i < 80; i++)
                        queue.Enqueue(sample, 0xFA00000000000000UL + (ulong)(r * 100 + i), isDirectory: false, t0);
                });
                Task flusher = Task.Run(async () =>
                {
                    startGate.Wait();
                    await queue.FlushAsync();
                });
                Task disposer = Task.Run(() =>
                {
                    startGate.Wait();
                    queue.Dispose();
                    queue.Dispose();
                });

                startGate.Set();
                await Task.WhenAll(writer1, writer2, flusher, disposer).WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        private sealed class SnapshotGateVolumeProvider : IVolumeIdentityProvider
        {
            private readonly IVolumeIdentityProvider _inner;
            private readonly ManualResetEventSlim _enteredGate;
            private readonly ManualResetEventSlim _releaseGate;
            private int _tripped;

            public SnapshotGateVolumeProvider(
                IVolumeIdentityProvider inner,
                ManualResetEventSlim enteredGate,
                ManualResetEventSlim releaseGate)
            {
                _inner = inner;
                _enteredGate = enteredGate;
                _releaseGate = releaseGate;
            }

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
            {
                if (Interlocked.Exchange(ref _tripped, 1) == 0)
                {
                    _enteredGate.Set();
                    _releaseGate.Wait(TimeSpan.FromSeconds(10));
                }

                return _inner.GetVolumesSnapshot(cancellationToken);
            }

            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
                => _inner.ResolvePathToVolume(fullPath, snapshot);

            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
                => _inner.ResolveRelativePathOnMountedVolume(volume, relativePath);

            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default)
                => _inner.GetProtectedOfflineHints(cancellationToken);

            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
                => _inner.IsPathReachableWithinTimeout(path, timeoutMs, out win32Error);
        }

        private sealed class CountingResolveVolumeProvider : IVolumeIdentityProvider
        {
            private readonly IVolumeIdentityProvider _inner;
            private int _resolveCalls;

            public int ResolveCalls => Volatile.Read(ref _resolveCalls);

            public CountingResolveVolumeProvider(IVolumeIdentityProvider inner) => _inner = inner;

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
                => _inner.GetVolumesSnapshot(cancellationToken);

            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
            {
                Interlocked.Increment(ref _resolveCalls);
                return _inner.ResolvePathToVolume(fullPath, snapshot);
            }

            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
                => _inner.ResolveRelativePathOnMountedVolume(volume, relativePath);

            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default)
                => _inner.GetProtectedOfflineHints(cancellationToken);

            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
                => _inner.IsPathReachableWithinTimeout(path, timeoutMs, out win32Error);
        }

        private sealed class FaultAfterNResolvesVolumeProvider : IVolumeIdentityProvider
        {
            private readonly IVolumeIdentityProvider _inner;
            private readonly int _faultAfterCalls;
            private int _calls;

            public FaultAfterNResolvesVolumeProvider(IVolumeIdentityProvider inner, int faultAfterCalls)
            {
                _inner = inner;
                _faultAfterCalls = faultAfterCalls;
            }

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
                => _inner.GetVolumesSnapshot(cancellationToken);

            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
            {
                if (Interlocked.Increment(ref _calls) >= _faultAfterCalls)
                    throw new InvalidOperationException("Simulated worker resolve fault");

                return _inner.ResolvePathToVolume(fullPath, snapshot);
            }

            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
                => _inner.ResolveRelativePathOnMountedVolume(volume, relativePath);

            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default)
                => _inner.GetProtectedOfflineHints(cancellationToken);

            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
                => _inner.IsPathReachableWithinTimeout(path, timeoutMs, out win32Error);
        }

        private sealed class BarrierResolveVolumeProvider : IVolumeIdentityProvider
        {
            private readonly IVolumeIdentityProvider _inner;
            private readonly ManualResetEventSlim _enteredGate;
            private readonly ManualResetEventSlim _releaseBarrier;
            private int _tripped;

            public BarrierResolveVolumeProvider(
                IVolumeIdentityProvider inner,
                ManualResetEventSlim enteredGate,
                ManualResetEventSlim releaseBarrier)
            {
                _inner = inner;
                _enteredGate = enteredGate;
                _releaseBarrier = releaseBarrier;
            }

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
                => _inner.GetVolumesSnapshot(cancellationToken);

            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
            {
                if (Interlocked.Exchange(ref _tripped, 1) == 0)
                {
                    _enteredGate.Set();
                    _releaseBarrier.Wait(TimeSpan.FromSeconds(10));
                }

                return _inner.ResolvePathToVolume(fullPath, snapshot);
            }

            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
                => _inner.ResolveRelativePathOnMountedVolume(volume, relativePath);

            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default)
                => _inner.GetProtectedOfflineHints(cancellationToken);

            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
                => _inner.IsPathReachableWithinTimeout(path, timeoutMs, out win32Error);
        }

        private sealed class FakeVolumeProvider : IVolumeIdentityProvider
        {
            private readonly IReadOnlyList<VolumeDescriptor> _volumes;
            public FakeVolumeProvider(IReadOnlyList<VolumeDescriptor> volumes) => _volumes = volumes;
            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default) => _volumes;
            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null) => null;
            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath) => null;
            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default) => Array.Empty<ProtectedVolumeHint>();
            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error) { win32Error = 0; return true; }
        }
    }
}
