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
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public sealed class PreloadRunSnapshot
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

        internal static PreloadRunSnapshot WithScheduledFlag(PreloadRunSnapshot source, bool isScheduled)
        {
            return new PreloadRunSnapshot
            {
                ProcessId = source.ProcessId,
                ProcessStartTimeUtcTicks = source.ProcessStartTimeUtcTicks,
                RunId = source.RunId,
                IsSilent = source.IsSilent,
                IsScheduled = isScheduled,
                State = source.State,
                Paths = source.Paths,
                ActivePath = source.ActivePath,
                ActivePathIndex = source.ActivePathIndex,
                TotalPaths = source.TotalPaths,
                CurrentFile = source.CurrentFile,
                DiscoveredItems = source.DiscoveredItems,
                ProcessedItems = source.ProcessedItems,
                ScanCompleted = source.ScanCompleted,
                Percent = source.Percent,
                CachedHits = source.CachedHits,
                ExtractedCount = source.ExtractedCount,
                ItemsPerSecond = source.ItemsPerSecond,
                ElapsedSeconds = source.ElapsedSeconds,
                EstimatedRemainingSeconds = source.EstimatedRemainingSeconds,
                StartedAtUtc = source.StartedAtUtc,
                UpdatedAtUtc = source.UpdatedAtUtc,
                FinishedAtUtc = source.FinishedAtUtc,
                ErrorMessage = source.ErrorMessage
            };
        }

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

            int discovered = Math.Max(0, s.DiscoveredItems);
            int processed = Math.Max(0, s.ProcessedItems);
            int percent = Math.Clamp(s.Percent, -1, 100);
            int totalPaths = Math.Max(0, s.TotalPaths);
            int activeIdx = totalPaths > 0 ? Math.Clamp(s.ActivePathIndex, 0, totalPaths) : Math.Max(0, s.ActivePathIndex);

            return new PreloadRunSnapshot
            {
                ProcessId = s.ProcessId,
                ProcessStartTimeUtcTicks = s.ProcessStartTimeUtcTicks,
                RunId = s.RunId ?? string.Empty,
                IsSilent = s.IsSilent,
                IsScheduled = s.IsScheduled,
                State = string.IsNullOrWhiteSpace(s.State) ? "Processing" : s.State,
                Paths = s.Paths ?? Array.Empty<string>(),
                ActivePath = s.ActivePath ?? string.Empty,
                ActivePathIndex = activeIdx,
                TotalPaths = totalPaths,
                CurrentFile = safeCurrentFile,
                DiscoveredItems = discovered,
                ProcessedItems = processed,
                ScanCompleted = s.ScanCompleted,
                Percent = percent,
                CachedHits = Math.Max(0, s.CachedHits),
                ExtractedCount = Math.Max(0, s.ExtractedCount),
                ItemsPerSecond = Math.Max(0, s.ItemsPerSecond),
                ElapsedSeconds = Math.Max(0, s.ElapsedSeconds),
                EstimatedRemainingSeconds = s.EstimatedRemainingSeconds.HasValue
                    ? Math.Max(0, s.EstimatedRemainingSeconds.Value)
                    : null,
                StartedAtUtc = s.StartedAtUtc ?? string.Empty,
                UpdatedAtUtc = s.UpdatedAtUtc ?? string.Empty,
                FinishedAtUtc = s.FinishedAtUtc,
                ErrorMessage = s.ErrorMessage
            };
        }
    }

    /// <summary>
    /// Publishes throttled cross-process progress snapshots for an active preloader run and listens
    /// for graceful cancellation signals from the GUI.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class PreloadRunReporter : IDisposable
    {
        private readonly object _sync = new();
        private readonly List<(ThumbnailsPreloader Preloader, int PathIndex)> _attached = new();
        private readonly IReadOnlyList<string> _paths;
        private readonly bool _isSilent;
        private readonly bool _isScheduled;
        private readonly string _statusDir;
        private readonly string _runFilePath;
        private readonly string _lastRunFilePath;
        private readonly int _processId;
        private readonly long _processStartTimeUtcTicks;
        private readonly string _runId;
        private readonly DateTimeOffset _startedAtUtc;
        private readonly Action? _onCancelRequested;

        private EventWaitHandle? _cancelEvent;
        private RegisteredWaitHandle? _cancelWaitReg;
        private System.Threading.Timer? _timer;
        private string? _overrideState;
        private int _cancelRequested;
        private int _completed;
        private int _disposed;
        private readonly object _fileIoSync = new();

        public bool IsCancellationRequested => Volatile.Read(ref _cancelRequested) != 0;

        private PreloadRunReporter(
            IReadOnlyList<string> paths,
            bool isSilent,
            bool isScheduled,
            Action? onCancelRequested,
            string statusDir,
            int updateIntervalMs)
        {
            _paths = paths.ToArray();
            _isSilent = isSilent;
            _isScheduled = isScheduled;
            _onCancelRequested = onCancelRequested;
            _statusDir = statusDir;
            _processId = Environment.ProcessId;
            _processStartTimeUtcTicks = TryGetCurrentProcessStartUtcTicks();
            _runId = Guid.NewGuid().ToString("N");
            _startedAtUtc = DateTimeOffset.UtcNow;
            _runFilePath = Path.Combine(_statusDir, PreloadProgressTracker.GetRunFileName(_processId));
            _lastRunFilePath = Path.Combine(_statusDir, PreloadProgressTracker.LastRunFileName);

            InitializeCancelWaitHandle();
            PublishProgress();

            int clampedInterval = Math.Clamp(updateIntervalMs, 100, 10000);
            _timer = new System.Threading.Timer(_ => OnTimerTick(), null, clampedInterval, clampedInterval);
        }

        public static PreloadRunReporter Start(
            IReadOnlyList<string> paths,
            bool isSilent,
            bool isScheduled,
            Action? onCancelRequested = null,
            string? statusDirectoryOverride = null,
            int updateIntervalMs = 500)
        {
            string dir = string.IsNullOrWhiteSpace(statusDirectoryOverride)
                ? PreloadProgressTracker.DefaultStatusDirectory
                : statusDirectoryOverride;

            PreloadProgressTracker.TryEnsureSafeStatusDirectory(dir);
            return new PreloadRunReporter(
                paths ?? Array.Empty<string>(),
                isSilent,
                isScheduled,
                onCancelRequested,
                dir,
                updateIntervalMs);
        }

        internal void AttachPreloader(ThumbnailsPreloader preloader, int oneBasedPathIndex)
        {
            if (preloader == null || Volatile.Read(ref _disposed) != 0)
                return;

            bool cancelAlreadyRequested;
            lock (_sync)
            {
                _attached.Add((preloader, oneBasedPathIndex));
                cancelAlreadyRequested = IsCancellationRequested;
            }

            if (cancelAlreadyRequested)
            {
                preloader.RequestCancel();
            }

            PublishProgress();
        }

        public void SetState(string state)
        {
            if (string.IsNullOrWhiteSpace(state))
                return;

            lock (_sync)
            {
                _overrideState = state.Trim();
            }

            PublishProgress();
        }

        public void PublishProgress()
        {
            lock (_fileIoSync)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _completed) != 0)
                    return;

                if (!PreloadProgressTracker.TryEnsureSafeStatusDirectory(_statusDir))
                    return;

                PreloadRunSnapshot snapshot = BuildSnapshot(finalState: null, errorMessage: null);
                WriteSnapshotAtomic(_runFilePath, snapshot);
            }
        }

        public void Complete(string finalState, string? errorMessage = null)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
                return;

            StopBackgroundMechanisms();

            lock (_fileIoSync)
            {
                if (PreloadProgressTracker.TryEnsureSafeStatusDirectory(_statusDir))
                {
                    if (_isScheduled || _isSilent)
                    {
                        PreloadRunSnapshot finalSnapshot = BuildSnapshot(finalState, errorMessage);
                        WriteSnapshotAtomic(_lastRunFilePath, finalSnapshot);
                    }

                    PreloadProgressTracker.TryDeleteFileSafe(_runFilePath);
                }
            }
        }

        private void OnTimerTick()
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _completed) != 0)
                return;

            PublishProgress();
        }

        private void InitializeCancelWaitHandle()
        {
            try
            {
                _cancelEvent = CreatePermissiveCancelEvent(PreloadProgressTracker.GetCancelEventName(_processId));
                _cancelWaitReg = ThreadPool.RegisterWaitForSingleObject(
                    _cancelEvent,
                    (_, timedOut) =>
                    {
                        if (!timedOut && Volatile.Read(ref _disposed) == 0)
                        {
                            HandleExternalCancelSignal();
                        }
                    },
                    null,
                    Timeout.Infinite,
                    executeOnlyOnce: true);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to register preload cancel wait handle: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        private void HandleExternalCancelSignal()
        {
            if (Interlocked.Exchange(ref _cancelRequested, 1) != 0)
                return;

            WriteLine("Received external cancellation signal for active preloader run.", LoggingFrequency.PreloaderLogging);

            List<ThumbnailsPreloader> snapshot;
            lock (_sync)
            {
                snapshot = _attached.Select(x => x.Preloader).ToList();
            }

            foreach (var preloader in snapshot)
            {
                try
                {
                    preloader.RequestCancel();
                }
                catch { }
            }

            try
            {
                _onCancelRequested?.Invoke();
            }
            catch { }
        }

        private PreloadRunSnapshot BuildSnapshot(string? finalState, string? errorMessage)
        {
            List<(ThumbnailsPreloader Preloader, int PathIndex)> attachedCopy;
            string? overrideState;
            lock (_sync)
            {
                attachedCopy = new List<(ThumbnailsPreloader, int)>(_attached);
                overrideState = _overrideState;
            }

            int totalPaths = _paths.Count;
            int discovered = 0;
            int processed = 0;
            bool anyActive = false;
            bool anyScanning = false;
            bool anyProcessing = false;
            bool allAttachedScansDone = true;

            ThumbnailsPreloader? activePreloader = null;
            int activePathIndex = totalPaths > 0 ? 1 : 0;

            foreach (var (preloader, idx) in attachedCopy)
            {
                int d = preloader.DiscoveredItemsCount;
                int p = preloader.ProcessedItemsCount;
                bool scanDone = preloader.IsScanCompleted;
                var st = preloader.state;

                discovered += Math.Max(0, d);
                processed += Math.Max(0, p);

                if (!scanDone)
                    allAttachedScansDone = false;

                if (st == ThumbnailsPreloader.ThumbnailsPreloaderState.GettingNumberOfItems)
                {
                    anyScanning = true;
                    anyActive = true;
                    activePreloader = preloader;
                    activePathIndex = idx;
                }
                else if (st == ThumbnailsPreloader.ThumbnailsPreloaderState.Processing)
                {
                    anyProcessing = true;
                    anyActive = true;
                    activePreloader = preloader;
                    activePathIndex = idx;
                }
                else if (!anyActive)
                {
                    activePreloader = preloader;
                    activePathIndex = idx;
                }
            }

            bool scanCompleted = totalPaths > 0
                ? (attachedCopy.Count >= totalPaths && allAttachedScansDone)
                : allAttachedScansDone;

            string activePath = activePreloader?.TargetPath
                ?? (_paths.Count > 0 ? _paths[0] : string.Empty);

            string currentFile = activePreloader != null
                ? Path.GetFileName(activePreloader.CurrentFileName)
                : string.Empty;
            if (currentFile.Length > 260)
                currentFile = currentFile.Substring(0, 260);

            string state;
            if (!string.IsNullOrWhiteSpace(finalState))
            {
                state = finalState!;
            }
            else if (!string.IsNullOrWhiteSpace(overrideState))
            {
                state = overrideState!;
            }
            else if (anyProcessing)
            {
                state = "Processing";
            }
            else if (anyScanning || attachedCopy.Count == 0)
            {
                state = "Scanning";
            }
            else
            {
                state = "Processing";
            }

            int percent;
            if (string.Equals(finalState, "Done", StringComparison.Ordinal))
            {
                percent = 100;
            }
            else if (!scanCompleted && discovered == 0)
            {
                percent = -1;
            }
            else if (discovered == 0 && processed == 0)
            {
                percent = scanCompleted ? 100 : -1;
            }
            else
            {
                int safeTotal = Math.Max(1, Math.Max(discovered, processed));
                int rawPct = (int)((processed * 100L) / safeTotal);
                percent = Math.Clamp(rawPct, 0, scanCompleted ? 100 : 99);
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            double elapsedSeconds = Math.Max(0.0, (now - _startedAtUtc).TotalSeconds);
            double itemsPerSec = elapsedSeconds >= 0.25 && processed > 0
                ? Math.Round(processed / elapsedSeconds, 1)
                : 0.0;

            double? etaSeconds = null;
            if (finalState == null && scanCompleted && processed > 0 && discovered > processed && itemsPerSec > 0.0)
            {
                etaSeconds = Math.Round((discovered - processed) / itemsPerSec, 1);
            }

            long cachedHits = Interlocked.Read(ref ThumbnailPreloader.CachedHitsCount);
            long extractedCount = Interlocked.Read(ref ThumbnailPreloader.ExtractedCount);

            return new PreloadRunSnapshot
            {
                ProcessId = _processId,
                ProcessStartTimeUtcTicks = _processStartTimeUtcTicks,
                RunId = _runId,
                IsSilent = _isSilent,
                IsScheduled = _isScheduled,
                State = state,
                Paths = _paths,
                ActivePath = activePath,
                ActivePathIndex = activePathIndex,
                TotalPaths = totalPaths,
                CurrentFile = currentFile,
                DiscoveredItems = discovered,
                ProcessedItems = processed,
                ScanCompleted = scanCompleted,
                Percent = percent,
                CachedHits = Math.Max(0, cachedHits),
                ExtractedCount = Math.Max(0, extractedCount),
                ItemsPerSecond = itemsPerSec,
                ElapsedSeconds = Math.Round(elapsedSeconds, 1),
                EstimatedRemainingSeconds = etaSeconds,
                StartedAtUtc = _startedAtUtc.ToString("O"),
                UpdatedAtUtc = now.ToString("O"),
                FinishedAtUtc = finalState != null ? now.ToString("O") : null,
                ErrorMessage = errorMessage
            };
        }

        private static void WriteSnapshotAtomic(string targetPath, PreloadRunSnapshot snapshot)
        {
            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                PathSecurity.EnsureSafeFileForWrite(targetPath);
                PathSecurity.EnsureSafeFileForWrite(tempPath);

                byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(snapshot, PreloadProgressTracker.JsonOptions);
                File.WriteAllBytes(tempPath, utf8);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
            }
        }

        private static EventWaitHandle CreatePermissiveCancelEvent(string name)
        {
            try
            {
                var security = new EventWaitHandleSecurity();
                var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
                var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
                security.AddAccessRule(new EventWaitHandleAccessRule(admins, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new EventWaitHandleAccessRule(system, EventWaitHandleRights.FullControl, AccessControlType.Allow));

                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                if (identity.User != null)
                {
                    security.AddAccessRule(new EventWaitHandleAccessRule(
                        identity.User,
                        EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify,
                        AccessControlType.Allow));
                }

                return EventWaitHandleAcl.Create(
                    initialState: false,
                    EventResetMode.ManualReset,
                    name,
                    out _,
                    security);
            }
            catch
            {
                return new EventWaitHandle(false, EventResetMode.ManualReset, name);
            }
        }

        private static long TryGetCurrentProcessStartUtcTicks()
        {
            try
            {
                using Process p = Process.GetCurrentProcess();
                return p.StartTime.ToUniversalTime().Ticks;
            }
            catch
            {
                return 0;
            }
        }

        private void StopBackgroundMechanisms()
        {
            try { _timer?.Dispose(); } catch { }
            _timer = null;

            try { _cancelWaitReg?.Unregister(null); } catch { }
            _cancelWaitReg = null;

            try { _cancelEvent?.Dispose(); } catch { }
            _cancelEvent = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            StopBackgroundMechanisms();

            lock (_fileIoSync)
            {
                if (Volatile.Read(ref _completed) == 0)
                {
                    PreloadProgressTracker.TryDeleteFileSafe(_runFilePath);
                }
            }
        }
    }
}
