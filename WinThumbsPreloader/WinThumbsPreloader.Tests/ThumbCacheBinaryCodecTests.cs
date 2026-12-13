using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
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
    public sealed class ThumbCacheBinaryCodecTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly ITestOutputHelper _output;

        public ThumbCacheBinaryCodecTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_CodecTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private static void WriteCmmmStreamHeader(byte[] buf, uint streamTypeIndex, uint firstEntryOffset, uint firstFreeOffset)
        {
            "CMMM"u8.CopyTo(buf.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(8, 4), streamTypeIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), firstEntryOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), firstFreeOffset);
        }

        private static void WriteCmmmBlock(Span<byte> dest, uint cbEntry, ulong hash, uint cbId, byte fillPayload)
        {
            dest.Clear();
            "CMMM"u8.CopyTo(dest.Slice(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(4, 4), cbEntry);
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(8, 8), hash);
            BinaryPrimitives.WriteUInt32LittleEndian(dest.Slice(16, 4), cbId);
            if (cbEntry > 0x38)
            {
                dest.Slice(0x38, (int)(cbEntry - 0x38)).Fill(fillPayload);
            }
            ulong dataCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(dest.Slice(0x38, (int)(cbEntry - 0x38)));
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(0x28, 8), dataCrc);
            ulong hdrCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(dest.Slice(0, 0x30));
            BinaryPrimitives.WriteUInt64LittleEndian(dest.Slice(0x30, 8), hdrCrc);
        }

        private static byte[] BuildIdx(uint totalSlots, params (int SlotIndex, ulong Hash, int StreamIndex, uint Offset)[] entries)
        {
            byte[] idx = new byte[144 + (int)totalSlots * 72];
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0, 4), 0x2030000Cu);
            "IMMM"u8.CopyTo(idx.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(24, 4), totalSlots);

            for (int i = 0; i < totalSlots; i++)
            {
                int slotBase = 144 + i * 72;
                for (int s = 0; s < 14; s++)
                    BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(slotBase + 16 + s * 4, 4), uint.MaxValue);
            }

            uint used = 0;
            var seenSlots = new HashSet<int>();
            foreach (var (slotIndex, hash, streamIndex, offset) in entries)
            {
                int slotBase = 144 + slotIndex * 72;
                BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(slotBase, 8), hash);
                BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(slotBase + 8, 8), 0x100100UL);
                BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(slotBase + 16 + streamIndex * 4, 4), offset);
                if (seenSlots.Add(slotIndex))
                    used++;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(20, 4), used);
            return idx;
        }

        [Fact]
        public void InspectDirectory_CountsActiveUnreferencedMiddleAndTrailingFreeBytesAccurately()
        {
            string srcDir = Path.Combine(_tempDir, "src_inspect");
            Directory.CreateDirectory(srcDir);

            // Stream 4 (thumbcache_256.db):
            // 0x18..0x7B (cb=100, unaligned -> aligned next 0x80): active hash1 (referenced at slot 2)
            // 0x80..0xCF (cb=80): middle free block (hash=0, cbId=0)
            // 0xD0..0x12F (cb=96): unreferenced active block (orphanHash = 0xDEADBEEF)
            // 0x130..0x18F (cb=96): active hash2 (referenced at slot 9)
            // 0x190..0x290 (cb=256): trailing free block
            const ulong hash1 = 0x1111222233334444UL;
            const ulong unrefHash = 0xDEADBEEFCAFEBABEUL;
            const ulong hash2 = 0xAAAABBBBCCCCDDDDUL;

            byte[] stream = new byte[0x290];
            WriteCmmmStreamHeader(stream, 4, 0x18, 0x190);
            WriteCmmmBlock(stream.AsSpan(0x18, 100), 100, hash1, 16, 0x11);
            WriteCmmmBlock(stream.AsSpan(0x80, 80), 80, 0UL, 0, 0x00);
            WriteCmmmBlock(stream.AsSpan(0xD0, 96), 96, unrefHash, 16, 0x22);
            WriteCmmmBlock(stream.AsSpan(0x130, 96), 96, hash2, 16, 0x33);
            WriteCmmmBlock(stream.AsSpan(0x190, 256), 256, 0UL, 0, 0x00);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);

            byte[] idx = BuildIdx(16, (2, hash1, 4, 0x18u), (9, hash2, 4, 0x130u));
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(srcDir);

            Assert.True(inv.Valid);
            Assert.Equal(2, inv.ActiveEntriesCount);
            Assert.Equal(14, inv.EmptySlotCount);
            Assert.Equal(0, inv.TombstoneSlotCount);

            ThumbCacheStreamInventory s4 = inv.Streams[4];
            Assert.True(s4.Exists);
            Assert.Equal(0x290L, s4.FileBytes);
            Assert.Equal(2, s4.ActiveBlockCount);
            Assert.Equal(196L, s4.ActiveReferencedBytes);
            Assert.Equal(96L, s4.UnreferencedActiveBytes);
            Assert.Equal(80L, s4.MiddleFreeBytes);
            Assert.Equal(256L, s4.TrailingFreeBytes);
            Assert.Equal(96L + 80L + (256L - 56L), s4.ReclaimableSlackBytes);
        }

        [Fact]
        public void CompactDirectory_ShrinksStreamsPreservesSlotIndicesWritesTombstonesAndNeedsNoRepair()
        {
            string srcDir = Path.Combine(_tempDir, "src_compact");
            string dstDir = Path.Combine(_tempDir, "dst_compact");
            Directory.CreateDirectory(srcDir);

            const ulong keep1 = 0x1000000000000001UL;
            const ulong remove1 = 0x2000000000000002UL;
            const ulong keep2 = 0x9000000000000009UL; // tests high bit set
            const ulong unref = 0x3000000000000003UL;

            byte[] stream = new byte[0x500];
            WriteCmmmStreamHeader(stream, 4, 0x18, 0x400);
            WriteCmmmBlock(stream.AsSpan(0x18, 100), 100, keep1, 16, 0xAA);     // unaligned 100 bytes
            WriteCmmmBlock(stream.AsSpan(0x80, 128), 128, remove1, 16, 0xBB);   // to remove
            WriteCmmmBlock(stream.AsSpan(0x100, 128), 128, unref, 16, 0xCC);    // unreferenced slack
            WriteCmmmBlock(stream.AsSpan(0x180, 112), 112, keep2, 16, 0xDD);    // keep
            WriteCmmmBlock(stream.AsSpan(0x400, 0x100), 0x100, 0UL, 0, 0x00);   // trailing free
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);

            // Slot 1: keep1, Slot 5: remove1, Slot 11: keep2
            byte[] idx = BuildIdx(16, (1, keep1, 4, 0x18u), (5, remove1, 4, 0x80u), (11, keep2, 4, 0x180u));
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            ThumbCacheCompactResult result = ThumbCacheBinaryCodec.CompactDirectory(
                srcDir,
                dstDir,
                new HashSet<ulong> { remove1 });

            Assert.True(result.Ok, result.FailureReason);
            Assert.Equal(1, result.RemovedSlotsCount);
            Assert.Equal(2, result.SurvivingSlotsCount);
            Assert.True(result.OutputTotalBytes < result.SourceTotalBytes);

            // SanitizeThumbCacheDirectory must report false (zero repairs needed)
            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dstDir));

            byte[] outIdx = File.ReadAllBytes(Path.Combine(dstDir, "thumbcache_idx.db"));
            Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(outIdx.AsSpan(20, 4)));

            // Slot 1 preserved at slot index 1, offset 0x18
            Assert.Equal(keep1, BinaryPrimitives.ReadUInt64LittleEndian(outIdx.AsSpan(144 + 1 * 72, 8)));
            uint keep1NewOff = BinaryPrimitives.ReadUInt32LittleEndian(outIdx.AsSpan(144 + 1 * 72 + 16 + 4 * 4, 4));
            Assert.Equal(0x18u, keep1NewOff);

            // Slot 5 converted to tombstone (ulong.MaxValue) with cleared offsets
            Assert.Equal(ulong.MaxValue, BinaryPrimitives.ReadUInt64LittleEndian(outIdx.AsSpan(144 + 5 * 72, 8)));
            Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(outIdx.AsSpan(144 + 5 * 72 + 16 + 4 * 4, 4)));

            // Slot 11 preserved at slot index 11, aligned after 100-byte block (0x18 + 104 = 0x80)
            Assert.Equal(keep2, BinaryPrimitives.ReadUInt64LittleEndian(outIdx.AsSpan(144 + 11 * 72, 8)));
            uint keep2NewOff = BinaryPrimitives.ReadUInt32LittleEndian(outIdx.AsSpan(144 + 11 * 72 + 16 + 4 * 4, 4));
            Assert.Equal(0x80u, keep2NewOff);

            byte[] outStream = File.ReadAllBytes(Path.Combine(dstDir, "thumbcache_256.db"));
            Assert.Equal(24 + 104 + 112 + 56, outStream.Length);
            Assert.Equal(0xAA, outStream[keep1NewOff + 0x38]);
            Assert.Equal(0xDD, outStream[keep2NewOff + 0x38]);
        }

        [Fact]
        public void CompactDirectory_WhenAllEntriesRemoved_Creates24ByteEmptyStreamAndTombstones()
        {
            string srcDir = Path.Combine(_tempDir, "src_empty");
            string dstDir = Path.Combine(_tempDir, "dst_empty");
            Directory.CreateDirectory(srcDir);

            const ulong onlyHash = 0x5555666677778888UL;
            byte[] stream = new byte[24 + 96];
            WriteCmmmStreamHeader(stream, 4, 0x18, 0x18);
            WriteCmmmBlock(stream.AsSpan(0x18, 96), 96, onlyHash, 16, 0xEF);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), BuildIdx(4, (0, onlyHash, 4, 0x18u)));

            ThumbCacheCompactResult result = ThumbCacheBinaryCodec.CompactDirectory(
                srcDir,
                dstDir,
                new HashSet<ulong> { onlyHash });

            Assert.True(result.Ok, result.FailureReason);
            Assert.Equal(1, result.RemovedSlotsCount);
            Assert.Equal(0, result.SurvivingSlotsCount);
            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dstDir));

            byte[] outStream = File.ReadAllBytes(Path.Combine(dstDir, "thumbcache_256.db"));
            Assert.Equal(24, outStream.Length);
            Assert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(outStream.AsSpan(16, 4)));
            Assert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(outStream.AsSpan(20, 4)));
        }

        [Fact]
        public void LogicalEvictInStaging_PreservesFileSizeMarksRemovedBlockFreeAndTombstonesSlot()
        {
            string srcDir = Path.Combine(_tempDir, "src_logical");
            string dstDir = Path.Combine(_tempDir, "dst_logical");
            Directory.CreateDirectory(srcDir);

            const ulong keepHash = 0x123456789ABCDEF0UL;
            const ulong removeHash = 0x0FEDCBA987654321UL;

            byte[] stream = new byte[24 + 96 + 96 + 56];
            WriteCmmmStreamHeader(stream, 4, 24, 24 + 96 + 96);
            WriteCmmmBlock(stream.AsSpan(24, 96), 96, keepHash, 16, 0x42);
            WriteCmmmBlock(stream.AsSpan(24 + 96, 96), 96, removeHash, 16, 0x99);
            WriteCmmmBlock(stream.AsSpan(24 + 192, 56), 56, 0UL, 0, 0x00);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), BuildIdx(8, (1, keepHash, 4, 24u), (3, removeHash, 4, 120u)));

            ThumbCacheCompactResult result = ThumbCacheBinaryCodec.LogicalEvictInStaging(
                srcDir,
                dstDir,
                new HashSet<ulong> { removeHash });

            Assert.True(result.Ok, result.FailureReason);
            Assert.Equal(result.SourceTotalBytes, result.OutputTotalBytes);
            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dstDir));

            byte[] outStream = File.ReadAllBytes(Path.Combine(dstDir, "thumbcache_256.db"));
            Assert.Equal(stream.Length, outStream.Length);
            Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(outStream.AsSpan(120 + 8, 8)));
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(outStream.AsSpan(120 + 16, 4)));
            ulong expectedCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(outStream.AsSpan(120, 0x30));
            Assert.Equal(expectedCrc, BinaryPrimitives.ReadUInt64LittleEndian(outStream.AsSpan(120 + 0x30, 8)));
        }

        [Fact]
        [Trait("Category", "LiveHostCacheSpike")]
        public async Task Spike_RealWindows_PkeyThumbnailCacheId_MatchesWtsThumbnailId_AndLiveIdxEntry()
        {
            string sampleFile = Path.Combine(_tempDir, "spike_verify.bmp");
            using (var bmp = new Bitmap(96, 96))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.DarkOrange);
                bmp.Save(sampleFile, ImageFormat.Bmp);
            }

            string sampleSubDir = Path.Combine(_tempDir, "spike_folder");
            Directory.CreateDirectory(sampleSubDir);
            File.Copy(sampleFile, Path.Combine(sampleSubDir, "inside.bmp"));

            ulong propFileHash = 0;
            ulong wtsFileHash = 0;
            ulong propDirHash = 0;
            ulong propFileHashAfterTouch = 0;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sta = new Thread(() =>
            {
                try
                {
                    ThumbnailPreloader.PreloadThumbnail(sampleFile, [96, 256]);
                    ThumbnailIdResolver.TryGetThumbnailCacheId(sampleFile, out propFileHash);
                    ThumbnailPreloader.TryGetWtsThumbnailId(sampleFile, 256, out wtsFileHash);
                    ThumbnailIdResolver.TryGetThumbnailCacheId(sampleSubDir, out propDirHash);

                    // Touch file mtime and verify hash updates dynamically
                    File.SetLastWriteTimeUtc(sampleFile, DateTime.UtcNow.AddMinutes(5));
                    ThumbnailIdResolver.TryGetThumbnailCacheId(sampleFile, out propFileHashAfterTouch);

                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    ThumbnailPreloader.CleanupCurrentThreadComObjects();
                }
            })
            {
                IsBackground = true
            };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();

            await tcs.Task;

            _output.WriteLine($"PKEY_ThumbnailCacheId (file):      0x{propFileHash:X16}");
            _output.WriteLine($"WTS_THUMBNAILID (256px):           0x{wtsFileHash:X16}");
            _output.WriteLine($"PKEY_ThumbnailCacheId (afterTouch):0x{propFileHashAfterTouch:X16}");
            _output.WriteLine($"PKEY_ThumbnailCacheId (folder):    0x{propDirHash:X16}");

            Assert.NotEqual(0UL, propFileHash);
            Assert.Equal(propFileHash, wtsFileHash);
            Assert.NotEqual(propFileHash, propFileHashAfterTouch);

            // Also verify against real live Explorer thumbcache_idx.db (read-only)
            ThumbCacheInventory liveInv = ThumbCacheBinaryCodec.InspectDirectory(CacheInventory.ExplorerCacheDirectory);
            if (liveInv.Valid)
            {
                bool foundInLiveIdx = false;
                foreach (var entry in liveInv.ActiveEntries)
                {
                    if (entry.Hash == propFileHash)
                    {
                        foundInLiveIdx = true;
                        break;
                    }
                }
                _output.WriteLine($"Live thumbcache_idx.db valid=true, active={liveInv.ActiveEntriesCount}, foundSpikeFileHash={foundInLiveIdx}");
                Assert.True(foundInLiveIdx, $"Expected PKEY_ThumbnailCacheId 0x{propFileHash:X16} to appear in live Windows thumbcache_idx.db.");
            }
        }

        [Fact]
        public void CompactDirectory_RefusesNtfsJunctionSourceOrStaging()
        {
            string realSource = Path.Combine(_tempDir, "real_source");
            string cleanStaging = Path.Combine(_tempDir, "clean_staging");
            string decoyTarget = Path.Combine(_tempDir, "decoy_target");
            string junctionSource = Path.Combine(_tempDir, "junction_source");
            string junctionStaging = Path.Combine(_tempDir, "junction_staging");

            Directory.CreateDirectory(realSource);
            Directory.CreateDirectory(cleanStaging);
            Directory.CreateDirectory(decoyTarget);

            byte[] idxBytes = new byte[ThumbCacheBinaryCodec.ImmmFileHeaderBytes];
            "IMMM"u8.CopyTo(idxBytes.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(idxBytes.AsSpan(8, 4), 32u);
            File.WriteAllBytes(Path.Combine(realSource, "thumbcache_idx.db"), idxBytes);
            File.WriteAllBytes(Path.Combine(decoyTarget, "thumbcache_idx.db"), idxBytes);

            static void CreateJunction(string linkPath, string targetPath)
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                Assert.NotNull(proc);
                proc!.WaitForExit(10000);
                Assert.Equal(0, proc.ExitCode);
            }

            CreateJunction(junctionSource, decoyTarget);
            CreateJunction(junctionStaging, decoyTarget);

            try
            {
                var emptySet = new HashSet<ulong>();

                ThumbCacheCompactResult srcBlocked = ThumbCacheBinaryCodec.CompactDirectory(
                    junctionSource,
                    cleanStaging,
                    emptySet);
                Assert.False(srcBlocked.Ok);
                Assert.False(string.IsNullOrWhiteSpace(srcBlocked.FailureReason));

                ThumbCacheCompactResult stgBlocked = ThumbCacheBinaryCodec.CompactDirectory(
                    realSource,
                    junctionStaging,
                    emptySet);
                Assert.False(stgBlocked.Ok);
                Assert.False(string.IsNullOrWhiteSpace(stgBlocked.FailureReason));

                ThumbCacheCompactResult logBlocked = ThumbCacheBinaryCodec.LogicalEvictInStaging(
                    realSource,
                    junctionStaging,
                    emptySet);
                Assert.False(logBlocked.Ok);
                Assert.False(string.IsNullOrWhiteSpace(logBlocked.FailureReason));

                ThumbCacheCompactResult logSrcBlocked = ThumbCacheBinaryCodec.LogicalEvictInStaging(
                    junctionSource,
                    cleanStaging,
                    emptySet);
                Assert.False(logSrcBlocked.Ok);
                Assert.False(string.IsNullOrWhiteSpace(logSrcBlocked.FailureReason));
            }
            finally
            {
                try { if (Directory.Exists(junctionSource)) Directory.Delete(junctionSource, recursive: false); } catch { }
                try { if (Directory.Exists(junctionStaging)) Directory.Delete(junctionStaging, recursive: false); } catch { }
            }
        }

        [Fact]
        public void InspectAndCompact_RejectsUnsupportedImmmVersion()
        {
            string badDir = Path.Combine(_tempDir, "bad_immm_ver");
            string stgDir = Path.Combine(_tempDir, "bad_immm_stg");
            Directory.CreateDirectory(badDir);
            Directory.CreateDirectory(stgDir);

            byte[] idxBytes = new byte[ThumbCacheBinaryCodec.ImmmFileHeaderBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(idxBytes.AsSpan(0, 4), 0x2030000Cu);
            "IMMM"u8.CopyTo(idxBytes.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(idxBytes.AsSpan(8, 4), 99u); // Unsupported version
            File.WriteAllBytes(Path.Combine(badDir, "thumbcache_idx.db"), idxBytes);

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(badDir);
            Assert.False(inv.Valid);

            ThumbCacheCompactResult comp = ThumbCacheBinaryCodec.CompactDirectory(badDir, stgDir, new HashSet<ulong>());
            Assert.False(comp.Ok);
        }

        [Fact]
        public void SanitizeThumbCacheDirectory_WhenBlock2IsCorrupt_PreservesValidSlot0Pointer()
        {
            string dir = Path.Combine(_tempDir, "corrupt_midstream");
            Directory.CreateDirectory(dir);

            const ulong hValid = 0x1111222233334444UL;
            byte[] stream = new byte[24 + 0x38 * 2];
            WriteCmmmStreamHeader(stream, 4u, 24u, 24u);
            WriteCmmmBlock(stream.AsSpan(24, 0x38), 0x38u, hValid, 16u, 0x22);
            // Block #2 at offset 24 + 0x38 has corrupt magic/CRC
            stream[24 + 0x38] = (byte)'B';
            stream[24 + 0x38 + 1] = (byte)'A';
            stream[24 + 0x38 + 2] = (byte)'D';
            stream[24 + 0x38 + 3] = (byte)'!';
            File.WriteAllBytes(Path.Combine(dir, "thumbcache_256.db"), stream);

            byte[] idx = BuildIdx(2u, (0, hValid, 4, 24u));
            File.WriteAllBytes(Path.Combine(dir, "thumbcache_idx.db"), idx);

            _ = ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dir);

            byte[] updatedIdx = File.ReadAllBytes(Path.Combine(dir, "thumbcache_idx.db"));
            uint survivingOff = BinaryPrimitives.ReadUInt32LittleEndian(updatedIdx.AsSpan(144 + 16 + 4 * 4, 4));
            Assert.Equal(24u, survivingOff);
        }

        [Fact]
        public void LogicalEvictInStaging_WhenSanitizerModifiesOtherStream_IncludesItInModifiedFileNames()
        {
            string srcDir = Path.Combine(_tempDir, "src_log_sanitize");
            string stgDir = Path.Combine(_tempDir, "stg_log_sanitize");
            Directory.CreateDirectory(srcDir);

            const ulong hKeep = 0x1010101010101010UL;
            const ulong hDrop = 0x2020202020202020UL;
            const ulong hUnref = 0x3030303030303030UL;

            // Stream 4 (256) has hKeep and hDrop
            byte[] s256 = new byte[24 + 0x38 * 2];
            WriteCmmmStreamHeader(s256, 4u, 24u, (uint)s256.Length);
            WriteCmmmBlock(s256.AsSpan(24, 0x38), 0x38u, hKeep, 16u, 0x11);
            WriteCmmmBlock(s256.AsSpan(24 + 0x38, 0x38), 0x38u, hDrop, 16u, 0x22);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), s256);

            // Stream 3 (96) has an unreferenced active block that SanitizeThumbCacheDirectory will repair
            byte[] s96 = new byte[24 + 0x38];
            WriteCmmmStreamHeader(s96, 3u, 24u, 24u);
            WriteCmmmBlock(s96.AsSpan(24, 0x38), 0x38u, hUnref, 16u, 0x33);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_96.db"), s96);

            byte[] idx = BuildIdx(4u, (0, hKeep, 4, 24u), (1, hDrop, 4, (uint)(24 + 0x38)));
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            ThumbCacheCompactResult res = ThumbCacheBinaryCodec.LogicalEvictInStaging(srcDir, stgDir, new HashSet<ulong> { hDrop });
            Assert.True(res.Ok, res.FailureReason);
            Assert.Contains("thumbcache_256.db", res.ModifiedFileNames, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("thumbcache_96.db", res.ModifiedFileNames, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("thumbcache_idx.db", res.ModifiedFileNames, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void CompactDirectory_SkipsTornBlockWithBadHeaderCrc64()
        {
            string srcDir = Path.Combine(_tempDir, "src_bad_crc");
            string dstDir = Path.Combine(_tempDir, "dst_bad_crc");
            Directory.CreateDirectory(srcDir);

            const ulong hGood = 0x1010101010101010UL;
            const ulong hTorn = 0x2020202020202020UL;

            byte[] stream = new byte[24 + 96 + 96 + 56];
            WriteCmmmStreamHeader(stream, 4, 24, 24 + 96 + 96);
            WriteCmmmBlock(stream.AsSpan(24, 96), 96, hGood, 16, 0x11);
            WriteCmmmBlock(stream.AsSpan(24 + 96, 96), 96, hTorn, 16, 0x22);
            // Corrupt torn block's HeaderCrc64
            BinaryPrimitives.WriteUInt64LittleEndian(stream.AsSpan(24 + 96 + 0x30, 8), 0xDEADBEEFCAFEBABEUL);
            WriteCmmmBlock(stream.AsSpan(24 + 192, 56), 56, 0UL, 0, 0x00);

            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);
            byte[] idx = BuildIdx(4, (0, hGood, 4, 24), (1, hTorn, 4, 24 + 96));
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            ThumbCacheCompactResult comp = ThumbCacheBinaryCodec.CompactDirectory(srcDir, dstDir, new HashSet<ulong>());
            Assert.True(comp.Ok, comp.FailureReason);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(dstDir);
            Assert.True(after.Valid);
            var goodSlot = Assert.Single(after.ActiveEntries, e => e.Hash == hGood);
            Assert.NotEqual(uint.MaxValue, goodSlot.StreamOffsets[4]);
            var tornSlot = Assert.Single(after.ActiveEntries, e => e.Hash == hTorn);
            Assert.Equal(uint.MaxValue, tornSlot.StreamOffsets[4]); // Torn block skipped cleanly!
        }

        [Fact]
        public void InspectDirectory_StrictBlockWalk_RejectsCorruptMidStreamBlockAndInvalidFirstEntry()
        {
            string dirCorrupt = Path.Combine(_tempDir, "strict_corrupt");
            Directory.CreateDirectory(dirCorrupt);

            const ulong hGood = 0x5151515151515151UL;
            const ulong hCorrupt = 0x6262626262626262UL;

            byte[] stream = new byte[24 + 96 + 96];
            WriteCmmmStreamHeader(stream, 4, 24, 24);
            WriteCmmmBlock(stream.AsSpan(24, 96), 96, hGood, 16, 0x11);
            WriteCmmmBlock(stream.AsSpan(24 + 96, 96), 96, hCorrupt, 16, 0x22);
            BinaryPrimitives.WriteUInt64LittleEndian(stream.AsSpan(24 + 96 + 0x30, 8), 0xBAD0C0FFEE000001UL);

            File.WriteAllBytes(Path.Combine(dirCorrupt, "thumbcache_256.db"), stream);
            File.WriteAllBytes(Path.Combine(dirCorrupt, "thumbcache_idx.db"), BuildIdx(4, (0, hGood, 4, 24)));

            ThumbCacheInventory lenient = ThumbCacheBinaryCodec.InspectDirectory(dirCorrupt, strictBlockWalk: false);
            Assert.True(lenient.Valid);

            ThumbCacheInventory strict = ThumbCacheBinaryCodec.InspectDirectory(dirCorrupt, strictBlockWalk: true);
            Assert.False(strict.Valid);
            Assert.Contains("corrupt CMMM", strict.FailureReason, StringComparison.OrdinalIgnoreCase);

            string dirBadFirst = Path.Combine(_tempDir, "strict_bad_first");
            Directory.CreateDirectory(dirBadFirst);
            byte[] badFirst = new byte[24 + 64];
            WriteCmmmStreamHeader(badFirst, 4, 12, 24); // Invalid FirstEntry (< 24)
            File.WriteAllBytes(Path.Combine(dirBadFirst, "thumbcache_256.db"), badFirst);
            File.WriteAllBytes(Path.Combine(dirBadFirst, "thumbcache_idx.db"), BuildIdx(4, (0, hGood, 4, 24)));

            ThumbCacheInventory strictFirst = ThumbCacheBinaryCodec.InspectDirectory(dirBadFirst, strictBlockWalk: true);
            Assert.False(strictFirst.Valid);
            Assert.Contains("FirstEntry", strictFirst.FailureReason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void LogicalEvictInStaging_PreservesBlockWhenHashMismatchesExpectation()
        {
            string srcDir = Path.Combine(_tempDir, "src_mismatch");
            string dstDir = Path.Combine(_tempDir, "dst_mismatch");
            Directory.CreateDirectory(srcDir);

            const ulong hRemoveIdx = 0x3030303030303030UL;
            const ulong hActualBlock = 0x4040404040404040UL;

            byte[] stream = new byte[24 + 96 + 56];
            WriteCmmmStreamHeader(stream, 4, 24, 24 + 96);
            // Actual block on disk holds hActualBlock, NOT hRemoveIdx!
            WriteCmmmBlock(stream.AsSpan(24, 96), 96, hActualBlock, 16, 0x55);
            WriteCmmmBlock(stream.AsSpan(24 + 96, 56), 56, 0UL, 0, 0x00);

            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), stream);
            // Stale index slot 0 claims offset 24 belongs to hRemoveIdx, while live slot 1 references hActualBlock at offset 24
            byte[] idx = BuildIdx(4, (0, hRemoveIdx, 4, 24), (1, hActualBlock, 4, 24));
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            ThumbCacheCompactResult res = ThumbCacheBinaryCodec.LogicalEvictInStaging(
                srcDir, dstDir, new HashSet<ulong> { hRemoveIdx });
            Assert.True(res.Ok, res.FailureReason);

            byte[] dstStream = File.ReadAllBytes(Path.Combine(dstDir, "thumbcache_256.db"));
            // Actual block at offset 24 must NOT have been zeroed because its hash did not match hRemoveIdx!
            Assert.Equal(hActualBlock, BinaryPrimitives.ReadUInt64LittleEndian(dstStream.AsSpan(24 + 8, 8)));
            Assert.DoesNotContain("thumbcache_256.db", res.ModifiedFileNames, StringComparer.OrdinalIgnoreCase);

            ThumbCacheInventory after = ThumbCacheBinaryCodec.InspectDirectory(dstDir);
            Assert.True(after.Valid);
            var survivingSlot = Assert.Single(after.ActiveEntries, e => e.Hash == hActualBlock);
            Assert.Equal(24u, survivingSlot.StreamOffsets[4]);
            Assert.DoesNotContain(after.ActiveEntries, e => e.Hash == hRemoveIdx);
        }

        private static byte[] BuildStreamFile(
            uint streamTypeIndex,
            IEnumerable<(ulong Hash, uint CbEntry, byte Fill, bool IsFree)> blocks,
            out Dictionary<ulong, uint> hashToOffset)
        {
            hashToOffset = new Dictionary<ulong, uint>();
            using var ms = new MemoryStream();
            byte[] fileHdr = new byte[ThumbCacheBinaryCodec.CmmmFileHeaderBytes];
            ms.Write(fileHdr);

            uint firstFree = ThumbCacheBinaryCodec.CmmmFileHeaderBytes;
            bool sawFree = false;

            foreach (var (hash, cbEntry, fill, isFree) in blocks)
            {
                uint offset = (uint)ms.Position;
                uint alignedLen = (uint)(((cbEntry + 7) / 8) * 8);
                byte[] blk = new byte[alignedLen];
                WriteCmmmBlock(blk.AsSpan(0, (int)cbEntry), cbEntry, isFree ? 0UL : hash, isFree ? 0u : 16u, isFree ? (byte)0 : fill);
                ms.Write(blk);

                if (isFree)
                {
                    firstFree = offset;
                    sawFree = true;
                }
                else if (hash != 0)
                {
                    hashToOffset[hash] = offset;
                }
            }

            if (!sawFree)
            {
                firstFree = (uint)ms.Position;
            }

            byte[] bytes = ms.ToArray();
            WriteCmmmStreamHeader(bytes, streamTypeIndex, ThumbCacheBinaryCodec.CmmmFileHeaderBytes, firstFree);
            return bytes;
        }

        [Fact]
        public void MultiStreamCmmmFiles_InspectCompactAndLogicalEvict_MaintainPerStreamOffsetsAndCounts()
        {
            string srcDir = Path.Combine(_tempDir, "multi_src");
            string dstCompact = Path.Combine(_tempDir, "multi_compact");
            string dstLogical = Path.Combine(_tempDir, "multi_logical");
            Directory.CreateDirectory(srcDir);

            const ulong hKeepMulti = 0x1001000000000001UL;
            const ulong hRemoveMulti = 0x2002000000000002UL;
            const ulong hKeepSrOnly = 0x3003000000000003UL;
            const ulong hUnref256 = 0xDEADBEEF00000001UL;

            // Stream 1 (32), Stream 3 (96), Stream 4 (256), Stream 9 (sr)
            byte[] s32 = BuildStreamFile(1u,
                new[]
                {
                    (hKeepMulti, 80u, (byte)0x11, false),
                    (hRemoveMulti, 80u, (byte)0x22, false),
                    (0UL, 56u, (byte)0, true)
                },
                out var off32);

            byte[] s96 = BuildStreamFile(3u,
                new[]
                {
                    (0UL, 64u, (byte)0, true), // middle free block
                    (hKeepMulti, 112u, (byte)0x33, false),
                    (0UL, 56u, (byte)0, true)
                },
                out var off96);

            byte[] s256 = BuildStreamFile(4u,
                new[]
                {
                    (hRemoveMulti, 128u, (byte)0x44, false),
                    (hUnref256, 96u, (byte)0x55, false), // unreferenced block
                    (hKeepMulti, 144u, (byte)0x66, false),
                    (0UL, 128u, (byte)0, true)
                },
                out var off256);

            byte[] sSr = BuildStreamFile(9u,
                new[]
                {
                    (hRemoveMulti, 96u, (byte)0x77, false),
                    (hKeepSrOnly, 120u, (byte)0x88, false),
                    (0UL, 56u, (byte)0, true)
                },
                out var offSr);

            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_32.db"), s32);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_96.db"), s96);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_256.db"), s256);
            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_sr.db"), sSr);

            byte[] idx = new byte[144 + 8 * 72];
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(0, 4), 0x2030000Cu);
            "IMMM"u8.CopyTo(idx.AsSpan(4, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(8, 4), 32u);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(20, 4), 3u);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(24, 4), 8u);
            for (int i = 0; i < 8; i++)
            {
                int slotBase = 144 + i * 72;
                for (int s = 0; s < 14; s++)
                    BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(slotBase + 16 + s * 4, 4), uint.MaxValue);
            }

            // Slot 0: hKeepMulti (streams 1, 3, 4)
            int s0 = 144 + 0 * 72;
            BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(s0, 8), hKeepMulti);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s0 + 16 + 1 * 4, 4), off32[hKeepMulti]);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s0 + 16 + 3 * 4, 4), off96[hKeepMulti]);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s0 + 16 + 4 * 4, 4), off256[hKeepMulti]);

            // Slot 3: hRemoveMulti (streams 1, 4, 9)
            int s3 = 144 + 3 * 72;
            BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(s3, 8), hRemoveMulti);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s3 + 16 + 1 * 4, 4), off32[hRemoveMulti]);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s3 + 16 + 4 * 4, 4), off256[hRemoveMulti]);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s3 + 16 + 9 * 4, 4), offSr[hRemoveMulti]);

            // Slot 6: hKeepSrOnly (stream 9)
            int s6 = 144 + 6 * 72;
            BinaryPrimitives.WriteUInt64LittleEndian(idx.AsSpan(s6, 8), hKeepSrOnly);
            BinaryPrimitives.WriteUInt32LittleEndian(idx.AsSpan(s6 + 16 + 9 * 4, 4), offSr[hKeepSrOnly]);

            File.WriteAllBytes(Path.Combine(srcDir, "thumbcache_idx.db"), idx);

            // 1. InspectDirectory across multi-stream cache
            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(srcDir, strictBlockWalk: true);
            Assert.True(inv.Valid, inv.FailureReason);
            Assert.Equal(3, inv.ActiveEntriesCount);
            Assert.Equal(2, inv.Streams[1].ActiveBlockCount);
            Assert.Equal(1, inv.Streams[3].ActiveBlockCount);
            Assert.Equal(64L, inv.Streams[3].MiddleFreeBytes);
            Assert.Equal(2, inv.Streams[4].ActiveBlockCount);
            Assert.Equal(96L, inv.Streams[4].UnreferencedActiveBytes);
            Assert.Equal(2, inv.Streams[9].ActiveBlockCount);

            // 2. CompactDirectory shrinks all streams and preserves multi-stream slot indices
            ThumbCacheCompactResult compactRes = ThumbCacheBinaryCodec.CompactDirectory(
                srcDir,
                dstCompact,
                new HashSet<ulong> { hRemoveMulti });
            Assert.True(compactRes.Ok, compactRes.FailureReason);
            Assert.Equal(1, compactRes.RemovedSlotsCount);
            Assert.Equal(2, compactRes.SurvivingSlotsCount);
            Assert.True(compactRes.OutputTotalBytes < compactRes.SourceTotalBytes);
            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dstCompact));

            ThumbCacheInventory afterCompact = ThumbCacheBinaryCodec.InspectDirectory(dstCompact, strictBlockWalk: true);
            Assert.True(afterCompact.Valid, afterCompact.FailureReason);
            Assert.Equal(2, afterCompact.ActiveEntriesCount);
            Assert.Equal(1, afterCompact.TombstoneSlotCount);
            var keptMulti = Assert.Single(afterCompact.ActiveEntries, e => e.Hash == hKeepMulti);
            Assert.Equal(0, keptMulti.SlotIndex);
            Assert.NotEqual(uint.MaxValue, keptMulti.StreamOffsets[1]);
            Assert.NotEqual(uint.MaxValue, keptMulti.StreamOffsets[3]);
            Assert.NotEqual(uint.MaxValue, keptMulti.StreamOffsets[4]);
            var keptSr = Assert.Single(afterCompact.ActiveEntries, e => e.Hash == hKeepSrOnly);
            Assert.Equal(6, keptSr.SlotIndex);
            Assert.NotEqual(uint.MaxValue, keptSr.StreamOffsets[9]);

            // 3. LogicalEvictInStaging zeroes removed blocks across all streams without altering file lengths
            ThumbCacheCompactResult logicalRes = ThumbCacheBinaryCodec.LogicalEvictInStaging(
                srcDir,
                dstLogical,
                new HashSet<ulong> { hRemoveMulti });
            Assert.True(logicalRes.Ok, logicalRes.FailureReason);
            Assert.Equal(logicalRes.SourceTotalBytes, logicalRes.OutputTotalBytes);
            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dstLogical));
            ThumbCacheInventory afterLogical = ThumbCacheBinaryCodec.InspectDirectory(dstLogical, strictBlockWalk: true);
            Assert.True(afterLogical.Valid, afterLogical.FailureReason);
            Assert.Equal(2, afterLogical.ActiveEntriesCount);
            Assert.Contains(afterLogical.ActiveEntries, e => e.Hash == hKeepMulti);
            Assert.Contains(afterLogical.ActiveEntries, e => e.Hash == hKeepSrOnly);
        }

        [Theory]
        [InlineData("bad_magic")]
        [InlineData("bad_crc")]
        [InlineData("tiny_cb_entry")]
        [InlineData("overflow_cb_entry")]
        public void InspectAndSanitize_RejectsCorruptedMidChainBlocks(string corruptionKind)
        {
            string dir = Path.Combine(_tempDir, "mid_corrupt_" + corruptionKind);
            Directory.CreateDirectory(dir);

            const ulong hBlock1 = 0x1111111111111111UL;
            const ulong hBlock2 = 0x2222222222222222UL;
            const ulong hHealthy96 = 0x3333333333333333UL;

            // Stream 4 (256) with valid block 1 at 24 and corrupted mid-chain block 2 at 24 + 96
            byte[] s256 = new byte[24 + 96 + 96 + 56];
            WriteCmmmStreamHeader(s256, 4u, 24u, 24u); // intentionally stale FirstFreeEntryOffset
            WriteCmmmBlock(s256.AsSpan(24, 96), 96u, hBlock1, 16u, 0x11);
            WriteCmmmBlock(s256.AsSpan(24 + 96, 96), 96u, hBlock2, 16u, 0x22);
            WriteCmmmBlock(s256.AsSpan(24 + 192, 56), 56u, 0UL, 0u, 0x00);

            int blk2Off = 24 + 96;
            switch (corruptionKind)
            {
                case "bad_magic":
                    s256[blk2Off] = (byte)'X';
                    break;
                case "bad_crc":
                    BinaryPrimitives.WriteUInt64LittleEndian(s256.AsSpan(blk2Off + 0x30, 8), 0xBAD0000000000001UL);
                    break;
                case "tiny_cb_entry":
                    BinaryPrimitives.WriteUInt32LittleEndian(s256.AsSpan(blk2Off + 4, 4), 16u);
                    BinaryPrimitives.WriteUInt64LittleEndian(
                        s256.AsSpan(blk2Off + 0x30, 8),
                        ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(s256.AsSpan(blk2Off, 0x30)));
                    break;
                case "overflow_cb_entry":
                    BinaryPrimitives.WriteUInt32LittleEndian(s256.AsSpan(blk2Off + 4, 4), 999_999u);
                    BinaryPrimitives.WriteUInt64LittleEndian(
                        s256.AsSpan(blk2Off + 0x30, 8),
                        ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(s256.AsSpan(blk2Off, 0x30)));
                    break;
            }

            File.WriteAllBytes(Path.Combine(dir, "thumbcache_256.db"), s256);

            // Also add a healthy stream 3 (96) with stale FirstFreeEntryOffset to verify sanitizer preserves corrupt stream 4 while repairing stream 3
            byte[] s96 = new byte[24 + 96 + 56];
            WriteCmmmStreamHeader(s96, 3u, 24u, 24u); // stale; actual trailing free is at 24 + 96
            WriteCmmmBlock(s96.AsSpan(24, 96), 96u, hHealthy96, 16u, 0x33);
            WriteCmmmBlock(s96.AsSpan(24 + 96, 56), 56u, 0UL, 0u, 0x00);
            File.WriteAllBytes(Path.Combine(dir, "thumbcache_96.db"), s96);

            byte[] idx = BuildIdx(4u, (0, hBlock1, 4, 24u), (1, hHealthy96, 3, 24u));
            File.WriteAllBytes(Path.Combine(dir, "thumbcache_idx.db"), idx);

            // InspectDirectory(strictBlockWalk: true) must reject the corrupt mid-chain block
            ThumbCacheInventory strict = ThumbCacheBinaryCodec.InspectDirectory(dir, strictBlockWalk: true);
            Assert.False(strict.Valid);
            Assert.Contains("thumbcache_256.db", strict.FailureReason, StringComparison.OrdinalIgnoreCase);

            // SanitizeThumbCacheDirectory must NOT rewrite the corrupt thumbcache_256.db and must preserve slot 0 pointer
            _ = ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(dir, out HashSet<string> modifiedFiles);
            Assert.DoesNotContain("thumbcache_256.db", modifiedFiles, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("thumbcache_96.db", modifiedFiles, StringComparer.OrdinalIgnoreCase);

            byte[] after256 = File.ReadAllBytes(Path.Combine(dir, "thumbcache_256.db"));
            Assert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(after256.AsSpan(20, 4)));

            byte[] afterIdx = File.ReadAllBytes(Path.Combine(dir, "thumbcache_idx.db"));
            Assert.Equal(24u, BinaryPrimitives.ReadUInt32LittleEndian(afterIdx.AsSpan(144 + 16 + 4 * 4, 4)));
        }

        [Fact]
        public void AllCodecEntryPoints_RejectIdxLargerThan256MiBCapWithBoundedMemory()
        {
            string srcDir = Path.Combine(_tempDir, "oversized_idx_src");
            string dstDir = Path.Combine(_tempDir, "oversized_idx_dst");
            Directory.CreateDirectory(srcDir);

            string idxPath = Path.Combine(srcDir, "thumbcache_idx.db");
            using (var fs = new FileStream(idxPath, FileMode.Create, FileAccess.Write))
            {
                byte[] header = new byte[ThumbCacheBinaryCodec.ImmmFileHeaderBytes];
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), 0x2030000Cu);
                "IMMM"u8.CopyTo(header.AsSpan(4, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), ThumbCacheBinaryCodec.ExpectedCacheFormatVersion);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), 1u);
                fs.Write(header);
                fs.SetLength(ThumbCacheBinaryCodec.MaxThumbCacheIdxBytes + 4096);
            }

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(srcDir);
            Assert.False(inv.Valid);
            Assert.Contains("cap", inv.FailureReason, StringComparison.OrdinalIgnoreCase);

            ThumbCacheCompactResult compact = ThumbCacheBinaryCodec.CompactDirectory(srcDir, dstDir, new HashSet<ulong>());
            Assert.False(compact.Ok);
            Assert.Contains("cap", compact.FailureReason, StringComparison.OrdinalIgnoreCase);

            ThumbCacheCompactResult logical = ThumbCacheBinaryCodec.LogicalEvictInStaging(srcDir, dstDir, new HashSet<ulong>());
            Assert.False(logical.Ok);
            Assert.Contains("cap", logical.FailureReason, StringComparison.OrdinalIgnoreCase);

            Assert.False(ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(srcDir));

            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.True(allocDelta < 16L * 1024 * 1024, $"Expected bounded allocations (<16 MB), got {allocDelta / (1024 * 1024)} MB.");
        }
    }
}
