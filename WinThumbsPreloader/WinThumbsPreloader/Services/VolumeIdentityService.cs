#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Resolves stable hardware/network volume identities (<c>VolumeGuid</c>, volume serial numbers,
    /// storage bus types via <c>IOCTL_STORAGE_QUERY_PROPERTY</c>, and canonical UNC roots) and performs
    /// fail-closed reachability probes so disconnected removable/USB drives and offline network shares
    /// are strictly protected.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class VolumeIdentityService : IVolumeIdentityProvider
    {
        public const int DefaultNetworkProbeTimeoutMs = 2000;

        // STORAGE_BUS_TYPE values from Windows SDK winioctl.h
        internal const int BusTypeUnknown = VolumeNativeMethods.BusTypeUnknown;
        internal const int BusType1394 = VolumeNativeMethods.BusType1394;
        internal const int BusTypeUsb = VolumeNativeMethods.BusTypeUsb;
        internal const int BusTypeSd = VolumeNativeMethods.BusTypeSd;
        internal const int BusTypeMmc = VolumeNativeMethods.BusTypeMmc;

        private readonly NetworkShareProber _shareProber;

        public VolumeIdentityService(
            int networkProbeTimeoutMs = DefaultNetworkProbeTimeoutMs,
            string? presetsFilePathOverride = null)
            : this(networkProbeTimeoutMs, presetsFilePathOverride, null, null)
        {
        }

        internal VolumeIdentityService(
            int networkProbeTimeoutMs,
            string? presetsFilePathOverride,
            Func<string, int, (bool Success, int Win32Error)>? pathReachabilityProbe,
            Func<string, (bool Success, string? UncPath)>? mappedDriveUncResolver)
        {
            int clampedTimeoutMs = Math.Clamp(networkProbeTimeoutMs, 100, 15000);
            _shareProber = new NetworkShareProber(
                clampedTimeoutMs,
                presetsFilePathOverride,
                pathReachabilityProbe,
                mappedDriveUncResolver);
        }

        public static bool IsExternalBusType(int busType) =>
            VolumeNativeMethods.IsExternalBusType(busType);

        internal static bool IsLikelyVirtualOrCloudVolume(
            string? dosDeviceTarget,
            bool hasPhysicalStorageBus,
            string? fileSystem,
            string? label,
            uint? volumeSerialNumber)
        {
            _ = fileSystem;

            if (volumeSerialNumber == 0x19831116u)
                return true;

            if (!string.IsNullOrWhiteSpace(label) &&
                label.Contains("Google Drive", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(dosDeviceTarget))
            {
                string trimmed = dosDeviceTarget.Trim();
                if (trimmed.StartsWith(@"\??\", StringComparison.OrdinalIgnoreCase))
                    return true;

                string[] virtualDriverTokens =
                [
                    @"\Dokan",
                    @"\WinFsp",
                    @"\CbFs",
                    @"\GoogleDrive",
                    @"\Cloud",
                    @"\pCloud",
                    @"\rclone",
                    @"\FUSE",
                    @"\Box",
                    @"\Dropbox"
                ];

                foreach (string token in virtualDriverTokens)
                {
                    if (trimmed.Contains(token, StringComparison.OrdinalIgnoreCase))
                        return true;
                }

                if (!hasPhysicalStorageBus &&
                    !trimmed.StartsWith(@"\Device\Harddisk", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith(@"\Device\CdRom", StringComparison.OrdinalIgnoreCase) &&
                    !trimmed.StartsWith(@"\Device\Floppy", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool TryParseStorageDeviceDescriptor(
            ReadOnlySpan<byte> descriptor,
            out bool removableMedia,
            out int busType) =>
            VolumeNativeMethods.TryParseStorageDeviceDescriptor(descriptor, out removableMedia, out busType);

        public static bool TryQueryStorageDeviceBus(
            string volumeOrDriveDevicePath,
            out bool removableMedia,
            out int busType) =>
            VolumeNativeMethods.TryQueryStorageDeviceBus(volumeOrDriveDevicePath, out removableMedia, out busType);

        public static bool TryNormalizeUncRoot(string? rawPath, [NotNullWhen(true)] out string? uncRoot) =>
            NetworkShareProber.TryNormalizeUncRoot(rawPath, out uncRoot);

        public static string BuildVolumeIdForLocalGuid(string volumeGuid) =>
            "vol:" + VolumeNativeMethods.EnsureTrailingBackslash(volumeGuid.Trim().ToUpperInvariant());

        public static string BuildVolumeIdForUncRoot(string uncRoot) =>
            NetworkShareProber.BuildVolumeIdForUncRoot(uncRoot);

        internal static bool IsWNetEnumerationRangeSafe(uint count, int structSize, uint bufferSize) =>
            VolumeNativeMethods.IsWNetEnumerationRangeSafe(count, structSize, bufferSize);

        public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
        {
            var volumes = new List<VolumeDescriptor>();
            var seenVolumeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            EnumerateMountedLocalVolumes(volumes, seenVolumeIds, cancellationToken);
            _shareProber.EnumerateNetworkAndMappedVolumes(volumes, seenVolumeIds, cancellationToken);

            return volumes;
        }

        private static void EnumerateMountedLocalVolumes(
            List<VolumeDescriptor> target,
            HashSet<string> seenVolumeIds,
            CancellationToken cancellationToken)
        {
            VolumeNativeMethods.EnumerateLocalVolumeGuids(cancellationToken, volumeGuid =>
            {
                string[] mountPoints = VolumeNativeMethods.GetVolumeMountPoints(volumeGuid);

                uint driveType = VolumeNativeMethods.ResolveDriveType(volumeGuid, mountPoints);
                if (driveType == VolumeNativeMethods.DRIVE_REMOTE)
                    return;

                string? primaryMountRoot = SelectPrimaryMountRoot(mountPoints);
                string? driveLetter = VolumeNativeMethods.ExtractDriveLetterColon(primaryMountRoot);
                string devicePathForBus = !string.IsNullOrEmpty(driveLetter)
                    ? @"\\.\" + driveLetter
                    : volumeGuid.TrimEnd('\\');

                bool hasBusInfo = VolumeNativeMethods.TryQueryStorageDeviceBus(devicePathForBus, out bool removableMedia, out int busType);

                VolumeKind kind = ClassifyLocalVolumeKind(driveType, removableMedia, busType);
                bool hasVolumeInfo = VolumeNativeMethods.TryGetVolumeMetadata(
                    volumeGuid,
                    out string? label,
                    out uint? serial,
                    out string? fileSystem,
                    out int win32Err);
                string? dosTarget = VolumeNativeMethods.TryQueryDosDeviceTarget(driveLetter);
                bool isVirtualOrCloud = IsLikelyVirtualOrCloudVolume(dosTarget, hasBusInfo, fileSystem, label, serial);

                VolumeProbeStatus status = VolumeProbeStatus.Online;
                string? errorReason = null;

                if (string.IsNullOrEmpty(primaryMountRoot))
                {
                    status = VolumeProbeStatus.OfflineDisconnected;
                    errorReason = "Volume is not currently assigned a mount path.";
                }
                else if (!hasVolumeInfo)
                {
                    status = kind == VolumeKind.Optical || win32Err == 21
                        ? VolumeProbeStatus.OfflineDisconnected
                        : VolumeProbeStatus.OfflineError;
                    errorReason = new Win32Exception(win32Err).Message;
                }

                string volumeId = BuildVolumeIdForLocalGuid(volumeGuid);
                if (seenVolumeIds.Add(volumeId))
                {
                    target.Add(new VolumeDescriptor
                    {
                        VolumeId = volumeId,
                        Kind = kind,
                        Status = status,
                        VolumeGuid = volumeGuid,
                        VolumeSerialNumber = serial,
                        CurrentMountRoot = primaryMountRoot,
                        DriveLetter = driveLetter,
                        Label = label,
                        FileSystem = fileSystem,
                        StorageBusType = hasBusInfo ? busType : -1,
                        RemovableMedia = removableMedia,
                        IsVirtualOrCloudDrive = isVirtualOrCloud,
                        ErrorReason = errorReason
                    });
                }
            });
        }

        public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return null;

            string candidate = Environment.ExpandEnvironmentVariables(fullPath.Trim().Trim('"')).Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
                candidate += "\\";

            // Perform purely lexical normalization first so offline UNC paths never block on synchronous SMB timeouts.
            string normalized;
            try
            {
                normalized = Path.IsPathRooted(candidate) ? Path.GetFullPath(candidate) : candidate;
            }
            catch
            {
                normalized = candidate;
            }

            IReadOnlyList<VolumeDescriptor> volumes = snapshot ?? GetVolumesSnapshot();

            // 1. Direct UNC path
            ResolvedVolumePath? uncResolved = _shareProber.TryResolveUncPath(normalized, volumes);
            if (uncResolved != null)
                return uncResolved;

            // 2. Drive-rooted or NTFS-mounted local path
            if (normalized.Length >= 2 && normalized[1] == ':' && char.IsLetter(normalized[0]))
                return ResolveDriveRootedPath(normalized, volumes);

            return null;
        }

        private ResolvedVolumePath ResolveDriveRootedPath(string normalized, IReadOnlyList<VolumeDescriptor> volumes)
        {
            string driveLetter = $"{char.ToUpperInvariant(normalized[0])}:";
            string driveRoot = $"{driveLetter}\\";

            // Fast-path: when drive X:\ matches an online local volume in snapshot with no nested mount points under X:\,
            // resolve directly from snapshot without per-file Win32/WNet/Registry calls.
            bool hasNestedMountPoint = false;
            VolumeDescriptor? fastDriveMatch = null;
            foreach (VolumeDescriptor v in volumes)
            {
                if (v.Status != VolumeProbeStatus.Online || string.IsNullOrEmpty(v.CurrentMountRoot))
                    continue;

                string candidateMountRoot = VolumeNativeMethods.EnsureTrailingBackslash(v.CurrentMountRoot);
                if (candidateMountRoot.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase))
                {
                    if (candidateMountRoot.Length > driveRoot.Length)
                    {
                        hasNestedMountPoint = true;
                        break;
                    }

                    if (v.Kind != VolumeKind.NetworkShare && fastDriveMatch == null)
                        fastDriveMatch = v;
                }
            }

            if (!hasNestedMountPoint && fastDriveMatch != null)
            {
                return new ResolvedVolumePath
                {
                    Volume = fastDriveMatch,
                    RelativePath = VolumeNativeMethods.ExtractRelativePath(normalized, driveRoot),
                    FullPath = normalized
                };
            }

            // Check mapped network drive first (WNetGetConnection + HKCU\Network) in case normalized returned drive letter
            ResolvedVolumePath? mappedResolved = _shareProber.TryResolveMappedDrivePath(normalized, driveLetter, driveRoot, volumes);
            if (mappedResolved != null)
                return mappedResolved;

            // Resolve NTFS mount point / Volume GUID dynamically (handles folder mount points too)
            if (VolumeNativeMethods.TryGetVolumeGuidForPath(normalized, out string mountRoot, out string pathVolumeGuid))
            {
                string guidVolumeId = BuildVolumeIdForLocalGuid(pathVolumeGuid);
                VolumeDescriptor? matchedByGuid = volumes.FirstOrDefault(v =>
                    string.Equals(v.VolumeId, guidVolumeId, StringComparison.OrdinalIgnoreCase));

                if (matchedByGuid != null)
                {
                    return new ResolvedVolumePath
                    {
                        Volume = matchedByGuid,
                        RelativePath = VolumeNativeMethods.ExtractRelativePath(normalized, mountRoot),
                        FullPath = normalized
                    };
                }
            }

            // Longest mounted prefix match across snapshot local volumes
            VolumeDescriptor? bestLocalMatch = null;
            int bestLen = -1;
            foreach (VolumeDescriptor v in volumes)
            {
                if (string.IsNullOrEmpty(v.CurrentMountRoot))
                    continue;

                string root = VolumeNativeMethods.EnsureTrailingBackslash(v.CurrentMountRoot);
                if (normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase) && root.Length > bestLen)
                {
                    bestLocalMatch = v;
                    bestLen = root.Length;
                }
            }

            if (bestLocalMatch != null && !string.IsNullOrEmpty(bestLocalMatch.CurrentMountRoot))
            {
                return new ResolvedVolumePath
                {
                    Volume = bestLocalMatch,
                    RelativePath = VolumeNativeMethods.ExtractRelativePath(normalized, bestLocalMatch.CurrentMountRoot),
                    FullPath = normalized
                };
            }

            // Offline/unmounted drive fallback (fail-closed)
            var offlineDrive = new VolumeDescriptor
            {
                VolumeId = "drive:" + driveLetter.ToLowerInvariant(),
                Kind = VolumeNativeMethods.SafeIsNetDrive(driveLetter[0]) != 0 ? VolumeKind.NetworkShare : VolumeKind.Unknown,
                Status = VolumeProbeStatus.OfflineDisconnected,
                DriveLetter = driveLetter,
                Label = driveLetter,
                ErrorReason = $"Drive {driveLetter} is not currently mounted."
            };

            return new ResolvedVolumePath
            {
                Volume = offlineDrive,
                RelativePath = VolumeNativeMethods.ExtractRelativePath(normalized, driveRoot),
                FullPath = normalized
            };
        }

        public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
        {
            if (volume == null ||
                volume.Status != VolumeProbeStatus.Online ||
                string.IsNullOrWhiteSpace(volume.CurrentMountRoot))
            {
                return null;
            }

            string mountRoot = VolumeNativeMethods.EnsureTrailingBackslash(volume.CurrentMountRoot);
            string sanitizedRel = (relativePath ?? string.Empty).Replace('/', '\\').TrimStart('\\');

            if (string.IsNullOrEmpty(sanitizedRel))
                return mountRoot.TrimEnd('\\');

            if (Path.IsPathRooted(sanitizedRel))
                return null;

            foreach (string segment in sanitizedRel.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "." || segment == "..")
                    return null;
            }

            try
            {
                string fullMountRoot = Path.GetFullPath(mountRoot);
                string combined = Path.GetFullPath(Path.Combine(fullMountRoot, sanitizedRel));
                string rootPrefix = fullMountRoot.EndsWith("\\", StringComparison.Ordinal)
                    ? fullMountRoot
                    : fullMountRoot + "\\";

                if (!combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(combined, fullMountRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return combined;
            }
            catch
            {
                return null;
            }
        }

        public bool IsVolumeStillMountedAndMatching(VolumeDescriptor volume)
        {
            if (volume == null || string.IsNullOrWhiteSpace(volume.CurrentMountRoot))
                return false;

            string root = VolumeNativeMethods.EnsureTrailingBackslash(volume.CurrentMountRoot);

            if (volume.Kind == VolumeKind.NetworkShare || root.StartsWith(@"\\", StringComparison.Ordinal))
                return _shareProber.IsMappedNetworkShareStillMatching(volume, root);

            if (!string.IsNullOrWhiteSpace(volume.VolumeGuid))
            {
                if (!VolumeNativeMethods.TryGetVolumeGuidForMountPoint(root, out string liveGuid) ||
                    !string.Equals(liveGuid, volume.VolumeGuid, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return VolumeNativeMethods.TryGetVolumeMetadata(root, out _, out uint? liveSerial, out _, out _) &&
                   (!volume.VolumeSerialNumber.HasValue || !liveSerial.HasValue || liveSerial.Value == volume.VolumeSerialNumber.Value);
        }

        public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<VolumeDescriptor> snapshot = GetVolumesSnapshot(cancellationToken);
            return GetProtectedOfflineHints(snapshot, cancellationToken);
        }

        public IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(
            IReadOnlyList<VolumeDescriptor> existingSnapshot,
            CancellationToken cancellationToken = default)
        {
            IReadOnlyList<VolumeDescriptor> snapshot = existingSnapshot ?? GetVolumesSnapshot(cancellationToken);
            return _shareProber.GetProtectedOfflineHints(snapshot, ResolvePathToVolume, cancellationToken);
        }

        public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error) =>
            IsPathReachableWithinTimeout(path, timeoutMs, CancellationToken.None, out win32Error);

        internal bool IsPathReachableWithinTimeout(string path, int timeoutMs, CancellationToken cancellationToken, out int win32Error) =>
            _shareProber.IsPathReachableWithinTimeout(path, timeoutMs, cancellationToken, out win32Error);

        private static string? SelectPrimaryMountRoot(string[] mountPoints)
        {
            if (mountPoints.Length == 0)
                return null;

            foreach (string mp in mountPoints)
            {
                if (mp.Length == 3 && char.IsLetter(mp[0]) && mp[1] == ':' && mp[2] == '\\')
                    return $"{char.ToUpperInvariant(mp[0])}:\\";
            }

            string? bestNonLetter = mountPoints
                .Where(m => !string.IsNullOrWhiteSpace(m))
                .OrderBy(m => m, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            return bestNonLetter != null ? VolumeNativeMethods.EnsureTrailingBackslash(bestNonLetter) : null;
        }

        private static VolumeKind ClassifyLocalVolumeKind(uint driveType, bool removableMedia, int busType)
        {
            if (driveType == VolumeNativeMethods.DRIVE_CDROM)
                return VolumeKind.Optical;

            if (driveType == VolumeNativeMethods.DRIVE_REMOTE)
                return VolumeKind.NetworkShare;

            if (driveType == VolumeNativeMethods.DRIVE_REMOVABLE || removableMedia || IsExternalBusType(busType))
                return VolumeKind.ExternalRemovable;

            if (driveType == VolumeNativeMethods.DRIVE_FIXED)
                return VolumeKind.FixedLocal;

            return VolumeKind.Unknown;
        }
    }
}
