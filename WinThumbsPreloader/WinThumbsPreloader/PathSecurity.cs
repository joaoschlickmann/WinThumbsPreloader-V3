using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

#nullable enable

namespace WinThumbsPreloader
{
    /// <summary>
    /// Centralized filesystem security helpers for detecting NTFS reparse points (junctions, symlinks,
    /// mount points), resolving canonical directory targets to prevent traversal loops, and enforcing
    /// bounded regular-file checks before reading, writing, or deleting state/cache files.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class PathSecurity
    {
        private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFFu;
        private const uint FILE_ATTRIBUTE_DIRECTORY = 0x0010u;
        private const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x0400u;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000u;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000u;
        private const uint GENERIC_READ = 0x80000000u;
        private const uint VOLUME_NAME_DOS = 0x0u;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFileAttributesW(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            FileShare dwShareMode,
            IntPtr lpSecurityAttributes,
            FileMode dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        internal static bool ShouldFailClosedOnGetFileAttributesError(int win32Error) =>
            win32Error != ERROR_FILE_NOT_FOUND && win32Error != ERROR_PATH_NOT_FOUND;

        internal static string TrimTrailingDirectorySeparatorsUnlessRoot(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string trimmed = path.Trim();
            string? root = Path.GetPathRoot(trimmed);
            if (!string.IsNullOrEmpty(root) &&
                root.Length == 3 &&
                root[1] == ':' &&
                (root[2] == Path.DirectorySeparatorChar || root[2] == Path.AltDirectorySeparatorChar) &&
                string.Equals(
                    trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return root;
            }

            string result = trimmed.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return result.Length > 0 ? result : trimmed;
        }

        /// <summary>
        /// Fast single-syscall check for <see cref="FileAttributes.ReparsePoint"/> on an existing path.
        /// Fails closed on Win32 errors other than file/path not found (2 / 3).
        /// </summary>
        public static bool IsReparsePoint(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string normalized = TrimTrailingDirectorySeparatorsUnlessRoot(path);
            uint attrs = GetFileAttributesW(normalized);
            if (attrs == INVALID_FILE_ATTRIBUTES)
                return ShouldFailClosedOnGetFileAttributesError(Marshal.GetLastWin32Error());

            return (attrs & FILE_ATTRIBUTE_REPARSE_POINT) != 0;
        }

        /// <summary>
        /// Determines whether an existing path is a redirecting link, NTFS junction, or volume mount point
        /// (as opposed to an in-place cloud sync placeholder such as OneDrive Files On-Demand).
        /// </summary>
        public static bool IsLinkOrJunction(string? path)
        {
            if (!IsReparsePoint(path))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(path!);
                FileSystemInfo info = Directory.Exists(fullPath)
                    ? new DirectoryInfo(fullPath)
                    : new FileInfo(fullPath);

                if (info.LinkTarget != null)
                    return true;

                // Volume mount points (\??\Volume{GUID}\) may report a null LinkTarget in .NET;
                // verify that the OS-resolved final path matches the normalized path itself.
                if (!TryGetCanonicalPathKey(fullPath, out string? canonicalKey))
                    return true;

                string expectedKey = NormalizePathKey(fullPath);
                return !string.Equals(expectedKey, canonicalKey, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return true;
            }
        }

        /// <summary>
        /// Checks whether <paramref name="fileOrDirectoryPath"/> or its parent hierarchy contains unsafe
        /// reparse points. When <paramref name="rejectAnyLeafOrParentReparsePoint"/> is <c>true</c>, any
        /// reparse point on the target itself or its immediate parent directory is rejected outright, and
        /// all higher ancestor directories are checked for redirecting junctions/symlinks.
        /// </summary>
        public static bool HasReparsePointOrJunctionInPath(
            string? fileOrDirectoryPath,
            bool rejectAnyLeafOrParentReparsePoint = true)
        {
            if (string.IsNullOrWhiteSpace(fileOrDirectoryPath))
                return true;

            string fullPath;
            try
            {
                fullPath = TrimTrailingDirectorySeparatorsUnlessRoot(Path.GetFullPath(fileOrDirectoryPath));
            }
            catch
            {
                return true;
            }

            if (rejectAnyLeafOrParentReparsePoint)
            {
                if (IsReparsePoint(fullPath))
                    return true;

                string? immediateParent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(immediateParent) && IsReparsePoint(immediateParent))
                    return true;
            }
            else if (IsLinkOrJunction(fullPath))
            {
                return true;
            }

            string? root = Path.GetPathRoot(fullPath);
            string? current = Path.GetDirectoryName(fullPath);

            while (!string.IsNullOrEmpty(current) &&
                   !string.Equals(current, root, StringComparison.OrdinalIgnoreCase))
            {
                if (IsLinkOrJunction(current))
                    return true;

                string? next = Path.GetDirectoryName(current);
                if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase))
                    break;

                current = next;
            }

            return false;
        }

