using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class OrphanCleanupAtomicTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _cacheDir;
        private readonly string _backupDir;
        private readonly string _dbPath;
        private readonly string _stagingParent;
        private readonly bool _originalResetRecognized;

        public OrphanCleanupAtomicTests()
        {
            _originalResetRecognized = Settings.Default.ResetRecognized;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_OrphanAtomicTests_" + Guid.NewGuid().ToString("N"));
            _cacheDir = Path.Combine(_tempDir, "ExplorerCache");
            _backupDir = Path.Combine(_tempDir, "Backup");
            _dbPath = Path.Combine(_tempDir, "catalog.db");
            _stagingParent = Path.Combine(_tempDir, "Work");
            Directory.CreateDirectory(_cacheDir);
            Directory.CreateDirectory(_backupDir);
            Directory.CreateDirectory(_stagingParent);
        }

        public void Dispose()
        {
            Settings.Default.ResetRecognized = _originalResetRecognized;
            CacheBackupEngine.AutoRestoreFailedUntilCacheGrows = false;
            try { CacheBackupLock.Release(); } catch { }

            try
            {
                if (File.Exists(_dbPath))
                    new ThumbnailCatalogStore(_dbPath).CheckpointTruncate();
            }
            catch { }

            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private sealed class FixedLocalTestVolumeProvider : IVolumeIdentityProvider
        {
            private readonly VolumeDescriptor _vol;

            public FixedLocalTestVolumeProvider(VolumeDescriptor vol)
            {
                _vol = vol;
            }

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default) => new[] { _vol };
            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null) => null;
            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath) =>
                Path.Combine(volume.CurrentMountRoot!, relativePath);
            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default) =>
                Array.Empty<ProtectedVolumeHint>();
            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error) { win32Error = 0; return true; }
        }

        private sealed class StaticFileProbe : IFileMetadataProbe
        {
            private readonly Dictionary<string, FileProbeResult> _results = new(StringComparer.OrdinalIgnoreCase);
            public void Set(string path, FileProbeResult res) => _results[path] = res;
            public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId) =>
                _results.TryGetValue(fullPath, out var r) ? r : new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 };
        }

        private static void WriteCacheFixture(string dir, params (ulong Hash, uint PayloadSize, byte Fill)[] entries)
        {
            var offsets = new List<(ulong Hash, uint Offset)>();
            using var ms = new MemoryStream();
            byte[] fileHdr = new byte[ThumbCacheBinaryCodec.CmmmFileHeaderBytes];
            "CMMM"u8.CopyTo(fileHdr.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(4, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(8, 4), 4u);
            BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(16, 4), 24u);
            ms.Write(fileHdr);

            foreach (var (hash, payloadSize, fill) in entries)
            {
                uint aligned = (uint)(((payloadSize + 7) / 8) * 8);
                uint len = (uint)ThumbCacheBinaryCodec.CmmmBlockHeaderBytes + aligned;
                uint off = (uint)ms.Position;
                byte[] block = new byte[len];
                "CMMM"u8.CopyTo(block.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4, 4), len);
                BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8, 8), hash);
                block.AsSpan(ThumbCacheBinaryCodec.CmmmBlockHeaderBytes).Fill(fill);
                BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0x28, 8), ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(block.AsSpan(ThumbCacheBinaryCodec.CmmmBlockHeaderBytes)));
                BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0x30, 8), ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(block.AsSpan(0, 0x30)));
                ms.Write(block);
                offsets.Add((hash, off));
            }

            uint freeOff = (uint)ms.Position;
            byte[] free = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
            "CMMM"u8.CopyTo(free.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(free.AsSpan(4, 4), (uint)ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(free.AsSpan(0x30, 8), ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(free.AsSpan(0, 0x30)));
            ms.Write(free);

            byte[] db = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(db.AsSpan(20, 4), freeOff);
            File.WriteAllBytes(Path.Combine(dir, "thumbcache_256.db"), db);

            uint totalSlots = 32;
            byte[] idx = new byte[ThumbCacheBinaryCodec.ImmmFileHeaderBytes + totalSlots * ThumbCacheBinaryCodec.ImmmSlotBytes];
            "IMMM"u8.CopyTo(idx.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(20, 4), (uint)entries.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(24, 4), totalSlots);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(28 + 4 * 4, 4), (uint)db.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(84 + 4 * 4, 4), (uint)entries.Length);

            for (int slot = 0; slot < totalSlots; slot++)
            {
                int b = ThumbCacheBinaryCodec.ImmmFileHeaderBytes + slot * ThumbCacheBinaryCodec.ImmmSlotBytes;
                for (int s = 0; s < ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length; s++)
                    BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(b + 16 + s * 4, 4), uint.MaxValue);
            }

            for (int i = 0; i < offsets.Count; i++)
            {
                int slotIdx = i * 3 + 2;
                int b = ThumbCacheBinaryCodec.ImmmFileHeaderBytes + slotIdx * ThumbCacheBinaryCodec.ImmmSlotBytes;
                BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(b, 8), offsets[i].Hash);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(b + 16 + 4 * 4, 4), offsets[i].Offset);
            }

            File.WriteAllBytes(Path.Combine(dir, "thumbcache_idx.db"), idx);
        }

        [Fact]
        public async Task ExecuteCleanAsync_WhenSwapFailsMidFlight_RollsBackOriginalCacheAndRestartsExplorer()
        {
            WriteCacheFixture(_cacheDir, (0x101UL, 4096, 0xAA), (0x102UL, 8192, 0xBB));
            byte[] orig256 = File.ReadAllBytes(Path.Combine(_cacheDir, "thumbcache_256.db"));
            byte[] origIdx = File.ReadAllBytes(Path.Combine(_cacheDir, "thumbcache_idx.db"));

            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{1111}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = 0x101UL, VolumeId = vol.VolumeId, RelativePath = @"a\alive.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = 0x102UL, VolumeId = vol.VolumeId, RelativePath = @"a\orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\a\alive.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\a\orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            bool closed = false;
            bool restarted = false;

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                _backupDir,
                closeExplorerAsync: () => { closed = true; return Task.CompletedTask; },
                restartExplorerAsync: () => { restarted = true; return Task.CompletedTask; },
                syncBackupAsync: _ => Task.FromResult(true),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    // Corrupt target first file then throw on second to force full rollback
                    File.WriteAllBytes(Path.Combine(target, "thumbcache_256.db"), new byte[] { 1, 2, 3 });
                    throw new IOException("Simulated swap I/O failure.");
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                SyncBackupAfterClean = true
            });

            Assert.False(res.Ok);
            Assert.True(res.RolledBack);
            Assert.True(closed);
            Assert.True(restarted);
            Assert.Equal(orig256, File.ReadAllBytes(Path.Combine(_cacheDir, "thumbcache_256.db")));
            Assert.Equal(origIdx, File.ReadAllBytes(Path.Combine(_cacheDir, "thumbcache_idx.db")));
            Assert.Equal(2, store.GetCatalogStats().TotalEntries); // Catalog untouched on rollback
        }

        [Fact]
        public async Task ExecuteCleanAsync_CompactMode_ShrinksFilesClearsResetFlagsAndSyncsBackup()
        {
            WriteCacheFixture(_cacheDir, (0x201UL, 1024, 0x11), (0x202UL, 16384, 0x22));

            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{2222}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = 0x201UL, VolumeId = vol.VolumeId, RelativePath = @"b\alive.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = 0x202UL, VolumeId = vol.VolumeId, RelativePath = @"b\orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\b\alive.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\b\orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            Settings.Default.ResetRecognized = true;
            CacheBackupEngine.AutoRestoreFailedUntilCacheGrows = true;
            bool syncCalled = false;

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                _backupDir,
                closeExplorerAsync: () => Task.CompletedTask,
                restartExplorerAsync: () => Task.CompletedTask,
                syncBackupAsync: _ =>
                {
                    // Backup lock stays continuously held across backup sync (acquireLock: false) to avoid a TOCTOU window, while IsMaintenanceInProgress remains true.
                    Assert.True(CacheBackupLock.IsHeldByThisProcess);
                    Assert.True(OrphanThumbnailService.IsMaintenanceInProgress);
                    syncCalled = true;
                    foreach (string f in Directory.GetFiles(_cacheDir, "thumbcache_*.db"))
                    {
                        File.Copy(f, Path.Combine(_backupDir, Path.GetFileName(f)), overwrite: true);
                    }
                    return Task.FromResult(true);
                },
                markMaintenanceCompletedAction: () =>
                {
                    Settings.Default.ResetRecognized = false;
                    CacheBackupEngine.AutoRestoreFailedUntilCacheGrows = false;
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                SyncBackupAfterClean = true
            });

            Assert.True(res.Ok, res.FailureReason);
            Assert.True(syncCalled);
            Assert.True(res.BackupSynced);
            Assert.Equal(1, res.RemovedEntriesCount);
            Assert.True(res.ReclaimedBytes > 10000);
            Assert.False(Settings.Default.ResetRecognized);
            Assert.False(CacheBackupEngine.AutoRestoreFailedUntilCacheGrows);
            Assert.False(OrphanThumbnailService.IsMaintenanceInProgress);
            Assert.False(CacheBackupLock.IsHeldByThisProcess);

            // Catalog should have removed 0x202 and preserved 0x201
            Assert.Equal(1, store.GetCatalogStats().TotalEntries);
            // Backup directory size must match compacted cache so AutoRestore never restores deleted orphans
            Assert.Equal(CacheInventory.SumDbFilesSize(_cacheDir, out _), CacheInventory.SumDbFilesSize(_backupDir, out _));
        }

        [Fact]
        public async Task ExecuteCleanAsync_LogicalOnlyMode_PreservesFileSizeAndFallsBackCleanlyOnSharingLock()
        {
            WriteCacheFixture(_cacheDir, (0x301UL, 1024, 0x11), (0x302UL, 4096, 0x22));
            long beforeLen256 = new FileInfo(Path.Combine(_cacheDir, "thumbcache_256.db")).Length;

            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{3333}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = 0x301UL, VolumeId = vol.VolumeId, RelativePath = @"c\alive.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = 0x302UL, VolumeId = vol.VolumeId, RelativePath = @"c\orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\c\alive.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\c\orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            int swapCalls = 0;
            bool closed = false;
            bool restarted = false;

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => { closed = true; return Task.CompletedTask; },
                restartExplorerAsync: () => { restarted = true; return Task.CompletedTask; },
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    swapCalls++;
                    if (swapCalls == 1)
                        throw new IOException("Simulated live memory-mapped sharing violation.");

                    foreach (string name in files)
                    {
                        File.Copy(Path.Combine(staging, name), Path.Combine(target, name), overwrite: true);
                    }
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.LogicalOnly,
                SyncBackupAfterClean = false
            });

            Assert.True(res.Ok, res.FailureReason);
            Assert.True(closed);
            Assert.True(restarted);
            Assert.Equal(2, swapCalls);
            Assert.Equal(beforeLen256, new FileInfo(Path.Combine(_cacheDir, "thumbcache_256.db")).Length);

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            Assert.True(inv.Valid);
            Assert.Equal(1, inv.ActiveEntriesCount);
            Assert.Equal(1, inv.TombstoneSlotCount);
            Assert.Equal(0x301UL, Assert.Single(inv.ActiveEntries).Hash);
        }

        [Fact]
        public void RestartManagerHelper_QueriesLockedFileSafely()
        {
            string testFile = Path.Combine(_tempDir, "locked-probe.db");
            File.WriteAllBytes(testFile, new byte[64]);

            using var fs = new FileStream(testFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            IReadOnlyList<LockingProcessInfo> procs = RestartManagerHelper.GetLockingProcesses(new[] { testFile });
            Assert.NotNull(procs);
        }

        [Fact]
        public async Task BackgroundJobCoordinator_RunsAnalysisJobAndUpdatesStatus()
        {
            WriteCacheFixture(_cacheDir, (0x401UL, 512, 0x33));
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{4444}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            var probe = new StaticFileProbe();

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => Task.CompletedTask,
                restartExplorerAsync: () => Task.CompletedTask);

            Assert.True(svc.StartAnalyzeJob());

            OrphanJobStatus status = svc.GetCurrentStatus();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while ((status.State == "analyzing" || status.State == "idle") && sw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(25);
                status = svc.GetCurrentStatus();
            }

            Assert.Equal("completed", status.State);
            Assert.NotNull(status.LastAnalysis);
            Assert.True(status.LastAnalysis!.Valid);
        }

        [Fact]
        public async Task Compact_OrdersThumbcacheIdxLastOnSwap_AndHandlesNoSyncBackupSuppression()
        {
            const ulong hAlive = 0x501UL;
            const ulong hOrphan = 0x502UL;
            WriteCacheFixture(_cacheDir, (hAlive, 4096, 0x11), (hOrphan, 8192, 0x22));
            // Seed existing backup with both entries (so backup looks larger than compacted Explorer cache)
            WriteCacheFixture(_backupDir, (hAlive, 4096, 0x11), (hOrphan, 8192, 0x22));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{5555}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hAlive, VolumeId = vol.VolumeId, RelativePath = @"k\alive.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hOrphan, VolumeId = vol.VolumeId, RelativePath = @"k\orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\k\alive.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\k\orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            List<string>? observedOrder = null;
            int closes = 0;
            int restarts = 0;

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: _backupDir,
                closeExplorerAsync: () => { closes++; return Task.CompletedTask; },
                restartExplorerAsync: () => { restarts++; return Task.CompletedTask; },
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    observedOrder = files.ToList();
                    foreach (string name in files)
                    {
                        File.Copy(Path.Combine(staging, name), Path.Combine(target, name), overwrite: true);
                    }
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                SyncBackupAfterClean = false
            });

            Assert.True(res.Ok, res.FailureReason);
            Assert.False(res.BackupSynced);
            Assert.Equal(1, closes);
            Assert.Equal(1, restarts);
            Assert.NotNull(observedOrder);
            Assert.Equal("thumbcache_idx.db", observedOrder![^1]);

            long afterBytes = CacheInventory.SumDbFilesSize(_cacheDir, out _);
            Assert.True(OrphanMaintenanceLock.ShouldSuppressFalseResetAfterCompaction(_backupDir, afterBytes, _stagingParent));
            // Real 24-byte cache wipe must NOT be suppressed
            Assert.False(OrphanMaintenanceLock.ShouldSuppressFalseResetAfterCompaction(_backupDir, 512, _stagingParent));
        }

        [Fact]
        public async Task LogicalOnly_UnauthorizedAccessRetry_ClosesExplorerAndSucceeds()
        {
            const ulong hKeep = 0x601UL;
            const ulong hDrop = 0x602UL;
            WriteCacheFixture(_cacheDir, (hKeep, 256, 0x41), (hDrop, 256, 0x42));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{6666}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hKeep, VolumeId = vol.VolumeId, RelativePath = @"u\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hDrop, VolumeId = vol.VolumeId, RelativePath = @"u\drop.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\u\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\u\drop.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            int swapCalls = 0;
            int closes = 0;
            int restarts = 0;

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => { closes++; return Task.CompletedTask; },
                restartExplorerAsync: () => { restarts++; return Task.CompletedTask; },
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    swapCalls++;
                    if (swapCalls == 1)
                        throw new UnauthorizedAccessException("Simulated Explorer section lock.");

                    foreach (string name in files)
                    {
                        File.Copy(Path.Combine(staging, name), Path.Combine(target, name), overwrite: true);
                    }
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.LogicalOnly,
                SyncBackupAfterClean = false
            });

            Assert.True(res.Ok, res.FailureReason);
            Assert.Equal(2, swapCalls);
            Assert.Equal(1, closes);
            Assert.Equal(1, restarts);
        }

        [Fact]
        public async Task ExecuteCleanAsync_LogicalOnly_ReStagesAfterClosingExplorerSoConcurrentLiveAdditionsSurvive()
        {
            const ulong hKeep = 0x701UL;
            const ulong hDrop = 0x702UL;
            const ulong hNewLive = 0x703UL;
            WriteCacheFixture(_cacheDir, (hKeep, 256, 0x11), (hDrop, 256, 0x22));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{7777}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hKeep, VolumeId = vol.VolumeId, RelativePath = @"l\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hDrop, VolumeId = vol.VolumeId, RelativePath = @"l\drop.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\l\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\l\drop.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            int swapCalls = 0;
            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () =>
                {
                    // Simulate Explorer writing hNewLive right before releasing locks and exiting
                    WriteCacheFixture(_cacheDir, (hKeep, 256, 0x11), (hDrop, 256, 0x22), (hNewLive, 256, 0x33));
                    return Task.CompletedTask;
                },
                restartExplorerAsync: () => Task.CompletedTask,
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    swapCalls++;
                    if (swapCalls == 1)
                        throw new IOException("Simulated Explorer live lock forcing fallback close + re-stage.");

                    foreach (string name in files)
                    {
                        File.Copy(Path.Combine(staging, name), Path.Combine(target, name), overwrite: true);
                    }
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.LogicalOnly,
                SyncBackupAfterClean = false
            });

            Assert.True(res.Ok, res.FailureReason);
            Assert.Equal(2, swapCalls);

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            Assert.True(inv.Valid);
            ulong[] hashes = inv.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.Contains(hKeep, hashes);
            Assert.Contains(hNewLive, hashes);
            Assert.DoesNotContain(hDrop, hashes);
        }

        [Fact]
        public async Task ExecuteCleanAsync_LogicalOnly_WhenCacheMutatesDuringLiveStaging_ClosesExplorerAndReStagesBeforeSwap()
        {
            const ulong hKeep = 0x711UL;
            const ulong hDrop = 0x712UL;
            const ulong hMutatedLive = 0x713UL;
            WriteCacheFixture(_cacheDir, (hKeep, 256, 0x11), (hDrop, 256, 0x22));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{7778}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hKeep, VolumeId = vol.VolumeId, RelativePath = @"m\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hDrop, VolumeId = vol.VolumeId, RelativePath = @"m\drop.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\m\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\m\drop.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            int closes = 0;
            int swapCalls = 0;
            var progress = new SyncMutationProgress((_, phase) =>
            {
                // Mutate target cache right as live staging runs, before pre-swap fingerprint check executes
                if (phase.Contains("Creating rollback snapshot", StringComparison.OrdinalIgnoreCase) && closes == 0)
                {
                    WriteCacheFixture(_cacheDir, (hKeep, 256, 0x11), (hDrop, 256, 0x22), (hMutatedLive, 256, 0x44));
                }
            });

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => { closes++; return Task.CompletedTask; },
                restartExplorerAsync: () => Task.CompletedTask,
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { },
                swapFileHookForTesting: (staging, target, files) =>
                {
                    swapCalls++;
                    foreach (string name in files)
                    {
                        File.Copy(Path.Combine(staging, name), Path.Combine(target, name), overwrite: true);
                    }
                });

            OrphanCleanResult res = await svc.ExecuteCleanAsync(
                new OrphanCleanOptions { Mode = OrphanCleanupMode.LogicalOnly, SyncBackupAfterClean = false },
                progress);

            Assert.True(res.Ok, res.FailureReason);
            Assert.Equal(1, closes);
            Assert.Equal(1, swapCalls); // Detected drift BEFORE first swap and re-staged cleanly!

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            Assert.True(inv.Valid);
            ulong[] hashes = inv.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.Contains(hKeep, hashes);
            Assert.Contains(hMutatedLive, hashes);
            Assert.DoesNotContain(hDrop, hashes);
        }

        private sealed class SyncMutationProgress : IProgress<(int Percent, string Phase)>
        {
            private readonly Action<int, string> _callback;
            public SyncMutationProgress(Action<int, string> callback) => _callback = callback;
            public void Report((int Percent, string Phase) value) => _callback(value.Percent, value.Phase);
        }

        [Fact]
        public async Task StartCleanJob_WhenCanceled_ReportsCanceledPhase()
        {
            const ulong hKeep = 0x801UL;
            const ulong hDrop = 0x802UL;
            WriteCacheFixture(_cacheDir, (hKeep, 256, 0x11), (hDrop, 256, 0x22));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{8888}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hKeep, VolumeId = vol.VolumeId, RelativePath = @"c\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hDrop, VolumeId = vol.VolumeId, RelativePath = @"c\drop.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new StaticFileProbe();
            probe.Set(@"C:\c\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.Set(@"C:\c\drop.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            var closingGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminalTcs = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);

            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                new FixedLocalTestVolumeProvider(vol),
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: async () =>
                {
                    closedSignal.TrySetResult();
                    await closingGate.Task;
                },
                restartExplorerAsync: () => Task.CompletedTask,
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { });

            svc.StatusChanged += s =>
            {
                if (s.State == "canceled" || s.State == "completed" || s.State == "failed")
                    terminalTcs.TrySetResult(s);
            };

            Assert.True(svc.StartCleanJob(new OrphanCleanOptions { Mode = OrphanCleanupMode.Compact, SyncBackupAfterClean = false }));
            await closedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            svc.CancelActiveJob();
            closingGate.TrySetResult();

            OrphanJobStatus finalStatus = await terminalTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("canceled", finalStatus.State);
            Assert.Equal("Canceled", finalStatus.Phase);
        }
    }
}
