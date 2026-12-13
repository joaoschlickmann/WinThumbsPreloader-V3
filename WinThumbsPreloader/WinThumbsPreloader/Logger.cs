using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using WinThumbsPreloader.Properties;

namespace WinThumbsPreloader
{
    public static class Logger
    {
        private const string LogFilePrefix = "WinThumbsPreloaderLog_";
        private const string LogFileSearchPattern = LogFilePrefix + "*.txt";
        private const long BytesPerMegabyte = 1024L * 1024L;
        private const long OpenFailureBackoffMs = 30_000;

        private static readonly object SyncRoot = new object();
        private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(10);

        private static bool loggerInitialized;
        private static string logFilePath;
        private static string activeLogDirectory;
        private static StreamWriter logStreamWriter;
        private static FileStream logFileStream;
        private static DateTime lastMaintenanceUtc = DateTime.MinValue;
        private static long _lastOpenFailureTickMs;
        private static string _lastFailedDirectory;
        private static int _openFailureAttempts;
        private static int _logFrequency = (int)ReadLoggingFrequency();

        public static LoggingFrequency currentLoggingFrequency
        {
            get => (LoggingFrequency)Volatile.Read(ref _logFrequency);
            set => Volatile.Write(ref _logFrequency, (int)value);
        }

        public enum LoggingFrequency
        {
            NoLogging,
            PreloaderLogging,
            GUILogging,
            AllLogging,
            DebugLogging
        }

        public enum LogFolderStatus
        {
            NotSelected,
            DefaultFolder,
            Writable,
            WritableAdmin,
            WillBeCreated,
            WillBeCreatedAdmin,
            NotWritable,
            InvalidPath
        }

        public sealed class LogFolderStatusInfo
        {
            public LogFolderStatus Status { get; init; }
            public string Message { get; init; }
            public string NormalizedPath { get; init; }
            public bool IsRunningAsAdmin { get; init; }
            public bool UsesDefaultPath { get; init; }

            public bool CanUseForLogging =>
                Status == LogFolderStatus.DefaultFolder ||
                Status == LogFolderStatus.Writable ||
                Status == LogFolderStatus.WritableAdmin ||
                Status == LogFolderStatus.WillBeCreated ||
                Status == LogFolderStatus.WillBeCreatedAdmin;
        }

        public sealed class LogCleanupResult
        {
            public int DeletedByAge { get; internal set; }
            public int FailedDeletes { get; internal set; }
            public long BytesFreed { get; internal set; }
            public int TotalDeleted => DeletedByAge;
        }

        public static LoggingFrequency LogFrequency
        {
            get => (LoggingFrequency)Volatile.Read(ref _logFrequency);
            set => Volatile.Write(ref _logFrequency, (int)value);
        }

        internal static int OpenFailureAttemptsInWindowForTests => Volatile.Read(ref _openFailureAttempts);

        internal static void ResetFailureBackoffForTests()
        {
            lock (SyncRoot)
            {
                _lastOpenFailureTickMs = 0;
                _lastFailedDirectory = null;
                Interlocked.Exchange(ref _openFailureAttempts, 0);
            }
        }

        public static string LastError { get; private set; } = string.Empty;

        public static void InitializeLogger()
        {
            lock (SyncRoot)
            {
                InitializeLoggerCoreNoLock(resetFailureBackoff: true);
            }
        }

        private static void InitializeLoggerCoreNoLock(bool resetFailureBackoff)
        {
            if (resetFailureBackoff)
            {
                _lastOpenFailureTickMs = 0;
                _lastFailedDirectory = null;
                Interlocked.Exchange(ref _openFailureAttempts, 0);
            }

            LogFrequency = ReadLoggingFrequency();
            LastError = string.Empty;

            string requestedDirectory = GetConfiguredLogDirectoryNoLock();
            if (!LoggingEnabledNoLock())
            {
                CloseWriterNoLock();
                return;
            }

            if (string.IsNullOrWhiteSpace(requestedDirectory))
            {
                CloseWriterNoLock();
                LastError = "Logging is enabled, but no logger folder has been selected.";
                return;
            }

            RunMaintenanceNoLock(requestedDirectory);
            if (loggerInitialized && logStreamWriter != null && LogFolderValidator.PathsEqual(activeLogDirectory, requestedDirectory))
                return;

            CloseWriterNoLock();
            if (!TryOpenNewLogFileNoLock(requestedDirectory, out Exception openException))
            {
                LastError = $"Failed to open the selected log folder '{requestedDirectory}': " + openException.Message;
                Debug.WriteLine(LastError);
                return;
            }

            WriteRawNoLock("Logger initialized - InitializeLogger()");
            WriteRawNoLock($"Logging frequency: {LogFrequency}");
            WriteRawNoLock($"Logging to file: {logFilePath}");
        }

