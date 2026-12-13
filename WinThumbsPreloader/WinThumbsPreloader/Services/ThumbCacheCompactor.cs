#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Performs staged physical compaction and logical eviction of Windows 10/11
    /// <c>thumbcache_*.db</c> and <c>thumbcache_idx.db</c> files while preserving slot indices.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class ThumbCacheCompactor
    {
        public static ThumbCacheCompactResult CompactDirectory(
            string sourceDirectory,
            string stagingDirectory,
            IReadOnlySet<ulong> hashesToRemove,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hashesToRemove);

            if (!TryPrepareStagingIdx(sourceDirectory, stagingDirectory, out string srcIdxPath, out byte[]? idxBytes, out ThumbCacheCompactResult? errorResult) ||
                idxBytes == null)
            {
                return errorResult!;
            }

            long sourceTotalBytes = idxBytes.Length;
            int streamCount = ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length;

            try
            {
                var survivingTargetsByStream = new List<(uint Offset, ulong Hash)>[streamCount];
                for (int s = 0; s < streamCount; s++)
                    survivingTargetsByStream[s] = new List<(uint, ulong)>();

                int removedSlotsCount = 0;
                int survivingSlotsCount = 0;

                ThumbCacheStreamWalker.ForEachImmmSlot(idxBytes, slot =>
                {
                    if (!slot.IsOccupied)
                        return;

                    if (hashesToRemove.Contains(slot.Hash))
                    {
                        removedSlotsCount++;
                        return;
                    }

                    survivingSlotsCount++;
                    for (int s = 0; s < streamCount; s++)
                    {
                        uint off = BitConverter.ToUInt32(idxBytes, slot.SlotBase + 16 + s * 4);
                        if (off != uint.MaxValue && off >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes)
                            survivingTargetsByStream[s].Add((off, slot.Hash));
                    }
                }, cancellationToken);

                var oldToNewOffsets = new Dictionary<uint, uint>[streamCount];
                var newStreamSizes = new uint[streamCount];
                var streamExists = new bool[streamCount];
                var modifiedFiles = new List<string>(streamCount + 1);
                long outputTotalBytes = idxBytes.Length;

                byte[] fileHdr = new byte[ThumbCacheBinaryCodec.CmmmFileHeaderBytes];
                byte[] blockHdr = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
                byte[] copyBuf = new byte[65536];
                byte[] zeroPad = new byte[8];
                byte[] freeTrailingHdr = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
                ThumbCacheStreamWalker.BuildFreeCmmmBlockHeader(freeTrailingHdr, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);

                for (int s = 0; s < streamCount; s++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    oldToNewOffsets[s] = new Dictionary<uint, uint>();

                    string streamName = ThumbCacheBinaryCodec.ThumbCacheStreamNames[s];
                    string streamFileName = $"thumbcache_{streamName}.db";
                    string srcStreamPath = Path.Combine(sourceDirectory, streamFileName);
                    string dstStreamPath = Path.Combine(stagingDirectory, streamFileName);
                    PathSecurity.EnsureSafeFileForWrite(dstStreamPath);

                    if (!File.Exists(srcStreamPath) || PathSecurity.IsReparsePoint(srcStreamPath))
                        continue;

                    PathSecurity.EnsureSafeFileForRead(srcStreamPath);

                    string? failureReason = CompactSingleStream(
                        streamName,
                        srcStreamPath,
                        dstStreamPath,
                        survivingTargetsByStream[s],
                        oldToNewOffsets[s],
                        fileHdr,
                        blockHdr,
                        copyBuf,
                        zeroPad,
                        freeTrailingHdr,
                        out long srcLen,
                        out uint newLen,
                        cancellationToken);

                    if (failureReason != null)
                        return new ThumbCacheCompactResult { Ok = false, FailureReason = failureReason };

                    streamExists[s] = true;
                    sourceTotalBytes += srcLen;
                    newStreamSizes[s] = newLen;
                    outputTotalBytes += newLen;
                    modifiedFiles.Add(streamFileName);
                    progress?.Report(Math.Clamp(((s + 1) * 80) / streamCount, 5, 80));
                }

                uint usedSlots = 0;
                var streamCounts = new uint[streamCount];

                ThumbCacheStreamWalker.ForEachImmmSlot(idxBytes, slot =>
                {
                    if (!slot.IsOccupied)
                    {
                        ThumbCacheStreamWalker.ClearSlotOffsets(idxBytes, slot.SlotBase, streamCount);
                        return;
                    }

                    if (hashesToRemove.Contains(slot.Hash))
                    {
                        ThumbCacheStreamWalker.WriteTombstoneSlot(idxBytes, slot.SlotBase, streamCount);
                        return;
                    }

                    usedSlots++;
                    for (int s = 0; s < streamCount; s++)
                    {
                        int offPos = slot.SlotBase + 16 + s * 4;
                        uint oldOff = BitConverter.ToUInt32(idxBytes, offPos);
                        if (oldOff == uint.MaxValue)
                            continue;

                        if (streamExists[s] && oldToNewOffsets[s].TryGetValue(oldOff, out uint newOff))
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), newOff);
                            streamCounts[s]++;
                        }
                        else
                        {
                            BitConverter.TryWriteBytes(idxBytes.AsSpan(offPos, 4), uint.MaxValue);
                        }
                    }
                }, cancellationToken);

                BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), usedSlots);
                for (int s = 0; s < streamCount; s++)
                {
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(28 + s * 4, 4), streamExists[s] ? newStreamSizes[s] : 0u);
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(84 + s * 4, 4), streamExists[s] ? streamCounts[s] : 0u);
                }

                WriteStagedIdxFile(srcIdxPath, stagingDirectory, idxBytes, modifiedFiles);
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

        private static string? CompactSingleStream(
            string streamName,
            string srcStreamPath,
            string dstStreamPath,
            List<(uint Offset, ulong Hash)> targets,
            Dictionary<uint, uint> oldToNewOffsets,
            byte[] fileHdr,
            byte[] blockHdr,
            byte[] copyBuf,
            byte[] zeroPad,
            byte[] freeTrailingHdr,
            out long srcLen,
            out uint newLen,
            CancellationToken cancellationToken)
        {
            srcLen = 0;
            newLen = 0;
            string streamFileName = $"thumbcache_{streamName}.db";
            DateTime srcLastWriteUtc = File.GetLastWriteTimeUtc(srcStreamPath);

            using (var srcFs = new FileStream(srcStreamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                srcLen = srcFs.Length;
                if (srcLen < ThumbCacheBinaryCodec.CmmmFileHeaderBytes || srcLen > uint.MaxValue)
                    return $"Source stream {streamFileName} has invalid file length ({srcLen} bytes).";

                if (srcFs.Read(fileHdr, 0, ThumbCacheBinaryCodec.CmmmFileHeaderBytes) != ThumbCacheBinaryCodec.CmmmFileHeaderBytes ||
                    !ThumbCacheStreamWalker.HasValidCmmmFileHeader(fileHdr))
                {
                    return $"Source stream {streamFileName} does not contain a valid CMMM header.";
                }

                // Deduplicate and sort by old offset for sequential read locality
                targets.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));

                using var dstFs = new FileStream(dstStreamPath, FileMode.Create, FileAccess.Write, FileShare.None, ThumbCacheBinaryCodec.CopyChunkBytes);
                dstFs.Write(fileHdr, 0, ThumbCacheBinaryCodec.CmmmFileHeaderBytes);

                int writtenBlocks = 0;
                uint lastOldOffset = 0;
                bool hasLastOldOffset = false;

                foreach (var (oldOffset, expectedHash) in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (hasLastOldOffset && oldOffset == lastOldOffset)
                        continue;

                    if (oldOffset < ThumbCacheBinaryCodec.CmmmFileHeaderBytes ||
                        (long)oldOffset + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes > srcLen)
                    {
                        continue;
                    }

                    srcFs.Position = oldOffset;
                    if (srcFs.Read(blockHdr, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes) != ThumbCacheBinaryCodec.CmmmBlockHeaderBytes ||
                        !ThumbCacheStreamWalker.HasCmmmSignature(blockHdr) ||
                        !ThumbCacheStreamWalker.HasValidCmmmBlockHeaderCrc64(blockHdr))
                    {
                        continue;
                    }

                    uint cbEntry = BitConverter.ToUInt32(blockHdr, 4);
                    ulong blockHash = BitConverter.ToUInt64(blockHdr, 8);
                    if (cbEntry < ThumbCacheBinaryCodec.CmmmBlockHeaderBytes ||
                        (long)oldOffset + cbEntry > srcLen ||
                        blockHash != expectedHash)
                    {
                        continue;
                    }

                    long newPosLong = dstFs.Position;
                    if (newPosLong + cbEntry + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes + 8 > uint.MaxValue)
                        return $"Compacted thumbcache_{streamName}.db would exceed 4 GB format limit.";

                    uint newOffset = (uint)newPosLong;
                    dstFs.Write(blockHdr, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);

                    long remaining = cbEntry - ThumbCacheBinaryCodec.CmmmBlockHeaderBytes;
                    while (remaining > 0)
                    {
                        int toRead = (int)Math.Min(copyBuf.Length, remaining);
                        int read = srcFs.Read(copyBuf, 0, toRead);
                        if (read <= 0)
                            return $"Unexpected EOF while compacting thumbcache_{streamName}.db at offset {oldOffset}.";

                        dstFs.Write(copyBuf, 0, read);
                        remaining -= read;
                    }

                    int remAlign = (int)(dstFs.Position % 8);
                    if (remAlign != 0)
                        dstFs.Write(zeroPad, 0, 8 - remAlign);

                    oldToNewOffsets[oldOffset] = newOffset;
                    lastOldOffset = oldOffset;
                    hasLastOldOffset = true;
                    writtenBlocks++;
                }

                uint firstFreeOffset = writtenBlocks == 0
                    ? (uint)ThumbCacheBinaryCodec.CmmmFileHeaderBytes
                    : (uint)dstFs.Position;
                if (writtenBlocks > 0)
                    dstFs.Write(freeTrailingHdr, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes);

                Span<byte> offsetsPatch = stackalloc byte[8];
                dstFs.Position = 16;
                BitConverter.TryWriteBytes(offsetsPatch.Slice(0, 4), (uint)ThumbCacheBinaryCodec.CmmmFileHeaderBytes);
                BitConverter.TryWriteBytes(offsetsPatch.Slice(4, 4), firstFreeOffset);
                dstFs.Write(offsetsPatch);
                dstFs.Flush();
                newLen = (uint)dstFs.Length;
            }

            try { File.SetLastWriteTimeUtc(dstStreamPath, srcLastWriteUtc); } catch { }
            return null;
        }

        public static ThumbCacheCompactResult LogicalEvictInStaging(
            string sourceDirectory,
            string stagingDirectory,
            IReadOnlySet<ulong> hashesToRemove,
            IProgress<int>? progress = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(hashesToRemove);

            if (!TryPrepareStagingIdx(sourceDirectory, stagingDirectory, out string srcIdxPath, out byte[]? idxBytes, out ThumbCacheCompactResult? errorResult) ||
                idxBytes == null)
            {
                return errorResult!;
            }

            long totalBytes = idxBytes.Length;
            int streamCount = ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length;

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

                ThumbCacheStreamWalker.ForEachImmmSlot(idxBytes, slot =>
                {
                    if (!slot.IsOccupied)
                    {
                        ThumbCacheStreamWalker.ClearSlotOffsets(idxBytes, slot.SlotBase, streamCount);
                        return;
                    }

                    if (hashesToRemove.Contains(slot.Hash))
                    {
                        removedSlotsCount++;
                        for (int s = 0; s < streamCount; s++)
                        {
                            uint off = BitConverter.ToUInt32(idxBytes, slot.SlotBase + 16 + s * 4);
                            if (off != uint.MaxValue && off >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes)
                                offsetsToFreeByStream[s].Add((off, slot.Hash));
                        }

                        ThumbCacheStreamWalker.WriteTombstoneSlot(idxBytes, slot.SlotBase, streamCount);
                        return;
                    }

                    survivingSlotsCount++;
                    usedSlots++;
                    for (int s = 0; s < streamCount; s++)
                    {
                        uint off = BitConverter.ToUInt32(idxBytes, slot.SlotBase + 16 + s * 4);
                        if (off != uint.MaxValue && off >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes)
                            streamCounts[s]++;
                    }
                }, cancellationToken);

                for (int s = 0; s < streamCount; s++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string streamFileName = $"thumbcache_{ThumbCacheBinaryCodec.ThumbCacheStreamNames[s]}.db";
                    string srcStreamPath = Path.Combine(sourceDirectory, streamFileName);
                    string dstStreamPath = Path.Combine(stagingDirectory, streamFileName);

                    if (!File.Exists(srcStreamPath) || PathSecurity.IsReparsePoint(srcStreamPath))
                        continue;

                    PathSecurity.EnsureSafeFileForRead(srcStreamPath);
                    PathSecurity.EnsureSafeFileForWrite(dstStreamPath);

                    bool streamZeroedAny = false;
                    DateTime lw = File.GetLastWriteTimeUtc(srcStreamPath);
                    using (var srcFs = new FileStream(srcStreamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, ThumbCacheBinaryCodec.CopyChunkBytes, FileOptions.SequentialScan))
                    using (var dstFs = new FileStream(dstStreamPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, ThumbCacheBinaryCodec.CopyChunkBytes))
                    {
                        srcFs.CopyTo(dstFs, ThumbCacheBinaryCodec.CopyChunkBytes);
                        totalBytes += dstFs.Length;

                        if (offsetsToFreeByStream[s].Count > 0 && dstFs.Length >= ThumbCacheBinaryCodec.CmmmFileHeaderBytes)
                        {
                            byte[] hdr56 = new byte[ThumbCacheBinaryCodec.CmmmBlockHeaderBytes];
                            foreach (var (off, expectedHash) in offsetsToFreeByStream[s])
                            {
                                if ((long)off + ThumbCacheBinaryCodec.CmmmBlockHeaderBytes > dstFs.Length)
                                    continue;

                                dstFs.Position = off;
                                if (dstFs.Read(hdr56, 0, ThumbCacheBinaryCodec.CmmmBlockHeaderBytes) == ThumbCacheBinaryCodec.CmmmBlockHeaderBytes &&
                                    ThumbCacheStreamWalker.HasCmmmSignature(hdr56) &&
                                    BitConverter.ToUInt32(hdr56, 4) >= ThumbCacheBinaryCodec.CmmmBlockHeaderBytes &&
                                    BitConverter.ToUInt64(hdr56, 8) == expectedHash)
                                {
                                    ThumbCacheStreamWalker.ZeroBlockHeaderAndWriteCrc64(dstFs, off, hdr56);
                                    streamZeroedAny = true;
                                }
                            }
                        }

                        dstFs.Flush();
                    }

                    if (streamZeroedAny)
                        modifiedFiles.Add(streamFileName);

                    try { File.SetLastWriteTimeUtc(dstStreamPath, lw); } catch { }
                    progress?.Report(Math.Clamp(((s + 1) * 80) / streamCount, 5, 80));
                }

                BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), usedSlots);
                for (int s = 0; s < streamCount; s++)
                {
                    string dstStreamPath = Path.Combine(stagingDirectory, $"thumbcache_{ThumbCacheBinaryCodec.ThumbCacheStreamNames[s]}.db");
                    if (File.Exists(dstStreamPath))
                        BitConverter.TryWriteBytes(idxBytes.AsSpan(84 + s * 4, 4), streamCounts[s]);
                }

                WriteStagedIdxFile(srcIdxPath, stagingDirectory, idxBytes, modifiedFiles);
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

        private static bool TryPrepareStagingIdx(
            string sourceDirectory,
            string stagingDirectory,
            out string srcIdxPath,
            out byte[]? idxBytes,
            out ThumbCacheCompactResult? errorResult)
        {
            srcIdxPath = string.Empty;
            idxBytes = null;
            errorResult = null;

            if (!ValidateDirectoriesForStaging(sourceDirectory, stagingDirectory, out string validationError))
            {
                errorResult = new ThumbCacheCompactResult { Ok = false, FailureReason = validationError };
                return false;
            }

            srcIdxPath = Path.Combine(sourceDirectory, "thumbcache_idx.db");
            if (!ThumbCacheStreamWalker.TryReadValidatedIdxBytes(srcIdxPath, out idxBytes, out string idxError) || idxBytes == null)
            {
                errorResult = new ThumbCacheCompactResult { Ok = false, FailureReason = idxError };
                return false;
            }

            return true;
        }

        private static void WriteStagedIdxFile(
            string srcIdxPath,
            string stagingDirectory,
            byte[] idxBytes,
            List<string> modifiedFiles)
        {
            string dstIdxPath = Path.Combine(stagingDirectory, "thumbcache_idx.db");
            PathSecurity.EnsureSafeFileForWrite(dstIdxPath);
            DateTime idxLastWriteUtc = File.GetLastWriteTimeUtc(srcIdxPath);

            using (var dstIdxFs = new FileStream(dstIdxPath, FileMode.Create, FileAccess.Write, FileShare.None, ThumbCacheBinaryCodec.CopyChunkBytes))
            {
                dstIdxFs.Write(idxBytes, 0, idxBytes.Length);
                dstIdxFs.Flush();
            }
            try { File.SetLastWriteTimeUtc(dstIdxPath, idxLastWriteUtc); } catch { }
            modifiedFiles.Add("thumbcache_idx.db");
        }

        private static void MergeSanitizerModifiedFiles(string stagingDirectory, List<string> modifiedFiles)
        {
            if (!ThumbCacheSanitizer.SanitizeThumbCacheDirectory(stagingDirectory, out HashSet<string> sanitizedFiles) || sanitizedFiles.Count == 0)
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
    }
}
