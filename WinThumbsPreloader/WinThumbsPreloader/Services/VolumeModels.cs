#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    public enum VolumeKind
    {
        FixedLocal = 0,
        ExternalRemovable = 1,
        NetworkShare = 2,
        Optical = 3,
        Unknown = 4
    }

    public enum VolumeProbeStatus
    {
        Online = 0,
        OfflineDisconnected = 1,
        OfflineError = 2
    }

    public sealed class VolumeDescriptor
    {
        public string VolumeId { get; init; } = string.Empty;
        public VolumeKind Kind { get; init; }
        public VolumeProbeStatus Status { get; init; }
        public string? VolumeGuid { get; init; }
        public uint? VolumeSerialNumber { get; init; }
        public string? UncRoot { get; init; }
        public string? CurrentMountRoot { get; init; }
        public string? DriveLetter { get; init; }
        public string? Label { get; init; }
        public string? FileSystem { get; init; }
        public int StorageBusType { get; init; } = -1;
        public bool RemovableMedia { get; init; }
        public bool IsVirtualOrCloudDrive { get; init; }
        public string? ErrorReason { get; init; }
    }

    public sealed class ResolvedVolumePath
    {
        public VolumeDescriptor Volume { get; init; } = new VolumeDescriptor();
        public string RelativePath { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
    }

    public sealed class ProtectedVolumeHint
    {
        public string VolumeId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public VolumeKind Kind { get; init; }
        public VolumeProbeStatus Status { get; init; }
        public string? DriveLetter { get; init; }
        public string? UncRoot { get; init; }
        public string SourceHint { get; init; } = string.Empty;
        public string? ErrorReason { get; init; }
    }

    public interface IVolumeIdentityProvider
    {
        IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default);
        ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null);
        string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath);
        IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(CancellationToken cancellationToken = default);
        IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(
            IReadOnlyList<VolumeDescriptor> existingSnapshot,
            CancellationToken cancellationToken = default) => GetProtectedOfflineHints(cancellationToken);
        bool IsVolumeStillMountedAndMatching(VolumeDescriptor volume) => true;
        bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error);
    }
}
