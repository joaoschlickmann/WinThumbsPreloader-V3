using System;
using System.IO;
using System.Windows.Forms;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    internal static class LogFolderValidator
    {
        private const string AppDataFolderName = "WinThumbsPreloader";
        private const string LogFolderName = "WinThumbsPreloader Logs";

        private static readonly Lazy<string> RecommendedDefaultLogPath =
            new Lazy<string>(DetermineRecommendedDefaultLogPath);

        private static string PortableLogPath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LogFolderName);

        private static string LocalAppDataLogPath =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppDataFolderName,
                LogFolderName);

        public static string GetRecommendedDefaultLogPath() => RecommendedDefaultLogPath.Value;

        public static LogFolderStatusInfo GetLogFolderStatusInfo(string selectedPath)
        {
            bool runningAsAdmin = Program.IsRunningAsAdministrator();

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return CreateStatusInfo(LogFolderStatus.NotSelected, "Status: N/A", string.Empty, runningAsAdmin);
            }

            string normalizedPath;
            try
            {
                normalizedPath = NormalizeFolderPath(selectedPath);
            }
            catch
            {
                return CreateStatusInfo(LogFolderStatus.InvalidPath, "Status: Invalid logger folder path.", selectedPath, runningAsAdmin);
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(normalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(normalizedPath))
            {
                return CreateStatusInfo(LogFolderStatus.InvalidPath, "Status: Refusing reparse-point or junction logger folder.", normalizedPath, runningAsAdmin);
            }

            bool restricted = IsRestrictedPath(normalizedPath);

            try
            {
                if (Directory.Exists(normalizedPath))
                {
                    if (CanWriteToExistingDirectory(normalizedPath, out _))
                    {
                        return runningAsAdmin && restricted
                            ? CreateStatusInfo(LogFolderStatus.WritableAdmin, "Status: Writable (admin).", normalizedPath, true)
                            : CreateStatusInfo(LogFolderStatus.Writable, "Status: Writable.", normalizedPath, runningAsAdmin);
                    }

                    return CreateStatusInfo(LogFolderStatus.NotWritable, "Status: Not writable.", normalizedPath, runningAsAdmin);
                }

                string existingParent = FindExistingParentDirectory(normalizedPath);
                if (string.IsNullOrWhiteSpace(existingParent) ||
                    PathSecurity.HasReparsePointOrJunctionInPath(existingParent, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(existingParent))
                {
                    return CreateStatusInfo(LogFolderStatus.InvalidPath, "Status: Invalid path.", normalizedPath, runningAsAdmin);
                }

                bool parentRestricted = IsRestrictedPath(existingParent);
                if (CanWriteToExistingDirectory(existingParent, out _))
                {
                    return runningAsAdmin && (restricted || parentRestricted)
                        ? CreateStatusInfo(LogFolderStatus.WillBeCreatedAdmin, "Status: Folder will be created (admin).", normalizedPath, true)
                        : CreateStatusInfo(LogFolderStatus.WillBeCreated, "Status: Folder will be created.", normalizedPath, runningAsAdmin);
                }

                return CreateStatusInfo(LogFolderStatus.NotWritable, "Status: Not writable.", normalizedPath, runningAsAdmin);
            }
            catch
            {
                return CreateStatusInfo(LogFolderStatus.NotWritable, "Status: Not writable.", normalizedPath, runningAsAdmin);
            }
        }

        public static bool TryValidateLogFolderPath(string selectedPath, IWin32Window owner, out string normalizedPath, out string message)
        {
            if (TryValidateLogFolderPath(selectedPath, confirmAdminWarning: false, out normalizedPath, out message, out bool requiresAdminConfirmation))
            {
                return true;
            }

            if (!requiresAdminConfirmation)
            {
                return false;
            }

            DialogResult choice = MessageBox.Show(
                owner,
                message +
                Environment.NewLine +
                Environment.NewLine +
                "Logging may fail when WinThumbsPreloader is launched " +
                "normally without administrator privileges." +
                Environment.NewLine +
                Environment.NewLine +
                "Do you still want to use this folder?",
                "Logger Folder",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (choice != DialogResult.Yes)
            {
                normalizedPath = string.Empty;
                message = "Logger folder selection cancelled.";
                return false;
            }

            return TryValidateLogFolderPath(selectedPath, confirmAdminWarning: true, out normalizedPath, out message, out _);
        }

        public static bool TryValidateLogFolderPath(
            string selectedPath,
            bool confirmAdminWarning,
            out string normalizedPath,
            out string message,
            out bool requiresAdminConfirmation)
        {
            normalizedPath = string.Empty;
            message = string.Empty;
            requiresAdminConfirmation = false;

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                message = "No logger folder path was selected.";
                return false;
            }

            LogFolderStatusInfo statusInfo = GetLogFolderStatusInfo(selectedPath);
            if (!statusInfo.CanUseForLogging)
            {
                message = statusInfo.Message;
                return false;
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(statusInfo.NormalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(statusInfo.NormalizedPath))
            {
                message = "Status: Refusing reparse-point or junction logger folder.";
                return false;
            }

            if ((statusInfo.Status == LogFolderStatus.WritableAdmin || statusInfo.Status == LogFolderStatus.WillBeCreatedAdmin) &&
                !confirmAdminWarning)
            {
                requiresAdminConfirmation = true;
                normalizedPath = statusInfo.NormalizedPath;
                message = statusInfo.Message;
                return false;
            }

            try
            {
                DirectoryInfo dirInfo = Directory.CreateDirectory(statusInfo.NormalizedPath);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    message = "Refusing to use a reparse-point logger folder.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = "Failed to create logger folder: " + ex.Message;
                return false;
            }

            normalizedPath = statusInfo.NormalizedPath;
            message = "Logger folder set to: " + normalizedPath + ".";
            return true;
        }

        internal static string NormalizeFolderPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            return Path.GetFullPath(expanded).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        internal static bool PathsEqual(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second))
                return false;

            try
            {
                return NormalizeFolderPath(first).Equals(NormalizeFolderPath(second), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(first.Trim(), second.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        private static LogFolderStatusInfo CreateStatusInfo(LogFolderStatus status, string message, string normalizedPath, bool isAdmin) =>
            new LogFolderStatusInfo
            {
                Status = status,
                Message = message,
                NormalizedPath = normalizedPath,
                IsRunningAsAdmin = isAdmin,
                UsesDefaultPath = false
            };

        private static string DetermineRecommendedDefaultLogPath()
        {
            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            if (!IsRestrictedPath(baseDirectory) && CanWriteToExistingDirectory(baseDirectory, out _))
            {
                return PortableLogPath;
            }

            return LocalAppDataLogPath;
        }

        private static string FindExistingParentDirectory(string path)
        {
            try
            {
                DirectoryInfo directory = new DirectoryInfo(path);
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

        private static bool CanWriteToExistingDirectory(string directory, out string message)
        {
            message = string.Empty;
            try
            {
                if (!Directory.Exists(directory))
                {
                    message = "Folder does not exist.";
                    return false;
                }

                string testFile = Path.Combine(directory, ".WinThumbsPreloader_LogWriteTest_" + Guid.NewGuid().ToString("N") + ".tmp");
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
                string normalizedPath = NormalizeFolderPath(path);
                string normalizedRoot = NormalizeFolderPath(root);

                return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }
}
