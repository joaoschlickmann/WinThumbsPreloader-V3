using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class OrphanThumbnailServiceTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _cacheDir;
        private readonly string _dbPath;
        private readonly string _stagingParent;

        public OrphanThumbnailServiceTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_OrphanSvcTests_" + Guid.NewGuid().ToString("N"));
            _cacheDir = Path.Combine(_tempDir, "ExplorerCache");
            _dbPath = Path.Combine(_tempDir, "catalog.db");
            _stagingParent = Path.Combine(_tempDir, "Work");
            Directory.CreateDirectory(_cacheDir);
            Directory.CreateDirectory(_stagingParent);
        }

        public void Dispose()
        {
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

        private sealed class FakeVolumeProvider : IVolumeIdentityProvider
        {
            public List<VolumeDescriptor> Volumes { get; } = new();
            public List<ProtectedVolumeHint> OfflineHints { get; } = new();
            public Func<VolumeDescriptor, bool> IsMountedAndMatchingPredicate { get; set; } = _ => true;

            public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default) => Volumes.ToArray();

            public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null) => null;

            public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
            {
                if (volume.Status != VolumeProbeStatus.Online || string.IsNullOrEmpty(volume.CurrentMountRoot))
                    return null;
                return Path.Combine(volume.CurrentMountRoot, relativePath);
            }

            public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default) => OfflineHints.ToArray();

            public bool IsVolumeStillMountedAndMatching(VolumeDescriptor volume) => IsMountedAndMatchingPredicate(volume);

            public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
            {
                win32Error = 0;
                return false;
            }
        }

        private sealed class FakeFileMetadataProbe : IFileMetadataProbe
        {
            private readonly Dictionary<string, Func<bool, FileProbeResult>> _handlers = new(StringComparer.OrdinalIgnoreCase);

            public void SetResult(string fullPath, FileProbeResult result) =>
                _handlers[fullPath] = _ => result;

            public void SetHandler(string fullPath, Func<bool, FileProbeResult> handler) =>
                _handlers[fullPath] = handler;

            public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId)
            {
                if (_handlers.TryGetValue(fullPath, out var fn))
                    return fn(computeLiveCacheId);

                return new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 };
            }
        }

        private static void WriteSyntheticThumbCache(
            string cacheDir,
            params (ulong Hash, uint PayloadSize, byte Fill)[] entries)
        {
            // Stream 4 == thumbcache_256.db
            var blockOffsets = new List<(ulong Hash, uint Offset, uint BlockLen)>();
            using (var stream256 = new MemoryStream())
            {
                byte[] fileHdr = new byte[ThumbCacheBinaryCodec.CmmmFileHeaderBytes];
                "CMMM"u8.CopyTo(fileHdr.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(4, 4), 32u);
                BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(8, 4), 4u);
                BinaryPrimitives.WriteUInt32LittleEndian(fileHdr.AsSpan(16, 4), 24u);
                stream256.Write(fileHdr);

                foreach (var (hash, payloadSize, fill) in entries)
                {
                    uint alignedPayload = (uint)(((payloadSize + 7) / 8) * 8);
                    uint blockLen = (uint)ThumbCacheBinaryCodec.CmmmBlockHeaderBytes + alignedPayload;
                    uint offset = (uint)stream256.Position;
                    byte[] block = new byte[blockLen];
                    "CMMM"u8.CopyTo(block.AsSpan(0, 4));
                    BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(4, 4), blockLen);
                    BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8, 8), hash);
                    BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(16, 4), 0u);
                    block.AsSpan(ThumbCacheBinaryCodec.CmmmBlockHeaderBytes).Fill(fill);
                    ulong dataCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(block.AsSpan(ThumbCacheBinaryCodec.CmmmBlockHeaderBytes));
                    ulong hdrCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(block.AsSpan(0, 0x30));
                    BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0x28, 8), dataCrc);
                    BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(0x30, 8), hdrCrc);
                    stream256.Write(block);
                    blockOffsets.Add((hash, offset, blockLen));
                }

                uint firstFree = (uint)stream256.Position;
                byte[] trailingFree = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
                "CMMM"u8.CopyTo(trailingFree.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(trailingFree.AsSpan(4, 4), (uint)ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);
                ulong freeCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(trailingFree.AsSpan(0, 0x30));
                BinaryPrimitives.WriteUInt64LittleEndian(trailingFree.AsSpan(0x30, 8), freeCrc);
                stream256.Write(trailingFree);

                byte[] all256 = stream256.ToArray();
                BinaryPrimitives.WriteUInt32LittleEndian(all256.AsSpan(20, 4), firstFree);
                File.WriteAllBytes(Path.Combine(cacheDir, "thumbcache_256.db"), all256);

                uint totalSlots = (uint)Math.Max(16, entries.Length * 4);
                byte[] idx = new byte[ThumbCacheBinaryCodec.ImmmFileHeaderBytes + totalSlots * ThumbCacheBinaryCodec.ImmmSlotBytes];
                "IMMM"u8.CopyTo(idx.AsSpan(4, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8, 4), 32u);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(20, 4), (uint)entries.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(24, 4), totalSlots);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(28 + 4 * 4, 4), (uint)all256.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(84 + 4 * 4, 4), (uint)entries.Length);

                for (int slot = 0; slot < (int)totalSlots; slot++)
                {
                    int b = ThumbCacheBinaryCodec.ImmmFileHeaderBytes + slot * ThumbCacheBinaryCodec.ImmmSlotBytes;
                    for (int s = 0; s < ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length; s++)
                        BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(b + 16 + s * 4, 4), uint.MaxValue);
                }

                for (int i = 0; i < blockOffsets.Count; i++)
                {
                    // Spread across open slots cleanly
                    int slotIdx = i * 2 + 1;
                    int b = ThumbCacheBinaryCodec.ImmmFileHeaderBytes + slotIdx * ThumbCacheBinaryCodec.ImmmSlotBytes;
                    BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(b, 8), blockOffsets[i].Hash);
                    BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(b + 16 + 4 * 4, 4), blockOffsets[i].Offset);
                }

                File.WriteAllBytes(Path.Combine(cacheDir, "thumbcache_idx.db"), idx);
            }
        }

        private OrphanThumbnailService CreateService(
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumes,
            IFileMetadataProbe probe)
        {
            return new OrphanThumbnailService(
                _cacheDir,
                store,
                volumes,
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => Task.CompletedTask,
                restartExplorerAsync: () => Task.CompletedTask,
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { });
        }

        [Fact]
        public async Task Scenario1And2_DeletedAndModifiedLocalFiles_MarkedConfirmedOrphanWhileLiveStaysAlive()
        {
            const ulong hAlive = 0x1001UL;
            const ulong hDeleted = 0x1002UL;
            const ulong hOldModified = 0x1003UL;
            const ulong hNewModified = 0x1004UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hAlive, 128, 1),
                (hDeleted, 128, 2),
                (hOldModified, 128, 3),
                (hNewModified, 128, 4));

            var localVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{11111111-1111-1111-1111-111111111111}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                VolumeGuid = @"\\?\Volume{11111111-1111-1111-1111-111111111111}\",
                CurrentMountRoot = @"C:\",
                DriveLetter = "C:"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { localVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hAlive, VolumeId = localVol.VolumeId, RelativePath = @"Pics\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hDeleted, VolumeId = localVol.VolumeId, RelativePath = @"Pics\gone.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hOldModified, VolumeId = localVol.VolumeId, RelativePath = @"Pics\edited.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hNewModified, VolumeId = localVol.VolumeId, RelativePath = @"Pics\edited.jpg", LastWriteUtcTicks = t0 + 5000, LastSeenUtcTicks = t0 + 5000 }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(localVol);

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"C:\Pics\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.SetResult(@"C:\Pics\gone.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });
            probe.SetHandler(@"C:\Pics\edited.jpg", wantLiveId => new FileProbeResult
            {
                Outcome = FileProbeOutcome.Exists,
                LastWriteUtcTicks = t0 + 5000,
                LiveCacheId = wantLiveId ? hNewModified : null
            });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(2, report.AliveCount); // keep.jpg + edited.jpg (new hash)
            Assert.Equal(2, report.ConfirmedOrphanCount); // gone.jpg + old modified hash
            Assert.Equal(0, report.ProtectedOfflineCount);
            Assert.Equal(0, report.UnattributedLegacyCount);

            OrphanCleanResult clean = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                IncludeUnattributedLegacy = false,
                SyncBackupAfterClean = false
            });

            Assert.True(clean.Ok);
            Assert.Equal(2, clean.RemovedEntriesCount);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            ulong[] remainingHashes = after.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.Contains(hAlive, remainingHashes);
            Assert.Contains(hNewModified, remainingHashes);
            Assert.DoesNotContain(hDeleted, remainingHashes);
            Assert.DoesNotContain(hOldModified, remainingHashes);
        }

        [Fact]
        public async Task Scenario3And5_DisconnectedUsbAndOfflineNetworkShare_NeverDeleted()
        {
            const ulong hLocalOrphan = 0x2001UL;
            const ulong hOfflineUsb = 0x2002UL;
            const ulong hOfflineNas = 0x2003UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hLocalOrphan, 128, 1),
                (hOfflineUsb, 128, 2),
                (hOfflineNas, 128, 3));

            var localVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{AAAAAAAA-0000-0000-0000-000000000001}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"C:\",
                DriveLetter = "C:"
            };

            var disconnectedUsbVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{BBBBBBBB-0000-0000-0000-000000000002}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online, // Was online when cataloged
                VolumeGuid = @"\\?\Volume{BBBBBBBB-0000-0000-0000-000000000002}\",
                CurrentMountRoot = @"E:\",
                DriveLetter = "E:",
                Label = "MyPassport 4TB"
            };

            var disconnectedNasVol = new VolumeDescriptor
            {
                VolumeId = @"unc:\\truenas\photography",
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.Online, // Was online when cataloged
                UncRoot = @"\\truenas\photography",
                DriveLetter = "Z:",
                Label = @"\\truenas\photography"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(
                new[] { localVol, disconnectedUsbVol, disconnectedNasVol },
                new[]
                {
                    new CatalogEntryUpsert { CacheHash = hLocalOrphan, VolumeId = localVol.VolumeId, RelativePath = @"Temp\dead.png", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                    new CatalogEntryUpsert { CacheHash = hOfflineUsb, VolumeId = disconnectedUsbVol.VolumeId, RelativePath = @"Trips\2025\raw1.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                    new CatalogEntryUpsert { CacheHash = hOfflineNas, VolumeId = disconnectedNasVol.VolumeId, RelativePath = @"Archive\master.tif", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
                });

            // Now simulate: USB drive is unplugged (absent from live snapshot), NAS is OfflineDisconnected
            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(localVol);
            volumes.Volumes.Add(new VolumeDescriptor
            {
                VolumeId = disconnectedNasVol.VolumeId,
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.OfflineDisconnected,
                UncRoot = disconnectedNasVol.UncRoot,
                DriveLetter = "Z:",
                ErrorReason = "The network path was not found."
            });

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"C:\Temp\dead.png", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(1, report.ConfirmedOrphanCount);
            Assert.Equal(2, report.ProtectedOfflineCount);

            // Even if IncludeUnattributedLegacy were true, ProtectedOffline MUST NEVER be removed!
            OrphanCleanResult clean = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                IncludeUnattributedLegacy = true,
                SyncBackupAfterClean = false
            });

            Assert.True(clean.Ok);
            Assert.Equal(1, clean.RemovedEntriesCount);
            Assert.Equal(2, clean.ProtectedEntriesPreservedCount);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            ulong[] remaining = after.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.Contains(hOfflineUsb, remaining);
            Assert.Contains(hOfflineNas, remaining);
            Assert.DoesNotContain(hLocalOrphan, remaining);

            // Protected offline entries remain intact in SQLite catalog
            Dictionary<ulong, List<CatalogEntryRecord>> survivingCatalog = store.GetEntriesForHashes(new[] { hOfflineUsb, hOfflineNas, hLocalOrphan });
            Assert.True(survivingCatalog.ContainsKey(hOfflineUsb));
            Assert.True(survivingCatalog.ContainsKey(hOfflineNas));
            Assert.False(survivingCatalog.ContainsKey(hLocalOrphan));
        }

        [Fact]
        public async Task Scenario4_UsbDriveRemountedUnderNewDriveLetter_ResolvedViaVolumeGuid()
        {
            const ulong hUsbAlive = 0x3001UL;
            const ulong hUsbDeleted = 0x3002UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hUsbAlive, 128, 1),
                (hUsbDeleted, 128, 2));

            string usbVolGuid = @"\\?\Volume{CCCCCCCC-1111-2222-3333-444444444444}\";
            string usbVolId = VolumeIdentityService.BuildVolumeIdForLocalGuid(usbVolGuid);

            // Cataloged originally when mounted at E:\
            var usbWhenCataloged = new VolumeDescriptor
            {
                VolumeId = usbVolId,
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                VolumeGuid = usbVolGuid,
                CurrentMountRoot = @"E:\",
                DriveLetter = "E:"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { usbWhenCataloged }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hUsbAlive, VolumeId = usbVolId, RelativePath = @"Media\still_there.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hUsbDeleted, VolumeId = usbVolId, RelativePath = @"Media\deleted_on_usb.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            // Re-plugged later -> Windows assigns G:\ to the exact same VolumeGuid!
            var usbRemountedAtG = new VolumeDescriptor
            {
                VolumeId = usbVolId,
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                VolumeGuid = usbVolGuid,
                CurrentMountRoot = @"G:\",
                DriveLetter = "G:"
            };

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(usbRemountedAtG);

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"G:\Media\still_there.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.SetResult(@"G:\Media\deleted_on_usb.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.Equal(1, report.AliveCount);
            Assert.Equal(1, report.ConfirmedOrphanCount);
            Assert.Equal(0, report.ProtectedOfflineCount);
        }

        [Fact]
        public async Task Scenario6_TransientErrorDuringProbe_PromotesEntireVolumeFailClosed()
        {
            const ulong hLookedMissingFirst = 0x4001UL;
            const ulong hHitTransientError = 0x4002UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hLookedMissingFirst, 128, 1),
                (hHitTransientError, 128, 2));

            var flakyVol = new VolumeDescriptor
            {
                VolumeId = @"unc:\\flaky-nas\photos",
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.Online,
                UncRoot = @"\\flaky-nas\photos",
                CurrentMountRoot = @"\\flaky-nas\photos\"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { flakyVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hLookedMissingFirst, VolumeId = flakyVol.VolumeId, RelativePath = @"a\one.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hHitTransientError, VolumeId = flakyVol.VolumeId, RelativePath = @"b\two.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(flakyVol);

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"\\flaky-nas\photos\a\one.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });
            probe.SetResult(@"\\flaky-nas\photos\b\two.jpg", new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = 64 /* ERROR_NETNAME_DELETED */ });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            // Even the first hash (which saw ERROR_FILE_NOT_FOUND before the second hit ERROR_NETNAME_DELETED)
            // must be promoted fail-closed to ProtectedOffline when the same volume errors during the run!
            Assert.Equal(0, report.ConfirmedOrphanCount);
            Assert.Equal(2, report.ProtectedOfflineCount);
            Assert.Contains(report.Volumes, v => v.VolumeId == flakyVol.VolumeId && v.PromotedFailClosed);
        }

        [Fact]
        public async Task Scenario7_UnattributedLegacyAndPinnedVolume_FollowFailClosedOptInRules()
        {
            const ulong hLegacy = 0x5001UL;
            const ulong hPinnedMissing = 0x5002UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hLegacy, 128, 1),
                (hPinnedMissing, 128, 2));

            var pinnedVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{DDDDDDDD-1111-1111-1111-111111111111}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"H:\",
                DriveLetter = "H:"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { pinnedVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hPinnedMissing, VolumeId = pinnedVol.VolumeId, RelativePath = @"Vault\secret.png", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });
            Assert.True(store.SetVolumePinned(pinnedVol.VolumeId, true));

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(pinnedVol);
            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"H:\Vault\secret.png", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.Equal(1, report.UnattributedLegacyCount);
            Assert.Equal(1, report.ProtectedOfflineCount); // Pinned volume protected even when online
            Assert.Equal(0, report.ConfirmedOrphanCount);

            // Default cleanup skips unattributed legacy entries (fail-closed)
            OrphanCleanResult defaultClean = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                IncludeUnattributedLegacy = false,
                SyncBackupAfterClean = false
            });
            Assert.True(defaultClean.Ok);
            Assert.Equal(0, defaultClean.RemovedEntriesCount);

            // Explicit opt-in removes legacy entry while STILL preserving pinned entry
            OrphanCleanResult optedInClean = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                IncludeUnattributedLegacy = true,
                SyncBackupAfterClean = false
            });
            Assert.True(optedInClean.Ok);
            Assert.Equal(1, optedInClean.RemovedEntriesCount);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            ulong[] remaining = after.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.DoesNotContain(hLegacy, remaining);
            Assert.Contains(hPinnedMissing, remaining);
        }

        [Fact]
        public async Task Scenario8_MidAnalysisVolumeDisconnect_ErrorPathNotFound_PromotesFailClosed()
        {
            const ulong hUsbFile = 0x6001UL;
            WriteSyntheticThumbCache(_cacheDir, (hUsbFile, 128, 7));

            var usbVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{EEEEEEEE-1111-1111-1111-111111111111}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"E:\",
                DriveLetter = "E:",
                VolumeSerialNumber = 0xCAFE0001u
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { usbVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hUsbFile, VolumeId = usbVol.VolumeId, RelativePath = @"Trip\photo.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider
            {
                IsMountedAndMatchingPredicate = v => !string.Equals(v.VolumeId, usbVol.VolumeId, StringComparison.OrdinalIgnoreCase)
            };
            volumes.Volumes.Add(usbVol);

            var probe = new FakeFileMetadataProbe();
            // Simulate Windows ERROR_PATH_NOT_FOUND (3) returned after USB E: unplugged mid-analysis
            probe.SetResult(@"E:\Trip\photo.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 3 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(0, report.ConfirmedOrphanCount);
            Assert.Equal(1, report.ProtectedOfflineCount);
            Assert.Contains(report.Volumes, v => v.VolumeId == usbVol.VolumeId && v.PromotedFailClosed);
        }

        [Fact]
        public async Task Scenario9_PreSwapVolumeDisconnect_AbortsCleanlyAndRestartsExplorer()
        {
            const ulong hUsbOrphan = 0x6002UL;
            WriteSyntheticThumbCache(_cacheDir, (hUsbOrphan, 128, 9));

            var usbVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{FFFFFFFF-1111-1111-1111-111111111111}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"F:\",
                DriveLetter = "F:",
                VolumeSerialNumber = 0xCAFE0002u
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { usbVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hUsbOrphan, VolumeId = usbVol.VolumeId, RelativePath = @"Gone\img.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            bool mountedNow = true;
            var volumes = new FakeVolumeProvider
            {
                IsMountedAndMatchingPredicate = _ => mountedNow
            };
            volumes.Volumes.Add(usbVol);

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"F:\Gone\img.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            int closeCalls = 0;
            int restartCalls = 0;
            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                volumes,
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () =>
                {
                    closeCalls++;
                    // Disconnect volume right after Explorer stops before compaction!
                    mountedNow = false;
                    return Task.CompletedTask;
                },
                restartExplorerAsync: () =>
                {
                    restartCalls++;
                    return Task.CompletedTask;
                },
                syncBackupAsync: _ => Task.FromResult(false),
                markMaintenanceCompletedAction: static () => { });

            OrphanCleanResult cleanRes = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                SyncBackupAfterClean = false
            });

            Assert.False(cleanRes.Ok);
            Assert.Contains("disconnected", cleanRes.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, closeCalls);
            Assert.Equal(1, restartCalls); // Explorer MUST be restarted even on early fail-closed abort!

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            Assert.Contains(hUsbOrphan, after.ActiveEntries.Select(e => e.Hash));
        }

        [Fact]
        public async Task StartAnalyzeJobAndSetVolumePinned_PinAndUnpin_UpdatesLastAnalysisVolumesImmediately()
        {
            const ulong hAlive = 0x7001UL;
            WriteSyntheticThumbCache(_cacheDir, (hAlive, 128, 1));

            string volId = @"vol:\\?\VOLUME{70010001-1111-2222-3333-444444444444}\";
            var usbVol = new VolumeDescriptor
            {
                VolumeId = volId,
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"H:\",
                DriveLetter = "H:"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { usbVol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hAlive, VolumeId = volId, RelativePath = @"Pics\ok.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(usbVol);
            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"H:\Pics\ok.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);

            var analyzeDone = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.StatusChanged += status =>
            {
                if (status.State is "completed" or "failed" or "canceled")
                    analyzeDone.TrySetResult(status);
            };

            Assert.True(svc.StartAnalyzeJob());
            OrphanJobStatus completed = await analyzeDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("completed", completed.State);

            Assert.True(svc.SetVolumePinned(volId, true));
            OrphanJobStatus pinnedStatus = svc.GetCurrentStatus();
            var pinnedVol = Assert.Single(pinnedStatus.LastAnalysis!.Volumes, v => v.VolumeId == volId);
            Assert.True(pinnedVol.IsPinned);
            Assert.Equal("Pinned (Always Protected)", pinnedVol.ProtectionReason);

            Assert.True(svc.SetVolumePinned(volId, false));
            OrphanJobStatus unpinnedStatus = svc.GetCurrentStatus();
            var unpinnedVol = Assert.Single(unpinnedStatus.LastAnalysis!.Volumes, v => v.VolumeId == volId);
            Assert.False(unpinnedVol.IsPinned);
            Assert.Null(unpinnedVol.ProtectionReason);
        }

        [Fact]
        public async Task StatusChanged_WhenSubscriberThrows_DoesNotWedgeActiveJobOrBlockNextRun()
        {
            WriteSyntheticThumbCache(_cacheDir, (0x7002UL, 128, 1));
            var store = new ThumbnailCatalogStore(_dbPath);
            var svc = CreateService(store, new FakeVolumeProvider(), new FakeFileMetadataProbe());

            var firstDone = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.StatusChanged += _ => throw new InvalidOperationException("Simulated subscriber crash");
            svc.StatusChanged += status =>
            {
                if (status.State is "completed" or "failed")
                    firstDone.TrySetResult(status);
            };

            Assert.True(svc.StartAnalyzeJob());
            OrphanJobStatus status1 = await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("completed", status1.State);

            // Second job must start cleanly without _activeJobCts stuck
            var secondDone = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.StatusChanged += status =>
            {
                if (status.State is "completed" or "failed")
                    secondDone.TrySetResult(status);
            };
            Assert.True(svc.StartAnalyzeJob());
            OrphanJobStatus status2 = await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("completed", status2.State);
        }

        [Fact]
        public async Task AnalyzeAsync_Win32ErrorFileNotFoundAndEndOfPass1VolumeDisconnect_PromoteFailClosed()
        {
            const ulong hMissingOnDisconnected = 0x8001UL;
            const ulong hModifiedVanishedOnDisconnect = 0x8002UL;
            WriteSyntheticThumbCache(_cacheDir,
                (hMissingOnDisconnected, 128, 1),
                (hModifiedVanishedOnDisconnect, 128, 2));

            var usbVolA = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{80010001-1111-2222-3333-444444444444}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"K:\",
                DriveLetter = "K:"
            };

            var usbVolB = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{80020002-1111-2222-3333-444444444444}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"L:\",
                DriveLetter = "L:"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { usbVolA, usbVolB }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hMissingOnDisconnected, VolumeId = usbVolA.VolumeId, RelativePath = @"Pics\a.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hModifiedVanishedOnDisconnect, VolumeId = usbVolB.VolumeId, RelativePath = @"Pics\b.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider
            {
                IsMountedAndMatchingPredicate = v => false
            };
            volumes.Volumes.Add(usbVolA);
            volumes.Volumes.Add(usbVolB);

            var probe = new FakeFileMetadataProbe();
            // VolA returns ERROR_FILE_NOT_FOUND (2), not only 3
            probe.SetResult(@"K:\Pics\a.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });
            // VolB exists on initial basic probe with changed mtime, then vanishes (NotFound) on liveId probe
            probe.SetHandler(@"L:\Pics\b.jpg", wantLiveId => wantLiveId
                ? new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 }
                : new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 + 9999 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(0, report.ConfirmedOrphanCount);
            Assert.Equal(2, report.ProtectedOfflineCount);
            Assert.Contains(report.Volumes, v => v.VolumeId == usbVolA.VolumeId && v.PromotedFailClosed);
            Assert.Contains(report.Volumes, v => v.VolumeId == usbVolB.VolumeId && v.PromotedFailClosed);
        }

        [Fact]
        public async Task WindowsFileMetadataProbe_ReusesSingleStaWorkerThreadAcrossSessionAndHandlesLongPaths()
        {
            string longSub = Path.Combine(_tempDir, new string('a', 110), new string('b', 110), new string('c', 50));
            Directory.CreateDirectory(longSub);

            var files = new List<string>();
            byte[] bmpBytes;
            using (var bmp = new System.Drawing.Bitmap(32, 32))
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Bmp);
                bmpBytes = ms.ToArray();
            }

            for (int i = 0; i < 4; i++)
            {
                string filePath = Path.Combine(longSub, $"sample_{i}.bmp");
                File.WriteAllBytes(filePath, bmpBytes);
                files.Add(filePath);
            }

            Assert.True(files[0].Length >= 260, $"Expected >=260 char path, got {files[0].Length}");

            var probe = new WindowsFileMetadataProbe();
            using IFileMetadataProbeSession session = probe.BeginSession();

            FileProbeResult[] results = await Task.Run(() =>
            {
                return files.Select(f => session.Probe(f, expectDirectory: false, computeLiveCacheId: true)).ToArray();
            });

            Assert.All(results, r =>
            {
                Assert.Equal(FileProbeOutcome.Exists, r.Outcome);
                Assert.True(r.LastWriteUtcTicks > 0);
            });

            var typedSession = Assert.IsType<WindowsFileMetadataProbe.Session>(session);
            Assert.Equal(1, typedSession.SpawnedStaThreadCount);
        }

        [Fact]
        public async Task ExecuteCleanAsync_WhenMaintenanceLockAlreadyHeld_RejectsCleanWithoutModifyingCache()
        {
            const ulong hKeep = 0x9001UL;
            const ulong hOrphan = 0x9002UL;
            WriteSyntheticThumbCache(_cacheDir, (hKeep, 256, 0x11), (hOrphan, 256, 0x22));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{9001}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hKeep, VolumeId = vol.VolumeId, RelativePath = @"k\keep.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hOrphan, VolumeId = vol.VolumeId, RelativePath = @"k\orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"C:\k\keep.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.SetResult(@"C:\k\orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(vol);

            int closeCalls = 0;
            int restartCalls = 0;
            var svc = new OrphanThumbnailService(
                _cacheDir,
                store,
                volumes,
                probe,
                _stagingParent,
                backupFolderOverride: null,
                closeExplorerAsync: () => { closeCalls++; return Task.CompletedTask; },
                restartExplorerAsync: () => { restartCalls++; return Task.CompletedTask; });

            var lockStatus = CacheMaintenanceLock.TryAcquire(
                backupFolderPath: null,
                out CacheMaintenanceLock.Lease? heldLease,
                out _,
                out string? lockErr,
                workDirectory: _stagingParent);
            Assert.Equal(CacheMaintenanceLock.AcquireStatus.Acquired, lockStatus);
            Assert.NotNull(heldLease);

            try
            {
                OrphanCleanResult cleanRes = await svc.ExecuteCleanAsync(new OrphanCleanOptions
                {
                    Mode = OrphanCleanupMode.Compact,
                    SyncBackupAfterClean = false
                });

                Assert.False(cleanRes.Ok);
                Assert.Equal(0, cleanRes.RemovedEntriesCount);
                Assert.Contains("already running", cleanRes.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(0, closeCalls);
                Assert.Equal(0, restartCalls);

                ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
                Assert.True(inv.Valid);
                Assert.Equal(2, inv.ActiveEntriesCount);
            }
            finally
            {
                heldLease?.Dispose();
            }
        }

        [Fact]
        public async Task BackgroundJobs_WhileJobActive_RejectConcurrentStartCallsUntilTerminalState()
        {
            const ulong hSample = 0x9101UL;
            WriteSyntheticThumbCache(_cacheDir, (hSample, 128, 0x11));

            long t0 = 639000000000000000L;
            var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{9101}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hSample, VolumeId = vol.VolumeId, RelativePath = @"Pics\sample.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(vol);

            using var enteredProbe = new ManualResetEventSlim(false);
            using var releaseProbe = new ManualResetEventSlim(false);
            var probe = new FakeFileMetadataProbe();
            probe.SetHandler(@"C:\Pics\sample.jpg", _ =>
            {
                enteredProbe.Set();
                releaseProbe.Wait(TimeSpan.FromSeconds(10));
                return new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 };
            });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            var firstTerminal = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.StatusChanged += s =>
            {
                if (s.State is "completed" or "failed" or "canceled")
                    firstTerminal.TrySetResult(s);
            };

            Assert.True(svc.StartAnalyzeJob());
            Assert.True(enteredProbe.Wait(TimeSpan.FromSeconds(5)), "Active analyze job did not reach probe barrier.");

            // All concurrent job starts must be rejected cleanly while the first job owns the slot
            Assert.False(svc.StartAnalyzeJob());
            Assert.False(svc.StartCleanJob(new OrphanCleanOptions { Mode = OrphanCleanupMode.Compact }));
            Assert.False(svc.StartCatalogJob(new[] { _tempDir }));

            releaseProbe.Set();
            OrphanJobStatus done = await firstTerminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("completed", done.State);

            // Once completed, starting another job succeeds
            var secondTerminal = new TaskCompletionSource<OrphanJobStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            svc.StatusChanged += s =>
            {
                if (s.State is "completed" or "failed" or "canceled")
                    secondTerminal.TrySetResult(s);
            };
            Assert.True(svc.StartAnalyzeJob());
            OrphanJobStatus secondDone = await secondTerminal.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("completed", secondDone.State);
        }

        [Fact]
        public async Task AnalyzeAndClean_RejectsJunctionCacheDirectoryStagingParentAndJunctionProbePath()
        {
            string realCacheTarget = Path.Combine(_tempDir, "RealCacheTarget");
            Directory.CreateDirectory(realCacheTarget);
            WriteSyntheticThumbCache(realCacheTarget, (0x9201UL, 128, 0x33));

            string junctionCache = Path.Combine(_tempDir, "JunctionCache");
            string realStagingTarget = Path.Combine(_tempDir, "RealStagingTarget");
            Directory.CreateDirectory(realStagingTarget);
            string junctionStaging = Path.Combine(_tempDir, "JunctionStaging");

            static void CreateJunction(string linkPath, string targetPath)
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                Assert.NotNull(proc);
                try
                {
                    Assert.True(proc!.WaitForExit(5000));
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

            CreateJunction(junctionCache, realCacheTarget);
            CreateJunction(junctionStaging, realStagingTarget);

            try
            {
                var store = new ThumbnailCatalogStore(_dbPath);
                var volumes = new FakeVolumeProvider();
                var probe = new FakeFileMetadataProbe();

                // 1. Junction Explorer cache directory rejected by AnalyzeAsync and ExecuteCleanAsync
                var junctionCacheSvc = new OrphanThumbnailService(
                    junctionCache,
                    store,
                    volumes,
                    probe,
                    _stagingParent,
                    backupFolderOverride: null,
                    closeExplorerAsync: () => Task.CompletedTask,
                    restartExplorerAsync: () => Task.CompletedTask);

                OrphanAnalysisReport badCacheAnalysis = await junctionCacheSvc.AnalyzeAsync();
                Assert.False(badCacheAnalysis.Valid);
                Assert.Contains("reparse", badCacheAnalysis.FailureReason, StringComparison.OrdinalIgnoreCase);

                OrphanCleanResult badCacheClean = await junctionCacheSvc.ExecuteCleanAsync(new OrphanCleanOptions
                {
                    Mode = OrphanCleanupMode.Compact,
                    SyncBackupAfterClean = false
                });
                Assert.False(badCacheClean.Ok);
                Assert.Contains("reparse", badCacheClean.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // 2. Junction staging parent rejected before creating staging subdirectories
                WriteSyntheticThumbCache(_cacheDir, (0x9202UL, 4096, 0x44));
                var vol = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{9202}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
                long t0 = 639000000000000000L;
                store.UpsertVolumesAndEntriesBatch(new[] { vol }, new[]
                {
                    new CatalogEntryUpsert { CacheHash = 0x9202UL, VolumeId = vol.VolumeId, RelativePath = @"d\dead.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
                });
                volumes.Volumes.Add(vol);
                probe.SetResult(@"C:\d\dead.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

                var junctionStagingSvc = new OrphanThumbnailService(
                    _cacheDir,
                    store,
                    volumes,
                    probe,
                    junctionStaging,
                    backupFolderOverride: null,
                    closeExplorerAsync: () => Task.CompletedTask,
                    restartExplorerAsync: () => Task.CompletedTask);

                OrphanCleanResult badStagingClean = await junctionStagingSvc.ExecuteCleanAsync(new OrphanCleanOptions
                {
                    Mode = OrphanCleanupMode.Compact,
                    SyncBackupAfterClean = false
                });
                Assert.False(badStagingClean.Ok);
                Assert.Contains("reparse", badStagingClean.FailureReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                Assert.Empty(Directory.GetFileSystemEntries(realStagingTarget));

                // 3. WindowsFileMetadataProbe treats ERROR_PATH_NOT_FOUND behind a junction ancestor (missing subdir or dangling junction) as TransientError (fail-closed)
                string nestedMissingBehindJunction = Path.Combine(junctionCache, "MissingSubdir", "missing.jpg");
                FileProbeResult nestedJunctionProbe = new WindowsFileMetadataProbe().Probe(nestedMissingBehindJunction, expectDirectory: false, computeLiveCacheId: true);
                Assert.Equal(FileProbeOutcome.TransientError, nestedJunctionProbe.Outcome);

                string danglingTarget = Path.Combine(_tempDir, "DanglingMissingTarget");
                Directory.CreateDirectory(danglingTarget);
                string danglingJunction = Path.Combine(_tempDir, "DanglingJunction");
                CreateJunction(danglingJunction, danglingTarget);
                try
                {
                    Directory.Delete(danglingTarget, recursive: false);
                    string pathThroughDangling = Path.Combine(danglingJunction, "file.jpg");
                    FileProbeResult danglingProbe = new WindowsFileMetadataProbe().Probe(pathThroughDangling, expectDirectory: false, computeLiveCacheId: true);
                    Assert.Equal(FileProbeOutcome.TransientError, danglingProbe.Outcome);
                }
                finally
                {
                    try { if (Directory.Exists(danglingJunction)) Directory.Delete(danglingJunction, recursive: false); } catch { }
                }

                // 4. Probing a directory junction directly skips Shell ID computation (LiveCacheId remains null)
                FileProbeResult directJunctionProbe = new WindowsFileMetadataProbe().Probe(junctionCache, expectDirectory: true, computeLiveCacheId: true);
                Assert.Equal(FileProbeOutcome.Exists, directJunctionProbe.Outcome);
                Assert.Null(directJunctionProbe.LiveCacheId);
            }
            finally
            {
                try { if (Directory.Exists(junctionCache)) Directory.Delete(junctionCache, recursive: false); } catch { }
                try { if (Directory.Exists(junctionStaging)) Directory.Delete(junctionStaging, recursive: false); } catch { }
            }
        }

        [Fact]
        public async Task CloudPlaceholder_OfflineAttribute_DoesNotHydrateAndFailsClosedInProbeAndAnalysis()
        {
            string mediaDir = Path.Combine(_tempDir, "CloudMedia");
            Directory.CreateDirectory(mediaDir);
            string cloudFile = Path.Combine(mediaDir, "cloud_only_placeholder.bmp");
            using (var bmp = new System.Drawing.Bitmap(16, 16))
            {
                bmp.Save(cloudFile, System.Drawing.Imaging.ImageFormat.Bmp);
            }

            File.SetAttributes(cloudFile, File.GetAttributes(cloudFile) | FileAttributes.Offline);

            // 1. WindowsFileMetadataProbe skips Shell ID hydration for Offline placeholders (LiveCacheId remains null)
            FileProbeResult probeResult = new WindowsFileMetadataProbe().Probe(cloudFile, expectDirectory: false, computeLiveCacheId: true);
            Assert.Equal(FileProbeOutcome.Exists, probeResult.Outcome);
            Assert.True(probeResult.LastWriteUtcTicks > 0);
            Assert.Null(probeResult.LiveCacheId);

            // 2. AnalyzeAsync fails closed (treats as Alive, NEVER ConfirmedOrphan) even when catalog mtime differs
            const ulong hCloud = 0x9301UL;
            WriteSyntheticThumbCache(_cacheDir, (hCloud, 256, 0x55));
            var localVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{9301}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = mediaDir + Path.DirectorySeparatorChar
            };
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { localVol }, new[]
            {
                new CatalogEntryUpsert
                {
                    CacheHash = hCloud,
                    VolumeId = localVol.VolumeId,
                    RelativePath = "cloud_only_placeholder.bmp",
                    LastWriteUtcTicks = probeResult.LastWriteUtcTicks - TimeSpan.FromMinutes(10).Ticks,
                    LastSeenUtcTicks = DateTime.UtcNow.Ticks
                }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(localVol);

            var svc = CreateService(store, volumes, new WindowsFileMetadataProbe());
            OrphanAnalysisReport report = await svc.AnalyzeAsync();
            Assert.True(report.Valid);
            Assert.Equal(1, report.AliveCount);
            Assert.Equal(0, report.ConfirmedOrphanCount);

            // 3. ThumbnailCatalogIndexer skips FileAttributes.Offline files without cataloging them
            var indexer = new ThumbnailCatalogIndexer(new ThumbnailCatalogStore(Path.Combine(_tempDir, "idx_cloud.db")), new VolumeIdentityService(200));
            try
            {
                CatalogIndexResult idxRes = await indexer.CatalogRootsAsync(new[] { mediaDir });
                Assert.True(idxRes.Ok, idxRes.FailureReason);
                Assert.Equal(0, idxRes.ItemsCataloged);
            }
            finally
            {
                try { new ThumbnailCatalogStore(Path.Combine(_tempDir, "idx_cloud.db")).CheckpointTruncate(); } catch { }
            }
        }

        [Fact]
        public async Task SharedCacheHash_BetweenLiveAndDeletedOrProtectedEntries_MustNotBeDeleted()
        {
            const ulong hSharedLiveAndDeleted = 0x9401UL;
            const ulong hSharedProtectedAndDeleted = 0x9402UL;
            const ulong hTrueOrphan = 0x9403UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hSharedLiveAndDeleted, 256, 0x11),
                (hSharedProtectedAndDeleted, 256, 0x22),
                (hTrueOrphan, 256, 0x33));

            var onlineVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{9401}\",
                Kind = VolumeKind.FixedLocal,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"C:\"
            };
            var offlineVol = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{9402}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.Online,
                CurrentMountRoot = @"E:\"
            };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { onlineVol, offlineVol }, new[]
            {
                // hSharedLiveAndDeleted points to BOTH a deleted copy and a still-live copy
                new CatalogEntryUpsert { CacheHash = hSharedLiveAndDeleted, VolumeId = onlineVol.VolumeId, RelativePath = @"Pics\deleted_dup.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hSharedLiveAndDeleted, VolumeId = onlineVol.VolumeId, RelativePath = @"Pics\live_dup.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                // hSharedProtectedAndDeleted points to a deleted local copy AND an offline USB copy
                new CatalogEntryUpsert { CacheHash = hSharedProtectedAndDeleted, VolumeId = onlineVol.VolumeId, RelativePath = @"Pics\deleted_copy.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hSharedProtectedAndDeleted, VolumeId = offlineVol.VolumeId, RelativePath = @"Backup\usb_copy.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                // hTrueOrphan has only a deleted copy
                new CatalogEntryUpsert { CacheHash = hTrueOrphan, VolumeId = onlineVol.VolumeId, RelativePath = @"Pics\pure_orphan.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            // Only onlineVol is currently mounted; offlineVol is unplugged
            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(onlineVol);

            var probe = new FakeFileMetadataProbe();
            probe.SetResult(@"C:\Pics\deleted_dup.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });
            probe.SetResult(@"C:\Pics\live_dup.jpg", new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 });
            probe.SetResult(@"C:\Pics\deleted_copy.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });
            probe.SetResult(@"C:\Pics\pure_orphan.jpg", new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = 2 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(1, report.AliveCount);
            Assert.Equal(1, report.ProtectedOfflineCount);
            Assert.Equal(1, report.ConfirmedOrphanCount);

            OrphanCleanResult clean = await svc.ExecuteCleanAsync(new OrphanCleanOptions
            {
                Mode = OrphanCleanupMode.Compact,
                SyncBackupAfterClean = false
            });

            Assert.True(clean.Ok, clean.FailureReason);
            Assert.Equal(1, clean.RemovedEntriesCount);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(_cacheDir);
            ulong[] remainingHashes = after.ActiveEntries.Select(e => e.Hash).ToArray();
            Assert.Contains(hSharedLiveAndDeleted, remainingHashes);
            Assert.Contains(hSharedProtectedAndDeleted, remainingHashes);
            Assert.DoesNotContain(hTrueOrphan, remainingHashes);
        }

        [Fact]
        public async Task AnalyzeAsync_LiveIdNullOrProbeFailure_FailsClosedAndNeverMarksOrphan()
        {
            const ulong hModifiedNullLiveId = 0x9501UL;
            const ulong hModifiedZeroLiveId = 0x9502UL;
            const ulong hBasicTransientErr = 0x9503UL;
            const ulong hModifiedTransientErr = 0x9504UL;

            WriteSyntheticThumbCache(_cacheDir,
                (hModifiedNullLiveId, 128, 1),
                (hModifiedZeroLiveId, 128, 2),
                (hBasicTransientErr, 128, 3),
                (hModifiedTransientErr, 128, 4));

            var volA = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{9501}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"C:\" };
            var volB = new VolumeDescriptor { VolumeId = @"vol:\\?\VOLUME{9502}\", Kind = VolumeKind.FixedLocal, Status = VolumeProbeStatus.Online, CurrentMountRoot = @"D:\" };

            long t0 = 639000000000000000L;
            var store = new ThumbnailCatalogStore(_dbPath);
            store.UpsertVolumesAndEntriesBatch(new[] { volA, volB }, new[]
            {
                new CatalogEntryUpsert { CacheHash = hModifiedNullLiveId, VolumeId = volA.VolumeId, RelativePath = @"a\null_id.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hModifiedZeroLiveId, VolumeId = volA.VolumeId, RelativePath = @"a\zero_id.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hBasicTransientErr, VolumeId = volB.VolumeId, RelativePath = @"b\basic_err.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 },
                new CatalogEntryUpsert { CacheHash = hModifiedTransientErr, VolumeId = volB.VolumeId, RelativePath = @"b\liveid_err.jpg", LastWriteUtcTicks = t0, LastSeenUtcTicks = t0 }
            });

            var volumes = new FakeVolumeProvider();
            volumes.Volumes.Add(volA);
            volumes.Volumes.Add(volB);

            var probe = new FakeFileMetadataProbe();
            // VolA: mtime changed, liveId returns null or 0 -> must fail closed as Alive!
            probe.SetHandler(@"C:\a\null_id.jpg", wantLiveId => new FileProbeResult
            {
                Outcome = FileProbeOutcome.Exists,
                LastWriteUtcTicks = t0 + 1000,
                LiveCacheId = null
            });
            probe.SetHandler(@"C:\a\zero_id.jpg", wantLiveId => new FileProbeResult
            {
                Outcome = FileProbeOutcome.Exists,
                LastWriteUtcTicks = t0 + 1000,
                LiveCacheId = wantLiveId ? 0UL : null
            });
            // VolB: transient error on basic probe and on liveId probe -> entire VolB promoted fail-closed!
            probe.SetResult(@"D:\b\basic_err.jpg", new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = 5 });
            probe.SetHandler(@"D:\b\liveid_err.jpg", wantLiveId => wantLiveId
                ? new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = 5 }
                : new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = t0 + 2000 });

            OrphanThumbnailService svc = CreateService(store, volumes, probe);
            OrphanAnalysisReport report = await svc.AnalyzeAsync();

            Assert.True(report.Valid);
            Assert.Equal(0, report.ConfirmedOrphanCount);
            Assert.Equal(2, report.AliveCount);
            Assert.Equal(2, report.ProtectedOfflineCount);
            Assert.Contains(report.Volumes, v => v.VolumeId == volB.VolumeId && v.PromotedFailClosed);
        }
    }
}
