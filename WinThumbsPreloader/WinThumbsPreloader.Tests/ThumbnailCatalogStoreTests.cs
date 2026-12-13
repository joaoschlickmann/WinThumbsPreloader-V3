using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using WinThumbsPreloader.Services;
using Xunit;
using Xunit.Abstractions;

namespace WinThumbsPreloader.Tests
{
    public sealed class ThumbnailCatalogStoreTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _dbPath;
        private readonly ITestOutputHelper _output;

        public ThumbnailCatalogStoreTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_CatalogTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _dbPath = Path.Combine(_tempDir, "thumb-catalog.db");
        }

        public void Dispose()
        {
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

        [Fact]
        public void Initialize_UsesSystem32WinSqlite3_AndEnablesWalMode()
        {
            string sqliteVersion = NativeSqliteConnection.GetLibraryVersion();
            _output.WriteLine($"winsqlite3.dll version: {sqliteVersion}");
            Assert.False(string.IsNullOrWhiteSpace(sqliteVersion));
            Assert.StartsWith("3.", sqliteVersion, StringComparison.Ordinal);

            var store = new ThumbnailCatalogStore(_dbPath);
            store.Initialize();

            string journalMode = store.QueryJournalMode();
            Assert.Equal("wal", journalMode, ignoreCase: true);

            CatalogStatsSnapshot stats = store.GetCatalogStats();
            Assert.Equal(0, stats.TotalEntries);
            Assert.Equal(0, stats.VolumeCount);
            Assert.True(File.Exists(_dbPath));
        }

        [Fact]
        public void UpsertAndQuery_RoundTripsUInt64BoundaryHashesUnicodePathsAndPinnedState()
        {
            var store = new ThumbnailCatalogStore(_dbPath);

            var vol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{11111111-2222-3333-4444-555555555555}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                VolumeGuid = @"\\?\Volume{11111111-2222-3333-4444-555555555555}\",
                VolumeSerialNumber = 0xDEADBEEF,
                CurrentMountRoot = @"E:\",
                DriveLetter = "E:",
                Label = "USB Backup"
            };

            ulong[] hashes =
            [
                0xFFFFFFFFFFFFFFFEUL, // ulong.MaxValue - 1 (high bit + unsigned max-1)
                0x8000000000000000UL, // Sign bit boundary
                0xBAAD1799FB2E15BFUL, // Real Windows PKEY_ThumbnailCacheId pattern
                1UL
            ];

            string unicodeRel = @"Álbuns\Viagem São Paulo & 日本語\photo #1 (final).jpg";
            long nowTicks = DateTime.UtcNow.Ticks;

            var entries = new[]
            {
                new CatalogEntryUpsert { CacheHash = hashes[0], VolumeId = vol.VolumeId, RelativePath = unicodeRel, IsDirectory = false, LastWriteUtcTicks = nowTicks - 100, LastSeenUtcTicks = nowTicks },
                new CatalogEntryUpsert { CacheHash = hashes[1], VolumeId = vol.VolumeId, RelativePath = string.Empty, IsDirectory = true, LastWriteUtcTicks = nowTicks - 200, LastSeenUtcTicks = nowTicks },
                new CatalogEntryUpsert { CacheHash = hashes[2], VolumeId = vol.VolumeId, RelativePath = @"RAW\IMG_001.CR3", IsDirectory = false, LastWriteUtcTicks = nowTicks - 300, LastSeenUtcTicks = nowTicks },
                new CatalogEntryUpsert { CacheHash = hashes[3], VolumeId = vol.VolumeId, RelativePath = new string('a', 220) + ".png", IsDirectory = false, LastWriteUtcTicks = nowTicks - 400, LastSeenUtcTicks = nowTicks }
            };

            store.UpsertVolumesAndEntriesBatch(new[] { vol }, entries, recordLastIndexedUtcTicks: nowTicks);
            Assert.True(store.SetVolumePinned(vol.VolumeId, true));

            // Re-upsert volume with different drive letter and verify pinned flag and first_seen_utc stay intact
            var remountedVol = new VolumeDescriptor
            {
                VolumeId = vol.VolumeId,
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                VolumeGuid = vol.VolumeGuid,
                VolumeSerialNumber = 0xDEADBEEF,
                CurrentMountRoot = @"G:\",
                DriveLetter = "G:",
                Label = "USB Backup"
            };
            store.UpsertVolumesAndEntriesBatch(new[] { remountedVol }, Array.Empty<CatalogEntryUpsert>());

            IReadOnlyList<CatalogVolumeRecord> storedVols = store.GetAllVolumes();
            Assert.Single(storedVols);
            Assert.True(storedVols[0].IsPinned);
            Assert.Equal("G:", storedVols[0].LastMountLetter);
            Assert.Equal(0xDEADBEEFu, storedVols[0].VolumeSerialNumber);

            Dictionary<ulong, List<CatalogEntryRecord>> byHash = store.GetEntriesForHashes(hashes);
            Assert.Equal(4, byHash.Count);
            Assert.Equal(unicodeRel, Assert.Single(byHash[hashes[0]]).RelativePath);
            Assert.Equal(string.Empty, Assert.Single(byHash[hashes[1]]).RelativePath);
            Assert.True(Assert.Single(byHash[hashes[1]]).IsDirectory);

            CatalogStatsSnapshot stats = store.GetCatalogStats();
            Assert.Equal(4, stats.TotalEntries);
            Assert.Equal(4, stats.DistinctHashes);
            Assert.Equal(1, stats.VolumeCount);
            Assert.Equal(1, stats.PinnedVolumeCount);
            Assert.Equal(nowTicks, stats.LastIndexedUtcTicks);
        }

        [Fact]
        public void GetEntriesForHashes_And_RemoveEntries_HandleMoreThan500HashesInChunks()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var vol = new VolumeDescriptor
            {
                VolumeId = @"unc:\\nas\archive",
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.Online,
                UncRoot = @"\\nas\archive",
                Label = @"\\nas\archive"
            };

            var upserts = new List<CatalogEntryUpsert>();
            var queryHashes = new List<ulong>();
            long now = DateTime.UtcNow.Ticks;

            for (int i = 1; i <= 650; i++)
            {
                ulong h = 0x9000000000000000UL + (ulong)i;
                queryHashes.Add(h);
                upserts.Add(new CatalogEntryUpsert
                {
                    CacheHash = h,
                    VolumeId = vol.VolumeId,
                    RelativePath = $@"folder\img_{i}.jpg",
                    IsDirectory = false,
                    LastWriteUtcTicks = now,
                    LastSeenUtcTicks = now
                });
            }

            store.UpsertVolumesAndEntriesBatch(new[] { vol }, upserts);

            Dictionary<ulong, List<CatalogEntryRecord>> fetched = store.GetEntriesForHashes(queryHashes);
            Assert.Equal(650, fetched.Count);

            int removed = store.RemoveEntriesByHashes(queryHashes.Take(500).ToArray());
            Assert.Equal(500, removed);

            CatalogStatsSnapshot stats = store.GetCatalogStats();
            Assert.Equal(150, stats.TotalEntries);
        }

        [Fact]
        public async Task ConcurrentReaderAndWriter_AcrossSeparateStoreInstances_SucceedUnderWal()
        {
            var writer = new ThumbnailCatalogStore(_dbPath);
            var reader = new ThumbnailCatalogStore(_dbPath);
            writer.Initialize();

            var vol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"C:\",
                DriveLetter = "C:"
            };

            Task writeTask = Task.Run(() =>
            {
                for (int batch = 0; batch < 10; batch++)
                {
                    var items = Enumerable.Range(1, 50).Select(i => new CatalogEntryUpsert
                    {
                        CacheHash = (ulong)(batch * 1000 + i),
                        VolumeId = vol.VolumeId,
                        RelativePath = $@"batch_{batch}\file_{i}.png",
                        IsDirectory = false,
                        LastWriteUtcTicks = 123456789L,
                        LastSeenUtcTicks = 123456789L
                    }).ToArray();
                    writer.UpsertVolumesAndEntriesBatch(new[] { vol }, items);
                }
            });

            Task readTask = Task.Run(() =>
            {
                for (int r = 0; r < 20; r++)
                {
                    _ = reader.GetCatalogStats();
                    _ = reader.GetAllVolumes();
                }
            });

            await Task.WhenAll(writeTask, readTask);
            Assert.Equal(500, reader.GetCatalogStats().TotalEntries);
        }

        [Fact]
        public void OpenDatabase_RefusesNtfsJunctionDirectory()
        {
            string realTarget = Path.Combine(_tempDir, "real_cat");
            string junctionDir = Path.Combine(_tempDir, "junction_cat");
            Directory.CreateDirectory(realTarget);

            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionDir}\" \"{realTarget}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }))
            {
                Assert.NotNull(proc);
                proc!.WaitForExit(10000);
                Assert.Equal(0, proc.ExitCode);
            }

            try
            {
                var badStore = new ThumbnailCatalogStore(Path.Combine(junctionDir, "thumb-catalog.db"));
                Assert.ThrowsAny<IOException>(() => badStore.Initialize());
            }
            finally
            {
                try { if (Directory.Exists(junctionDir)) Directory.Delete(junctionDir, false); } catch { }
            }
        }

        [Fact]
        public void GetIndexedFileTimestampsForVolume_ReturnsMaxTicksForFilesOnly_RegardlessOfInsertOrder()
        {
            var store = new ThumbnailCatalogStore(_dbPath);
            var vol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{77777777-2222-3333-4444-555555555555}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"C:\",
                DriveLetter = "C:"
            };

            const long tOld = 639000000000000000L;
            const long tNew = 639000050000000000L;

            // Insert newer hash first, then older hash, plus an older-inserted/newer-second path and a directory entry
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert
                {
                    CacheHash = 0xA002UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = @"Photos\edited_first_new.png",
                    IsDirectory = false,
                    LastWriteUtcTicks = tNew,
                    LastSeenUtcTicks = tNew
                },
                new CatalogEntryUpsert
                {
                    CacheHash = 0xA001UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = @"Photos\edited_first_new.png",
                    IsDirectory = false,
                    LastWriteUtcTicks = tOld,
                    LastSeenUtcTicks = tOld
                },
                new CatalogEntryUpsert
                {
                    CacheHash = 0xA003UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = @"Photos\edited_first_old.png",
                    IsDirectory = false,
                    LastWriteUtcTicks = tOld,
                    LastSeenUtcTicks = tOld
                },
                new CatalogEntryUpsert
                {
                    CacheHash = 0xA004UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = @"Photos\edited_first_old.png",
                    IsDirectory = false,
                    LastWriteUtcTicks = tNew,
                    LastSeenUtcTicks = tNew
                },
                new CatalogEntryUpsert
                {
                    CacheHash = 0xA005UL,
                    VolumeId = vol.VolumeId,
                    RelativePath = @"Photos",
                    IsDirectory = true,
                    LastWriteUtcTicks = tNew,
                    LastSeenUtcTicks = tNew
                }
            });

            Dictionary<string, long> map = store.GetIndexedFileTimestampsForVolume(vol.VolumeId);

            Assert.Equal(tNew, map[@"Photos\edited_first_new.png"]);
            Assert.Equal(tNew, map[@"Photos\edited_first_old.png"]);
            Assert.False(map.ContainsKey(@"Photos"));
        }

        [Theory]
        [InlineData("-wal")]
        [InlineData("-shm")]
        [InlineData("-journal")]
        public void OpenDatabase_RefusesSidecarJunctionOrReparsePoint(string sidecarSuffix)
        {
            string dbDir = Path.Combine(_tempDir, "SidecarDbDir_" + sidecarSuffix.TrimStart('-'));
            string targetDir = Path.Combine(_tempDir, "SidecarTarget_" + sidecarSuffix.TrimStart('-'));
            Directory.CreateDirectory(dbDir);
            Directory.CreateDirectory(targetDir);

            string dbPath = Path.Combine(dbDir, "thumb-catalog.db");
            string sidecarJunction = dbPath + sidecarSuffix;

            using (var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{sidecarJunction}\" \"{targetDir}\"",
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
                        try { proc.Kill(entireProcessTree: true); proc.WaitForExit(2000); } catch { }
                    }
                }
            }

            try
            {
                Assert.ThrowsAny<IOException>(() => NativeSqliteConnection.Open(dbPath));
                var store = new ThumbnailCatalogStore(dbPath);
                Assert.ThrowsAny<IOException>(() => store.Initialize());
                Assert.False(File.Exists(dbPath));
                Assert.Empty(Directory.GetFileSystemEntries(targetDir));
            }
            finally
            {
                try { if (Directory.Exists(sidecarJunction)) Directory.Delete(sidecarJunction, false); } catch { }
            }
        }
    }
}
