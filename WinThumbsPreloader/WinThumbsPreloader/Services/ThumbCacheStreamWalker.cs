#nullable enable
using System;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    internal enum CmmmWalkStopReason
    {
        Completed = 0,
        EmptyStream,
        InvalidFileLength,
        InvalidFileHeader,
        InvalidFirstEntryOffset,
        CorruptBlockHeader,
        InvalidBlockSize,
        MaxBlocksExceeded
    }

    internal readonly struct CmmmWalkResult
    {
        public CmmmWalkStopReason StopReason { get; init; }
        public long FileLength { get; init; }
        public uint FirstEntryOffset { get; init; }
        public uint HeaderFreeOffset { get; init; }
        public long FailureOffset { get; init; }
        public uint InvalidBlockSize { get; init; }
        public int BlocksWalked { get; init; }
        public bool HasMoreBlocksAfterLimit { get; init; }
    }

    internal readonly struct CmmmBlockInfo
    {
        public uint Offset { get; init; }
        public uint CbEntry { get; init; }
        public ulong Hash { get; init; }
        public uint CbId { get; init; }
        public long NextOffset { get; init; }
        public long FileLength { get; init; }
        public bool IsFree => Hash == 0 && CbId == 0;
        public bool IsTrailing => NextOffset >= FileLength;
    }

    internal readonly struct ImmmSlotRef
    {
        public int SlotIndex { get; init; }
        public int SlotBase { get; init; }
        public ulong Hash { get; init; }
        public bool IsEmpty => Hash == 0;
        public bool IsTombstone => Hash == ulong.MaxValue;
        public bool IsOccupied => Hash != 0 && Hash != ulong.MaxValue;
    }

    /// <summary>
    /// Canonical binary walkers, validators, and CRC64 primitives for Windows 10/11
    /// <c>CMMM</c> (<c>thumbcache_*.db</c>) stream chains and <c>IMMM</c> (<c>thumbcache_idx.db</c>) slot tables.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class ThumbCacheStreamWalker
    {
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

        public static bool HasCmmmSignature(ReadOnlySpan<byte> span) =>
            span.Length >= 4 &&
            span[0] == (byte)'C' &&
            span[1] == (byte)'M' &&
            span[2] == (byte)'M' &&
            span[3] == (byte)'M';

        public static bool HasValidCmmmFileHeader(ReadOnlySpan<byte> hdr) =>
            hdr.Length >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes &&
            HasCmmmSignature(hdr) &&
            BitConverter.ToUInt32(hdr.Slice(4, 4)) == ThumbCacheBinaryCodec.ExpectedCacheFormatVersion;

        public static bool HasValidCmmmBlockHeaderCrc64(ReadOnlySpan<byte> blockHdr) =>
            blockHdr.Length >= ThumbCacheBinaryCodec.CmmmBlockHeaderBytes &&
            BitConverter.ToUInt64(blockHdr.Slice(0x30, 8)) == ComputeThumbCacheCrc64(blockHdr.Slice(0, 0x30));

        public static bool HasImmmSignature(ReadOnlySpan<byte> span) =>
            span.Length >= 12 &&
            span[4] == (byte)'I' &&
            span[5] == (byte)'M' &&
            span[6] == (byte)'M' &&
            span[7] == (byte)'M' &&
            BitConverter.ToUInt32(span.Slice(8, 4)) == ThumbCacheBinaryCodec.ExpectedCacheFormatVersion;

        public static long AdvanceBlockOffset(FileStream fs, long pos, uint cbEntry, long fileLength, byte[] magicCheck)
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

        public static void BuildFreeCmmmBlockHeader(Span<byte> hdr56, uint cbEntry)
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

        public static void ZeroBlockHeaderAndWriteCrc64(Stream fs, long offset, byte[] hdr56)
        {
            Array.Clear(hdr56, 8, 40); // Zero +0x08..+0x2F
            ulong crc = ComputeThumbCacheCrc64(hdr56.AsSpan(0, 0x30));
            BitConverter.TryWriteBytes(hdr56.AsSpan(0x30, 8), crc);
            fs.Position = offset;
            fs.Write(hdr56, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);
        }

        public static CmmmWalkResult WalkCmmmStreamBlocks(
            FileStream fs,
            byte[] fileHeaderBuffer,
            Action<CmmmBlockInfo> onBlock,
            CancellationToken cancellationToken = default)
        {
            long fileLength = fs.Length;
            if (fileLength < ThumbCacheBinaryCodec.CmmmFileHeaderBytes || fileLength > uint.MaxValue)
            {
                return new CmmmWalkResult
                {
                    StopReason = CmmmWalkStopReason.InvalidFileLength,
                    FileLength = fileLength
                };
            }

            fs.Position = 0;
            if (fs.Read(fileHeaderBuffer, 0, ThumbCacheBinaryCodec.CmmmFileHeaderBytes) != ThumbCacheBinaryCodec.CmmmFileHeaderBytes ||
                !HasValidCmmmFileHeader(fileHeaderBuffer))
            {
                return new CmmmWalkResult
                {
                    StopReason = CmmmWalkStopReason.InvalidFileHeader,
                    FileLength = fileLength
                };
            }

            uint firstEntryOffset = BitConverter.ToUInt32(fileHeaderBuffer, 16);
            uint headerFreeOffset = BitConverter.ToUInt32(fileHeaderBuffer, 20);

            if (fileLength == ThumbCacheBinaryCodec.CmmmFileHeaderBytes)
            {
                return new CmmmWalkResult
                {
                    StopReason = CmmmWalkStopReason.EmptyStream,
                    FileLength = fileLength,
                    FirstEntryOffset = firstEntryOffset,
                    HeaderFreeOffset = headerFreeOffset
                };
            }

            if (firstEntryOffset < ThumbCacheBinaryCodec.CmmmFileHeaderBytes ||
                (long)firstEntryOffset + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes > fileLength)
            {
                return new CmmmWalkResult
                {
                    StopReason = CmmmWalkStopReason.InvalidFirstEntryOffset,
                    FileLength = fileLength,
                    FirstEntryOffset = firstEntryOffset,
                    HeaderFreeOffset = headerFreeOffset
                };
            }

            byte[] blockHdr = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
            byte[] magicCheck = new byte[4];
            long pos = firstEntryOffset;
            int blocksWalked = 0;

            while (pos >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes &&
                   pos + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes <= fileLength &&
                   blocksWalked < ThumbCacheBinaryCodec.MaxBlocksPerStream)
            {
                cancellationToken.ThrowIfCancellationRequested();
                fs.Position = pos;
                if (fs.Read(blockHdr, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes) != ThumbCacheBinaryCodec.CmmmBlockHeaderBytes ||
                    !HasCmmmSignature(blockHdr) ||
                    !HasValidCmmmBlockHeaderCrc64(blockHdr))
                {
                    return new CmmmWalkResult
                    {
                        StopReason = CmmmWalkStopReason.CorruptBlockHeader,
                        FileLength = fileLength,
                        FirstEntryOffset = firstEntryOffset,
                        HeaderFreeOffset = headerFreeOffset,
                        FailureOffset = pos,
                        BlocksWalked = blocksWalked
                    };
                }

                blocksWalked++;
                uint cbEntry = BitConverter.ToUInt32(blockHdr, 4);
                if (cbEntry < ThumbCacheBinaryCodec.CmmmBlockHeaderBytes || pos + cbEntry > fileLength)
                {
                    return new CmmmWalkResult
                    {
                        StopReason = CmmmWalkStopReason.InvalidBlockSize,
                        FileLength = fileLength,
                        FirstEntryOffset = firstEntryOffset,
                        HeaderFreeOffset = headerFreeOffset,
                        FailureOffset = pos,
                        InvalidBlockSize = cbEntry,
                        BlocksWalked = blocksWalked
                    };
                }

                ulong ullHash = BitConverter.ToUInt64(blockHdr, 8);
                uint cbId = BitConverter.ToUInt32(blockHdr, 16);
                long next = AdvanceBlockOffset(fs, pos, cbEntry, fileLength, magicCheck);

                onBlock(new CmmmBlockInfo
                {
                    Offset = (uint)pos,
                    CbEntry = cbEntry,
                    Hash = ullHash,
                    CbId = cbId,
                    NextOffset = next,
                    FileLength = fileLength
                });

                pos = next;
            }

            if (blocksWalked >= ThumbCacheBinaryCodec.MaxBlocksPerStream)
            {
                return new CmmmWalkResult
                {
                    StopReason = CmmmWalkStopReason.MaxBlocksExceeded,
                    FileLength = fileLength,
                    FirstEntryOffset = firstEntryOffset,
                    HeaderFreeOffset = headerFreeOffset,
                    BlocksWalked = blocksWalked,
                    HasMoreBlocksAfterLimit = pos + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes <= fileLength
                };
            }

            return new CmmmWalkResult
            {
                StopReason = CmmmWalkStopReason.Completed,
                FileLength = fileLength,
                FirstEntryOffset = firstEntryOffset,
                HeaderFreeOffset = headerFreeOffset,
                BlocksWalked = blocksWalked
            };
        }

        public static void ForEachImmmSlot(
            byte[] idxBytes,
            Action<ImmmSlotRef> visitor,
            CancellationToken cancellationToken = default)
        {
            uint totalSlots = BitConverter.ToUInt32(idxBytes, 24);
            for (uint i = 0; i < totalSlots; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int slotBase = checked((int)(ThumbCacheBinaryCodec.ImmmFileHeaderBytes + (long)i * ThumbCacheBinaryCodec.ImmmSlotBytes));
                ulong slotHash = BitConverter.ToUInt64(idxBytes, slotBase);
                visitor(new ImmmSlotRef
                {
                    SlotIndex = (int)i,
                    SlotBase = slotBase,
                    Hash = slotHash
                });
            }
        }

        public static bool ClearSlotOffsets(byte[] idxBytes, int slotBase, int streamCount)
        {
            bool changed = false;
            for (int s = 0; s < streamCount; s++)
            {
                int offPos = slotBase + 16 + s * 4;
                if (BitConverter.ToUInt32(idxBytes, offPos) != uint.MaxValue)
                {
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                    changed = true;
                }
            }
            return changed;
        }

        public static void WriteTombstoneSlot(byte[] idxBytes, int slotBase, int streamCount)
        {
            // Tombstone hash preserves open-addressing probe chains while removing entry
            BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase, 8), ulong.MaxValue);
            BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase + 8, 8), 0UL);
            ClearSlotOffsets(idxBytes, slotBase, streamCount);
        }

        public static bool TryReadValidatedIdxBytes(string idxPath, out byte[]? idxBytes, out string error)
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
                if (rawIdxLength < ThumbCacheBinaryCodec.ImmmFileHeaderBytes || rawIdxLength > ThumbCacheBinaryCodec.MaxThumbCacheIdxBytes)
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
                if (ThumbCacheBinaryCodec.ImmmFileHeaderBytes + (long)previewSlots * ThumbCacheBinaryCodec.ImmmSlotBytes > rawIdxLength)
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

                if (totalRead != buffer.Length || totalRead < ThumbCacheBinaryCodec.ImmmFileHeaderBytes || !HasImmmSignature(buffer))
                {
                    error = "Failed to read thumbcache_idx.db completely.";
                    return false;
                }

                uint totalSlots = BitConverter.ToUInt32(buffer, 24);
                if (ThumbCacheBinaryCodec.ImmmFileHeaderBytes + (long)totalSlots * ThumbCacheBinaryCodec.ImmmSlotBytes > totalRead)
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
    }
}