        public static void EnsureSafeFileForWrite(string filePath)
        {
            if (HasReparsePointOrJunctionInPath(filePath, rejectAnyLeafOrParentReparsePoint: true))
            {
                throw new IOException($"Refusing to write through a reparse point or symbolic link: '{filePath}'.");
            }
        }

        public static void EnsureSafeFileForRead(string filePath)
        {
            if (HasReparsePointOrJunctionInPath(filePath, rejectAnyLeafOrParentReparsePoint: true))
            {
                throw new IOException($"Refusing to read through a reparse point or symbolic link: '{filePath}'.");
            }
        }

        public static DirectoryInfo EnsureSafeDirectoryExists(
            string directoryPath,
            bool rejectAnyLeafOrParentReparsePoint = false)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                throw new ArgumentException("Directory path cannot be empty.", nameof(directoryPath));

            string fullPath = TrimTrailingDirectorySeparatorsUnlessRoot(Path.GetFullPath(directoryPath));
            if (HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint) ||
                IsReparsePoint(fullPath))
            {
                throw new IOException($"Refusing to create or use directory through a reparse point or symbolic link: '{fullPath}'.");
            }

            DirectoryInfo dirInfo = Directory.CreateDirectory(fullPath);
            if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
                HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint) ||
                IsReparsePoint(fullPath))
            {
                throw new IOException($"Directory resolved to an unsafe reparse point: '{fullPath}'.");
            }

            return dirInfo;
        }

        public static FileStream OpenSafeRegularFileForRead(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("File path cannot be empty.", nameof(filePath));

            string fullPath = TrimTrailingDirectorySeparatorsUnlessRoot(Path.GetFullPath(filePath));
            if (HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: true))
            {
                throw new IOException($"Refusing to open file through a reparse point or symbolic link: '{fullPath}'.");
            }

            SafeFileHandle handle = CreateFileW(
                fullPath,
                GENERIC_READ,
                FileShare.Read | FileShare.Delete,
                IntPtr.Zero,
                FileMode.Open,
                FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (err == ERROR_FILE_NOT_FOUND)
                    throw new FileNotFoundException($"File not found: '{fullPath}'.", fullPath);
                if (err == ERROR_PATH_NOT_FOUND)
                    throw new DirectoryNotFoundException($"Directory not found for '{fullPath}'.");

                throw new IOException($"Unable to safely open '{fullPath}' (Win32 error {err}).", err);
            }

            try
            {
                if (!GetFileInformationByHandle(handle, out BY_HANDLE_FILE_INFORMATION fileInfo))
                    throw new IOException($"Failed verifying attributes of opened file '{fullPath}'.");

                if ((fileInfo.FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0)
                    throw new IOException($"Refusing to read directory or reparse point '{fullPath}'.");

                var sb = new StringBuilder(512);
                uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                if (len >= sb.Capacity)
                {
                    sb.EnsureCapacity((int)len + 1);
                    len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                }

                if (len == 0 || len >= sb.Capacity)
                    throw new IOException($"Failed resolving canonical path for '{fullPath}'.");

                string finalKey = NormalizePathKey(sb.ToString(0, (int)len));
                string expectedKey = NormalizePathKey(fullPath);
                if (!string.Equals(finalKey, expectedKey, StringComparison.OrdinalIgnoreCase))
                {
                    string? parentDir = Path.GetDirectoryName(fullPath);
                    string fileName = Path.GetFileName(fullPath);
                    if (string.IsNullOrEmpty(parentDir) ||
                        !TryGetCanonicalPathKey(parentDir, out string? canonicalParent) ||
                        string.IsNullOrEmpty(canonicalParent) ||
                        !string.Equals(finalKey, NormalizePathKey(Path.Combine(canonicalParent, fileName)), StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException($"Canonical handle path '{finalKey}' does not match '{expectedKey}'.");
                    }
                }

                return new OwnedSafeFileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private sealed class OwnedSafeFileStream : FileStream
        {
            private readonly SafeFileHandle _ownedHandle;

            public OwnedSafeFileStream(SafeFileHandle handle, FileAccess access)
                : base(handle, access)
            {
                _ownedHandle = handle;
            }

            protected override void Dispose(bool disposing)
            {
                try
                {
                    base.Dispose(disposing);
                }
                finally
                {
                    if (disposing)
                        _ownedHandle.Dispose();
                }
            }
        }

        public static bool IsSafeRegularFileWithinLimit(string? filePath, long maxBytes, out long length)
        {
            length = 0;

            if (maxBytes < 0 || HasReparsePointOrJunctionInPath(filePath, rejectAnyLeafOrParentReparsePoint: true))
                return false;

            try
            {
                var fileInfo = new FileInfo(filePath!);
                if (!fileInfo.Exists)
                    return false;

                FileAttributes attrs = fileInfo.Attributes;
                if ((attrs & (FileAttributes.Directory | FileAttributes.Device | FileAttributes.ReparsePoint)) != 0)
                    return false;

                length = fileInfo.Length;
                return length >= 0 && length <= maxBytes;
            }
            catch
            {
                length = 0;
                return false;
            }
        }

        /// <summary>
        /// Resolves a directory (following any symlink, NTFS junction, or volume mount point) to a normalized
        /// canonical key suitable for cycle detection in <see cref="DirectoryScanner"/>.
        /// Returns <c>false</c> if the target is dangling, inaccessible, or self-referential at the OS level.
        /// </summary>
        public static bool TryGetCanonicalPathKey(string path, out string? canonicalKey)
        {
            canonicalKey = null;
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                using SafeFileHandle handle = CreateFileW(
                    path,
                    0u,
                    FileShare.ReadWrite | FileShare.Delete,
                    IntPtr.Zero,
                    FileMode.Open,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero);

                if (!handle.IsInvalid)
                {
                    var sb = new StringBuilder(512);
                    uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                    if (len >= sb.Capacity)
                    {
                        sb.EnsureCapacity((int)len + 1);
                        len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, VOLUME_NAME_DOS);
                    }

                    if (len > 0 && len < sb.Capacity)
                    {
                        canonicalKey = NormalizePathKey(sb.ToString(0, (int)len));
                        return canonicalKey.Length > 0;
                    }
                }

                // Fallback for network/provider paths that do not support GetFinalPathNameByHandleW
                string fullPath = Path.GetFullPath(path);
                var dirInfo = new DirectoryInfo(fullPath);
                if (dirInfo.LinkTarget != null)
                {
                    FileSystemInfo? resolved = Directory.ResolveLinkTarget(fullPath, returnFinalTarget: true);
                    if (resolved == null || !resolved.Exists)
                        return false;

                    canonicalKey = NormalizePathKey(resolved.FullName);
                    return canonicalKey.Length > 0;
                }

                if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
                    return false;

                canonicalKey = NormalizePathKey(fullPath);
                return canonicalKey.Length > 0;
            }
            catch
            {
                return false;
            }
        }

        public static string NormalizePathKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            ReadOnlySpan<char> span = path.AsSpan().Trim();
            bool strippedExtendedUnc = false;

            if (span.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                span = span.Slice(8);
                strippedExtendedUnc = true;
            }
            else if (span.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                span = span.Slice(4);
            }

            string normalized = strippedExtendedUnc
                ? @"\\" + span.ToString()
                : span.ToString();

            string? root = Path.GetPathRoot(normalized);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(normalized, root, StringComparison.OrdinalIgnoreCase))
            {
                return root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            }

            return normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static bool ValidateScheduledTaskExecutablePath(string? exePath)
        {
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            string trimmed = exePath.Trim().Trim('"');
            if (!trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                !Path.IsPathFullyQualified(trimmed) ||
                !File.Exists(trimmed) ||
                HasReparsePointOrJunctionInPath(trimmed))
            {
                return false;
            }

            return true;
        }
    }
}
