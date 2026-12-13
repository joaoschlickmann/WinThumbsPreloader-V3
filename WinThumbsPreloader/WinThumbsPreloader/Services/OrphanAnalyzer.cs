#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Executes the two-pass fail-closed 4-tier orphan thumbnail analysis against Explorer's
    /// binary cache index, SQLite catalog, volume snapshots, and live file metadata probes.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class OrphanAnalyzer
    {
        private readonly string _explorerCacheDirectory;
        private readonly ThumbnailCatalogStore _store;
        private readonly IVolumeIdentityProvider _volumeProvider;
        private readonly IFileMetadataProbe _fileProbe;

        public OrphanAnalyzer(
            string explorerCacheDirectory,
            ThumbnailCatalogStore store,
            IVolumeIdentityProvider volumeProvider,
            IFileMetadataProbe fileProbe)
        {
            _explorerCacheDirectory = explorerCacheDirectory;
            _store = store;
            _volumeProvider = volumeProvider;
            _fileProbe = fileProbe;
        }

        internal OrphanAnalysisReport Analyze(
            IProgress<(int Pct, string Phase)>? progress,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((5, "Inspecting Explorer thumbcache index..."));

            ThumbCacheInventory inv = ThumbCacheBinaryCodec.InspectDirectory(_explorerCacheDirectory, cancellationToken);
            if (!inv.Valid)
            {
                return new OrphanAnalysisReport
                {
                    Valid = false,
                    FailureReason = inv.FailureReason,
                    AnalyzedAtUtcTicks = DateTime.UtcNow.Ticks,
                    CatalogStats = SafeReadCatalogStats()
                };
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((20, "Checking mounted and offline volumes..."));

            IReadOnlyList<VolumeDescriptor> liveVolumes = _volumeProvider.GetVolumesSnapshot(cancellationToken);
            IReadOnlyList<CatalogVolumeRecord> catalogVolumes = _store.GetAllVolumes();
            IReadOnlyList<ProtectedVolumeHint> offlineHints = _volumeProvider.GetProtectedOfflineHints(liveVolumes, cancellationToken);

            var liveById = liveVolumes.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
            var catalogVolById = catalogVolumes.ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
            var allVolumeIds = new HashSet<string>(liveById.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (string id in catalogVolById.Keys) allVolumeIds.Add(id);

            ulong[] activeHashes = inv.ActiveEntries.Select(e => e.Hash).Distinct().ToArray();
            progress?.Report((35, $"Matching {activeHashes.Length} active thumbnails against catalog..."));
            Dictionary<ulong, List<CatalogEntryRecord>> entriesByHash = _store.GetEntriesForHashes(activeHashes, cancellationToken);

            var promotedFailClosedVolumes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var probeCache = new Dictionary<(string VolumeId, string RelPath, bool ExpectDir, bool NeedLiveId), FileProbeResult>();

            ProbeCatalogedEntries(entriesByHash, liveById, catalogVolById, promotedFailClosedVolumes, probeCache, progress, cancellationToken);

            progress?.Report((80, "Classifying orphans and calculating reclaimable bytes..."));

            var classification = ClassifyActiveSlots(inv, entriesByHash, liveById, catalogVolById, promotedFailClosedVolumes, probeCache, cancellationToken);
            long totalSlackBytes = 0;
            List<OrphanBucketSummary> bucketSummaries = BuildBucketSummaries(inv, classification, ref totalSlackBytes);
            List<OrphanVolumeSummary> volumeSummaries = BuildVolumeSummaries(
                allVolumeIds, liveById, catalogVolById, promotedFailClosedVolumes,
                classification.CatalogCountPerVol, classification.ProtectedSlotsPerVol, classification.OrphanSlotsPerVol);

            progress?.Report((100, "Analysis complete"));

            return new OrphanAnalysisReport
            {
                Valid = true,
                AnalyzedAtUtcTicks = DateTime.UtcNow.Ticks,
                TotalCacheBytes = inv.TotalCacheBytes,
                ActiveEntriesCount = inv.ActiveEntriesCount,
                AliveCount = classification.AliveCount,
                AliveBytes = classification.AliveBytes,
                ProtectedOfflineCount = classification.ProtectedCount,
                ProtectedOfflineBytes = classification.ProtectedBytes,
                ConfirmedOrphanCount = classification.OrphanCount,
                ConfirmedOrphanBytes = classification.OrphanBytes,
                UnattributedLegacyCount = classification.LegacyCount,
                UnattributedLegacyBytes = classification.LegacyBytes,
                InternalSlackBytes = totalSlackBytes,
                CatalogStats = SafeReadCatalogStats(),
                Buckets = bucketSummaries,
                Volumes = volumeSummaries,
                OfflineHints = offlineHints,
                ConfirmedOrphanHashes = classification.OrphanHashes,
                UnattributedLegacyHashes = classification.LegacyHashes,
                ProtectedOfflineHashes = classification.ProtectedHashes
            };
        }

        private void ProbeCatalogedEntries(
            Dictionary<ulong, List<CatalogEntryRecord>> entriesByHash,
            Dictionary<string, VolumeDescriptor> liveById,
            Dictionary<string, CatalogVolumeRecord> catalogVolById,
            Dictionary<string, string> promotedFailClosedVolumes,
            Dictionary<(string VolumeId, string RelPath, bool ExpectDir, bool NeedLiveId), FileProbeResult> probeCache,
            IProgress<(int Pct, string Phase)>? progress,
            CancellationToken cancellationToken)
        {
            var candidateOrphanVolumes = new Dictionary<string, VolumeDescriptor>(StringComparer.OrdinalIgnoreCase);
            var lastRevalidateTickByVol = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

            bool RevalidateVolumeIfNeeded(VolumeDescriptor vol, bool forceImmediate)
            {
                long nowTick = Environment.TickCount64;
                if (!forceImmediate &&
                    lastRevalidateTickByVol.TryGetValue(vol.VolumeId, out long prevTick) &&
                    (nowTick - prevTick) < 250)
                {
                    return true;
                }

                lastRevalidateTickByVol[vol.VolumeId] = nowTick;
                return _volumeProvider.IsVolumeStillMountedAndMatching(vol);
            }

            // Pass 1: Probe every cataloged candidate residing on currently online, non-pinned volumes.
            // Any transient error or volume identity/mount loss promotes that entire volume to ProtectedOffline (fail-closed).
            int hashIdx = 0;
            int totalHashCount = Math.Max(1, entriesByHash.Count);

            using (IFileMetadataProbeSession probeSession = _fileProbe.BeginSession())
            {
                foreach (var kvp in entriesByHash)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hashIdx++;
                    if (hashIdx % 250 == 0)
                        progress?.Report((Math.Clamp(35 + (hashIdx * 40) / totalHashCount, 35, 75), "Verifying cataloged files..."));

                    foreach (CatalogEntryRecord entry in kvp.Value)
                    {
                        if (promotedFailClosedVolumes.ContainsKey(entry.VolumeId))
                            continue;

                        catalogVolById.TryGetValue(entry.VolumeId, out CatalogVolumeRecord? catVol);
                        liveById.TryGetValue(entry.VolumeId, out VolumeDescriptor? liveVol);
                        if ((catVol != null && catVol.IsPinned) || liveVol == null || liveVol.Status != VolumeProbeStatus.Online)
                            continue;

                        string? fullPath = _volumeProvider.ResolveRelativePathOnMountedVolume(liveVol, entry.RelativePath);
                        if (fullPath == null)
                        {
                            promotedFailClosedVolumes[entry.VolumeId] = "Unable to safely map path onto mounted volume.";
                            continue;
                        }

                        FileProbeResult basicProbe = GetOrProbeCached(probeCache, probeSession, entry, fullPath, computeLiveCacheId: false);
                        if (basicProbe.Outcome == FileProbeOutcome.TransientError)
                        {
                            promotedFailClosedVolumes[entry.VolumeId] =
                                $"Fail-closed after error {basicProbe.Win32Error}: {FormatErrorDescription(basicProbe.Win32Error)}";
                            continue;
                        }

                        if (basicProbe.Outcome == FileProbeOutcome.NotFound)
                        {
                            candidateOrphanVolumes[entry.VolumeId] = liveVol;
                            if ((basicProbe.Win32Error == 2 || basicProbe.Win32Error == 3) &&
                                !RevalidateVolumeIfNeeded(liveVol, forceImmediate: basicProbe.Win32Error == 3))
                            {
                                promotedFailClosedVolumes[entry.VolumeId] =
                                    "Volume disconnected or changed identity during analysis; promoted fail-closed.";
                            }
                            continue;
                        }

                        // If file still exists and LastWriteTimeUtc changed since cataloged, query live PKEY_ThumbnailCacheId
                        if (basicProbe.Outcome == FileProbeOutcome.Exists && basicProbe.LastWriteUtcTicks != entry.LastWriteUtcTicks)
                        {
                            FileProbeResult liveIdProbe = GetOrProbeCached(probeCache, probeSession, entry, fullPath, computeLiveCacheId: true);
                            if (liveIdProbe.Outcome == FileProbeOutcome.TransientError)
                            {
                                promotedFailClosedVolumes[entry.VolumeId] =
                                    $"Fail-closed after property read error {liveIdProbe.Win32Error}.";
                            }
                            else if (liveIdProbe.Outcome == FileProbeOutcome.NotFound)
                            {
                                candidateOrphanVolumes[entry.VolumeId] = liveVol;
                                if (!RevalidateVolumeIfNeeded(liveVol, forceImmediate: true))
                                {
                                    promotedFailClosedVolumes[entry.VolumeId] =
                                        "Volume disconnected or changed identity during property verification; promoted fail-closed.";
                                }
                            }
                            else if (liveIdProbe.Outcome == FileProbeOutcome.Exists &&
                                     liveIdProbe.LiveCacheId.HasValue &&
                                     liveIdProbe.LiveCacheId.Value != 0 &&
                                     liveIdProbe.LiveCacheId.Value != kvp.Key)
                            {
                                candidateOrphanVolumes[entry.VolumeId] = liveVol;
                            }
                        }
                    }
                }
            }

            // Final end-of-Pass-1 identity check for every online volume that accumulated orphan candidates
            foreach (var candidateKvp in candidateOrphanVolumes)
            {
                if (!promotedFailClosedVolumes.ContainsKey(candidateKvp.Key) &&
                    !_volumeProvider.IsVolumeStillMountedAndMatching(candidateKvp.Value))
                {
                    promotedFailClosedVolumes[candidateKvp.Key] =
                        "Volume disconnected or changed identity before classification completed; promoted fail-closed.";
                }
            }
        }

        private static FileProbeResult GetOrProbeCached(
            Dictionary<(string VolumeId, string RelPath, bool ExpectDir, bool NeedLiveId), FileProbeResult> probeCache,
            IFileMetadataProbeSession probeSession,
            CatalogEntryRecord entry,
            string fullPath,
            bool computeLiveCacheId)
        {
            var key = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, computeLiveCacheId);
            if (!probeCache.TryGetValue(key, out FileProbeResult? result))
            {
                result = probeSession.Probe(fullPath, entry.IsDirectory, computeLiveCacheId);
                probeCache[key] = result;
            }
            return result;
        }

        private sealed class SlotClassificationState
        {
            public readonly int StreamCount = ThumbCacheBinaryCodec.ThumbCacheStreamNames.Length;
            public readonly long[] BucketAlive;
            public readonly long[] BucketProtected;
            public readonly long[] BucketOrphan;
            public readonly long[] BucketLegacy;
            public readonly HashSet<ulong> ProtectedHashes = new();
            public readonly HashSet<ulong> OrphanHashes = new();
            public readonly HashSet<ulong> LegacyHashes = new();
            public readonly Dictionary<string, int> CatalogCountPerVol = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> ProtectedSlotsPerVol = new(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, int> OrphanSlotsPerVol = new(StringComparer.OrdinalIgnoreCase);

            public int AliveCount, ProtectedCount, OrphanCount, LegacyCount;
            public long AliveBytes, ProtectedBytes, OrphanBytes, LegacyBytes;

            public SlotClassificationState()
            {
                BucketAlive = new long[StreamCount];
                BucketProtected = new long[StreamCount];
                BucketOrphan = new long[StreamCount];
                BucketLegacy = new long[StreamCount];
            }
        }

        private static SlotClassificationState ClassifyActiveSlots(
            ThumbCacheInventory inv,
            Dictionary<ulong, List<CatalogEntryRecord>> entriesByHash,
            Dictionary<string, VolumeDescriptor> liveById,
            Dictionary<string, CatalogVolumeRecord> catalogVolById,
            Dictionary<string, string> promotedFailClosedVolumes,
            Dictionary<(string VolumeId, string RelPath, bool ExpectDir, bool NeedLiveId), FileProbeResult> probeCache,
            CancellationToken cancellationToken)
        {
            var state = new SlotClassificationState();

            foreach (var list in entriesByHash.Values)
            {
                foreach (var entry in list)
                    state.CatalogCountPerVol[entry.VolumeId] = state.CatalogCountPerVol.GetValueOrDefault(entry.VolumeId) + 1;
            }

            // Pass 2: Deterministic 4-tier classification of every active slot in thumbcache_idx.db
            foreach (ThumbCacheIndexSlotEntry slot in inv.ActiveEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long slotBytes = slot.TotalBlockBytes;

                if (!entriesByHash.TryGetValue(slot.Hash, out List<CatalogEntryRecord>? entryList) || entryList.Count == 0)
                {
                    state.LegacyCount++;
                    state.LegacyBytes += slotBytes;
                    state.LegacyHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(state.BucketLegacy, slot);
                    continue;
                }

                bool hasAlive = false;
                bool hasProtected = false;
                foreach (CatalogEntryRecord entry in entryList)
                {
                    catalogVolById.TryGetValue(entry.VolumeId, out CatalogVolumeRecord? catVol);
                    liveById.TryGetValue(entry.VolumeId, out VolumeDescriptor? liveVol);

                    if ((catVol != null && catVol.IsPinned) ||
                        liveVol == null ||
                        liveVol.Status != VolumeProbeStatus.Online ||
                        promotedFailClosedVolumes.ContainsKey(entry.VolumeId))
                    {
                        hasProtected = true;
                        continue;
                    }

                    var basicKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, false);
                    if (!probeCache.TryGetValue(basicKey, out FileProbeResult? basicProbe) ||
                        basicProbe.Outcome == FileProbeOutcome.TransientError)
                    {
                        hasProtected = true;
                        continue;
                    }

                    if (basicProbe.Outcome == FileProbeOutcome.NotFound)
                        continue; // Candidate missing on online verified volume

                    if (basicProbe.LastWriteUtcTicks == entry.LastWriteUtcTicks)
                    {
                        hasAlive = true;
                        break;
                    }

                    var liveIdKey = (entry.VolumeId, entry.RelativePath, entry.IsDirectory, true);
                    if (probeCache.TryGetValue(liveIdKey, out FileProbeResult? liveIdProbe))
                    {
                        if (liveIdProbe.Outcome == FileProbeOutcome.TransientError)
                        {
                            hasProtected = true;
                        }
                        else if (liveIdProbe.Outcome == FileProbeOutcome.Exists &&
                                 (!liveIdProbe.LiveCacheId.HasValue || liveIdProbe.LiveCacheId.Value == 0 || liveIdProbe.LiveCacheId.Value == slot.Hash))
                        {
                            // Inconclusive property read fails closed (keep alive); matching hash means still alive
                            hasAlive = true;
                            break;
                        }
                    }
                    else
                    {
                        hasAlive = true;
                        break;
                    }
                }

                if (hasAlive)
                {
                    state.AliveCount++;
                    state.AliveBytes += slotBytes;
                    AddSlotBytesToBucket(state.BucketAlive, slot);
                }
                else if (hasProtected)
                {
                    state.ProtectedCount++;
                    state.ProtectedBytes += slotBytes;
                    state.ProtectedHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(state.BucketProtected, slot);
                    IncrementDistinctVolumeSlotCounts(entryList, state.ProtectedSlotsPerVol);
                }
                else
                {
                    state.OrphanCount++;
                    state.OrphanBytes += slotBytes;
                    state.OrphanHashes.Add(slot.Hash);
                    AddSlotBytesToBucket(state.BucketOrphan, slot);
                    IncrementDistinctVolumeSlotCounts(entryList, state.OrphanSlotsPerVol);
                }
            }

            return state;
        }

        private static void IncrementDistinctVolumeSlotCounts(
            List<CatalogEntryRecord> entryList,
            Dictionary<string, int> countsByVolume)
        {
            foreach (string volId in entryList.Select(e => e.VolumeId).Distinct(StringComparer.OrdinalIgnoreCase))
                countsByVolume[volId] = countsByVolume.GetValueOrDefault(volId) + 1;
        }

        private static List<OrphanBucketSummary> BuildBucketSummaries(
            ThumbCacheInventory inv,
            SlotClassificationState state,
            ref long totalSlackBytes)
        {
            var summaries = new List<OrphanBucketSummary>(inv.Streams.Count);
            for (int s = 0; s < inv.Streams.Count && s < state.StreamCount; s++)
            {
                ThumbCacheStreamInventory st = inv.Streams[s];
                long slack = st.Exists ? st.ReclaimableSlackBytes : 0;
                totalSlackBytes += slack;

                summaries.Add(new OrphanBucketSummary
                {
                    Bucket = st.Name,
                    FileBytes = st.FileBytes,
                    AliveBytes = state.BucketAlive[s],
                    ProtectedOfflineBytes = state.BucketProtected[s],
                    ConfirmedOrphanBytes = state.BucketOrphan[s],
                    UnattributedLegacyBytes = state.BucketLegacy[s],
                    SlackBytes = slack
                });
            }
            return summaries;
        }

        private static List<OrphanVolumeSummary> BuildVolumeSummaries(
            HashSet<string> allVolumeIds,
            Dictionary<string, VolumeDescriptor> liveById,
            Dictionary<string, CatalogVolumeRecord> catalogVolById,
            Dictionary<string, string> promotedFailClosedVolumes,
            Dictionary<string, int> catalogCountPerVol,
            Dictionary<string, int> protectedSlotsPerVol,
            Dictionary<string, int> orphanSlotsPerVol)
        {
            var volumeSummaries = new List<OrphanVolumeSummary>(allVolumeIds.Count);
            foreach (string volId in allVolumeIds.OrderBy(v => v, StringComparer.OrdinalIgnoreCase))
            {
                liveById.TryGetValue(volId, out VolumeDescriptor? liveVol);
                catalogVolById.TryGetValue(volId, out CatalogVolumeRecord? catVol);
                promotedFailClosedVolumes.TryGetValue(volId, out string? failClosedReason);

                bool isPinned = catVol?.IsPinned ?? false;
                bool promoted = failClosedReason != null;
                VolumeKind kind = liveVol?.Kind ?? catVol?.Kind ?? VolumeKind.Unknown;
                VolumeProbeStatus status = promoted
                    ? VolumeProbeStatus.OfflineError
                    : (liveVol?.Status ?? VolumeProbeStatus.OfflineDisconnected);

                string displayName = liveVol?.UncRoot
                    ?? catVol?.UncRoot
                    ?? liveVol?.Label
                    ?? catVol?.Label
                    ?? (liveVol?.DriveLetter != null ? $"{liveVol.DriveLetter} ({liveVol.VolumeGuid})" : null)
                    ?? (catVol?.LastMountLetter != null ? $"{catVol.LastMountLetter} (last seen)" : null)
                    ?? volId;

                string? protReason = isPinned
                    ? "Pinned (Always Protected)"
                    : (failClosedReason ?? (status != VolumeProbeStatus.Online ? (liveVol?.ErrorReason ?? "Disconnected / Offline") : null));

                volumeSummaries.Add(new OrphanVolumeSummary
                {
                    VolumeId = volId,
                    DisplayName = displayName,
                    Kind = kind,
                    Status = status,
                    IsPinned = isPinned,
                    PromotedFailClosed = promoted,
                    DriveLetter = liveVol?.DriveLetter ?? catVol?.LastMountLetter,
                    UncRoot = liveVol?.UncRoot ?? catVol?.UncRoot,
                    CatalogedEntriesCount = catalogCountPerVol.GetValueOrDefault(volId),
                    ProtectedSlotsCount = protectedSlotsPerVol.GetValueOrDefault(volId),
                    OrphanSlotsCount = orphanSlotsPerVol.GetValueOrDefault(volId),
                    ProtectionReason = protReason
                });
            }
            return volumeSummaries;
        }

        internal static OrphanAnalysisReport? UpdateAnalysisVolumePinState(
            OrphanAnalysisReport? analysis,
            string volumeId,
            bool pinned)
        {
            if (analysis == null || analysis.Volumes.Count == 0)
                return analysis;

            bool matched = false;
            var updatedVolumes = new List<OrphanVolumeSummary>(analysis.Volumes.Count);
            foreach (OrphanVolumeSummary vol in analysis.Volumes)
            {
                if (string.Equals(vol.VolumeId, volumeId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    string? nextReason = pinned
                        ? "Pinned (Always Protected)"
                        : (vol.Status == VolumeProbeStatus.Online && !vol.PromotedFailClosed
                            ? null
                            : (string.Equals(vol.ProtectionReason, "Pinned (Always Protected)", StringComparison.OrdinalIgnoreCase)
                                ? "Disconnected / Offline"
                                : vol.ProtectionReason));

                    updatedVolumes.Add(vol with { IsPinned = pinned, ProtectionReason = nextReason });
                }
                else
                {
                    updatedVolumes.Add(vol);
                }
            }

            return matched ? analysis with { Volumes = updatedVolumes } : analysis;
        }

        private CatalogStatsSnapshot SafeReadCatalogStats()
        {
            try { return _store.GetCatalogStats(); }
            catch { return new CatalogStatsSnapshot { DatabasePath = _store.DatabasePath }; }
        }

        private static void AddSlotBytesToBucket(long[] bucketTotals, ThumbCacheIndexSlotEntry slot)
        {
            int count = Math.Min(bucketTotals.Length, slot.StreamBlockSizes.Length);
            for (int s = 0; s < count; s++)
                bucketTotals[s] += slot.StreamBlockSizes[s];
        }

        private static string FormatErrorDescription(int code)
        {
            if ((code & unchecked((int)0x80000000)) != 0)
                return Marshal.GetExceptionForHR(code)?.Message ?? $"HRESULT 0x{code:X8}";
            return new Win32Exception(code).Message;
        }
    }
}