        public static void WriteLine(string message, LoggingFrequency frequency)
        {
            if (!ShouldLog(frequency))
                return;

            lock (SyncRoot)
            {
                if (!ShouldLogNoLock(frequency))
                    return;

                EnsureLoggerReadyNoLock();
                if (!loggerInitialized || logStreamWriter == null)
                    return;

                RotateLogFileIfNeededNoLock();
                if (!loggerInitialized || logStreamWriter == null)
                    return;

                string sanitizedMessage = (message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
                WriteRawNoLock($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: {sanitizedMessage}");

                if (DateTime.UtcNow - lastMaintenanceUtc >= MaintenanceInterval)
                    RunMaintenanceNoLock(activeLogDirectory);
            }
        }

        public static string GetRecommendedDefaultLogPath() =>
            LogFolderValidator.GetRecommendedDefaultLogPath();

        public static bool EnsureNoLoggingWithoutConfiguredPath()
        {
            lock (SyncRoot)
            {
                bool pathMissing = string.IsNullOrWhiteSpace(Settings.Default.LoggerFolderPath);
                bool settingChanged = PersistNoLoggingWhenPathMissing();

                if (pathMissing)
                {
                    LogFrequency = LoggingFrequency.NoLogging;
                    _lastOpenFailureTickMs = 0;
                    _lastFailedDirectory = null;
                    LastError = string.Empty;
                    CloseWriterNoLock();
                }

                return settingChanged;
            }
        }

        public static bool TryGetLogDirectory(out string logDirectory)
        {
            lock (SyncRoot)
            {
                logDirectory = GetLogDirectoryNoLock();
                return !string.IsNullOrWhiteSpace(logDirectory);
            }
        }

        public static string GetLogFolderPathForDisplay()
        {
            lock (SyncRoot)
            {
                string configuredPath = GetConfiguredLogDirectoryNoLock();
                return string.IsNullOrWhiteSpace(configuredPath) ? "N/A" : configuredPath;
            }
        }

        public static LogFolderStatusInfo GetLogFolderStatusInfo(string selectedPath) =>
            LogFolderValidator.GetLogFolderStatusInfo(selectedPath);

        public static bool TryValidateLogFolderPath(string selectedPath, System.Windows.Forms.IWin32Window owner, out string normalizedPath, out string message) =>
            LogFolderValidator.TryValidateLogFolderPath(selectedPath, owner, out normalizedPath, out message);

        public static bool TryValidateLogFolderPath(
            string selectedPath, bool confirmAdminWarning, out string normalizedPath, out string message, out bool requiresAdminConfirmation) =>
            LogFolderValidator.TryValidateLogFolderPath(selectedPath, confirmAdminWarning, out normalizedPath, out message, out requiresAdminConfirmation);

        public static long GetTotalLogsSize()
        {
            lock (SyncRoot)
            {
                string directory = GetLogDirectoryNoLock();
                return string.IsNullOrWhiteSpace(directory)
                    ? 0
                    : GetLogFilesNoLock(directory).Sum(file => SafeReadFileInfo(file, static f => f.Length, 0L));
            }
        }

        public static LogCleanupResult RunMaintenanceNow()
        {
            lock (SyncRoot)
            {
                string directory = GetLogDirectoryNoLock();
                return string.IsNullOrWhiteSpace(directory) ? new LogCleanupResult() : RunMaintenanceNoLock(directory);
            }
        }

        public static bool TryClearAllLogs(out int deletedCount, out int failedCount, out string message)
        {
            lock (SyncRoot)
            {
                deletedCount = 0;
                failedCount = 0;

                string directory = GetLogDirectoryNoLock();
                if (string.IsNullOrWhiteSpace(directory))
                {
                    message = "No logger folder has been selected.";
                    return false;
                }

                bool reopenLogger = LoggingEnabledNoLock();
                CloseWriterNoLock();

                foreach (FileInfo file in GetLogFilesNoLock(directory))
                {
                    if (TryDeleteFile(file))
                        deletedCount++;
                    else
                        failedCount++;
                }

                if (reopenLogger) TryOpenNewLogFileNoLock(directory, out _);

                if (failedCount == 0)
                {
                    message = reopenLogger
                        ? $"Cleared {deletedCount} log file(s). A new active log file was created."
                        : $"Cleared {deletedCount} log file(s).";
                    return true;
                }

                message = $"Deleted {deletedCount} log file(s), but {failedCount} file(s) could not be deleted because they were in use or inaccessible.";
                return false;
            }
        }

        private static bool PersistNoLoggingWhenPathMissing()
        {
            if (!string.IsNullOrWhiteSpace(Settings.Default.LoggerFolderPath))
                return false;

            int noLoggingValue = (int)LoggingFrequency.NoLogging;
            if (Settings.Default.LoggingFrequency == noLoggingValue)
                return false;

            try
            {
                Settings.Default.LoggingFrequency = noLoggingValue;
                Settings.Default.Save();
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("Failed to save NoLogging for a missing log path: " + ex.Message);
                return false;
            }
        }

        private static LoggingFrequency ReadLoggingFrequency()
        {
            if (string.IsNullOrWhiteSpace(Settings.Default.LoggerFolderPath))
            {
                PersistNoLoggingWhenPathMissing();
                return LoggingFrequency.NoLogging;
            }

            int value = Settings.Default.LoggingFrequency;
            return Enum.IsDefined(typeof(LoggingFrequency), value)
                ? (LoggingFrequency)value
                : LoggingFrequency.NoLogging;
        }

        private static bool LoggingEnabledNoLock() => LogFrequency != LoggingFrequency.NoLogging;

        internal static bool ShouldLog(LoggingFrequency frequency) => ShouldLogNoLock(frequency);

        private static bool ShouldLogNoLock(LoggingFrequency frequency)
        {
            LoggingFrequency current = LogFrequency;
            return current switch
            {
                LoggingFrequency.NoLogging => false,
                LoggingFrequency.PreloaderLogging => frequency == LoggingFrequency.PreloaderLogging || frequency == LoggingFrequency.AllLogging,
                LoggingFrequency.GUILogging => frequency == LoggingFrequency.GUILogging || frequency == LoggingFrequency.AllLogging,
                LoggingFrequency.AllLogging => frequency == LoggingFrequency.PreloaderLogging || frequency == LoggingFrequency.GUILogging || frequency == LoggingFrequency.AllLogging,
                LoggingFrequency.DebugLogging => frequency != LoggingFrequency.NoLogging,
                _ => false
            };
        }

        private static void EnsureLoggerReadyNoLock()
        {
            string desiredDirectory = GetConfiguredLogDirectoryNoLock();
            if (string.IsNullOrWhiteSpace(desiredDirectory))
            {
                CloseWriterNoLock();
                LastError = "Logging is enabled, but no logger folder has been selected.";
                return;
            }

            if (loggerInitialized && logStreamWriter != null && LogFolderValidator.PathsEqual(activeLogDirectory, desiredDirectory))
                return;

            long lastFailTick = _lastOpenFailureTickMs;
            if (lastFailTick != 0 &&
                !string.IsNullOrWhiteSpace(_lastFailedDirectory) &&
                LogFolderValidator.PathsEqual(_lastFailedDirectory, desiredDirectory) &&
                (Environment.TickCount64 - lastFailTick) < OpenFailureBackoffMs)
            {
                return;
            }

            InitializeLoggerCoreNoLock(resetFailureBackoff: false);
        }

        private static bool TryOpenNewLogFileNoLock(string directory, out Exception exception)
        {
            exception = null;
            if (string.IsNullOrWhiteSpace(directory))
            {
                exception = new InvalidOperationException("No logger folder has been selected.");
                CloseWriterNoLock();
                return false;
            }

            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(directory, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(directory))
                {
                    throw new IOException("Refusing to write log files inside a reparse-point or junction directory.");
                }

                DirectoryInfo dirInfo = Directory.CreateDirectory(directory);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Refusing to write log files inside a reparse-point directory.");

                int processId = Environment.ProcessId;
                DateTime now = DateTime.Now;

                for (int sequence = 0; sequence < 100; sequence++)
                {
                    // The PID distinguishes simultaneously running processes; numeric suffix avoids same-second collisions.
                    string collisionSuffix = sequence == 0 ? string.Empty : $"_{sequence}";
                    string candidatePath = Path.Combine(directory, $"{LogFilePrefix}{now:yyyyMMdd_HHmmss}_{processId}{collisionSuffix}.txt");

                    try
                    {
                        logFileStream = new FileStream(candidatePath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        logStreamWriter = new StreamWriter(logFileStream) { AutoFlush = true };
                        logFilePath = candidatePath;
                        activeLogDirectory = directory;
                        loggerInitialized = true;
                        _lastOpenFailureTickMs = 0;
                        _lastFailedDirectory = null;
                        return true;
                    }
                    catch (IOException) when (File.Exists(candidatePath))
                    {
                    }
                }

                throw new IOException("Could not create a unique log file name.");
            }
            catch (Exception ex)
            {
                exception = ex;
                _lastOpenFailureTickMs = Environment.TickCount64;
                _lastFailedDirectory = directory;
                Interlocked.Increment(ref _openFailureAttempts);
                CloseWriterNoLock();
                return false;
            }
        }

        private static void RotateLogFileIfNeededNoLock()
        {
            if (!loggerInitialized || logFileStream == null || logFileStream.Length < GetMaxLogFileSizeBytesNoLock())
                return;

            string directory = activeLogDirectory;
            WriteRawNoLock($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: Maximum log-file size reached. Rotating to a new file.");
            CloseWriterNoLock();

            if (!TryOpenNewLogFileNoLock(directory, out Exception exception))
            {
                LastError = "Failed to rotate log file: " + exception.Message;
                Debug.WriteLine(LastError);
                return;
            }

            WriteRawNoLock($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}: Logger continued in a new rotated log file.");
            RunMaintenanceNoLock(directory);
        }

        private static void WriteRawNoLock(string message)
        {
            try
            {
                logStreamWriter?.WriteLine(message);
            }
            catch (Exception ex)
            {
                LastError = "Failed to write to the log file: " + ex.Message;
                Debug.WriteLine(LastError);
            }
        }

        private static void CloseWriterNoLock()
        {
            try { logStreamWriter?.Flush(); } catch { }
            try { logStreamWriter?.Dispose(); } catch { }
            try { logFileStream?.Dispose(); } catch { }

            logStreamWriter = null;
            logFileStream = null;
            logFilePath = null;
            activeLogDirectory = null;
            loggerInitialized = false;
        }

        private static LogCleanupResult RunMaintenanceNoLock(string directory)
        {
            LogCleanupResult result = new LogCleanupResult();
            lastMaintenanceUtc = DateTime.UtcNow;

            if (!Settings.Default.AutoDeleteLogsByAge || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return result;

            DateTime cutoffUtc = DateTime.UtcNow.AddDays(-Math.Max(1, Settings.Default.LogRetentionDays));

            foreach (FileInfo file in GetLogFilesNoLock(directory)
                .Where(file => !IsCurrentLogFileNoLock(file.FullName))
                .Where(file => SafeReadFileInfo(file, static f => f.LastWriteTimeUtc, DateTime.MaxValue) < cutoffUtc)
                .OrderBy(file => SafeReadFileInfo(file, static f => f.LastWriteTimeUtc, DateTime.MaxValue)))
            {
                long length = SafeReadFileInfo(file, static f => f.Length, 0L);
                if (TryDeleteFile(file))
                {
                    result.DeletedByAge++;
                    result.BytesFreed += length;
                }
                else
                {
                    result.FailedDeletes++;
                }
            }

            return result;
        }

        private static long GetMaxLogFileSizeBytesNoLock()
        {
            long megabytes = Math.Max(1, Settings.Default.MaxLogFileSizeMB);
            return megabytes > long.MaxValue / BytesPerMegabyte ? long.MaxValue : megabytes * BytesPerMegabyte;
        }

        private static string GetConfiguredLogDirectoryNoLock()
        {
            string savedPath = Settings.Default.LoggerFolderPath;
            if (string.IsNullOrWhiteSpace(savedPath))
                return null;

            try { return LogFolderValidator.NormalizeFolderPath(savedPath); }
            catch { return null; }
        }

        private static string GetLogDirectoryNoLock() =>
            !string.IsNullOrWhiteSpace(activeLogDirectory) ? activeLogDirectory : GetConfiguredLogDirectoryNoLock();

        private static List<FileInfo> GetLogFilesNoLock(string directory)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                    return new List<FileInfo>();

                return new DirectoryInfo(directory).EnumerateFiles(LogFileSearchPattern, SearchOption.TopDirectoryOnly).ToList();
            }
            catch { return new List<FileInfo>(); }
        }

        private static bool IsCurrentLogFileNoLock(string path) =>
            !string.IsNullOrWhiteSpace(logFilePath) && LogFolderValidator.PathsEqual(path, logFilePath);

        private static bool TryDeleteFile(FileInfo file)
        {
            try
            {
                file.Refresh();
                if ((file.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    PathSecurity.HasReparsePointOrJunctionInPath(file.FullName))
                {
                    return false;
                }

                file.Delete();
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not delete old log file '{file.FullName}': {ex.Message}");
                return false;
            }
        }

        private static T SafeReadFileInfo<T>(FileInfo file, Func<FileInfo, T> selector, T fallback)
        {
            try
            {
                file.Refresh();
                return file.Exists ? selector(file) : fallback;
            }
            catch { return fallback; }
        }
    }
}
