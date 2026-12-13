#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Validates and repairs live-copy torn writes in Windows 10/11
    /// <c>thumbcache_*.db</c> headers and <c>thumbcache_idx.db</c> stream pointers.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class ThumbCacheSanitizer
    {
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
                int streamCount = ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length;
                var activeBlocksByStream = new Dictionary<uint, ulong>[streamCount];
                var streamSizes = new uint[streamCount];
                var streamExists = new bool[streamCount];
                var streamCorruptOrUnreadable = new bool[streamCount];
                var headerFreeOffsets = new uint[streamCount];
                var lastFreeOffsets = new uint[streamCount];
                byte[] hdr = new byte[ThumbCacheBinaryCodec.CmmmFileHeaderBytes];
                byte[] freeBytes = new byte[4];

                for (int s = 0; s < streamCount; s++)
                {
                    activeBlocksByStream[s] = new Dictionary<uint, ulong>();
                    string streamFileName = $"thumbcache_{ThumbCacheBinaryCodec.ThumbCacheStreamNames[s]}.db";
                    string streamPath = Path.Combine(directoryPath, streamFileName);
                    if (!File.Exists(streamPath) || PathSecurity.IsReparsePoint(streamPath))
                        continue;

                    try
                    {
                        DateTime lastWriteUtc = File.GetLastWriteTimeUtc(streamPath);
                        uint lastFreeOffset = 0;
                        bool streamModified = false;

                        using (var fs = new FileStream(streamPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                        {
                            CmmmWalkResult walk = ThumbCacheStreamWalker.WalkCmmmStreamBlocks(
                                fs,
                                hdr,
                                block =>
                                {
                                    if (block.IsFree)
                                    {
                                        lastFreeOffset = block.Offset;
                                    }
                                    else if (block.Hash != 0)
                                    {
                                        activeBlocksByStream[s][block.Offset] = block.Hash;
                                    }
                                });

                            if (walk.StopReason == CmmmWalkStopReason.InvalidFileLength ||
                                walk.StopReason == CmmmWalkStopReason.InvalidFileHeader)
                            {
                                streamCorruptOrUnreadable[s] = true;
                                continue;
                            }

                            streamExists[s] = true;
                            streamSizes[s] = (uint)walk.FileLength;
                            headerFreeOffsets[s] = walk.HeaderFreeOffset;

                            if (walk.StopReason == CmmmWalkStopReason.EmptyStream)
                            {
                                lastFreeOffset = ThumbCacheBinaryCodec.CmmmFileHeaderBytes;
                            }
                            else if (walk.StopReason == CmmmWalkStopReason.InvalidFirstEntryOffset)
                            {
                                if (walk.FirstEntryOffset < ThumbCacheBinaryCodec.CmmmFileHeaderBytes ||
                                    walk.FirstEntryOffset >= walk.FileLength)
                                {
                                    streamCorruptOrUnreadable[s] = true;
                                }
                            }
                            else if (walk.StopReason == CmmmWalkStopReason.CorruptBlockHeader ||
                                     walk.StopReason == CmmmWalkStopReason.InvalidBlockSize ||
                                     walk.StopReason == CmmmWalkStopReason.MaxBlocksExceeded)
                            {
                                streamCorruptOrUnreadable[s] = true;
                            }

                            lastFreeOffsets[s] = lastFreeOffset;

                            if (!streamCorruptOrUnreadable[s] &&
                                lastFreeOffset >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes &&
                                walk.HeaderFreeOffset != lastFreeOffset)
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
                if (!ThumbCacheStreamWalker.TryReadValidatedIdxBytes(idxPath, out byte[]? idxBytes, out _) || idxBytes == null)
                    return modified;

                DateTime idxLastWriteUtc = File.GetLastWriteTimeUtc(idxPath);
                bool idxModified = false;
                uint usedSlots = 0;
                var streamCounts = new uint[streamCount];
                var referencedOffsets = new HashSet<uint>[streamCount];
                for (int s = 0; s < streamCount; s++)
                    referencedOffsets[s] = new HashSet<uint>();

                ThumbCacheStreamWalker.ForEachImmmSlot(idxBytes, slot =>
                {
                    if (!slot.IsOccupied)
                    {
                        if (ThumbCacheStreamWalker.ClearSlotOffsets(idxBytes, slot.SlotBase, streamCount))
                            idxModified = true;
                        return;
                    }

                    usedSlots++;

                    for (int s = 0; s < streamCount; s++)
                    {
                        int offPos = slot.SlotBase + 16 + s * 4;
                        uint off = BitConverter.ToUInt32(idxBytes, offPos);
                        if (off == uint.MaxValue || streamCorruptOrUnreadable[s])
                            continue;

                        if (streamExists[s] &&
                            off >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes &&
                            activeBlocksByStream[s].TryGetValue(off, out ulong blockHash) &&
                            blockHash == slot.Hash &&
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
                });

                for (int s = 0; s < streamCount; s++)
                {
                    if (streamCorruptOrUnreadable[s])
                        continue;

                    if (!streamExists[s])
                    {
                        if (PatchUInt32IfChanged(idxBytes, 28 + s * 4, 0u)) idxModified = true;
                        if (PatchUInt32IfChanged(idxBytes, 84 + s * 4, 0u)) idxModified = true;
                        continue;
                    }

                    if (activeBlocksByStream[s].Count > referencedOffsets[s].Count)
                    {
                        string streamFileName = $"thumbcache_{ThumbCacheBinaryCodec.ThumbCacheStreamNames[s]}.db";
                        if (FreeUnreferencedStreamBlocks(
                            directoryPath,
                            streamFileName,
                            activeBlocksByStream[s].Keys,
                            referencedOffsets[s],
                            ref headerFreeOffsets[s],
                            ref lastFreeOffsets[s],
                            freeBytes))
                        {
                            modified = true;
                            modifiedFileNames.Add(streamFileName);
                        }
                    }

                    if (PatchUInt32IfChanged(idxBytes, 28 + s * 4, streamSizes[s])) idxModified = true;
                    if (PatchUInt32IfChanged(idxBytes, 84 + s * 4, streamCounts[s])) idxModified = true;
                }

                if (PatchUInt32IfChanged(idxBytes, 20, usedSlots))
                    idxModified = true;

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

        private static bool FreeUnreferencedStreamBlocks(
            string directoryPath,
            string streamFileName,
            IEnumerable<uint> activeBlockOffsets,
            HashSet<uint> referencedOffsets,
            ref uint headerFreeOffset,
            ref uint lastFreeOffset,
            byte[] freeBytes)
        {
            string streamPath = Path.Combine(directoryPath, streamFileName);
            DateTime lw = File.GetLastWriteTimeUtc(streamPath);
            uint maxFreedOffset = 0;
            bool freedAny = false;

            using (var fs = new FileStream(streamPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                byte[] hdr56 = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
                foreach (uint blockOff in activeBlockOffsets)
                {
                    if (referencedOffsets.Contains(blockOff))
                        continue;

                    fs.Position = blockOff;
                    if (fs.Read(hdr56, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes) == ThumbCacheBinaryCodec.CmmmBlockHeaderBytes)
                    {
                        ThumbCacheStreamWalker.ZeroBlockHeaderAndWriteCrc64(fs, blockOff, hdr56);
                        freedAny = true;
                        if (blockOff > maxFreedOffset)
                            maxFreedOffset = blockOff;
                    }
                }

                if (freedAny)
                {
                    uint newFreeOffset = Math.Max(lastFreeOffset, maxFreedOffset);
                    if (newFreeOffset >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes && newFreeOffset != headerFreeOffset)
                    {
                        BitConverter.TryWriteBytes(freeBytes, newFreeOffset);
                        fs.Position = 20;
                        fs.Write(freeBytes, 0, 4);
                        headerFreeOffset = newFreeOffset;
                        lastFreeOffset = newFreeOffset;
                    }

                    fs.Flush();
                }
            }

            if (freedAny)
            {
                try { File.SetLastWriteTimeUtc(streamPath, lw); } catch { }
            }

            return freedAny;
        }

        private static bool PatchUInt32IfChanged(byte[] buffer, int offset, uint value)
        {
            if (BitConverter.ToUInt32(buffer, offset) == value)
                return false;

            BitConverter.TryWriteBytes(buffer.AsSpan(offset, 4), value);
            return true;
        }
    }
}
