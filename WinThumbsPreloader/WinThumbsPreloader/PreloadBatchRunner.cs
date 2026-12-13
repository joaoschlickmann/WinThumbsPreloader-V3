using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Services;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    internal static class PreloadBatchRunner
    {
        public static void RunPreloaderMode(Options options)
        {
            Program.ConfigureWinFormsApplication();

            using var context = new PreloaderApplicationContext(options);
            Application.Run(context);
        }

        public static async Task StartPreloadersAsync(Options options)
        {
            if (options.paths == null || options.paths.Count == 0)
                return;

            // Reserve all active instances upfront so sequential/throttled execution does not exit early
            Interlocked.Add(ref Program.activeInstances, options.paths.Count);
            WriteLine($"Active Instances reserved: {Program.activeInstances}", LoggingFrequency.DebugLogging);

            int maxParallel = options.maxParallelInstances > 0
                ? options.maxParallelInstances
                : options.paths.Count;

            ThumbnailPreloader.ResetCounters();

            using var batchCancelCts = new CancellationTokenSource();
            var activePreloaders = new ConcurrentBag<ThumbnailsPreloader>();
            using var reporter = PreloadRunReporter.Start(
                options.paths,
                options.silentMode,
                options.isScheduled,
                onCancelRequested: () =>
                {
                    try { batchCancelCts.Cancel(); } catch { }
                    foreach (var preloader in activePreloaders)
                    {
                        preloader.RequestCancel();
                    }
                });

            using var semaphore = new SemaphoreSlim(maxParallel, maxParallel);
            var preloaderTasks = new List<Task>(options.paths.Count);

            for (int i = 0; i < options.paths.Count; i++)
            {
                string currentPath = options.paths[i];
                int pathIndex = i + 1;
                preloaderTasks.Add(RunSinglePathWithThrottleAsync(
                    currentPath,
                    pathIndex,
                    options,
                    semaphore,
                    reporter,
                    activePreloaders,
                    batchCancelCts.Token));
            }

            try
            {
                await Task.WhenAll(preloaderTasks);
                bool anyCanceled = reporter.IsCancellationRequested ||
                    activePreloaders.Any(p => p.state == ThumbnailsPreloader.ThumbnailsPreloaderState.Canceled);
                reporter.Complete(anyCanceled ? "Canceled" : "Done");
            }
            catch (Exception ex)
            {
                reporter.Complete(reporter.IsCancellationRequested ? "Canceled" : "Failed", ex.Message);
                throw;
            }
        }

        private static async Task RunSinglePathWithThrottleAsync(
            string path,
            int pathIndex,
            Options options,
            SemaphoreSlim semaphore,
            PreloadRunReporter reporter,
            ConcurrentBag<ThumbnailsPreloader> activePreloaders,
            CancellationToken cancellationToken)
        {
            bool acquired = false;
            ThumbnailsPreloader preloader = null;
            try
            {
                await semaphore.WaitAsync(cancellationToken);
                acquired = true;
                cancellationToken.ThrowIfCancellationRequested();

                WriteLine($"exePath: {path}", LoggingFrequency.PreloaderLogging);
                preloader = new ThumbnailsPreloader(
                    path,
                    options.includeNestedDirectories,
                    options.silentMode,
                    options.multiThreaded,
                    options.threadCount,
                    reporter);

                activePreloaders.Add(preloader);
                reporter.AttachPreloader(preloader, pathIndex);
                await preloader.StartPreloaderAsync();
            }
            catch (OperationCanceledException) when (preloader == null)
            {
                int remaining = Interlocked.Decrement(ref Program.activeInstances);
                WriteLine($"Queued path '{path}' canceled before start. Active instances remaining: {remaining}", LoggingFrequency.PreloaderLogging);
                if (remaining == 0 && !Program.formOpen)
                {
                    Application.Exit();
                }
            }
            finally
            {
                if (acquired)
                    semaphore.Release();
            }
        }

        public static bool ShouldShowUnhandledPreloaderDialog(Options options) =>
            options != null && !options.silentMode && !options.isScheduled;

        public static int RunCatalogAndOrphanCli(
            Options options,
            Func<IReadOnlyList<string>, Task<CatalogIndexResult>> catalogAsync = null,
            Func<Task<OrphanAnalysisReport>> analyzeOrphansAsync = null,
            Func<OrphanCleanOptions, Task<OrphanCleanResult>> cleanOrphansAsync = null)
        {
            if (options == null)
                return 1;

            if (options.unknownFlagProvided || options.invalidPathProvided || options.badOrNoArguments)
            {
                WriteLine(
                    $"Refusing catalog/orphan CLI due to invalid arguments (UnknownFlag={options.unknownFlagProvided}, InvalidPath={options.invalidPathProvided}, BadOrNoArgs={options.badOrNoArguments}).",
                    LoggingFrequency.AllLogging);
                return 1;
            }

            if (!options.catalogDrives && !options.cleanOrphans)
                return 1;

            if (!options.catalogDrives && options.paths != null && options.paths.Count > 0)
            {
                WriteLine("Refusing -clean-orphans CLI with unexpected path arguments when -catalog is not specified.", LoggingFrequency.AllLogging);
                return 1;
            }

            if (options.catalogDrives)
            {
                int catalogExit = ExecuteCatalogCli(options, catalogAsync);
                if (catalogExit != 0 || !options.cleanOrphans)
                    return catalogExit;
            }

            if (options.cleanOrphans)
            {
                return ExecuteOrphanCleanCli(options, analyzeOrphansAsync, cleanOrphansAsync);
            }

            return 0;
        }

        private static int ExecuteCatalogCli(
            Options options,
            Func<IReadOnlyList<string>, Task<CatalogIndexResult>> catalogAsync)
        {
            try
            {
                WriteLine("Running connected drive cataloger via CLI.", LoggingFrequency.AllLogging);
                IReadOnlyList<string> explicitRoots = options.paths != null && options.paths.Count > 0
                    ? options.paths
                    : null;
                CatalogIndexResult idxRes = (catalogAsync != null
                    ? catalogAsync(explicitRoots)
                    : new ThumbnailCatalogIndexer().CatalogRootsAsync(explicitRoots)).GetAwaiter().GetResult();

                if (idxRes == null)
                {
                    WriteLine("CLI catalog returned null result.", LoggingFrequency.AllLogging);
                    return 1;
                }

                WriteLine($"CLI catalog result: Ok={idxRes.Ok}, Scanned={idxRes.ItemsScanned}, Cataloged={idxRes.ItemsCataloged}, Elapsed={idxRes.ElapsedMs}ms, Error={idxRes.FailureReason}", LoggingFrequency.AllLogging);
                return idxRes.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteLine("CLI catalog error: " + ex, LoggingFrequency.AllLogging);
                return 1;
            }
        }

        private static int ExecuteOrphanCleanCli(
            Options options,
            Func<Task<OrphanAnalysisReport>> analyzeOrphansAsync,
            Func<OrphanCleanOptions, Task<OrphanCleanResult>> cleanOrphansAsync)
        {
            try
            {
                WriteLine("Running fail-closed orphan thumbnail cleanup via CLI.", LoggingFrequency.AllLogging);
                if (options.dryRunOrphans)
                {
                    OrphanAnalysisReport report = (analyzeOrphansAsync != null
                        ? analyzeOrphansAsync()
                        : new OrphanThumbnailService().AnalyzeAsync()).GetAwaiter().GetResult();
                    if (report == null)
                    {
                        WriteLine("CLI orphan dry-run returned null report.", LoggingFrequency.AllLogging);
                        return 1;
                    }

                    WriteLine($"CLI orphan dry-run: Valid={report.Valid}, ConfirmedOrphans={report.ConfirmedOrphanCount} ({report.ConfirmedOrphanBytes} bytes), Slack={report.InternalSlackBytes} bytes, ProtectedOffline={report.ProtectedOfflineCount} ({report.ProtectedOfflineBytes} bytes), UnattributedLegacy={report.UnattributedLegacyCount} ({report.UnattributedLegacyBytes} bytes)", LoggingFrequency.AllLogging);
                    return report.Valid ? 0 : 1;
                }

                var cleanOptions = new OrphanCleanOptions
                {
                    Mode = options.logicalOnlyOrphans ? OrphanCleanupMode.LogicalOnly : OrphanCleanupMode.Compact,
                    IncludeUnattributedLegacy = false,
                    SyncBackupAfterClean = !options.noSyncBackupOrphans
                };
                OrphanCleanResult cleanRes = (cleanOrphansAsync != null
                    ? cleanOrphansAsync(cleanOptions)
                    : new OrphanThumbnailService().ExecuteCleanAsync(cleanOptions)).GetAwaiter().GetResult();
                if (cleanRes == null)
                {
                    WriteLine("CLI orphan clean returned null result.", LoggingFrequency.AllLogging);
                    return 1;
                }

                WriteLine($"CLI orphan clean: Ok={cleanRes.Ok}, Removed={cleanRes.RemovedEntriesCount}, PreservedProtected={cleanRes.ProtectedEntriesPreservedCount}, Reclaimed={cleanRes.ReclaimedBytes}, RestartedExplorer={cleanRes.ExplorerWasRestarted}, BackupSynced={cleanRes.BackupSynced}, Error={cleanRes.FailureReason}", LoggingFrequency.AllLogging);
                return cleanRes.Ok ? 0 : 1;
            }
            catch (Exception ex)
            {
                WriteLine("CLI orphan cleanup error: " + ex, LoggingFrequency.AllLogging);
                return 1;
            }
        }

        private sealed class PreloaderApplicationContext : ApplicationContext
        {
            private readonly Options _options;
            private bool _started;

            public PreloaderApplicationContext(Options options)
            {
                _options = options;

                // Idle will occur after Application.Run has started pumping messages.
                Application.Idle += Application_Idle;
            }

            private async void Application_Idle(object sender, EventArgs e)
            {
                if (_started)
                    return;

                _started = true;
                Application.Idle -= Application_Idle;

                try
                {
                    await StartPreloadersAsync(_options);
                }
                catch (Exception ex)
                {
                    WriteLine("Unhandled preloader exception: " + ex, LoggingFrequency.PreloaderLogging);
                    Environment.ExitCode = 1;

                    if (ShouldShowUnhandledPreloaderDialog(_options))
                    {
                        MessageBox.Show(
                            "An error occurred while preloading thumbnails.\n\n" + ex.Message,
                            "Preloader Error",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                }
                finally
                {
                    // Stops Application.Run(context).
                    ExitThread();
                }
            }

            protected override void Dispose(bool disposing)
            {
                Application.Idle -= Application_Idle;
                base.Dispose(disposing);
            }
        }
    }
}
