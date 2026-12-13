#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    public sealed class ThumbCacheStreamInventory
    {
        public string Name { get; init; } = string.Empty;
        public bool Exists { get; init; }
        public long FileBytes { get; init; }
        public int ActiveBlockCount { get; init; }
        public long ActiveReferencedBytes { get; init; }
        public long UnreferencedActiveBytes { get; init; }
        public long MiddleFreeBytes { get; init; }
        public long TrailingFreeBytes { get; init; }

        public long ReclaimableSlackBytes =>
            UnreferencedActiveBytes + MiddleFreeBytes + Math.Max(0L, TrailingFreeBytes - ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);
    }

    public sealed class ThumbCacheIndexSlotEntry
    {
        public int SlotIndex { get; init; }
        public ulong Hash { get; init; }
        public ulong Meta { get; init; }
        public uint[] StreamOffsets { get; init; } = Array.Empty<uint>();
        public uint[] StreamBlockSizes { get; init; } = Array.Empty<uint>();

        public long TotalBlockBytes
        {
            get
            {
                long sum = 0;
                for (int i = 0; i < StreamBlockSizes.Length; i++)
                    sum += StreamBlockSizes[i];
                return sum;
            }
        }
    }

    public sealed class ThumbCacheInventory
    {
        public bool Valid { get; init; }
        public string FailureReason { get; init; } = string.Empty;
        public uint TotalSlots { get; init; }
        public uint UsedSlotsHeader { get; init; }
        public int ActiveEntriesCount { get; init; }
        public int TombstoneSlotCount { get; init; }
        public int EmptySlotCount { get; init; }
        public long IdxFileBytes { get; init; }
        public long TotalCacheBytes { get; init; }
        public IReadOnlyList<ThumbCacheStreamInventory> Streams { get; init; } = Array.Empty<ThumbCacheStreamInventory>();
        public IReadOnlyList<ThumbCacheIndexSlotEntry> ActiveEntries { get; init; } = Array.Empty<ThumbCacheIndexSlotEntry>();
    }

    public sealed class ThumbCacheCompactResult
    {
        public bool Ok { get; init; }
        public string FailureReason { get; init; } = string.Empty;
        public int RemovedSlotsCount { get; init; }
        public int SurvivingSlotsCount { get; init; }
        public long SourceTotalBytes { get; init; }
        public long OutputTotalBytes { get; init; }
        public long ReclaimedBytes => Math.Max(0L, SourceTotalBytes - OutputTotalBytes);
        public IReadOnlyList<string> ModifiedFileNames { get; init; } = Array.Empty<string>();
    }

    /// <summary>
    /// Reads, validates, logically evicts, and physically compacts Windows 10/11
    /// <c>thumbcache_*.db</c> (<c>CMMM</c>) and <c>thumbcache_idx.db</c> (<c>IMMM</c> v32) caches
    /// without altering surviving hash-table slot indices.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class ThumbCacheBinaryCodec
    {
        public const int CmmmFileHeaderBytes = 24;
        public const int CmmmBlockHeaderBytes = 0x38; // 56 bytes
        public const int ImmmFileHeaderBytes = 144;
        public const int ImmmSlotBytes = 72;
        public const uint ExpectedCacheFormatVersion = 32u;
        public const int MaxBlocksPerStream = 4_000_000;
        public const long MaxThumbCacheIdxBytes = 256L * 1024 * 1024;
        public const int CopyChunkBytes = 1024 * 1024;

        public static readonly string[] ThumbCacheStreamNames =
        [
            "16", "32", "48", "96", "256", "768", "1280", "1920", "2560",
            "sr", "wide", "exif", "wide_alternate", "custom_stream"
        ];

        public static ulong ComputeThumbCacheCrc64(ReadOnlySpan<byte> buffer)
            => ThumbCacheStreamWalker.ComputeThumbCacheCrc64(buffer);

        /// <summary>
        /// Validates and repairs Windows 10/11 <c>thumbcache_*.db</c> headers and <c>thumbcache_idx.db</c> stream pointers
        /// so that live-copy torn writes (stale <c>FirstFreeEntryOffset</c> or out-of-sync index pointers/counts) cannot
        /// trigger <c>thumbcache.dll</c> to reset the cache (<c>0x80041221</c>).
        /// </summary>
        public static bool SanitizeThumbCacheDirectory(string directoryPath)
            => ThumbCacheSanitizer.SanitizeThumbCacheDirectory(directoryPath, out _);

        public static bool SanitizeThumbCacheDirectory(string directoryPath, out HashSet<string> modifiedFileNames)
            => ThumbCacheSanitizer.SanitizeThumbCacheDirectory(directoryPath, out modifiedFileNames);

        /// <summary>
        /// Reads <c>thumbcache_idx.db</c> and walks all 14 <c>thumbcache_*.db</c> streams read-only to produce
        /// a complete inventory of active hash slots, per-stream block sizes, unreferenced blocks, and free slack.
        /// </summary>
        public static ThumbCacheInventory InspectDirectory(
            string directoryPath,
            CancellationToken cancellationToken = default)
            => InspectDirectory(directoryPath, strictBlockWalk: false, cancellationToken);

        public static ThumbCacheInventory InspectDirectory(
            string directoryPath,
            bool strictBlockWalk,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
                return new ThumbCacheInventory { Valid = false, FailureReason = "Thumbnail cache directory does not exist." };

            if (PathSecurity.HasReparsePointOrJunctionInPath(directoryPath))
                return new ThumbCacheInventory { Valid = false, FailureReason = "Refusing reparse point or junction in cache path." };

            string idxPath = Path.Combine(directoryPath, "thumbcache_idx.db");
            if (!ThumbCacheStreamWalker.TryReadValidatedIdxBytes(idxPath, out byte[]? idxBytes, out string idxError) || idxBytes == null)
                return new ThumbCacheInventory { Valid = false, FailureReason = idxError };

            uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
            uint usedSlotsHeader = BitConverter.ToUInt32(idxBytes, 20);
            int streamCount = ThumbCacheStreamNames.Length;

            var streamBlockSizes = new Dictionary<uint, (ulong Hash, uint CbEntry)>[streamCount];
            var streamExists = new bool[streamCount];
            var streamFileLengths = new long[streamCount];
            var streamMiddleFree = new long[streamCount];
            var streamTrailingFree = new long[streamCount];
            byte[] fileHdr = new byte[CmmmFileHeaderBytes];

            for (int s = 0; s < streamCount; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                streamBlockSizes[s] = new Dictionary<uint, (ulong, uint)>();
                string streamName = ThumbCacheStreamNames[s];
                string streamPath = Path.Combine(directoryPath, $"thumbcache_{streamName}.db");
                if (!File.Exists(streamPath) || PathSecurity.IsReparsePoint(streamPath))
                    continue;

                try
                {
                    using var fs = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    CmmmWalkResult walk = ThumbCacheStreamWalker.WalkCmmmStreamBlocks(
                        fs,
                        fileHdr,
                        block =>
                        {
                            if (block.IsFree)
                            {
                                if (block.IsTrailing)
                                    streamTrailingFree[s] += block.CbEntry;
                                else
                                    streamMiddleFree[s] += block.NextOffset - block.Offset;
                            }
                            else if (block.Hash != 0)
                            {
                                streamBlockSizes[s][block.Offset] = (block.Hash, block.CbEntry);
                            }
                        },
                        cancellationToken);

                    string? walkError = ValidateInspectWalkResult(streamName, walk, strictBlockWalk);
                    if (walkError != null)
                        return new ThumbCacheInventory { Valid = false, FailureReason = walkError };

                    streamExists[s] = true;
                    streamFileLengths[s] = walk.FileLength;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return new ThumbCacheInventory
                    {
                        Valid = false,
                        FailureReason = $"Unable to read thumbcache_{streamName}.db safely: {ex.Message}"
                    };
                }
                catch (Exception ex)
                {
                    return new ThumbCacheInventory
                    {
                        Valid = false,
                        FailureReason = $"Failed while inspecting thumbcache_{streamName}.db: {ex.Message}"
                    };
                }
            }

            var activeEntries = new List<ThumbCacheIndexSlotEntry>();
            var referencedOffsets = new HashSet<uint>[streamCount];
            var referencedBytes = new long[streamCount];
            var activeBlockCount = new int[streamCount];
            for (int s = 0; s < streamCount; s++)
                referencedOffsets[s] = new HashSet<uint>();

            int tombstones = 0;
            int emptySlots = 0;

            ThumbCacheStreamWalker.ForEachImmmSlot(idxBytes, slot =>
            {
                if (slot.IsEmpty)
                {
                    emptySlots++;
                    return;
                }

                if (slot.IsTombstone)
                {
                    tombstones++;
                    return;
                }

                ulong meta = BitConverter.ToUInt64(idxBytes, slot.SlotBase + 8);
                uint[] offsets = new uint[streamCount];
                uint[] sizes = new uint[streamCount];

                for (int s = 0; s < streamCount; s++)
                {
                    uint off = BitConverter.ToUInt32(idxBytes, slot.SlotBase + 16 + s * 4);
                    offsets[s] = off;

                    if (off != uint.MaxValue &&
                        streamExists[s] &&
                        streamBlockSizes[s].TryGetValue(off, out var blk) &&
                        blk.Hash == slot.Hash)
                    {
                        sizes[s] = blk.CbEntry;
                        if (referencedOffsets[s].Add(off))
                        {
                            referencedBytes[s] += blk.CbEntry;
                            activeBlockCount[s]++;
                        }
                    }
                }

                activeEntries.Add(new ThumbCacheIndexSlotEntry
                {
                    SlotIndex = slot.SlotIndex,
                    Hash = slot.Hash,
                    Meta = meta,
                    StreamOffsets = offsets,
                    StreamBlockSizes = sizes
                });
            }, cancellationToken);

            var streamInventories = new ThumbCacheStreamInventory[streamCount];
            long totalBytes = idxBytes.Length;

            for (int s = 0; s < streamCount; s++)
            {
                long unreferencedBytes = 0;
                foreach (var kvp in streamBlockSizes[s])
                {
                    if (!referencedOffsets[s].Contains(kvp.Key))
                        unreferencedBytes += kvp.Value.CbEntry;
                }

                totalBytes += streamFileLengths[s];
                streamInventories[s] = new ThumbCacheStreamInventory
                {
                    Name = ThumbCacheStreamNames[s],
                    Exists = streamExists[s],
                    FileBytes = streamFileLengths[s],
                    ActiveBlockCount = activeBlockCount[s],
                    ActiveReferencedBytes = referencedBytes[s],
                    UnreferencedActiveBytes = unreferencedBytes,
                    MiddleFreeBytes = streamMiddleFree[s],
                    TrailingFreeBytes = streamTrailingFree[s]
                };
            }

            return new ThumbCacheInventory
            {
                Valid = true,
                TotalSlots = totalSlots,
                UsedSlotsHeader = usedSlotsHeader,
                ActiveEntriesCount = activeEntries.Count,
                TombstoneSlotCount = tombstones,
                EmptySlotCount = emptySlots,
                IdxFileBytes = idxBytes.Length,
                TotalCacheBytes = totalBytes,
                Streams = streamInventories,
                ActiveEntries = activeEntries
            };
        }

        private static string? ValidateInspectWalkResult(string streamName, CmmmWalkResult walk, bool strictBlockWalk)
        {
            return walk.StopReason switch
            {
                CmmmWalkStopReason.InvalidFileLength =>
                    $"thumbcache_{streamName}.db has invalid file length ({walk.FileLength} bytes).",
                CmmmWalkStopReason.InvalidFileHeader =>
                    $"thumbcache_{streamName}.db has an invalid or unsupported CMMM header.",
                CmmmWalkStopReason.InvalidFirstEntryOffset when strictBlockWalk =>
                    $"thumbcache_{streamName}.db has invalid FirstEntry offset ({walk.FirstEntryOffset}).",
                CmmmWalkStopReason.CorruptBlockHeader when strictBlockWalk =>
                    $"thumbcache_{streamName}.db has corrupt CMMM block header at offset {walk.FailureOffset}.",
                CmmmWalkStopReason.InvalidBlockSize when strictBlockWalk =>
                    $"thumbcache_{streamName}.db has invalid CMMM block size ({walk.InvalidBlockSize}) at offset {walk.FailureOffset}.",
                CmmmWalkStopReason.MaxBlocksExceeded when strictBlockWalk && walk.HasMoreBlocksAfterLimit =>
                    $"thumbcache_{streamName}.db exceeded MaxBlocksPerStream ({MaxBlocksPerStream}).",
                _ => null
            };
        }

        /// <summary>
        /// Writes a physically compacted copy of <paramref name="sourceDirectory"/> into <paramref name="stagingDirectory"/>,
        /// removing every hash in <paramref name="hashesToRemove"/> (converting their slots to tombstones while preserving
        /// exact slot indices for all surviving entries) and stripping unreferenced/free <c>CMMM</c> blocks to shrink files.
        /// </summary>
        public static ThumbCacheCompactResult CompactDirectory(
            string sourceDirectory,
            string stagingDirectory,
            IReadOnlySet<ulong> hashesToRemove,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            => ThumbCacheCompactor.CompactDirectory(sourceDirectory, stagingDirectory, hashesToRemove, progress, cancellationToken);

        /// <summary>
        /// Creates a logically evicted copy in <paramref name="stagingDirectory"/> where removed hashes become
        /// index tombstones and their <c>CMMM</c> blocks are converted to valid CRC64 free blocks without changing file sizes.
        /// </summary>
        public static ThumbCacheCompactResult LogicalEvictInStaging(
            string sourceDirectory,
            string stagingDirectory,
            IReadOnlySet<ulong> hashesToRemove,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
            => ThumbCacheCompactor.LogicalEvictInStaging(sourceDirectory, stagingDirectory, hashesToRemove, progress, cancellationToken);
    }
}
