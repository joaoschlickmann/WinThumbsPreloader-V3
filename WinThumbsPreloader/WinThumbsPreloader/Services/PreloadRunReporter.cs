#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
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
