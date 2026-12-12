#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Forms;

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
        internal const int BusTypeUnknown = 0x00;
        internal const int BusType1394 = 0x04;
        internal const int BusTypeUsb = 0x07;
        internal const int BusTypeSd = 0x0C;
        internal const int BusTypeMmc = 0x0D;

        // DRIVE_* constants from Windows SDK winbase.h
        private const uint DRIVE_REMOVABLE = 2;
        private const uint DRIVE_FIXED = 3;
        private const uint DRIVE_REMOTE = 4;
        private const uint DRIVE_CDROM = 5;

        // WNet constants from Windows SDK winnetwk.h
        private const uint RESOURCE_REMEMBERED = 0x00000003;
        private const uint RESOURCETYPE_DISK = 0x00000001;

        // Storage IOCTL / file attributes
        private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;
        private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
        private const int ERROR_MORE_DATA = 234;
        private const int ERROR_NO_MORE_ITEMS = 259;

        private readonly int _networkProbeTimeoutMs;
        private readonly string? _presetsFilePathOverride;
        private readonly Func<string, int, (bool Success, int Win32Error)>? _pathReachabilityProbeOverride;
        private readonly Func<string, (bool Success, string? UncPath)>? _mappedDriveUncResolverOverride;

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
            _networkProbeTimeoutMs = Math.Clamp(networkProbeTimeoutMs, 100, 15000);
            _presetsFilePathOverride = presetsFilePathOverride;
            _pathReachabilityProbeOverride = pathReachabilityProbe;
            _mappedDriveUncResolverOverride = mappedDriveUncResolver;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct NETRESOURCEW
        {
            public uint dwScope;
            public uint dwType;
            public uint dwDisplayType;
            public uint dwUsage;
            public IntPtr lpLocalName;
            public IntPtr lpRemoteName;
            public IntPtr lpComment;
            public IntPtr lpProvider;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr FindFirstVolumeW(
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextVolumeW(
            IntPtr hFindVolume,
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName,
            [Out] char[]? lpszVolumePathNames,
            uint cchBufferLength,
            out uint lpcchReturnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationW(
            string? lpRootPathName,
            [Out] char[] lpVolumeNameBuffer,
            uint nVolumeNameSize,
            out uint lpVolumeSerialNumber,
            out uint lpMaximumComponentLength,
            out uint lpFileSystemFlags,
            [Out] char[] lpFileSystemNameBuffer,
            uint nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNameW(
            string lpszFileName,
            [Out] char[] lpszVolumePathName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint,
            [Out] char[] lpszVolumeName,
            uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetDriveTypeW(string? lpRootPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            byte[] lpInBuffer,
            uint nInBufferSize,
            byte[] lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetOpenEnumW(
            uint dwScope,
            uint dwType,
            uint dwUsage,
            IntPtr lpNetResource,
            out IntPtr lphEnum);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetEnumResourceW(
            IntPtr hEnum,
            ref uint lpcCount,
            IntPtr lpBuffer,
            ref uint lpBufferSize);

        [DllImport("mpr.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetCloseEnum(IntPtr hEnum);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint QueryDosDeviceW(
            string lpDeviceName,
            [Out] char[] lpTargetPath,
            uint ucchMax);

        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int IsNetDrive(int iDrive);

        public static bool IsExternalBusType(int busType) =>
            busType == BusTypeUsb ||
            busType == BusType1394 ||
            busType == BusTypeSd ||
            busType == BusTypeMmc;

        private static string? TryQueryDosDeviceTarget(string? driveLetter)
        {
            if (string.IsNullOrWhiteSpace(driveLetter) || driveLetter.Length < 2 || driveLetter[1] != ':')
                return null;

            string deviceName = driveLetter.Substring(0, 2);
            char[] buffer = new char[512];
            uint len = QueryDosDeviceW(deviceName, buffer, (uint)buffer.Length);
            if (len == 0)
                return null;

            string target = ExtractNullTerminatedString(buffer);
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }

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
            out int busType)
        {
            removableMedia = false;
            busType = BusTypeUnknown;

            // STORAGE_DEVICE_DESCRIPTOR has BusType at byte offset 28..31
            if (descriptor.Length < 32)
                return false;

            uint reportedSize = BitConverter.ToUInt32(descriptor.Slice(4, 4));
            if (reportedSize < 32)
                return false;

            removableMedia = descriptor[10] != 0;
            busType = BitConverter.ToInt32(descriptor.Slice(28, 4));
            return true;
        }

        public static bool TryQueryStorageDeviceBus(
            string volumeOrDriveDevicePath,
            out bool removableMedia,
            out int busType)
        {
            removableMedia = false;
            busType = BusTypeUnknown;

            if (string.IsNullOrWhiteSpace(volumeOrDriveDevicePath))
                return false;

            string trimmedDevicePath = volumeOrDriveDevicePath.TrimEnd('\\');
            IntPtr handle = CreateFileW(
                trimmedDevicePath,
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return false;

            try
            {
                // STORAGE_PROPERTY_QUERY: PropertyId = StorageDeviceProperty (0), QueryType = PropertyStandardQuery (0)
                byte[] query = new byte[12];
                byte[] output = new byte[4096];

                if (!DeviceIoControl(
                    handle,
                    IOCTL_STORAGE_QUERY_PROPERTY,
                    query,
                    (uint)query.Length,
                    output,
                    (uint)output.Length,
                    out uint bytesReturned,
                    IntPtr.Zero))
                {
                    return false;
                }

                int validLen = (int)Math.Min(bytesReturned, (uint)output.Length);
                return TryParseStorageDeviceDescriptor(output.AsSpan(0, validLen), out removableMedia, out busType);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static bool TryNormalizeUncRoot(string? rawPath, [NotNullWhen(true)] out string? uncRoot)
        {
            uncRoot = null;
            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string trimmed = rawPath.Trim();
            if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = @"\\" + trimmed.Substring(8);
            }

            if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return false;
            }

            string withoutLeadingSlashes = trimmed.TrimStart('\\');
            string[] parts = withoutLeadingSlashes.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                return false;

            string server = parts[0].Trim();
            string share = parts[1].Trim();
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(share))
                return false;

            uncRoot = $@"\\{server}\{share}";
            return true;
        }

        public static string BuildVolumeIdForLocalGuid(string volumeGuid)
        {
            string normalized = EnsureTrailingBackslash(volumeGuid.Trim().ToUpperInvariant());
            return "vol:" + normalized;
        }

        public static string BuildVolumeIdForUncRoot(string uncRoot)
        {
            return "unc:" + uncRoot.Trim().TrimEnd('\\').ToLowerInvariant();
        }

        public IReadOnlyList<VolumeDescriptor> GetVolumesSnapshot(CancellationToken cancellationToken = default)
        {
            var volumes = new List<VolumeDescriptor>();
            var seenVolumeIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            EnumerateMountedLocalVolumes(volumes, seenVolumeIds, cancellationToken);
            EnumerateNetworkAndMappedVolumes(volumes, seenVolumeIds, cancellationToken);

            return volumes;
        }

        private void EnumerateMountedLocalVolumes(
            List<VolumeDescriptor> target,
            HashSet<string> seenVolumeIds,
            CancellationToken cancellationToken)
        {
            char[] volumeBuffer = new char[260];
            IntPtr findHandle = FindFirstVolumeW(volumeBuffer, (uint)volumeBuffer.Length);
            if (findHandle == IntPtr.Zero || findHandle == new IntPtr(-1))
                return;

            try
            {
                do
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    string rawVolumeGuid = ExtractNullTerminatedString(volumeBuffer);
                    if (!string.IsNullOrWhiteSpace(rawVolumeGuid))
                    {
                        string volumeGuid = EnsureTrailingBackslash(rawVolumeGuid);
                        string[] mountPoints = GetVolumeMountPoints(volumeGuid);

                        uint driveType = ResolveDriveType(volumeGuid, mountPoints);
                        if (driveType == DRIVE_REMOTE)
                            continue;

                        string? primaryMountRoot = SelectPrimaryMountRoot(mountPoints);
                        string? driveLetter = ExtractDriveLetterColon(primaryMountRoot);
                        string? devicePathForBus = !string.IsNullOrEmpty(driveLetter)
                            ? @"\\.\" + driveLetter
                            : volumeGuid.TrimEnd('\\');

                        bool removableMedia = false;
                        int busType = BusTypeUnknown;
                        bool hasBusInfo = TryQueryStorageDeviceBus(devicePathForBus, out removableMedia, out busType);

                        VolumeKind kind = ClassifyLocalVolumeKind(driveType, removableMedia, busType);
                        bool hasVolumeInfo = TryGetVolumeMetadata(
                            volumeGuid,
                            out string? label,
                            out uint? serial,
                            out string? fileSystem,
                            out int win32Err);
                        string? dosTarget = TryQueryDosDeviceTarget(driveLetter);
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
                    }

                    Array.Clear(volumeBuffer, 0, volumeBuffer.Length);
                }
                while (FindNextVolumeW(findHandle, volumeBuffer, (uint)volumeBuffer.Length));
            }
            finally
            {
                FindVolumeClose(findHandle);
            }
        }

        private void EnumerateNetworkAndMappedVolumes(
            List<VolumeDescriptor> target,
            HashSet<string> seenVolumeIds,
            CancellationToken cancellationToken)
        {
            // Canonical map: uncRoot -> (displayUncRoot, optional DriveLetter, IsRememberedDisconnectedHint)
            var discoveredShares = new Dictionary<string, (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError)>(
                StringComparer.OrdinalIgnoreCase);

            static void AddOrMergeShare(
                Dictionary<string, (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError)> map,
                string uncRoot,
                string? driveLetter,
                bool? connectedHint,
                string? error = null)
            {
                string key = uncRoot.TrimEnd('\\');
                if (map.TryGetValue(key, out var existing))
                {
                    map[key] = (
                        existing.DisplayUncRoot,
                        existing.DriveLetter ?? driveLetter,
                        existing.RememberedConnectedHint ?? connectedHint,
                        existing.ProviderError ?? error);
                }
                else
                {
                    map[key] = (key, driveLetter, connectedHint, error);
                }
            }

            // 1. User mapped drives persisted in HKCU\Network
            foreach (KeyValuePair<char, string> kvp in NetworkPathResolver.GetUserMappedDrives())
            {
                if (TryNormalizeUncRoot(kvp.Value, out string? uncRoot))
                {
                    string dl = $"{char.ToUpperInvariant(kvp.Key)}:";
                    int netState = SafeIsNetDrive(kvp.Key);
                    bool? hint = netState == 1 ? true : (netState == 2 ? false : null);
                    AddOrMergeShare(discoveredShares, uncRoot, dl, hint);
                }
            }

            // 2. WNet remembered connections (captures disconnected persistent mappings even when Explorer is off)
            foreach (var wnet in EnumerateWNetRememberedShares())
            {
                if (TryNormalizeUncRoot(wnet.RemoteName, out string? uncRoot))
                {
                    string? dl = ExtractDriveLetterColon(wnet.LocalName);
                    bool? hint = dl != null && SafeIsNetDrive(dl[0]) == 1 ? true : (bool?)null;
                    AddOrMergeShare(discoveredShares, uncRoot, dl, hint);
                }
            }

            // 3. Active DriveInfo network drives (catches session-only `net use` mappings)
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    if (di.DriveType != DriveType.Network)
                        continue;

                    string dl = di.Name.TrimEnd('\\');
                    if (dl.Length >= 2 && char.IsLetter(dl[0]) &&
                        NetworkPathResolver.TryResolveMappedDriveToUnc(di.Name, out string? remote) &&
                        TryNormalizeUncRoot(remote, out string? uncRoot))
                    {
                        bool? hint = SafeIsNetDrive(dl[0]) == 1 ? true : null;
                        AddOrMergeShare(discoveredShares, uncRoot, $"{char.ToUpperInvariant(dl[0])}:", hint);
                    }
                }
            }
            catch
            {
                // Best effort; WNet & HKCU still provide persistent mappings
            }

            if (discoveredShares.Count == 0)
                return;

            // Probe all unique network shares concurrently with bounded concurrency and timeout (single Task level)
            var shareItems = discoveredShares.Values.ToArray();
            var probeTasks = new Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)>[shareItems.Length];
            using var gate = new SemaphoreSlim(4, 4);

            for (int i = 0; i < shareItems.Length; i++)
            {
                var item = shareItems[i];
                probeTasks[i] = ProbeDiscoveredShareAsync(item, gate, cancellationToken);
            }

            try
            {
                Task.WhenAll(probeTasks).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Inspect individual completed/faulted tasks below and fail closed on any faulted probe
            }

            async Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)> ProbeDiscoveredShareAsync(
                (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError) item,
                SemaphoreSlim concurrencyGate,
                CancellationToken ct)
            {
                await concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    string probeTarget = EnsureTrailingBackslash(item.DisplayUncRoot);
                    (bool online, int err) = await ProbePathReachableAsync(probeTarget, _networkProbeTimeoutMs, ct).ConfigureAwait(false);
                    if (online)
                    {
                        return (item.DisplayUncRoot, item.DriveLetter, VolumeProbeStatus.Online, (string?)null);
                    }

                    VolumeProbeStatus status = err == 1460 /* ERROR_TIMEOUT */
                        ? VolumeProbeStatus.OfflineError
                        : VolumeProbeStatus.OfflineDisconnected;

                    string reason = !string.IsNullOrWhiteSpace(item.ProviderError)
                        ? item.ProviderError!
                        : (err == 1460
                            ? $"Network share did not respond within {_networkProbeTimeoutMs} ms."
                            : new Win32Exception(err != 0 ? err : 53 /* ERROR_BAD_NETPATH */).Message);

                    return (item.DisplayUncRoot, item.DriveLetter, status, (string?)reason);
                }
                finally
                {
                    concurrencyGate.Release();
                }
            }

            for (int i = 0; i < shareItems.Length; i++)
            {
                Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)> task = probeTasks[i];
                string uncRoot = shareItems[i].DisplayUncRoot;
                string? dl = shareItems[i].DriveLetter;
                VolumeProbeStatus status;
                string? errReason;

                if (task.Status == TaskStatus.RanToCompletion)
                {
                    status = task.Result.Status;
                    errReason = task.Result.ErrorReason;
                }
                else
                {
                    status = VolumeProbeStatus.OfflineError;
                    errReason = task.Exception?.GetBaseException().Message ?? "Network probe failed.";
                }

                string volumeId = BuildVolumeIdForUncRoot(uncRoot);
                if (seenVolumeIds.Add(volumeId))
                {
                    target.Add(new VolumeDescriptor
                    {
                        VolumeId = volumeId,
                        Kind = VolumeKind.NetworkShare,
                        Status = status,
                        UncRoot = uncRoot,
                        CurrentMountRoot = status == VolumeProbeStatus.Online
                            ? (dl != null ? $"{dl}\\" : EnsureTrailingBackslash(uncRoot))
                            : null,
                        DriveLetter = dl,
                        Label = uncRoot,
                        FileSystem = null,
                        StorageBusType = -1,
                        RemovableMedia = false,
                        ErrorReason = errReason
                    });
                }
            }
        }

        public ResolvedVolumePath? ResolvePathToVolume(string fullPath, IReadOnlyList<VolumeDescriptor>? snapshot = null)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return null;

            string candidate = Environment.ExpandEnvironmentVariables(fullPath.Trim().Trim('"')).Replace('/', '\\');
            if (string.IsNullOrWhiteSpace(candidate))
                return null;

            if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
            {
                candidate += "\\";
            }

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

            // 1. Direct UNC path or mapped network drive resolved by NetworkPathResolver
            if (TryNormalizeUncRoot(normalized, out string? uncRoot))
            {
                string uncId = BuildVolumeIdForUncRoot(uncRoot);
                VolumeDescriptor? matchedUnc = volumes.FirstOrDefault(v =>
                    string.Equals(v.VolumeId, uncId, StringComparison.OrdinalIgnoreCase));

                if (matchedUnc == null)
                {
                    bool online = IsPathReachableWithinTimeout(
                        EnsureTrailingBackslash(uncRoot),
                        _networkProbeTimeoutMs,
                        out int err);

                    matchedUnc = new VolumeDescriptor
                    {
                        VolumeId = uncId,
                        Kind = VolumeKind.NetworkShare,
                        Status = online ? VolumeProbeStatus.Online : VolumeProbeStatus.OfflineDisconnected,
                        UncRoot = uncRoot,
                        CurrentMountRoot = online ? EnsureTrailingBackslash(uncRoot) : null,
                        Label = uncRoot,
                        ErrorReason = online ? null : new Win32Exception(err != 0 ? err : 53).Message
                    };
                }

                string rel = ExtractRelativePath(normalized, uncRoot);
                return new ResolvedVolumePath
                {
                    Volume = matchedUnc,
                    RelativePath = rel,
                    FullPath = normalized
                };
            }

            // 2. Drive-rooted or NTFS-mounted local path
            if (normalized.Length >= 2 && normalized[1] == ':' && char.IsLetter(normalized[0]))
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

                    string candidateMountRoot = EnsureTrailingBackslash(v.CurrentMountRoot);
                    if (candidateMountRoot.StartsWith(driveRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        if (candidateMountRoot.Length > driveRoot.Length)
                        {
                            hasNestedMountPoint = true;
                            break;
                        }

                        if (v.Kind != VolumeKind.NetworkShare && fastDriveMatch == null)
                        {
                            fastDriveMatch = v;
                        }
                    }
                }

                if (!hasNestedMountPoint && fastDriveMatch != null)
                {
                    return new ResolvedVolumePath
                    {
                        Volume = fastDriveMatch,
                        RelativePath = ExtractRelativePath(normalized, driveRoot),
                        FullPath = normalized
                    };
                }

                // Check mapped network drive first (WNetGetConnection + HKCU\Network) in case normalized returned drive letter
                if (TryResolveMappedDriveUnc(driveRoot, out string? mappedUnc) &&
                    TryNormalizeUncRoot(mappedUnc, out string? mappedUncRoot))
                {
                    string mappedId = BuildVolumeIdForUncRoot(mappedUncRoot);
                    VolumeDescriptor? matchedMapped = volumes.FirstOrDefault(v =>
                        string.Equals(v.VolumeId, mappedId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(v.DriveLetter, driveLetter, StringComparison.OrdinalIgnoreCase));

                    matchedMapped ??= new VolumeDescriptor
                    {
                        VolumeId = mappedId,
                        Kind = VolumeKind.NetworkShare,
                        Status = VolumeProbeStatus.OfflineDisconnected,
                        UncRoot = mappedUncRoot,
                        DriveLetter = driveLetter,
                        Label = mappedUncRoot,
                        ErrorReason = "Mapped network drive is disconnected."
                    };

                    return new ResolvedVolumePath
                    {
                        Volume = matchedMapped,
                        RelativePath = ExtractRelativePath(normalized, driveRoot),
                        FullPath = normalized
                    };
                }

                // Resolve NTFS mount point / Volume GUID dynamically (handles folder mount points too)
                if (TryGetVolumeGuidForPath(normalized, out string? mountRoot, out string? pathVolumeGuid))
                {
                    string guidVolumeId = BuildVolumeIdForLocalGuid(pathVolumeGuid);
                    VolumeDescriptor? matchedByGuid = volumes.FirstOrDefault(v =>
                        string.Equals(v.VolumeId, guidVolumeId, StringComparison.OrdinalIgnoreCase));

                    if (matchedByGuid != null)
                    {
                        return new ResolvedVolumePath
                        {
                            Volume = matchedByGuid,
                            RelativePath = ExtractRelativePath(normalized, mountRoot),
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

                    string root = EnsureTrailingBackslash(v.CurrentMountRoot);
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
                        RelativePath = ExtractRelativePath(normalized, bestLocalMatch.CurrentMountRoot),
                        FullPath = normalized
                    };
                }

                // Offline/unmounted drive fallback (fail-closed)
                var offlineDrive = new VolumeDescriptor
                {
                    VolumeId = "drive:" + driveLetter.ToLowerInvariant(),
                    Kind = SafeIsNetDrive(driveLetter[0]) != 0 ? VolumeKind.NetworkShare : VolumeKind.Unknown,
                    Status = VolumeProbeStatus.OfflineDisconnected,
                    DriveLetter = driveLetter,
                    Label = driveLetter,
                    ErrorReason = $"Drive {driveLetter} is not currently mounted."
                };

                return new ResolvedVolumePath
                {
                    Volume = offlineDrive,
                    RelativePath = ExtractRelativePath(normalized, driveRoot),
                    FullPath = normalized
                };
            }

            return null;
        }

        public string? ResolveRelativePathOnMountedVolume(VolumeDescriptor volume, string relativePath)
        {
            if (volume == null ||
                volume.Status != VolumeProbeStatus.Online ||
                string.IsNullOrWhiteSpace(volume.CurrentMountRoot))
            {
                return null;
            }

            string mountRoot = EnsureTrailingBackslash(volume.CurrentMountRoot);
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

            string root = EnsureTrailingBackslash(volume.CurrentMountRoot);

            if (volume.Kind == VolumeKind.NetworkShare || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                if (!IsPathReachableWithinTimeout(root, _networkProbeTimeoutMs, out _))
                    return false;

                if (root.Length >= 2 && root[1] == ':' && char.IsLetter(root[0]) &&
                    !string.IsNullOrWhiteSpace(volume.UncRoot))
                {
                    if (!TryResolveMappedDriveUnc(root, out string? liveMappedUnc) ||
                        !TryNormalizeUncRoot(liveMappedUnc, out string? liveUncRoot) ||
                        !string.Equals(liveUncRoot.TrimEnd('\\'), volume.UncRoot.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (!string.IsNullOrWhiteSpace(volume.VolumeGuid))
            {
                char[] guidBuf = new char[128];
                if (!GetVolumeNameForVolumeMountPointW(root, guidBuf, (uint)guidBuf.Length))
                    return false;

                string liveGuid = EnsureTrailingBackslash(ExtractNullTerminatedString(guidBuf));
                if (!string.Equals(liveGuid, volume.VolumeGuid, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return TryGetVolumeMetadata(root, out _, out uint? liveSerial, out _, out _) &&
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
            var hints = new List<ProtectedVolumeHint>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IReadOnlyList<VolumeDescriptor> snapshot = existingSnapshot ?? GetVolumesSnapshot(cancellationToken);
            foreach (VolumeDescriptor vol in snapshot)
            {
                if (vol.Status != VolumeProbeStatus.Online && seenIds.Add(vol.VolumeId))
                {
                    hints.Add(new ProtectedVolumeHint
                    {
                        VolumeId = vol.VolumeId,
                        DisplayName = vol.UncRoot ?? vol.Label ?? vol.DriveLetter ?? vol.VolumeId,
                        Kind = vol.Kind,
                        Status = vol.Status,
                        DriveLetter = vol.DriveLetter,
                        UncRoot = vol.UncRoot,
                        SourceHint = vol.Kind == VolumeKind.NetworkShare ? "MappedOrRememberedNetworkShare" : "UnmountedVolume",
                        ErrorReason = vol.ErrorReason
                    });
                }
            }

            try
            {
                List<BulkPreloaderForm.BulkPreset> presets = PreloadService.LoadPresetsFromDisk(_presetsFilePathOverride);
                var pendingUncRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var seenOtherTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var otherPresetPaths = new List<string>();
                var onlineUncIds = new HashSet<string>(
                    snapshot.Where(v => v.Status == VolumeProbeStatus.Online && v.Kind == VolumeKind.NetworkShare)
                            .Select(v => v.VolumeId),
                    StringComparer.OrdinalIgnoreCase);

                foreach (BulkPreloaderForm.BulkPreset preset in presets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (preset.Paths == null)
                        continue;

                    foreach (string rawPath in preset.Paths)
                    {
                        if (string.IsNullOrWhiteSpace(rawPath))
                            continue;

                        string normalizedPreset = NormalizePresetInput(rawPath);
                        if (string.IsNullOrWhiteSpace(normalizedPreset))
                            continue;

                        if (TryNormalizeUncRoot(normalizedPreset, out string? uncRoot))
                        {
                            string uncId = BuildVolumeIdForUncRoot(uncRoot);
                            if (!seenIds.Contains(uncId) && !onlineUncIds.Contains(uncId))
                            {
                                pendingUncRoots.TryAdd(uncId, uncRoot);
                            }
                            continue;
                        }

                        if (seenOtherTargets.Add(normalizedPreset))
                        {
                            otherPresetPaths.Add(normalizedPreset);
                        }
                    }
                }

                if (pendingUncRoots.Count > 0)
                {
                    using var gate = new SemaphoreSlim(4, 4);
                    var probeTasks = pendingUncRoots.Select(async kvp =>
                    {
                        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            (bool online, int err) = await ProbePathReachableAsync(
                                EnsureTrailingBackslash(kvp.Value),
                                _networkProbeTimeoutMs,
                                cancellationToken).ConfigureAwait(false);

                            return (VolumeId: kvp.Key, UncRoot: kvp.Value, Online: online, Err: err);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }).ToArray();

                    var probedResults = Task.WhenAll(probeTasks).GetAwaiter().GetResult();
                    foreach (var r in probedResults)
                    {
                        if (!r.Online && seenIds.Add(r.VolumeId))
                        {
                            hints.Add(new ProtectedVolumeHint
                            {
                                VolumeId = r.VolumeId,
                                DisplayName = r.UncRoot,
                                Kind = VolumeKind.NetworkShare,
                                Status = r.Err == 1460 ? VolumeProbeStatus.OfflineError : VolumeProbeStatus.OfflineDisconnected,
                                UncRoot = r.UncRoot,
                                SourceHint = "BulkPreset",
                                ErrorReason = new Win32Exception(r.Err != 0 ? r.Err : 53).Message
                            });
                        }
                    }
                }

                foreach (string presetPath in otherPresetPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ResolvedVolumePath? resolved = ResolvePathToVolume(presetPath, snapshot);
                    if (resolved != null &&
                        resolved.Volume.Status != VolumeProbeStatus.Online &&
                        seenIds.Add(resolved.Volume.VolumeId))
                    {
                        hints.Add(new ProtectedVolumeHint
                        {
                            VolumeId = resolved.Volume.VolumeId,
                            DisplayName = resolved.Volume.UncRoot ?? resolved.Volume.Label ?? resolved.Volume.DriveLetter ?? presetPath,
                            Kind = resolved.Volume.Kind,
                            Status = resolved.Volume.Status,
                            DriveLetter = resolved.Volume.DriveLetter,
                            UncRoot = resolved.Volume.UncRoot,
                            SourceHint = "BulkPreset",
                            ErrorReason = resolved.Volume.ErrorReason
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Preset reading is strictly best-effort informational protection hints
            }

            return hints;
        }

        public bool IsPathReachableWithinTimeout(string path, int timeoutMs, out int win32Error)
        {
            return IsPathReachableWithinTimeout(path, timeoutMs, CancellationToken.None, out win32Error);
        }

        internal bool IsPathReachableWithinTimeout(string path, int timeoutMs, CancellationToken cancellationToken, out int win32Error)
        {
            win32Error = 0;
            if (string.IsNullOrWhiteSpace(path))
            {
                win32Error = 3; // ERROR_PATH_NOT_FOUND
                return false;
            }

            if (_pathReachabilityProbeOverride != null)
            {
                (bool ok, int err) = _pathReachabilityProbeOverride(path, timeoutMs);
                win32Error = err;
                return ok;
            }

            int boundedMs = Math.Clamp(timeoutMs, 50, 15000);
            var probeTask = Task.Run(() =>
            {
                uint attrs = GetFileAttributesW(path);
                int lastErr = attrs == INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
                return (Success: attrs != INVALID_FILE_ATTRIBUTES, Err: lastErr);
            }, CancellationToken.None);

            try
            {
                if (!probeTask.Wait(boundedMs, cancellationToken))
                {
                    win32Error = 1460; // ERROR_TIMEOUT
                    return false;
                }

                win32Error = probeTask.Result.Err;
                return probeTask.Result.Success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                win32Error = 1460;
                return false;
            }
        }

        private async Task<(bool Success, int Win32Error)> ProbePathReachableAsync(
            string path,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
                return (false, 3);

            if (_pathReachabilityProbeOverride != null)
                return _pathReachabilityProbeOverride(path, timeoutMs);

            int boundedMs = Math.Clamp(timeoutMs, 50, 15000);
            var probeTask = Task.Run(() =>
            {
                uint attrs = GetFileAttributesW(path);
                int lastErr = attrs == INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
                return (Success: attrs != INVALID_FILE_ATTRIBUTES, Err: lastErr);
            }, CancellationToken.None);

            try
            {
                return await probeTask.WaitAsync(TimeSpan.FromMilliseconds(boundedMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return (false, 1460);
            }
        }

        private bool TryResolveMappedDriveUnc(string path, out string? uncPath)
        {
            if (_mappedDriveUncResolverOverride != null)
            {
                (bool ok, string? resolved) = _mappedDriveUncResolverOverride(path);
                uncPath = resolved;
                return ok && !string.IsNullOrWhiteSpace(resolved);
            }

            return NetworkPathResolver.TryResolveMappedDriveToUnc(path, out uncPath);
        }

        private static string NormalizePresetInput(string rawPath)
        {
            string candidate = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"')).Replace('/', '\\');
            if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
                candidate += "\\";

            return candidate;
        }

        private static string[] GetVolumeMountPoints(string volumeGuid)
        {
            uint cap = 512;
            char[] buffer = new char[cap];

            if (!GetVolumePathNamesForVolumeNameW(volumeGuid, buffer, cap, out uint needed))
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ERROR_MORE_DATA && needed > cap && needed <= 65536)
                {
                    buffer = new char[needed];
                    if (!GetVolumePathNamesForVolumeNameW(volumeGuid, buffer, needed, out needed))
                        return Array.Empty<string>();
                }
                else
                {
                    return Array.Empty<string>();
                }
            }

            var results = new List<string>();
            int start = 0;
            for (int i = 0; i < buffer.Length; i++)
            {
                if (buffer[i] == '\0')
                {
                    if (i == start)
                        break;

                    string entry = new string(buffer, start, i - start);
                    if (!string.IsNullOrWhiteSpace(entry))
                        results.Add(entry);
                    start = i + 1;
                }
            }

            return results.ToArray();
        }

        private static uint ResolveDriveType(string volumeGuid, string[] mountPoints)
        {
            if (mountPoints.Length > 0)
            {
                return GetDriveTypeW(mountPoints[0]);
            }

            return GetDriveTypeW(volumeGuid);
        }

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

            return bestNonLetter != null ? EnsureTrailingBackslash(bestNonLetter) : null;
        }

        private static VolumeKind ClassifyLocalVolumeKind(uint driveType, bool removableMedia, int busType)
        {
            if (driveType == DRIVE_CDROM)
                return VolumeKind.Optical;

            if (driveType == DRIVE_REMOTE)
                return VolumeKind.NetworkShare;

            if (driveType == DRIVE_REMOVABLE || removableMedia || IsExternalBusType(busType))
                return VolumeKind.ExternalRemovable;

            if (driveType == DRIVE_FIXED)
                return VolumeKind.FixedLocal;

            return VolumeKind.Unknown;
        }

        private static bool TryGetVolumeMetadata(
            string rootPath,
            out string? label,
            out uint? serial,
            out string? fileSystem,
            out int win32Error)
        {
            label = null;
            serial = null;
            fileSystem = null;
            win32Error = 0;

            char[] volName = new char[261];
            char[] fsName = new char[261];

            if (!GetVolumeInformationW(
                rootPath,
                volName,
                (uint)volName.Length,
                out uint sn,
                out _,
                out _,
                fsName,
                (uint)fsName.Length))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            string lbl = ExtractNullTerminatedString(volName);
            string fs = ExtractNullTerminatedString(fsName);
            label = string.IsNullOrWhiteSpace(lbl) ? null : lbl;
            serial = sn;
            fileSystem = string.IsNullOrWhiteSpace(fs) ? null : fs;
            return true;
        }

        private static bool TryGetVolumeGuidForPath(
            string fullPath,
            out string mountRoot,
            out string volumeGuid)
        {
            mountRoot = string.Empty;
            volumeGuid = string.Empty;

            const int MaxMountPathChars = 32768;
            char[] mountBuf = ArrayPool<char>.Shared.Rent(MaxMountPathChars);
            char[] guidBuf = ArrayPool<char>.Shared.Rent(128);
            try
            {
                if (!GetVolumePathNameW(fullPath, mountBuf, MaxMountPathChars))
                    return false;

                string candidateRoot = ExtractNullTerminatedString(mountBuf.AsSpan(0, MaxMountPathChars));
                if (string.IsNullOrWhiteSpace(candidateRoot))
                    return false;

                candidateRoot = EnsureTrailingBackslash(candidateRoot);
                if (!GetVolumeNameForVolumeMountPointW(candidateRoot, guidBuf, 128))
                    return false;

                string guid = ExtractNullTerminatedString(guidBuf.AsSpan(0, 128));
                if (string.IsNullOrWhiteSpace(guid))
                    return false;

                mountRoot = candidateRoot;
                volumeGuid = EnsureTrailingBackslash(guid);
                return true;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(mountBuf);
                ArrayPool<char>.Shared.Return(guidBuf);
            }
        }

        private static List<(string? LocalName, string? RemoteName)> EnumerateWNetRememberedShares()
        {
            var results = new List<(string? LocalName, string? RemoteName)>();
            uint rc = WNetOpenEnumW(RESOURCE_REMEMBERED, RESOURCETYPE_DISK, 0, IntPtr.Zero, out IntPtr hEnum);
            if (rc != 0 || hEnum == IntPtr.Zero)
                return results;

            IntPtr buffer = IntPtr.Zero;
            try
            {
                uint bufferSize = 16384;
                buffer = Marshal.AllocHGlobal((int)bufferSize);
                int structSize = Marshal.SizeOf<NETRESOURCEW>();

                while (true)
                {
                    uint count = 0xFFFFFFFF;
                    uint sizeNeeded = bufferSize;
                    uint enumRc = WNetEnumResourceW(hEnum, ref count, buffer, ref sizeNeeded);
                    if (enumRc == ERROR_NO_MORE_ITEMS)
                        break;

                    if (enumRc == ERROR_MORE_DATA && sizeNeeded > bufferSize && sizeNeeded <= 262144)
                    {
                        Marshal.FreeHGlobal(buffer);
                        buffer = IntPtr.Zero;
                        bufferSize = sizeNeeded;
                        buffer = Marshal.AllocHGlobal((int)bufferSize);
                        continue;
                    }

                    if (enumRc != 0)
                        break;

                    if (!IsWNetEnumerationRangeSafe(count, structSize, bufferSize))
                        break;

                    for (uint i = 0; i < count; i++)
                    {
                        IntPtr itemPtr = IntPtr.Add(buffer, (int)(i * (uint)structSize));
                        NETRESOURCEW nr = Marshal.PtrToStructure<NETRESOURCEW>(itemPtr);
                        string? localName = nr.lpLocalName != IntPtr.Zero ? Marshal.PtrToStringUni(nr.lpLocalName) : null;
                        string? remoteName = nr.lpRemoteName != IntPtr.Zero ? Marshal.PtrToStringUni(nr.lpRemoteName) : null;
                        if (!string.IsNullOrWhiteSpace(remoteName))
                        {
                            results.Add((localName, remoteName));
                        }
                    }
                }
            }
            catch
            {
                // Best effort enumeration
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                }
                WNetCloseEnum(hEnum);
            }

            return results;
        }

        internal static bool IsWNetEnumerationRangeSafe(uint count, int structSize, uint bufferSize)
        {
            if (structSize <= 0 || bufferSize == 0)
                return false;

            return (ulong)count * (uint)structSize <= bufferSize;
        }

        private static int SafeIsNetDrive(char driveLetter)
        {
            char upper = char.ToUpperInvariant(driveLetter);
            if (upper < 'A' || upper > 'Z')
                return 0;

            try
            {
                return IsNetDrive(upper - 'A');
            }
            catch
            {
                return 0;
            }
        }

        private static string? ExtractDriveLetterColon(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string trimmed = path.Trim();
            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
                return $"{char.ToUpperInvariant(trimmed[0])}:";

            return null;
        }

        private static string ExtractRelativePath(string fullPath, string volumeRoot)
        {
            string rootWithSlash = EnsureTrailingBackslash(volumeRoot);
            if (fullPath.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath.Substring(rootWithSlash.Length).TrimStart('\\');
            }

            string rootNoSlash = volumeRoot.TrimEnd('\\');
            if (fullPath.StartsWith(rootNoSlash, StringComparison.OrdinalIgnoreCase))
            {
                return fullPath.Substring(rootNoSlash.Length).TrimStart('\\');
            }

            return fullPath.TrimStart('\\');
        }

        private static string EnsureTrailingBackslash(string path) =>
            path.EndsWith("\\", StringComparison.Ordinal) ? path : path + "\\";

        private static string ExtractNullTerminatedString(ReadOnlySpan<char> buffer)
        {
            int idx = buffer.IndexOf('\0');
            return idx >= 0 ? new string(buffer.Slice(0, idx)) : new string(buffer);
        }
    }
}
