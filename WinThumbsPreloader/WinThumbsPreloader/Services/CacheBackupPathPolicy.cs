#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Principal;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public enum BackupFolderStatus
    {
        NotSelected,
        Writable,
        WritableAdmin,
        WillBeCreated,
        WillBeCreatedAdmin,
        NotWritable,
        InvalidPath
    }

    public sealed class BackupFolderStatusInfo
    {
        public BackupFolderStatus Status { get; init; }
        public string Message { get; init; } = string.Empty;
        public string NormalizedPath { get; init; } = string.Empty;
        public bool IsRunningAsAdmin { get; init; }
        public bool CanUseForBackup =>
            Status == BackupFolderStatus.Writable ||
            Status == BackupFolderStatus.WritableAdmin ||
            Status == BackupFolderStatus.WillBeCreated ||
            Status == BackupFolderStatus.WillBeCreatedAdmin;
    }

    [SupportedOSPlatform("windows")]
    internal static class CacheBackupPathPolicy
    {
        private const string BackupFolderName = "Explorer Backup";
        private const string AppDataFolderName = "WinThumbsPreloader";
        private const string BackupInfoFileName = ".WinThumbsPreloader_BackupInfo.txt";

        private static readonly object _backupStatusCacheSync = new();
        private static readonly Dictionary<(string NormalizedPath, bool IsRunningAsAdmin, bool DirectoryExists), BackupFolderStatusInfo> _backupFolderStatusCache = new();
        private static (string BaseDirectory, bool IsRunningAsAdmin, string Path)? _cachedRecommendedBackupPath;

        private static string PortableBackupPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BackupFolderName);

        private static string LocalAppDataBackupPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDataFolderName, BackupFolderName);

        public static event EventHandler? BackupInfoChanged;
        public static event EventHandler? BackupPathChanged;

        public static void NotifyBackupInfoChanged()
        {
            BackupInfoChanged?.Invoke(null, EventArgs.Empty);
        }

        public static void NotifyBackupPathChanged()
        {
            InvalidateBackupFolderStatusCache();
            BackupPathChanged?.Invoke(null, EventArgs.Empty);
            NotifyBackupInfoChanged();
        }

        internal static void InvalidateBackupFolderStatusCache()
        {
            lock (_backupStatusCacheSync)
            {
                _backupFolderStatusCache.Clear();
                _cachedRecommendedBackupPath = null;
            }
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static BackupFolderStatusInfo GetBackupFolderStatusInfo(string? selectedPath)
            => GetBackupFolderStatusInfo(selectedPath, bypassCache: false);

        public static BackupFolderStatusInfo GetBackupFolderStatusInfo(string? selectedPath, bool bypassCache)
        {
            bool runningAsAdmin = IsRunningAsAdministrator();

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.NotSelected,
                    Message = "Status: No backup folder selected.",
                    NormalizedPath = string.Empty,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            string normalizedPath;

            try
            {
                normalizedPath = NormalizeFolderPath(selectedPath);
            }
            catch
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Invalid path.",
                    NormalizedPath = selectedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            if (IsSameOrUnder(normalizedPath, CacheInventory.DefaultExplorerCacheDirectory) ||
                IsSameOrUnder(normalizedPath, CacheInventory.ExplorerCacheDirectory))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Cannot use the Explorer cache folder.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(normalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(normalizedPath))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Refusing reparse-point or junction path.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            bool exists = Directory.Exists(normalizedPath);
            var cacheKey = (NormalizedPath: normalizedPath.ToUpperInvariant(), IsRunningAsAdmin: runningAsAdmin, DirectoryExists: exists);
            if (!bypassCache)
            {
                lock (_backupStatusCacheSync)
                {
                    if (_backupFolderStatusCache.TryGetValue(cacheKey, out BackupFolderStatusInfo? cached))
                        return cached;
                }
            }

            bool restricted = IsRestrictedPath(normalizedPath);
            BackupFolderStatusInfo evaluated;

            try
            {
                if (exists)
                {
                    if (CanWriteToExistingDirectory(normalizedPath, out _))
                    {
                        evaluated = runningAsAdmin && restricted
                            ? new BackupFolderStatusInfo
                            {
                                Status = BackupFolderStatus.WritableAdmin,
                                Message = "Status: Writable (admin).",
                                NormalizedPath = normalizedPath,
                                IsRunningAsAdmin = runningAsAdmin
                            }
                            : new BackupFolderStatusInfo
                            {
                                Status = BackupFolderStatus.Writable,
                                Message = "Status: Writable.",
                                NormalizedPath = normalizedPath,
                                IsRunningAsAdmin = runningAsAdmin
                            };
                    }
                    else
                    {
                        evaluated = new BackupFolderStatusInfo
                        {
                            Status = BackupFolderStatus.NotWritable,
                            Message = "Status: Not writable.",
                            NormalizedPath = normalizedPath,
                            IsRunningAsAdmin = runningAsAdmin
                        };
                    }
                }
                else
                {
                    string? parent = FindExistingParentDirectory(normalizedPath);

                    if (string.IsNullOrWhiteSpace(parent) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(parent, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(parent))
                    {
                        evaluated = new BackupFolderStatusInfo
                        {
                            Status = BackupFolderStatus.InvalidPath,
                            Message = "Status: Invalid path.",
                            NormalizedPath = normalizedPath,
                            IsRunningAsAdmin = runningAsAdmin
                        };
                    }
                    else
                    {
                        bool parentRestricted = IsRestrictedPath(parent);

                        if (CanWriteToExistingDirectory(parent, out _))
                        {
                            evaluated = runningAsAdmin && (restricted || parentRestricted)
                                ? new BackupFolderStatusInfo
                                {
                                    Status = BackupFolderStatus.WillBeCreatedAdmin,
                                    Message = "Status: Folder will be created (admin).",
                                    NormalizedPath = normalizedPath,
                                    IsRunningAsAdmin = runningAsAdmin
                                }
                                : new BackupFolderStatusInfo
                                {
                                    Status = BackupFolderStatus.WillBeCreated,
                                    Message = "Status: Folder will be created.",
                                    NormalizedPath = normalizedPath,
                                    IsRunningAsAdmin = runningAsAdmin
                                };
                        }
                        else
                        {
                            evaluated = new BackupFolderStatusInfo
                            {
                                Status = BackupFolderStatus.NotWritable,
                                Message = "Status: Not writable.",
                                NormalizedPath = normalizedPath,
                                IsRunningAsAdmin = runningAsAdmin
                            };
                        }
                    }
                }
            }
            catch
            {
                evaluated = new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.NotWritable,
                    Message = "Status: Not writable.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            lock (_backupStatusCacheSync)
            {
                _backupFolderStatusCache[cacheKey] = evaluated;
            }
            return evaluated;
        }

        private static string? FindExistingParentDirectory(string path)
        {
            try
            {
                DirectoryInfo? directory = new DirectoryInfo(path);

                while (directory != null)
                {
                    if (directory.Exists)
                        return directory.FullName;

                    directory = directory.Parent;
                }
            }
            catch { }

            return null;
        }

        private static string GetBackupInfoFilePath(string backupFolder)
        {
            return Path.Combine(backupFolder, BackupInfoFileName);
        }

        internal static void SaveLastBackupDateTimeForFolder(string backupFolder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(backupFolder))
                    return;

                Directory.CreateDirectory(backupFolder);

                string infoFile = GetBackupInfoFilePath(backupFolder);

                File.WriteAllText(infoFile, DateTimeOffset.Now.ToString("O"));

                WriteLine("Last backup date saved for folder: " + backupFolder, LoggingFrequency.GUILogging);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to save last backup date: " + ex.Message, LoggingFrequency.GUILogging);
            }
        }

        internal static void DeleteLastBackupDateTimeForFolder(string backupFolder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(backupFolder))
                    return;

                string infoFile = GetBackupInfoFilePath(backupFolder);

                if (File.Exists(infoFile))
                    File.Delete(infoFile);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to delete last backup date file: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static DateTimeOffset? GetLastBackupDateTimeForFolder(string? backupFolder)
        {
            if (string.IsNullOrWhiteSpace(backupFolder))
                return null;

            string normalizedFolder;

            try
            {
                normalizedFolder = NormalizeFolderPath(backupFolder);
            }
            catch
            {
                return null;
            }

            if (!Directory.Exists(normalizedFolder))
                return null;

            string[] backupFiles;

            try
            {
                backupFiles = Directory.GetFiles(normalizedFolder, "thumbcache_*.db", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return null;
            }

            if (backupFiles.Length == 0)
                return null;

            string infoFile = GetBackupInfoFilePath(normalizedFolder);

            try
            {
                if (File.Exists(infoFile))
                {
                    string text = File.ReadAllText(infoFile).Trim();

                    if (DateTimeOffset.TryParse(text, out DateTimeOffset parsed))
                        return parsed.ToLocalTime();
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to read last backup date file: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            try
            {
                DateTime newestWriteTimeUtc = backupFiles
                    .Select(File.GetLastWriteTimeUtc)
                    .OrderByDescending(x => x)
                    .FirstOrDefault();

                if (newestWriteTimeUtc != default)
                    return new DateTimeOffset(newestWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
            }
            catch (Exception ex)
            {
                WriteLine("Failed to infer last backup date from backup files: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            return null;
        }

        public static string GetBackupPathForDisplay()
        {
            return TryGetBackupPath(out string path) ? path : "N/A";
        }

        public static bool TryGetBackupPath(out string backupFolder)
        {
            backupFolder = null!;

            string savedPath = Settings.Default.BackupCacheFolderPath;

            if (string.IsNullOrWhiteSpace(savedPath))
                return false;

            try
            {
                backupFolder = NormalizeFolderPath(savedPath);
                return true;
            }
            catch
            {
                backupFolder = null!;
                return false;
            }
        }

        public static string GetRecommendedDefaultBackupPath()
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            bool isAdmin = IsRunningAsAdministrator();

            lock (_backupStatusCacheSync)
            {
                if (_cachedRecommendedBackupPath is { } cached &&
                    string.Equals(cached.BaseDirectory, baseDirectory, StringComparison.OrdinalIgnoreCase) &&
                    cached.IsRunningAsAdmin == isAdmin)
                {
                    return cached.Path;
                }
            }

            string resolved = (!IsRestrictedPath(baseDirectory) && CanWriteToExistingDirectory(baseDirectory, out _))
                ? PortableBackupPath
                : LocalAppDataBackupPath;

            lock (_backupStatusCacheSync)
            {
                _cachedRecommendedBackupPath = (baseDirectory, isAdmin, resolved);
            }

            return resolved;
        }

        internal static bool TrySetBackupFolderPath(
            string? selectedPath,
            bool confirmAdminWarning,
            out string message,
            out bool requiresAdminConfirmation,
            out BackupFolderStatusInfo statusInfo)
        {
            message = string.Empty;
            requiresAdminConfirmation = false;
            statusInfo = GetBackupFolderStatusInfo(selectedPath, bypassCache: true);

            string normalizedPath;

            try
            {
                normalizedPath = NormalizeFolderPath(selectedPath);
            }
            catch (Exception ex)
            {
                message = "Invalid backup folder path: " + ex.Message;
                return false;
            }

            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                message = "No backup folder path was selected.";
                return false;
            }

            if (IsSameOrUnder(normalizedPath, CacheInventory.DefaultExplorerCacheDirectory))
            {
                message = "The backup folder cannot be inside the Explorer thumbnail cache folder.";
                return false;
            }

            if (!statusInfo.CanUseForBackup)
            {
                message = statusInfo.Message;
                return false;
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(statusInfo.NormalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(statusInfo.NormalizedPath))
            {
                message = "The backup folder cannot be or traverse a reparse point or junction.";
                return false;
            }

            if ((statusInfo.Status == BackupFolderStatus.WritableAdmin ||
                 statusInfo.Status == BackupFolderStatus.WillBeCreatedAdmin) &&
                !confirmAdminWarning)
            {
                requiresAdminConfirmation = true;
                message = statusInfo.Message;
                return false;
            }

            try
            {
                DirectoryInfo dirInfo = Directory.CreateDirectory(statusInfo.NormalizedPath);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    message = "The backup folder cannot be a reparse point.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = "Failed to create backup folder: " + ex.Message;
                return false;
            }

            lock (CacheService.SettingsSync)
            {
                Settings.Default.BackupCacheFolderPath = statusInfo.NormalizedPath;
                Settings.Default.Save();
            }

            NotifyBackupPathChanged();

            message = "Backup folder set to: " + statusInfo.NormalizedPath + ".";
            WriteLine(message, LoggingFrequency.GUILogging);

            return true;
        }

        internal static string NormalizeFolderPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            return Path.GetFullPath(expanded);
        }

        internal static bool TryEnsureWritableBackupFolder(string folder, out string message)
        {
            message = string.Empty;

            try
            {
                Directory.CreateDirectory(folder);

                string testFile = Path.Combine(folder, ".WinThumbsPreloader_WriteTest_" + Guid.NewGuid().ToString("N") + ".tmp");

                File.WriteAllText(testFile, "test");
                File.Delete(testFile);

                return true;
            }
            catch (Exception ex)
            {
                if (IsLikelyPermissionDenied(ex))
                {
                    message =
                        "Windows denied permission to write to the selected backup folder. \n\n" +
                        "Choose a different folder, such as your AppData folder, Documents folder, or another writable location. \n\n" +
                        "Folder:\n" + folder;
                }
                else
                {
                    message =
                        "The selected backup folder could not be created or written to.\n\n" +
                        "Folder:\n" + folder + "\n\n" +
                        "Error:\n" + ex.Message;
                }

                WriteLine("Backup folder write test failed: " + ex.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        private static bool CanWriteToExistingDirectory(string folder, out string message)
        {
            message = string.Empty;

            try
            {
                if (!Directory.Exists(folder))
                {
                    message = "Folder does not exist.";
                    return false;
                }

                string testFile = Path.Combine(folder, ".WinThumbsPreloader_WriteTest_" + Guid.NewGuid().ToString("N") + ".tmp");

                File.WriteAllText(testFile, "test");
                File.Delete(testFile);

                return true;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return false;
            }
        }

        private static bool IsRestrictedPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

            return IsSameOrUnder(path, programFiles) ||
                   IsSameOrUnder(path, programFilesX86) ||
                   IsSameOrUnder(path, windows);
        }

        private static bool IsSameOrUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
                return false;

            try
            {
                string normalizedPath = NormalizeForCompare(path);
                string normalizedRoot = NormalizeForCompare(root);

                return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeForCompare(string path)
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        internal static bool IsLikelyPermissionDenied(Exception ex)
        {
            return ex is UnauthorizedAccessException ||
                   ex is SecurityException ||
                   ((uint)ex.HResult == 0x80070005);
        }
    }
}
