#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Low-level Win32 P/Invoke declarations and native storage/volume/WNet helpers used by
    /// <see cref="VolumeIdentityService"/> and <see cref="NetworkShareProber"/>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class VolumeNativeMethods
    {
        // STORAGE_BUS_TYPE values from Windows SDK winioctl.h
        internal const int BusTypeUnknown = 0x00;
        internal const int BusType1394 = 0x04;
        internal const int BusTypeUsb = 0x07;
        internal const int BusTypeSd = 0x0C;
        internal const int BusTypeMmc = 0x0D;

        // DRIVE_* constants from Windows SDK winbase.h
        internal const uint DRIVE_REMOVABLE = 2;
        internal const uint DRIVE_FIXED = 3;
        internal const uint DRIVE_REMOTE = 4;
        internal const uint DRIVE_CDROM = 5;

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
        private static extern IntPtr FindFirstVolumeW([Out] char[] lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindNextVolumeW(IntPtr hFindVolume, [Out] char[] lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FindVolumeClose(IntPtr hFindVolume);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNamesForVolumeNameW(
            string lpszVolumeName, [Out] char[]? lpszVolumePathNames, uint cchBufferLength, out uint lpcchReturnLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationW(
            string? lpRootPathName, [Out] char[] lpVolumeNameBuffer, uint nVolumeNameSize,
            out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength, out uint lpFileSystemFlags,
            [Out] char[] lpFileSystemNameBuffer, uint nFileSystemNameSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumePathNameW(string lpszFileName, [Out] char[] lpszVolumePathName, uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPointW(
            string lpszVolumeMountPoint, [Out] char[] lpszVolumeName, uint cchBufferLength);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetDriveTypeW(string? lpRootPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr CreateFileW(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(
            IntPtr hDevice, uint dwIoControlCode, byte[] lpInBuffer, uint nInBufferSize,
            byte[] lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetOpenEnumW(
            uint dwScope, uint dwType, uint dwUsage, IntPtr lpNetResource, out IntPtr lphEnum);

        [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetEnumResourceW(
            IntPtr hEnum, ref uint lpcCount, IntPtr lpBuffer, ref uint lpBufferSize);

        [DllImport("mpr.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WNetCloseEnum(IntPtr hEnum);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint QueryDosDeviceW(string lpDeviceName, [Out] char[] lpTargetPath, uint ucchMax);

        [DllImport("shell32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int IsNetDrive(int iDrive);

        internal static bool IsExternalBusType(int busType) =>
            busType == BusTypeUsb ||
            busType == BusType1394 ||
            busType == BusTypeSd ||
            busType == BusTypeMmc;

        internal static void EnumerateLocalVolumeGuids(CancellationToken cancellationToken, Action<string> onVolumeGuid)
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
                        onVolumeGuid(EnsureTrailingBackslash(rawVolumeGuid));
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

        internal static string? TryQueryDosDeviceTarget(string? driveLetter)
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

        internal static bool TryQueryStorageDeviceBus(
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

        internal static bool TryGetFileAttributes(string path, out int win32Error)
        {
            uint attrs = GetFileAttributesW(path);
            win32Error = attrs == INVALID_FILE_ATTRIBUTES ? Marshal.GetLastWin32Error() : 0;
            return attrs != INVALID_FILE_ATTRIBUTES;
        }

        internal static string[] GetVolumeMountPoints(string volumeGuid)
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

        internal static uint ResolveDriveType(string volumeGuid, string[] mountPoints) =>
            mountPoints.Length > 0 ? GetDriveTypeW(mountPoints[0]) : GetDriveTypeW(volumeGuid);

        internal static bool TryGetVolumeMetadata(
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

        internal static bool TryGetVolumeGuidForMountPoint(string rootPath, out string volumeGuid)
        {
            volumeGuid = string.Empty;
            char[] guidBuf = new char[128];
            if (!GetVolumeNameForVolumeMountPointW(rootPath, guidBuf, (uint)guidBuf.Length))
                return false;

            string guid = ExtractNullTerminatedString(guidBuf);
            if (string.IsNullOrWhiteSpace(guid))
                return false;

            volumeGuid = EnsureTrailingBackslash(guid);
            return true;
        }

        internal static bool TryGetVolumeGuidForPath(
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

        internal static List<(string? LocalName, string? RemoteName)> EnumerateWNetRememberedShares()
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

                    if (enumRc != 0 || !IsWNetEnumerationRangeSafe(count, structSize, bufferSize))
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

        internal static int SafeIsNetDrive(char driveLetter)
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

        internal static string? ExtractDriveLetterColon(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string trimmed = path.Trim();
            if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
                return $"{char.ToUpperInvariant(trimmed[0])}:";

            return null;
        }

        internal static string ExtractRelativePath(string fullPath, string volumeRoot)
        {
            string rootWithSlash = EnsureTrailingBackslash(volumeRoot);
            if (fullPath.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
                return fullPath.Substring(rootWithSlash.Length).TrimStart('\\');

            string rootNoSlash = volumeRoot.TrimEnd('\\');
            if (fullPath.StartsWith(rootNoSlash, StringComparison.OrdinalIgnoreCase))
                return fullPath.Substring(rootNoSlash.Length).TrimStart('\\');

            return fullPath.TrimStart('\\');
        }

        internal static string EnsureTrailingBackslash(string path) =>
            path.EndsWith("\\", StringComparison.Ordinal) ? path : path + "\\";

        internal static string ExtractNullTerminatedString(ReadOnlySpan<char> buffer)
        {
            int idx = buffer.IndexOf('\0');
            return idx >= 0 ? new string(buffer.Slice(0, idx)) : new string(buffer);
        }
    }
}
