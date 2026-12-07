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

        public ThumbnailCatalogIndexerTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_IndexerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _dbPath = Path.Combine(_tempDir, "catalog.db");
            _presetsOverride = Path.Combine(_tempDir, "presets.json");
            File.WriteAllText(_presetsOverride, "[]");
        }

        public void Dispose()
        {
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
                proc!.WaitForExit(10000);
                Assert.Equal(0, proc.ExitCode);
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
    }
}
