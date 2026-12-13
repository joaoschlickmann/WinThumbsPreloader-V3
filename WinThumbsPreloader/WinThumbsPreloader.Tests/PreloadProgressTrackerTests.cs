using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class PreloadProgressTrackerTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly List<string> _createdJunctions = new();
        private readonly bool _originalFormOpen;
        private readonly int _originalActiveInstances;

        public PreloadProgressTrackerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_ProgressTrackerTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _originalFormOpen = Program.formOpen;
            _originalActiveInstances = Volatile.Read(ref Program.activeInstances);
            Program.formOpen = true;
        }

        public void Dispose()
        {
            Program.formOpen = _originalFormOpen;
            Interlocked.Exchange(ref Program.activeInstances, _originalActiveInstances);

            for (int i = _createdJunctions.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Directory.Exists(_createdJunctions[i]))
                        Directory.Delete(_createdJunctions[i], recursive: false);
                }
                catch { }
            }

            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private void CreateNtfsJunction(string junctionPath, string targetPath)
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            Assert.NotNull(proc);
            try
            {
                Assert.True(proc!.WaitForExit(5000));
                Assert.Equal(0, proc.ExitCode);
                _createdJunctions.Add(junctionPath);
            }
            finally
            {
                if (!proc!.HasExited)
                {
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                    catch { }
                }
            }
        }

        private static void CreateSampleBitmap(string path)
        {
            using var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Teal);
            }
            bmp.Save(path, ImageFormat.Bmp);
        }

        [Fact]
        public void PreloadRunReporter_WritesActiveRunAndRecordsLastRunOnComplete()
        {
            string statusDir = Path.Combine(_tempDir, "RunStatus");
            string sampleFolder = Path.Combine(_tempDir, "Media");
            Directory.CreateDirectory(sampleFolder);

            using var reporter = PreloadRunReporter.Start(
                [sampleFolder],
                isSilent: true,
                isScheduled: true,
                statusDirectoryOverride: statusDir,
                updateIntervalMs: 250);

            IReadOnlyList<PreloadRunSnapshot> active = PreloadProgressTracker.ReadActiveRuns(statusDir);
            Assert.Single(active);
            Assert.Equal(Environment.ProcessId, active[0].ProcessId);
            Assert.True(active[0].IsSilent);
            Assert.True(active[0].IsScheduled);
            Assert.Equal("Scanning", active[0].State);
            Assert.Equal(-1, active[0].Percent);

            reporter.Complete("Done");

            Assert.Empty(PreloadProgressTracker.ReadActiveRuns(statusDir));
            PreloadRunSnapshot? last = PreloadProgressTracker.ReadLastCompletedRun(statusDir);
            Assert.NotNull(last);
            Assert.Equal("Done", last!.State);
            Assert.Equal(100, last.Percent);
            Assert.False(string.IsNullOrWhiteSpace(last.FinishedAtUtc));
        }

        [Fact]
        public void PreloadProgressTracker_PrunesDeadRuns_EnforcesSizeCap_AndRejectsJunctionDirectory()
        {
            string statusDir = Path.Combine(_tempDir, "SafeStatus");
            Directory.CreateDirectory(statusDir);

            // Dead PID file should be pruned
            string deadFile = Path.Combine(statusDir, "run-999999.json");
            var deadSnapshot = new PreloadRunSnapshot
            {
                ProcessId = 999999,
                ProcessStartTimeUtcTicks = 12345,
                RunId = "dead-run",
                IsSilent = true,
                IsScheduled = true,
                State = "Processing",
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            File.WriteAllBytes(deadFile, JsonSerializer.SerializeToUtf8Bytes(deadSnapshot, PreloadProgressTracker.JsonOptions));

            // Oversized > 64 KB file must be ignored safely
            string oversizedFile = Path.Combine(statusDir, "run-888888.json");
            File.WriteAllText(oversizedFile, new string('X', (int)PreloadProgressTracker.MaxStatusFileBytes + 256));

            IReadOnlyList<PreloadRunSnapshot> active = PreloadProgressTracker.ReadActiveRuns(
                statusDir,
                isProcessAliveOverride: (_, _) => false);

            Assert.Empty(active);
            Assert.False(File.Exists(deadFile));

            // Junction directory must be rejected
            string realTarget = Path.Combine(_tempDir, "RealTarget");
            Directory.CreateDirectory(realTarget);
            string liveInsideTarget = Path.Combine(realTarget, $"run-{Environment.ProcessId}.json");
            var liveSnapshot = new PreloadRunSnapshot
            {
                ProcessId = Environment.ProcessId,
                RunId = "junction-test",
                State = "Processing",
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            File.WriteAllBytes(liveInsideTarget, JsonSerializer.SerializeToUtf8Bytes(liveSnapshot, PreloadProgressTracker.JsonOptions));

            string junctionDir = Path.Combine(_tempDir, "JunctionStatus");
            CreateNtfsJunction(junctionDir, realTarget);

            Assert.Empty(PreloadProgressTracker.ReadActiveRuns(junctionDir, (_, _) => true));
        }

        [Fact]
        public void PreloadProgressTracker_SignalCancel_DeliversSignalToReporterAndAttachedPreloader()
        {
            string statusDir = Path.Combine(_tempDir, "CancelStatus");
            string mediaDir = Path.Combine(_tempDir, "CancelMedia");
            Directory.CreateDirectory(mediaDir);

            using var canceledEvent = new ManualResetEventSlim(false);
            using var reporter = PreloadRunReporter.Start(
                [mediaDir],
                isSilent: true,
                isScheduled: true,
                onCancelRequested: () => canceledEvent.Set(),
                statusDirectoryOverride: statusDir,
                updateIntervalMs: 250);

            var preloader = new ThumbnailsPreloader(
                mediaDir,
                includeNestedDirectories: true,
                silentMode: true,
                multiThreaded: false,
                threadCount: 1,
                runReporter: reporter);
            reporter.AttachPreloader(preloader, 1);

            bool signaled = PreloadProgressTracker.SignalCancel(Environment.ProcessId);

            Assert.True(signaled);
            Assert.True(canceledEvent.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(reporter.IsCancellationRequested);
            Assert.Equal(ThumbnailsPreloader.ThumbnailsPreloaderState.Canceled, preloader.state);

            reporter.Complete("Canceled");
        }

        [Fact]
        [Trait("Category", "LiveHostCacheSpike")]
        public async Task ThumbnailsPreloader_WithRunReporter_PublishesProgressAndCompletes()
        {
            string statusDir = Path.Combine(_tempDir, "PipelineStatus");
            string mediaDir = Path.Combine(_tempDir, "PipelineMedia");
            Directory.CreateDirectory(mediaDir);

            for (int i = 0; i < 4; i++)
            {
                CreateSampleBitmap(Path.Combine(mediaDir, $"frame_{i}.bmp"));
            }

            ThumbnailPreloader.ResetCounters();
            Interlocked.Exchange(ref Program.activeInstances, 1);

            using var reporter = PreloadRunReporter.Start(
                [mediaDir],
                isSilent: true,
                isScheduled: true,
                statusDirectoryOverride: statusDir,
                updateIntervalMs: 100);

            var preloader = new ThumbnailsPreloader(
                mediaDir,
                includeNestedDirectories: true,
                silentMode: true,
                multiThreaded: false,
                threadCount: 1,
                runReporter: reporter);

            reporter.AttachPreloader(preloader, 1);
            await preloader.StartPreloaderAsync();
            reporter.PublishProgress();

            IReadOnlyList<PreloadRunSnapshot> active = PreloadProgressTracker.ReadActiveRuns(statusDir);
            Assert.Single(active);
            Assert.True(active[0].ProcessedItems >= 4);
            Assert.True(active[0].DiscoveredItems >= 4);
            Assert.True(active[0].ScanCompleted);
            Assert.Equal(100, active[0].Percent);
            Assert.Equal(mediaDir, active[0].ActivePath);

            reporter.Complete("Done");

            Assert.Empty(PreloadProgressTracker.ReadActiveRuns(statusDir));
            PreloadRunSnapshot? completed = PreloadProgressTracker.ReadLastCompletedRun(statusDir);
            Assert.NotNull(completed);
            Assert.Equal("Done", completed!.State);
            Assert.True(completed.ProcessedItems >= 4);
        }

        [Fact]
        public void ScheduleService_BuildExecutionStatus_MarksSilentRunAsScheduledWhenTaskRunning()
        {
            string statusDir = Path.Combine(_tempDir, "SchedulerProjection");
            Directory.CreateDirectory(statusDir);

            string runFile = Path.Combine(statusDir, $"run-{Environment.ProcessId}.json");
            var silentRun = new PreloadRunSnapshot
            {
                ProcessId = Environment.ProcessId,
                RunId = "legacy-silent",
                IsSilent = true,
                IsScheduled = false,
                State = "Processing",
                DiscoveredItems = 100,
                ProcessedItems = 25,
                ScanCompleted = true,
                Percent = 25,
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            File.WriteAllBytes(runFile, JsonSerializer.SerializeToUtf8Bytes(silentRun, PreloadProgressTracker.JsonOptions));

            var service = new ScheduleService(statusDir);
            ScheduleExecutionStatus status = service.BuildExecutionStatus(
                taskExists: true,
                enabled: true,
                isTaskRunningInScheduler: true,
                isProcessAliveOverride: (_, _) => true);

            Assert.True(status.IsPreloadingActive);
            Assert.True(status.IsTaskRunningInScheduler);
            Assert.Equal("Running", status.TaskStateText);
            Assert.Single(status.ActiveRuns);
            Assert.True(status.ActiveRuns[0].IsScheduled);
        }

        [Fact]
        public void ReadActiveRuns_TransientSharingViolation_DoesNotDeleteLockedRunFile()
        {
            string statusDir = Path.Combine(_tempDir, "LockedRunFile");
            Directory.CreateDirectory(statusDir);

            string runFile = Path.Combine(statusDir, $"run-{Environment.ProcessId}.json");
            var activeRun = new PreloadRunSnapshot
            {
                ProcessId = Environment.ProcessId,
                RunId = "locked-run",
                State = "Processing",
                DiscoveredItems = 10,
                ProcessedItems = 5,
                UpdatedAtUtc = DateTimeOffset.UtcNow.ToString("O")
            };
            File.WriteAllBytes(runFile, JsonSerializer.SerializeToUtf8Bytes(activeRun, PreloadProgressTracker.JsonOptions));

            using (var exclusiveLock = new FileStream(runFile, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete))
            {
                IReadOnlyList<PreloadRunSnapshot> active = PreloadProgressTracker.ReadActiveRuns(statusDir);
                Assert.Empty(active);
            }

            Assert.True(File.Exists(runFile), "Transient lock/IO read failure must not delete another process's run-*.json file.");
        }

        [Fact]
        public async Task PreloadRunReporter_ConcurrentPublishAndComplete_NeverLeavesRunFileBehind()
        {
            string statusDir = Path.Combine(_tempDir, "ConcurrentComplete");
            Directory.CreateDirectory(statusDir);
            string expectedRunFile = Path.Combine(statusDir, PreloadProgressTracker.GetRunFileName(Environment.ProcessId));

            for (int iteration = 0; iteration < 25; iteration++)
            {
                using PreloadRunReporter reporter = PreloadRunReporter.Start(
                    new[] { _tempDir },
                    isSilent: true,
                    isScheduled: false,
                    statusDirectoryOverride: statusDir,
                    updateIntervalMs: 100);

                using var startGate = new ManualResetEventSlim(false);
                Task publishStorm = Task.Run(() =>
                {
                    startGate.Wait();
                    for (int i = 0; i < 40; i++)
                    {
                        reporter.PublishProgress();
                    }
                });

                startGate.Set();
                reporter.Complete("Done");
                await publishStorm;

                // Post-Complete PublishProgress must also be a strict no-op
                reporter.PublishProgress();
                Assert.False(File.Exists(expectedRunFile), $"Run file remained after Complete on iteration {iteration}.");
            }
        }
    }
}
