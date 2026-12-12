#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using static WinThumbsPreloader.Logger;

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
        public int ReclaimedUnreferencedBlocksCount { get; init; }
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

        private static readonly ulong[] ThumbCacheCrc64Table = BuildThumbCacheCrc64Table();

        private static ulong[] BuildThumbCacheCrc64Table()
        {
            var table = new ulong[256];
            const ulong poly = 0x92C64265D32139A4UL;
            for (int i = 0; i < 256; i++)
            {
                ulong crc = (ulong)i;
                for (int b = 0; b < 8; b++)
                {
                    crc = (crc & 1UL) != 0 ? (crc >> 1) ^ poly : (crc >> 1);
                }
                table[i] = crc;
            }
            return table;
        }

        public static ulong ComputeThumbCacheCrc64(ReadOnlySpan<byte> buffer)
        {
            ulong crc = ulong.MaxValue;
            for (int i = 0; i < buffer.Length; i++)
            {
                byte idx = (byte)((byte)crc ^ buffer[i]);
                crc = (crc >> 8) ^ ThumbCacheCrc64Table[idx];
            }
            return crc;
        }

        internal static bool HasCmmmSignature(ReadOnlySpan<byte> span) =>
            span.Length >= 4 &&
            span[0] == (byte)'C' &&
            span[1] == (byte)'M' &&
            span[2] == (byte)'M' &&
            span[3] == (byte)'M';

        internal static bool HasValidCmmmFileHeader(ReadOnlySpan<byte> hdr) =>
            hdr.Length >= CmmmFileHeaderBytes &&
            HasCmmmSignature(hdr) &&
            BitConverter.ToUInt32(hdr.Slice(4, 4)) == ExpectedCacheFormatVersion;

        internal static bool HasValidCmmmBlockHeaderCrc64(ReadOnlySpan<byte> blockHdr) =>
            blockHdr.Length >= CmmmBlockHeaderBytes &&
            BitConverter.ToUInt64(blockHdr.Slice(0x30, 8)) == ComputeThumbCacheCrc64(blockHdr.Slice(0, 0x30));

        internal static bool HasImmmSignature(ReadOnlySpan<byte> span) =>
            span.Length >= 12 &&
            span[4] == (byte)'I' &&
            span[5] == (byte)'M' &&
            span[6] == (byte)'M' &&
            span[7] == (byte)'M' &&
            BitConverter.ToUInt32(span.Slice(8, 4)) == ExpectedCacheFormatVersion;

        internal static long AdvanceBlockOffset(FileStream fs, long pos, uint cbEntry, long fileLength, byte[] magicCheck)
        {
            long next = pos + cbEntry;
            long rem = next % 8;
            if (rem == 0)
                return next;

            long aligned = next + (8 - rem);
            if (next + 4 <= fileLength)
            {
                fs.Position = next;
                if (fs.Read(magicCheck, 0, 4) == 4 && HasCmmmSignature(magicCheck))
                {
                    return next;
                }
            }

            return aligned;
        }

        internal static void BuildFreeCmmmBlockHeader(Span<byte> hdr56, uint cbEntry)
        {
            hdr56.Clear();
            hdr56[0] = (byte)'C';
            hdr56[1] = (byte)'M';
            hdr56[2] = (byte)'M';
            hdr56[3] = (byte)'M';
            BitConverter.TryWriteBytes(hdr56.Slice(4, 4), cbEntry);
            ulong crc = ComputeThumbCacheCrc64(hdr56.Slice(0, 0x30));
            BitConverter.TryWriteBytes(hdr56.Slice(0x30, 8), crc);
        }

        /// <summary>
        /// Validates and repairs Windows 10/11 <c>thumbcache_*.db</c> headers and <c>thumbcache_idx.db</c> stream pointers
        /// so that live-copy torn writes (stale <c>FirstFreeEntryOffset</c> or out-of-sync index pointers/counts) cannot
        /// trigger <c>thumbcache.dll</c> to reset the cache (<c>0x80041221</c>).
        /// </summary>
        public static bool SanitizeThumbCacheDirectory(string directoryPath)
            => SanitizeThumbCacheDirectory(directoryPath, out _);

        public static bool SanitizeThumbCacheDirectory(string directoryPath, out HashSet<string> modifiedFileNames)
        {
            modifiedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(directoryPath) ||
                !Directory.Exists(directoryPath) ||
                PathSecurity.HasReparsePointOrJunctionInPath(directoryPath))
            {
                return false;
            }

            bool modified = false;

            try
            {
                var activeBlocksByStream = new Dictionary<uint, ulong>[ThumbCacheStreamNames.Length];
                var streamSizes = new uint[ThumbCacheStreamNames.Length];
                var streamExists = new bool[ThumbCacheStreamNames.Length];
                var streamCorruptOrUnreadable = new bool[ThumbCacheStreamNames.Length];
                var headerFreeOffsets = new uint[ThumbCacheStreamNames.Length];
                var lastFreeOffsets = new uint[ThumbCacheStreamNames.Length];
                byte[] hdr = new byte[CmmmFileHeaderBytes];
                byte[] freeBytes = new byte[4];

                for (int s = 0; s < ThumbCacheStreamNames.Length; s++)
                {
                    activeBlocksByStream[s] = new Dictionary<uint, ulong>();
                    string streamFileName = $"thumbcache_{ThumbCacheStreamNames[s]}.db";
                    string streamPath = Path.Combine(directoryPath, streamFileName);
                    if (!File.Exists(streamPath) || PathSecurity.IsReparsePoint(streamPath))
                        continue;

                    try
                    {
                        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(streamPath);
                        long fileLength;
                        uint firstEntryOffset;
                        uint headerFreeOffset;
                        uint lastFreeOffset = 0;
                        bool streamModified = false;

                        using (var fs = new FileStream(streamPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                        {
                            fileLength = fs.Length;
                            if (fileLength < CmmmFileHeaderBytes || fileLength > uint.MaxValue)
                            {
                                streamCorruptOrUnreadable[s] = true;
                                continue;
                            }

                            if (fs.Read(hdr, 0, CmmmFileHeaderBytes) != CmmmFileHeaderBytes || !HasValidCmmmFileHeader(hdr))
                            {
                                streamCorruptOrUnreadable[s] = true;
                                continue;
                            }

                            streamExists[s] = true;
                            streamSizes[s] = (uint)fileLength;

                            firstEntryOffset = BitConverter.ToUInt32(hdr, 16);
                            headerFreeOffset = BitConverter.ToUInt32(hdr, 20);
                            headerFreeOffsets[s] = headerFreeOffset;

                            if (fileLength == CmmmFileHeaderBytes)
                            {
                                lastFreeOffset = CmmmFileHeaderBytes;
                            }
                            else if (firstEntryOffset < CmmmFileHeaderBytes || firstEntryOffset >= fileLength)
                            {
                                streamCorruptOrUnreadable[s] = true;
                            }
                            else
                            {
                                byte[] blockHdr = new byte[CmmmBlockHeaderBytes];
                                byte[] magicCheck = new byte[4];
                                long pos = firstEntryOffset;
                                int blocksWalked = 0;

                                while (pos >= CmmmFileHeaderBytes && pos + CmmmBlockHeaderBytes <= fileLength && blocksWalked < MaxBlocksPerStream)
                                {
                                    fs.Position = pos;
                                    if (fs.Read(blockHdr, 0, CmmmBlockHeaderBytes) != CmmmBlockHeaderBytes ||
                                        !HasCmmmSignature(blockHdr) ||
                                        !HasValidCmmmBlockHeaderCrc64(blockHdr))
                                    {
                                        streamCorruptOrUnreadable[s] = true;
                                        break;
                                    }

                                    blocksWalked++;
                                    uint cbEntry = BitConverter.ToUInt32(blockHdr, 4);
                                    if (cbEntry < CmmmBlockHeaderBytes || pos + cbEntry > fileLength)
                                    {
                                        streamCorruptOrUnreadable[s] = true;
                                        break;
                                    }

                                    ulong ullHash = BitConverter.ToUInt64(blockHdr, 8);
                                    uint cbId = BitConverter.ToUInt32(blockHdr, 16);

                                    if (ullHash == 0 && cbId == 0)
                                    {
                                        lastFreeOffset = (uint)pos;
                                    }
                                    else if (ullHash != 0)
                                    {
                                        activeBlocksByStream[s][(uint)pos] = ullHash;
                                    }

                                    pos = AdvanceBlockOffset(fs, pos, cbEntry, fileLength, magicCheck);
                                }

                                if (blocksWalked >= MaxBlocksPerStream)
                                {
                                    streamCorruptOrUnreadable[s] = true;
                                }
                            }

                            lastFreeOffsets[s] = lastFreeOffset;

                            if (!streamCorruptOrUnreadable[s] && lastFreeOffset >= CmmmFileHeaderBytes && headerFreeOffset != lastFreeOffset)
                            {
                                fs.Position = 20;
                                BitConverter.TryWriteBytes(freeBytes, lastFreeOffset);
                                fs.Write(freeBytes, 0, 4);
                                fs.Flush();
                                headerFreeOffsets[s] = lastFreeOffset;
                                streamModified = true;
                                modified = true;
                                modifiedFileNames.Add(streamFileName);
                            }
                        }

                        if (streamModified)
                        {
                            try { File.SetLastWriteTimeUtc(streamPath, lastWriteUtc); } catch { }
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        streamCorruptOrUnreadable[s] = true;
                        WriteLine($"SanitizeThumbCacheDirectory warning on {streamFileName}: {ex.Message}", LoggingFrequency.DebugLogging);
                    }
                }

                string idxPath = Path.Combine(directoryPath, "thumbcache_idx.db");
                if (!TryReadValidatedIdxBytes(idxPath, out byte[]? idxBytes, out _) || idxBytes == null)
                    return modified;

                DateTime idxLastWriteUtc = File.GetLastWriteTimeUtc(idxPath);
                uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
                bool idxModified = false;
                uint usedSlots = 0;
                var streamCounts = new uint[ThumbCacheStreamNames.Length];
                var referencedOffsets = new HashSet<uint>[ThumbCacheStreamNames.Length];
                for (int s = 0; s < ThumbCacheStreamNames.Length; s++)
                    referencedOffsets[s] = new HashSet<uint>();

                for (uint i = 0; i < totalSlots; i++)
                {
                    int slotBase = checked((int)(ImmmFileHeaderBytes + (long)i * ImmmSlotBytes));
                    ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);

                    if (slotHash == 0 || slotHash == ulong.MaxValue)
                    {
                        for (int s = 0; s < ThumbCacheStreamNames.Length; s++)
                        {
                            int offPos = slotBase + 16 + s * 4;
                            if (BitConverter.ToUInt32(idxBytes, offPos) != uint.MaxValue)
                            {
                                BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                                idxModified = true;
                            }
                        }
                        continue;
                    }

                    usedSlots++;

                    for (int s = 0; s < ThumbCacheStreamNames.Length; s++)
                    {
                        int offPos = slotBase + 16 + s * 4;
                        uint off = BitConverter.ToUInt32(idxBytes, offPos);
                        if (off == uint.MaxValue)
                            continue;

                        if (streamCorruptOrUnreadable[s])
                            continue;

                        if (!streamExists[s])
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                            idxModified = true;
                            continue;
                        }

                        if (off >= CmmmFileHeaderBytes &&
                            activeBlocksByStream[s].TryGetValue(off, out ulong blockHash) &&
                            blockHash == slotHash &&
                            referencedOffsets[s].Add(off))
                        {
                            streamCounts[s]++;
                        }
                        else
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                            idxModified = true;
                        }
                    }
                }

                // Mark any unreferenced active CMMM blocks in stream files as valid free blocks (with valid HeaderCrc64)
                for (int s = 0; s < ThumbCacheStreamNames.Length; s++)
                {
                    if (streamCorruptOrUnreadable[s])
                        continue;

                    if (!streamExists[s])
                    {
                        int sizePosAbsent = 28 + s * 4;
                        if (BitConverter.ToUInt32(idxBytes, sizePosAbsent) != 0)
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(sizePosAbsent, 4), 0u);
                            idxModified = true;
                        }
                        int countPosAbsent = 84 + s * 4;
                        if (BitConverter.ToUInt32(idxBytes, countPosAbsent) != 0)
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(countPosAbsent, 4), 0u);
                            idxModified = true;
                        }
                        continue;
                    }

                    if (activeBlocksByStream[s].Count > referencedOffsets[s].Count)
                    {
                        string streamFileName = $"thumbcache_{ThumbCacheStreamNames[s]}.db";
                        string streamPath = Path.Combine(directoryPath, streamFileName);
                        DateTime lw = File.GetLastWriteTimeUtc(streamPath);
                        uint maxFreedOffset = 0;
                        bool freedAny = false;
                        using (var fs = new FileStream(streamPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                        {
                            byte[] hdr56 = new byte[CmmmBlockHeaderBytes];
                            foreach (uint blockOff in activeBlocksByStream[s].Keys)
                            {
                                if (referencedOffsets[s].Contains(blockOff))
                                    continue;

                                fs.Position = blockOff;
                                if (fs.Read(hdr56, 0, CmmmBlockHeaderBytes) == CmmmBlockHeaderBytes)
                                {
                                    Array.Clear(hdr56, 8, 40); // Zero +0x08..+0x2F
                                    ulong crc = ComputeThumbCacheCrc64(hdr56.AsSpan(0, 0x30));
                                    BitConverter.TryWriteBytes(hdr56.AsSpan(0x30, 8), crc);
                                    fs.Position = blockOff;
                                    fs.Write(hdr56, 0, CmmmBlockHeaderBytes);
                                    freedAny = true;
                                    if (blockOff > maxFreedOffset)
                                        maxFreedOffset = blockOff;
                                }
                            }

                            if (freedAny)
                            {
                                uint newFreeOffset = Math.Max(lastFreeOffsets[s], maxFreedOffset);
                                if (newFreeOffset >= CmmmFileHeaderBytes && newFreeOffset != headerFreeOffsets[s])
                                {
                                    BitConverter.TryWriteBytes(freeBytes, newFreeOffset);
                                    fs.Position = 20;
                                    fs.Write(freeBytes, 0, 4);
                                    headerFreeOffsets[s] = newFreeOffset;
                                    lastFreeOffsets[s] = newFreeOffset;
                                }

                                fs.Flush();
                                modified = true;
                                modifiedFileNames.Add(streamFileName);
                            }
                        }

                        if (freedAny)
                        {
                            try { File.SetLastWriteTimeUtc(streamPath, lw); } catch { }
                        }
                    }

                    int sizePos = 28 + s * 4;
                    if (BitConverter.ToUInt32(idxBytes, sizePos) != streamSizes[s])
                    {
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(sizePos, 4), streamSizes[s]);
                        idxModified = true;
                    }

                    int countPos = 84 + s * 4;
                    if (BitConverter.ToUInt32(idxBytes, countPos) != streamCounts[s])
                    {
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(countPos, 4), streamCounts[s]);
                        idxModified = true;
                    }
                }

                if (BitConverter.ToUInt32(idxBytes, 20) != usedSlots)
                {
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), usedSlots);
                    idxModified = true;
                }

                if (idxModified)
                {
                    using (var idxFs = new FileStream(idxPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                    {
                        idxFs.Position = 0;
                        idxFs.Write(idxBytes, 0, idxBytes.Length);
                        if (idxFs.Length != idxBytes.Length)
                            idxFs.SetLength(idxBytes.Length);
                        idxFs.Flush();
                    }
                    try { File.SetLastWriteTimeUtc(idxPath, idxLastWriteUtc); } catch { }
                    modified = true;
                    modifiedFileNames.Add("thumbcache_idx.db");
                }
            }
            catch (Exception ex)
            {
                WriteLine("SanitizeThumbCacheDirectory warning: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            return modified;
        }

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
            {
                return new ThumbCacheInventory { Valid = false, FailureReason = "Thumbnail cache directory does not exist." };
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(directoryPath))
            {
                return new ThumbCacheInventory { Valid = false, FailureReason = "Refusing reparse point or junction in cache path." };
            }

            string idxPath = Path.Combine(directoryPath, "thumbcache_idx.db");
            if (!TryReadValidatedIdxBytes(idxPath, out byte[]? idxBytes, out string idxError) || idxBytes == null)
            {
                return new ThumbCacheInventory { Valid = false, FailureReason = idxError };
            }

            uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
            uint usedSlotsHeader = BitConverter.ToUInt32(idxBytes, 20);
            int streamCount = ThumbCacheStreamNames.Length;

            var streamBlockSizes = new Dictionary<uint, (ulong Hash, uint CbEntry)>[streamCount];
            var streamExists = new bool[streamCount];
            var streamFileLengths = new long[streamCount];
            var streamMiddleFree = new long[streamCount];
            var streamTrailingFree = new long[streamCount];

            byte[] fileHdr = new byte[CmmmFileHeaderBytes];
            byte[] blockHdr = new byte[CmmmBlockHeaderBytes];
            byte[] magicCheck = new byte[4];

            for (int s = 0; s < streamCount; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                streamBlockSizes[s] = new Dictionary<uint, (ulong, uint)>();
                string streamPath = Path.Combine(directoryPath, $"thumbcache_{ThumbCacheStreamNames[s]}.db");
                if (!File.Exists(streamPath) || PathSecurity.IsReparsePoint(streamPath))
                    continue;

                try
                {
                    using var fs = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long len = fs.Length;
                    if (len < CmmmFileHeaderBytes || len > uint.MaxValue)
                    {
                        return new ThumbCacheInventory
                        {
                            Valid = false,
                            FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db has invalid file length ({len} bytes)."
                        };
                    }

                    if (fs.Read(fileHdr, 0, CmmmFileHeaderBytes) != CmmmFileHeaderBytes || !HasValidCmmmFileHeader(fileHdr))
                    {
                        return new ThumbCacheInventory
                        {
                            Valid = false,
                            FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db has an invalid or unsupported CMMM header."
                        };
                    }

                    streamExists[s] = true;
                    streamFileLengths[s] = len;

                    if (len == CmmmFileHeaderBytes)
                        continue;

                    uint firstEntry = BitConverter.ToUInt32(fileHdr, 16);
                    long pos = firstEntry;
                    if (strictBlockWalk && (firstEntry < CmmmFileHeaderBytes || firstEntry + CmmmBlockHeaderBytes > len))
                    {
                        return new ThumbCacheInventory
                        {
                            Valid = false,
                            FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db has invalid FirstEntry offset ({firstEntry})."
                        };
                    }

                    int blocksWalked = 0;
                    while (pos >= CmmmFileHeaderBytes && pos + CmmmBlockHeaderBytes <= len && blocksWalked < MaxBlocksPerStream)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        fs.Position = pos;
                        if (fs.Read(blockHdr, 0, CmmmBlockHeaderBytes) != CmmmBlockHeaderBytes ||
                            !HasCmmmSignature(blockHdr) ||
                            !HasValidCmmmBlockHeaderCrc64(blockHdr))
                        {
                            if (strictBlockWalk)
                            {
                                return new ThumbCacheInventory
                                {
                                    Valid = false,
                                    FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db has corrupt CMMM block header at offset {pos}."
                                };
                            }
                            break;
                        }

                        blocksWalked++;
                        uint cbEntry = BitConverter.ToUInt32(blockHdr, 4);
                        if (cbEntry < CmmmBlockHeaderBytes || pos + cbEntry > len)
                        {
                            if (strictBlockWalk)
                            {
                                return new ThumbCacheInventory
                                {
                                    Valid = false,
                                    FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db has invalid CMMM block size ({cbEntry}) at offset {pos}."
                                };
                            }
                            break;
                        }

                        ulong ullHash = BitConverter.ToUInt64(blockHdr, 8);
                        uint cbId = BitConverter.ToUInt32(blockHdr, 16);

                        long next = AdvanceBlockOffset(fs, pos, cbEntry, len, magicCheck);
                        bool isTrailing = next >= len;

                        if (ullHash == 0 && cbId == 0)
                        {
                            if (isTrailing)
                                streamTrailingFree[s] += cbEntry;
                            else
                                streamMiddleFree[s] += next - pos;
                        }
                        else if (ullHash != 0)
                        {
                            streamBlockSizes[s][(uint)pos] = (ullHash, cbEntry);
                        }

                        pos = next;
                    }

                    if (strictBlockWalk && blocksWalked >= MaxBlocksPerStream && pos + CmmmBlockHeaderBytes <= len)
                    {
                        return new ThumbCacheInventory
                        {
                            Valid = false,
                            FailureReason = $"thumbcache_{ThumbCacheStreamNames[s]}.db exceeded MaxBlocksPerStream ({MaxBlocksPerStream})."
                        };
                    }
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
                        FailureReason = $"Unable to read thumbcache_{ThumbCacheStreamNames[s]}.db safely: {ex.Message}"
                    };
                }
                catch (Exception ex)
                {
                    return new ThumbCacheInventory
                    {
                        Valid = false,
                        FailureReason = $"Failed while inspecting thumbcache_{ThumbCacheStreamNames[s]}.db: {ex.Message}"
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

            for (uint i = 0; i < totalSlots; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slotBase = checked((int)(ImmmFileHeaderBytes + (long)i * ImmmSlotBytes));
                ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);

                if (slotHash == 0)
                {
                    emptySlots++;
                    continue;
                }

                if (slotHash == ulong.MaxValue)
                {
                    tombstones++;
                    continue;
                }

                ulong meta = BitConverter.ToUInt64(idxBytes, slotBase + 8);
                uint[] offsets = new uint[streamCount];
                uint[] sizes = new uint[streamCount];

                for (int s = 0; s < streamCount; s++)
                {
                    uint off = BitConverter.ToUInt32(idxBytes, slotBase + 16 + s * 4);
                    offsets[s] = off;

                    if (off != uint.MaxValue &&
                        streamExists[s] &&
                        streamBlockSizes[s].TryGetValue(off, out var blk) &&
                        blk.Hash == slotHash)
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
                    SlotIndex = (int)i,
                    Hash = slotHash,
                    Meta = meta,
                    StreamOffsets = offsets,
                    StreamBlockSizes = sizes
                });
            }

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
        {
            ArgumentNullException.ThrowIfNull(hashesToRemove);

            if (!ValidateDirectoriesForStaging(sourceDirectory, stagingDirectory, out string validationError))
            {
                return new ThumbCacheCompactResult { Ok = false, FailureReason = validationError };
            }

            string srcIdxPath = Path.Combine(sourceDirectory, "thumbcache_idx.db");
            if (!TryReadValidatedIdxBytes(srcIdxPath, out byte[]? idxBytes, out string idxError) || idxBytes == null)
            {
                return new ThumbCacheCompactResult { Ok = false, FailureReason = idxError };
            }

            long sourceTotalBytes = idxBytes.Length;
            uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
            int streamCount = ThumbCacheStreamNames.Length;

            try
            {
                // Collect surviving (oldOffset -> slotHash) pairs per stream so each stream can be compacted sequentially
            var survivingTargetsByStream = new List<(uint Offset, ulong Hash)>[streamCount];
            for (int s = 0; s < streamCount; s++)
                survivingTargetsByStream[s] = new List<(uint, ulong)>();

            int removedSlotsCount = 0;
            int survivingSlotsCount = 0;

            for (uint i = 0; i < totalSlots; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slotBase = checked((int)(ImmmFileHeaderBytes + (long)i * ImmmSlotBytes));
                ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);

                if (slotHash == 0 || slotHash == ulong.MaxValue)
                    continue;

                if (hashesToRemove.Contains(slotHash))
                {
                    removedSlotsCount++;
                    continue;
                }

                survivingSlotsCount++;
                for (int s = 0; s < streamCount; s++)
                {
                    uint off = BitConverter.ToUInt32(idxBytes, slotBase + 16 + s * 4);
                    if (off != uint.MaxValue && off >= CmmmFileHeaderBytes)
                    {
                        survivingTargetsByStream[s].Add((off, slotHash));
                    }
                }
            }

            var oldToNewOffsets = new Dictionary<uint, uint>[streamCount];
            var newStreamSizes = new uint[streamCount];
            var streamExists = new bool[streamCount];
            var modifiedFiles = new List<string>(streamCount + 1);
            long outputTotalBytes = idxBytes.Length;

            byte[] fileHdr = new byte[CmmmFileHeaderBytes];
            byte[] blockHdr = new byte[CmmmBlockHeaderBytes];
            byte[] copyBuf = new byte[65536];
            byte[] zeroPad = new byte[8];
            byte[] freeTrailingHdr = new byte[CmmmBlockHeaderBytes];
            BuildFreeCmmmBlockHeader(freeTrailingHdr, CmmmBlockHeaderBytes);
            Span<byte> offsetsPatch = stackalloc byte[8];

            for (int s = 0; s < streamCount; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                oldToNewOffsets[s] = new Dictionary<uint, uint>();

                string streamName = ThumbCacheStreamNames[s];
                string streamFileName = $"thumbcache_{streamName}.db";
                string srcStreamPath = Path.Combine(sourceDirectory, streamFileName);
                string dstStreamPath = Path.Combine(stagingDirectory, streamFileName);
                PathSecurity.EnsureSafeFileForWrite(dstStreamPath);

                if (!File.Exists(srcStreamPath) || PathSecurity.IsReparsePoint(srcStreamPath))
                    continue;

                PathSecurity.EnsureSafeFileForRead(srcStreamPath);

                DateTime srcLastWriteUtc = File.GetLastWriteTimeUtc(srcStreamPath);

                using (var srcFs = new FileStream(srcStreamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long srcLen = srcFs.Length;
                    if (srcLen < CmmmFileHeaderBytes || srcLen > uint.MaxValue)
                    {
                        return new ThumbCacheCompactResult
                        {
                            Ok = false,
                            FailureReason = $"Source stream {streamFileName} has invalid file length ({srcLen} bytes)."
                        };
                    }

                    if (srcFs.Read(fileHdr, 0, CmmmFileHeaderBytes) != CmmmFileHeaderBytes || !HasValidCmmmFileHeader(fileHdr))
                    {
                        return new ThumbCacheCompactResult
                        {
                            Ok = false,
                            FailureReason = $"Source stream {streamFileName} does not contain a valid CMMM header."
                        };
                    }

                    streamExists[s] = true;
                    sourceTotalBytes += srcLen;

                    // Deduplicate and sort by old offset for sequential read locality
                    survivingTargetsByStream[s].Sort(static (a, b) => a.Offset.CompareTo(b.Offset));

                    using var dstFs = new FileStream(dstStreamPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyChunkBytes);
                    dstFs.Write(fileHdr, 0, CmmmFileHeaderBytes);

                    int writtenBlocks = 0;
                    uint lastOldOffset = 0;
                    bool hasLastOldOffset = false;

                    foreach (var (oldOffset, expectedHash) in survivingTargetsByStream[s])
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (hasLastOldOffset && oldOffset == lastOldOffset)
                            continue;

                        if (oldOffset < CmmmFileHeaderBytes || (long)oldOffset + CmmmBlockHeaderBytes > srcLen)
                            continue;

                        srcFs.Position = oldOffset;
                        if (srcFs.Read(blockHdr, 0, CmmmBlockHeaderBytes) != CmmmBlockHeaderBytes ||
                            !HasCmmmSignature(blockHdr) ||
                            !HasValidCmmmBlockHeaderCrc64(blockHdr))
                        {
                            continue;
                        }

                        uint cbEntry = BitConverter.ToUInt32(blockHdr, 4);
                        ulong blockHash = BitConverter.ToUInt64(blockHdr, 8);
                        if (cbEntry < CmmmBlockHeaderBytes || (long)oldOffset + cbEntry > srcLen || blockHash != expectedHash)
                            continue;

                        long newPosLong = dstFs.Position;
                        if (newPosLong + cbEntry + CmmmBlockHeaderBytes + 8 > uint.MaxValue)
                        {
                            return new ThumbCacheCompactResult
                            {
                                Ok = false,
                                FailureReason = $"Compacted thumbcache_{streamName}.db would exceed 4 GB format limit."
                            };
                        }

                        uint newOffset = (uint)newPosLong;
                        dstFs.Write(blockHdr, 0, CmmmBlockHeaderBytes);

                        long remaining = cbEntry - CmmmBlockHeaderBytes;
                        while (remaining > 0)
                        {
                            int toRead = (int)Math.Min(copyBuf.Length, remaining);
                            int read = srcFs.Read(copyBuf, 0, toRead);
                            if (read <= 0)
                                return new ThumbCacheCompactResult
                                {
                                    Ok = false,
                                    FailureReason = $"Unexpected EOF while compacting thumbcache_{streamName}.db at offset {oldOffset}."
                                };

                            dstFs.Write(copyBuf, 0, read);
                            remaining -= read;
                        }

                        int remAlign = (int)(dstFs.Position % 8);
                        if (remAlign != 0)
                        {
                            dstFs.Write(zeroPad, 0, 8 - remAlign);
                        }

                        oldToNewOffsets[s][oldOffset] = newOffset;
                        lastOldOffset = oldOffset;
                        hasLastOldOffset = true;
                        writtenBlocks++;
                    }

                    uint firstFreeOffset;
                    if (writtenBlocks == 0)
                    {
                        firstFreeOffset = CmmmFileHeaderBytes;
                    }
                    else
                    {
                        firstFreeOffset = (uint)dstFs.Position;
                        dstFs.Write(freeTrailingHdr, 0, CmmmBlockHeaderBytes);
                    }

                    dstFs.Position = 16;
                    BitConverter.TryWriteBytes(offsetsPatch.Slice(0, 4), (uint)CmmmFileHeaderBytes);
                    BitConverter.TryWriteBytes(offsetsPatch.Slice(4, 4), firstFreeOffset);
                    dstFs.Write(offsetsPatch);
                    dstFs.Flush();

                    newStreamSizes[s] = (uint)dstFs.Length;
                    outputTotalBytes += dstFs.Length;
                }

                modifiedFiles.Add(streamFileName);
                try { File.SetLastWriteTimeUtc(dstStreamPath, srcLastWriteUtc); } catch { }
                progress?.Report(Math.Clamp(((s + 1) * 80) / streamCount, 5, 80));
            }

            // Rewrite thumbcache_idx.db slots in place (tombstone removed hashes, remap surviving offsets)
            uint usedSlots = 0;
            var streamCounts = new uint[streamCount];

            for (uint i = 0; i < totalSlots; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slotBase = checked((int)(ImmmFileHeaderBytes + (long)i * ImmmSlotBytes));
                ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);

                if (slotHash == 0 || slotHash == ulong.MaxValue)
                {
                    ClearSlotOffsets(idxBytes, slotBase, streamCount);
                    continue;
                }

                if (hashesToRemove.Contains(slotHash))
                {
                    // Tombstone hash preserves open-addressing probe chains while removing entry
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase, 8), ulong.MaxValue);
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase + 8, 8), 0UL);
                    ClearSlotOffsets(idxBytes, slotBase, streamCount);
                    continue;
                }

                usedSlots++;
                for (int s = 0; s < streamCount; s++)
                {
                    int offPos = slotBase + 16 + s * 4;
                    uint oldOff = BitConverter.ToUInt32(idxBytes, offPos);
                    if (oldOff == uint.MaxValue)
                        continue;

                    if (!streamExists[s])
                    {
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                        continue;
                    }

                    if (oldToNewOffsets[s].TryGetValue(oldOff, out uint newOff))
                    {
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), newOff);
                        streamCounts[s]++;
                    }
                    else
                    {
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                    }
                }
            }

            BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), usedSlots);
            for (int s = 0; s < streamCount; s++)
            {
                BitConverter.TryWriteBytes(idxBytes.AsSpan(28 + s * 4, 4), streamExists[s] ? newStreamSizes[s] : 0u);
                BitConverter.TryWriteBytes(idxBytes.AsSpan(84 + s * 4, 4), streamExists[s] ? streamCounts[s] : 0u);
            }

            string dstIdxPath = Path.Combine(stagingDirectory, "thumbcache_idx.db");
            PathSecurity.EnsureSafeFileForWrite(dstIdxPath);
            DateTime idxLastWriteUtc = File.GetLastWriteTimeUtc(srcIdxPath);

            using (var dstIdxFs = new FileStream(dstIdxPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyChunkBytes))
            {
                dstIdxFs.Write(idxBytes, 0, idxBytes.Length);
                dstIdxFs.Flush();
            }
            try { File.SetLastWriteTimeUtc(dstIdxPath, idxLastWriteUtc); } catch { }
            modifiedFiles.Add("thumbcache_idx.db");

            // Final consistency verification on staged output
            MergeSanitizerModifiedFiles(stagingDirectory, modifiedFiles);
            progress?.Report(100);

            return new ThumbCacheCompactResult
            {
                Ok = true,
                RemovedSlotsCount = removedSlotsCount,
                SurvivingSlotsCount = survivingSlotsCount,
                SourceTotalBytes = sourceTotalBytes,
                OutputTotalBytes = outputTotalBytes,
                ModifiedFileNames = modifiedFiles
            };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ThumbCacheCompactResult
                {
                    Ok = false,
                    FailureReason = $"Failed while compacting thumbnail cache: {ex.Message}"
                };
            }
        }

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
        {
            ArgumentNullException.ThrowIfNull(hashesToRemove);

            if (!ValidateDirectoriesForStaging(sourceDirectory, stagingDirectory, out string validationError))
            {
                return new ThumbCacheCompactResult { Ok = false, FailureReason = validationError };
            }

            string srcIdxPath = Path.Combine(sourceDirectory, "thumbcache_idx.db");
            if (!TryReadValidatedIdxBytes(srcIdxPath, out byte[]? idxBytes, out string idxError) || idxBytes == null)
            {
                return new ThumbCacheCompactResult { Ok = false, FailureReason = idxError };
            }

            long totalBytes = idxBytes.Length;
            uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
            int streamCount = ThumbCacheStreamNames.Length;

            var offsetsToFreeByStream = new List<(uint Offset, ulong ExpectedHash)>[streamCount];
            for (int s = 0; s < streamCount; s++)
                offsetsToFreeByStream[s] = new List<(uint, ulong)>();

            try
            {
                var modifiedFiles = new List<string>();
            int removedSlotsCount = 0;
            int survivingSlotsCount = 0;
            uint usedSlots = 0;
            var streamCounts = new uint[streamCount];

            for (uint i = 0; i < totalSlots; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slotBase = checked((int)(ImmmFileHeaderBytes + (long)i * ImmmSlotBytes));
                ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);

                if (slotHash == 0 || slotHash == ulong.MaxValue)
                {
                    ClearSlotOffsets(idxBytes, slotBase, streamCount);
                    continue;
                }

                if (hashesToRemove.Contains(slotHash))
                {
                    removedSlotsCount++;
                    for (int s = 0; s < streamCount; s++)
                    {
                        int offPos = slotBase + 16 + s * 4;
                        uint off = BitConverter.ToUInt32(idxBytes, offPos);
                        if (off != uint.MaxValue && off >= CmmmFileHeaderBytes)
                        {
                            offsetsToFreeByStream[s].Add((off, slotHash));
                        }
                    }

                    BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase, 8), ulong.MaxValue);
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase + 8, 8), 0UL);
                    ClearSlotOffsets(idxBytes, slotBase, streamCount);
                    continue;
                }

                survivingSlotsCount++;
                usedSlots++;
                for (int s = 0; s < streamCount; s++)
                {
                    uint off = BitConverter.ToUInt32(idxBytes, slotBase + 16 + s * 4);
                    if (off != uint.MaxValue && off >= CmmmFileHeaderBytes)
                    {
                        streamCounts[s]++;
                    }
                }
            }

            for (int s = 0; s < streamCount; s++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string streamName = ThumbCacheStreamNames[s];
                string streamFileName = $"thumbcache_{streamName}.db";
                string srcStreamPath = Path.Combine(sourceDirectory, streamFileName);
                string dstStreamPath = Path.Combine(stagingDirectory, streamFileName);

                if (!File.Exists(srcStreamPath) || PathSecurity.IsReparsePoint(srcStreamPath))
                    continue;

                PathSecurity.EnsureSafeFileForRead(srcStreamPath);
                PathSecurity.EnsureSafeFileForWrite(dstStreamPath);

                bool streamZeroedAny = false;
                DateTime lw = File.GetLastWriteTimeUtc(srcStreamPath);
                using (var srcFs = new FileStream(srcStreamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, CopyChunkBytes, FileOptions.SequentialScan))
                using (var dstFs = new FileStream(dstStreamPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, CopyChunkBytes))
                {
                    srcFs.CopyTo(dstFs, CopyChunkBytes);
                    totalBytes += dstFs.Length;

                    if (offsetsToFreeByStream[s].Count > 0 && dstFs.Length >= CmmmFileHeaderBytes)
                    {
                        byte[] hdr56 = new byte[CmmmBlockHeaderBytes];
                        foreach (var (off, expectedHash) in offsetsToFreeByStream[s])
                        {
                            if ((long)off + CmmmBlockHeaderBytes > dstFs.Length)
                                continue;

                            dstFs.Position = off;
                            if (dstFs.Read(hdr56, 0, CmmmBlockHeaderBytes) == CmmmBlockHeaderBytes &&
                                HasCmmmSignature(hdr56) &&
                                BitConverter.ToUInt32(hdr56, 4) >= CmmmBlockHeaderBytes &&
                                BitConverter.ToUInt64(hdr56, 8) == expectedHash)
                            {
                                Array.Clear(hdr56, 8, 40);
                                ulong crc = ComputeThumbCacheCrc64(hdr56.AsSpan(0, 0x30));
                                BitConverter.TryWriteBytes(hdr56.AsSpan(0x30, 8), crc);
                                dstFs.Position = off;
                                dstFs.Write(hdr56, 0, CmmmBlockHeaderBytes);
                                streamZeroedAny = true;
                            }
                        }
                    }

                    dstFs.Flush();
                }

                if (streamZeroedAny)
                {
                    modifiedFiles.Add(streamFileName);
                }

                try { File.SetLastWriteTimeUtc(dstStreamPath, lw); } catch { }
                progress?.Report(Math.Clamp(((s + 1) * 80) / streamCount, 5, 80));
            }

            BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), usedSlots);
            for (int s = 0; s < streamCount; s++)
            {
                string dstStreamPath = Path.Combine(stagingDirectory, $"thumbcache_{ThumbCacheStreamNames[s]}.db");
                if (File.Exists(dstStreamPath))
                {
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(84 + s * 4, 4), streamCounts[s]);
                }
            }

            string dstIdxPath = Path.Combine(stagingDirectory, "thumbcache_idx.db");
            PathSecurity.EnsureSafeFileForWrite(dstIdxPath);
            DateTime idxLastWriteUtc = File.GetLastWriteTimeUtc(srcIdxPath);

            using (var dstIdxFs = new FileStream(dstIdxPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyChunkBytes))
            {
                dstIdxFs.Write(idxBytes, 0, idxBytes.Length);
                dstIdxFs.Flush();
            }
            try { File.SetLastWriteTimeUtc(dstIdxPath, idxLastWriteUtc); } catch { }
            modifiedFiles.Add("thumbcache_idx.db");

            MergeSanitizerModifiedFiles(stagingDirectory, modifiedFiles);
            progress?.Report(100);

            return new ThumbCacheCompactResult
            {
                Ok = true,
                RemovedSlotsCount = removedSlotsCount,
                SurvivingSlotsCount = survivingSlotsCount,
                SourceTotalBytes = totalBytes,
                OutputTotalBytes = totalBytes,
                ModifiedFileNames = modifiedFiles
            };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ThumbCacheCompactResult
                {
                    Ok = false,
                    FailureReason = $"Failed during logical eviction staging: {ex.Message}"
                };
            }
        }

        private static void MergeSanitizerModifiedFiles(string stagingDirectory, List<string> modifiedFiles)
        {
            if (!SanitizeThumbCacheDirectory(stagingDirectory, out HashSet<string> sanitizedFiles) || sanitizedFiles.Count == 0)
                return;

            var seen = new HashSet<string>(modifiedFiles, StringComparer.OrdinalIgnoreCase);
            foreach (string file in sanitizedFiles)
            {
                if (seen.Add(file))
                    modifiedFiles.Add(file);
            }
        }

        private static bool ValidateDirectoriesForStaging(string sourceDirectory, string stagingDirectory, out string error)
        {
            error = string.Empty;
            if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            {
                error = "Source cache directory does not exist.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(stagingDirectory))
            {
                error = "Staging directory path is empty.";
                return false;
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(sourceDirectory))
            {
                error = "Source cache directory traverses a reparse point or junction.";
                return false;
            }

            try
            {
                DirectoryInfo stageInfo = Directory.CreateDirectory(stagingDirectory);
                if ((stageInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    PathSecurity.HasReparsePointOrJunctionInPath(stagingDirectory))
                {
                    error = "Staging directory cannot be or traverse a reparse point or junction.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = "Failed to prepare staging directory: " + ex.Message;
                return false;
            }

            return true;
        }

        internal static bool TryReadValidatedIdxBytes(string idxPath, out byte[]? idxBytes, out string error)
        {
            idxBytes = null;
            error = string.Empty;

            if (!File.Exists(idxPath) || PathSecurity.IsReparsePoint(idxPath) || PathSecurity.HasReparsePointOrJunctionInPath(idxPath))
            {
                error = "thumbcache_idx.db was not found or failed path safety checks.";
                return false;
            }

            try
            {
                using var idxFs = new FileStream(idxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                long rawIdxLength = idxFs.Length;
                if (rawIdxLength < ImmmFileHeaderBytes || rawIdxLength > MaxThumbCacheIdxBytes)
                {
                    error = "thumbcache_idx.db size is invalid or exceeds safety cap.";
                    return false;
                }

                Span<byte> idxHdr = stackalloc byte[32];
                if (idxFs.Read(idxHdr) < 32 || !HasImmmSignature(idxHdr))
                {
                    error = "thumbcache_idx.db does not contain a valid IMMM header.";
                    return false;
                }

                uint previewSlots = BitConverter.ToUInt32(idxHdr.Slice(24, 4));
                if (ImmmFileHeaderBytes + (long)previewSlots * ImmmSlotBytes > rawIdxLength)
                {
                    error = "thumbcache_idx.db slot table exceeds file length.";
                    return false;
                }

                idxFs.Position = 0;
                byte[] buffer = new byte[(int)rawIdxLength];
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int r = idxFs.Read(buffer, totalRead, buffer.Length - totalRead);
                    if (r <= 0) break;
                    totalRead += r;
                }

                if (totalRead != buffer.Length || totalRead < ImmmFileHeaderBytes || !HasImmmSignature(buffer))
                {
                    error = "Failed to read thumbcache_idx.db completely.";
                    return false;
                }

                uint totalSlots = BitConverter.ToUInt32(buffer, 24);
                if (ImmmFileHeaderBytes + (long)totalSlots * ImmmSlotBytes > totalRead)
                {
                    error = "thumbcache_idx.db read was truncated.";
                    return false;
                }

                idxBytes = buffer;
                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to read thumbcache_idx.db: " + ex.Message;
                return false;
            }
        }

        private static void ClearSlotOffsets(byte[] idxBytes, int slotBase, int streamCount)
        {
            for (int s = 0; s < streamCount; s++)
            {
                int offPos = slotBase + 16 + s * 4;
                if (BitConverter.ToUInt32(idxBytes, offPos) != uint.MaxValue)
                {
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                }
            }
        }
    }
}
