#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public sealed record PreloadRunSnapshot
    {
        public int ProcessId { get; init; }
        public long ProcessStartTimeUtcTicks { get; init; }
        public string RunId { get; init; } = string.Empty;
        public bool IsSilent { get; init; }
        public bool IsScheduled { get; init; }
        public string State { get; init; } = "Scanning";
        public IReadOnlyList<string> Paths { get; init; } = Array.Empty<string>();
        public string ActivePath { get; init; } = string.Empty;
        public int ActivePathIndex { get; init; }
        public int TotalPaths { get; init; }
        public string CurrentFile { get; init; } = string.Empty;
        public int DiscoveredItems { get; init; }
        public int ProcessedItems { get; init; }
        public bool ScanCompleted { get; init; }
        public int Percent { get; init; } = -1;
        public long CachedHits { get; init; }
        public long ExtractedCount { get; init; }
        public double ItemsPerSecond { get; init; }
        public double ElapsedSeconds { get; init; }
        public double? EstimatedRemainingSeconds { get; init; }
        public string StartedAtUtc { get; init; } = string.Empty;
        public string UpdatedAtUtc { get; init; } = string.Empty;
        public string? FinishedAtUtc { get; init; }
        public string? ErrorMessage { get; init; }
    }

    public sealed class ScheduleExecutionStatus
    {
        public bool IsTaskRunningInScheduler { get; init; }
        public bool IsPreloadingActive { get; init; }
        public string TaskStateText { get; init; } = "Not Scheduled";
        public IReadOnlyList<PreloadRunSnapshot> ActiveRuns { get; init; } = Array.Empty<PreloadRunSnapshot>();
        public PreloadRunSnapshot? LastCompletedRun { get; init; }
    }

    /// <summary>
    /// Cross-process telemetry reader and cancellation signaler for active and recently completed
    /// WinThumbsPreloader runs (including silent scheduled Task Scheduler executions).
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class PreloadProgressTracker
    {
        public const long MaxStatusFileBytes = 64L * 1024L;
        private const uint EVENT_MODIFY_STATE = 0x0002;
        private static readonly TimeSpan HeartbeatStaleWindow = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan ProcessStartTolerance = TimeSpan.FromSeconds(10);

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            MaxDepth = 8
        };

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenEventW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static string DefaultStatusDirectory =>
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinThumbsPreloader",
                "RunStatus");

        internal static string GetCancelEventName(int processId) =>
            $"Local\\WinThumbsPreloader_Cancel_{processId}";

        internal static string GetRunFileName(int processId) =>
            $"run-{processId}.json";

        internal const string LastRunFileName = "last-run.json";

        internal static bool IsSafeStatusDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(directoryPath);
                if (PathSecurity.HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(fullPath))
                {
                    return false;
                }

                if (Directory.Exists(fullPath))
                {
                    var dirInfo = new DirectoryInfo(fullPath);
                    if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                        return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool TryEnsureSafeStatusDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                return false;

            try
            {
                string fullPath = Path.GetFullPath(directoryPath);
                if (PathSecurity.HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(fullPath))
                {
                    return false;
                }

                DirectoryInfo dirInfo = Directory.CreateDirectory(fullPath);
                return (dirInfo.Attributes & FileAttributes.ReparsePoint) == 0;
            }
            catch
            {
                return false;
            }
        }

        public static IReadOnlyList<PreloadRunSnapshot> ReadActiveRuns(
            string? statusDirectoryOverride = null,
            Func<int, long, bool>? isProcessAliveOverride = null)
        {
            string statusDir = string.IsNullOrWhiteSpace(statusDirectoryOverride)
                ? DefaultStatusDirectory
                : statusDirectoryOverride;

            if (!Directory.Exists(statusDir) || !IsSafeStatusDirectory(statusDir))
                return Array.Empty<PreloadRunSnapshot>();

            var active = new List<PreloadRunSnapshot>();

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(statusDir, "run-*.json", SearchOption.TopDirectoryOnly))
                {
                    if (!PathSecurity.IsSafeRegularFileWithinLimit(filePath, MaxStatusFileBytes, out _))
                        continue;

                    PreloadRunSnapshot? snapshot = ReadSnapshotShared(filePath, out bool transientReadError);
                    if (transientReadError)
                        continue;

                    if (snapshot == null || snapshot.ProcessId <= 0)
                    {
                        TryDeleteFileSafe(filePath);
                        continue;
                    }

                    bool isAlive = isProcessAliveOverride != null
                        ? isProcessAliveOverride(snapshot.ProcessId, snapshot.ProcessStartTimeUtcTicks)
                        : IsProcessAliveAndMatching(snapshot.ProcessId, snapshot.ProcessStartTimeUtcTicks, snapshot.UpdatedAtUtc);

                    if (!isAlive)
                    {
                        TryDeleteFileSafe(filePath);
                        continue;
                    }

                    active.Add(NormalizeSnapshot(snapshot));
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed reading active preload run snapshots: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            return active
                .OrderByDescending(r => r.IsScheduled)
                .ThenByDescending(r => r.StartedAtUtc, StringComparer.Ordinal)
                .ThenBy(r => r.ProcessId)
                .ToList();
        }

        public static PreloadRunSnapshot? ReadLastCompletedRun(string? statusDirectoryOverride = null)
        {
            string statusDir = string.IsNullOrWhiteSpace(statusDirectoryOverride)
                ? DefaultStatusDirectory
                : statusDirectoryOverride;

            if (!Directory.Exists(statusDir) || !IsSafeStatusDirectory(statusDir))
                return null;

            string lastRunPath = Path.Combine(statusDir, LastRunFileName);
            if (!PathSecurity.IsSafeRegularFileWithinLimit(lastRunPath, MaxStatusFileBytes, out _))
                return null;

            PreloadRunSnapshot? snapshot = ReadSnapshotShared(lastRunPath);
            return snapshot != null ? NormalizeSnapshot(snapshot) : null;
        }

        public static bool SignalCancel(int processId)
        {
            if (processId <= 0)
                return false;

            string eventName = GetCancelEventName(processId);
            try
            {
                IntPtr eventHandle = OpenEventW(EVENT_MODIFY_STATE, false, eventName);
                if (eventHandle == IntPtr.Zero)
                    return false;

                try
                {
                    bool signaled = SetEvent(eventHandle);
                    if (signaled)
                    {
                        WriteLine($"Signaled preload cancellation for PID {processId}.", LoggingFrequency.GUILogging);
                    }
                    return signaled;
                }
                finally
                {
                    CloseHandle(eventHandle);
                }
            }
            catch (Exception ex)
            {
                WriteLine($"Failed to signal preload cancellation for PID {processId}: {ex.Message}", LoggingFrequency.GUILogging);
                return false;
            }
        }

        internal static PreloadRunSnapshot WithScheduledFlag(PreloadRunSnapshot source, bool isScheduled) =>
            source with { IsScheduled = isScheduled };

        private static PreloadRunSnapshot? ReadSnapshotShared(string filePath)
            => ReadSnapshotShared(filePath, out _);

        private static PreloadRunSnapshot? ReadSnapshotShared(string filePath, out bool transientReadError)
        {
            transientReadError = false;
            try
            {
                using var fs = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                if (fs.Length <= 0 || fs.Length > MaxStatusFileBytes)
                    return null;

                return JsonSerializer.Deserialize<PreloadRunSnapshot>(fs, JsonOptions);
            }
            catch (IOException)
            {
                transientReadError = true;
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                transientReadError = true;
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsProcessAliveAndMatching(int pid, long expectedStartTicks, string? updatedAtUtc)
        {
            if (pid <= 0)
                return false;

            try
            {
                using Process proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return false;

                try
                {
                    long actualStartTicks = proc.StartTime.ToUniversalTime().Ticks;
                    if (expectedStartTicks > 0 &&
                        Math.Abs(actualStartTicks - expectedStartTicks) > ProcessStartTolerance.Ticks)
                    {
                        return false;
                    }
                }
                catch (Win32Exception)
                {
                    // Cross-elevation boundary (e.g. non-admin GUI inspecting elevated scheduled task)
                    return IsHeartbeatFresh(updatedAtUtc);
                }
                catch (InvalidOperationException)
                {
                    return false;
                }

                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
            catch (Win32Exception)
            {
                return IsHeartbeatFresh(updatedAtUtc);
            }
        }

        private static bool IsHeartbeatFresh(string? updatedAtUtc)
        {
            if (string.IsNullOrWhiteSpace(updatedAtUtc))
                return false;

            if (!DateTimeOffset.TryParse(
                updatedAtUtc,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed))
            {
                return false;
            }

            return DateTimeOffset.UtcNow - parsed.ToUniversalTime() <= HeartbeatStaleWindow;
        }

        internal static void TryDeleteFileSafe(string filePath)
        {
            try
            {
                if (File.Exists(filePath))
                {
                    PathSecurity.EnsureSafeFileForWrite(filePath);
                    File.Delete(filePath);
                }
            }
            catch
            {
                // Ignore transient cleanup failure
            }
        }

        private static PreloadRunSnapshot NormalizeSnapshot(PreloadRunSnapshot s)
        {
            string safeCurrentFile = string.IsNullOrWhiteSpace(s.CurrentFile)
                ? string.Empty
                : Path.GetFileName(s.CurrentFile.Trim());
            if (safeCurrentFile.Length > 260)
                safeCurrentFile = safeCurrentFile.Substring(0, 260);

            int totalPaths = Math.Max(0, s.TotalPaths);
            int activeIdx = totalPaths > 0 ? Math.Clamp(s.ActivePathIndex, 0, totalPaths) : Math.Max(0, s.ActivePathIndex);

            return s with
            {
                RunId = s.RunId ?? string.Empty,
                State = string.IsNullOrWhiteSpace(s.State) ? "Processing" : s.State,
                Paths = s.Paths ?? Array.Empty<string>(),
                ActivePath = s.ActivePath ?? string.Empty,
                ActivePathIndex = activeIdx,
                TotalPaths = totalPaths,
                CurrentFile = safeCurrentFile,
                DiscoveredItems = Math.Max(0, s.DiscoveredItems),
                ProcessedItems = Math.Max(0, s.ProcessedItems),
                Percent = Math.Clamp(s.Percent, -1, 100),
                CachedHits = Math.Max(0, s.CachedHits),
                ExtractedCount = Math.Max(0, s.ExtractedCount),
                ItemsPerSecond = Math.Max(0, s.ItemsPerSecond),
                ElapsedSeconds = Math.Max(0, s.ElapsedSeconds),
                EstimatedRemainingSeconds = s.EstimatedRemainingSeconds.HasValue
                    ? Math.Max(0, s.EstimatedRemainingSeconds.Value)
                    : null,
                StartedAtUtc = s.StartedAtUtc ?? string.Empty,
                UpdatedAtUtc = s.UpdatedAtUtc ?? string.Empty
            };
        }
    }
}
