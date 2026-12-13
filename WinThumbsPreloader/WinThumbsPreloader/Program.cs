using System;
using System.Collections.Generic;
using System.Security.Principal;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Services;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    static class Program
    {
        public static Options AppOptions { get; internal set; }
        public static MainShellForm MainShell { get; internal set; }
        public static TrayHostController TrayHost { get; internal set; }
        public static WebView2MissingDialog ActiveMissingDialog { get; internal set; }

        public static int activeInstances = 0;
        public static bool formOpen = false;

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] arguments)
        {
            InitializeLogger();
            WriteLine("New instance started - Main(string[])", LoggingFrequency.PreloaderLogging);
            WriteLine("Arguments: " + string.Join(" ", arguments ?? Array.Empty<string>()), LoggingFrequency.PreloaderLogging);

            Options options = new Options(arguments);
            bool restoredPostUpdateMinimized = false;
            if ((arguments == null || arguments.Length == 0) && AutoUpdater.ConsumePostUpdateLaunchMinimized())
            {
                options.startMinimized = true;
                restoredPostUpdateMinimized = true;
            }
            AppOptions = options;

            WriteLine($"Options: Bad or no arguments = {options.badOrNoArguments}, Include nested directories = {options.includeNestedDirectories}, Multithreaded = {options.multiThreaded}, Silent mode = {options.silentMode}, Start minimized = {options.startMinimized}, Thread count = {options.threadCount}, Max parallel instances = {options.maxParallelInstances}", LoggingFrequency.PreloaderLogging);
            WriteLine($"Paths: {string.Join(Environment.NewLine, options.paths)}", LoggingFrequency.PreloaderLogging);

            if (TryHandleImmediateCliCommand(options))
                return;

            if (options.IsGuiLaunch && !SingleInstanceActivator.TryAcquireOrNotifyExisting(options))
            {
                WriteLine("Another GUI instance of WinThumbsPreloader is already open; delegating and exiting.", LoggingFrequency.AllLogging);
                return;
            }

            try
            {
                string[] elevationArgs = restoredPostUpdateMinimized ? new[] { "-startminimized" } : arguments;
                ShellHostLifecycle.HandleElevationState(elevationArgs);

                StartupAndProtectionService.EnsureThumbnailCacheProtection();

                if (options.startMinimized)
                {
                    WriteLine("Starting GUI minimized", LoggingFrequency.GUILogging);
                    ShellHostLifecycle.StartMinimized();
                }
                else if (options.openBulkPreloader || options.badOrNoArguments || options.paths == null || options.paths.Count == 0)
                {
                    WriteLine("Starting GUI", LoggingFrequency.AllLogging);
                    ShellHostLifecycle.OpenMainGui();
                }
                else if (options.paths.Count >= 1)
                {
                    WriteLine($"Active Instances: {activeInstances}", LoggingFrequency.DebugLogging);
                    WriteLine("Starting preloader", LoggingFrequency.PreloaderLogging);
                    PreloadBatchRunner.RunPreloaderMode(options);
                }
            }
            finally
            {
                ThumbnailCatalogWriterQueue.TryDisposeDefault();
                ShellHostLifecycle.CleanupTrayIconsOnExit();
                SingleInstanceActivator.Release();
            }
        }

        private static bool TryHandleImmediateCliCommand(Options options)
        {
            if (options.shutdownExisting)
            {
                WriteLine("Signaling existing GUI instance to shut down cleanly.", LoggingFrequency.AllLogging);
                SingleInstanceCoordinator.SignalShutdown();
                return true;
            }

            if (options.catalogDrives || options.cleanOrphans)
            {
                Environment.ExitCode = RunCatalogAndOrphanCli(options);
                return true;
            }

            if (options.unknownFlagProvided)
            {
                WriteLine("Exiting quietly due to unrecognized CLI flag.", LoggingFrequency.AllLogging);
                return true;
            }

            if (options.applyOptimizations)
            {
                WriteLine("Applying Windows optimizations via CLI helper.", LoggingFrequency.AllLogging);
                var profile = options.hasExplicitOptimizationProfile
                    ? WindowsOptimizer.OptimizationProfile.FromBitMask(options.optimizationProfileMask, options.optimizationIconCacheKb)
                    : WindowsOptimizer.OptimizationProfile.LoadFromSettings();
                WindowsOptimizer.ApplyOptimizations(profile, broadcastShellChange: true);
                return true;
            }

            if (options.restoreDefaults)
            {
                WriteLine("Restoring Windows optimization defaults via CLI helper.", LoggingFrequency.AllLogging);
                WindowsOptimizer.RestoreWindowsDefaults(broadcastShellChange: true);
                return true;
            }

            if (options.applyCodecs)
            {
                WriteLine($"Applying thumbnail codec mask 0x{options.codecsMask:X3} via CLI helper.", LoggingFrequency.AllLogging);
                CodecManager.ApplyCodecSelection(options.codecsMask, broadcastShellChange: true);
                return true;
            }

            if (options.uninstallCodecs)
            {
                WriteLine("Uninstalling thumbnail codecs via CLI helper.", LoggingFrequency.AllLogging);
                CodecManager.UninstallAllCodecs(broadcastShellChange: true);
                return true;
            }

            return false;
        }

        internal static void ConfigureWinFormsApplication()
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                var runningAsAdministrator = principal.IsInRole(WindowsBuiltInRole.Administrator);
                WriteLine("Running as administrator: " + runningAsAdministrator, LoggingFrequency.DebugLogging);
                return runningAsAdministrator;
            }
            catch
            {
                return false;
            }
        }

        public static void RestoreAndActivateExistingInstance(SingleInstanceActivationKind kind = SingleInstanceActivationKind.ShowMainWindow) =>
            SingleInstanceActivator.RestoreAndActivateExistingInstance(kind);

        public static void BringWindowToFront(Form form) =>
            SingleInstanceActivator.BringWindowToFront(form);

        public static void ExitApplication(int exitCode = 0) =>
            ShellHostLifecycle.ExitApplication(exitCode);

        internal static string ConsumeInitialShellView() =>
            ShellHostLifecycle.ConsumeInitialShellView();

        public static void ShowMainShell(string view = null) =>
            ShellHostLifecycle.ShowMainShell(view);

        internal static void FallbackToWebViewMissingDialog(MainShellForm failedShell) =>
            ShellHostLifecycle.FallbackToWebViewMissingDialog(failedShell);

        internal static void ShowWebViewMissingDialog(string pendingView = null) =>
            ShellHostLifecycle.ShowWebViewMissingDialog(pendingView);

        public static Task StartPreloadersAsync(Options options) =>
            PreloadBatchRunner.StartPreloadersAsync(options);

        public static bool RestartAsAdmin(string[] args) =>
            ShellHostLifecycle.RestartAsAdmin(args, showDialogs: true);

        public static bool RestartAsAdmin(string[] args, bool showDialogs) =>
            ShellHostLifecycle.RestartAsAdmin(args, showDialogs);

        internal static bool ShouldShowUnhandledPreloaderDialog(Options options) =>
            PreloadBatchRunner.ShouldShowUnhandledPreloaderDialog(options);

        internal static int RunCatalogAndOrphanCli(
            Options options,
            Func<IReadOnlyList<string>, Task<CatalogIndexResult>> catalogAsync = null,
            Func<Task<OrphanAnalysisReport>> analyzeOrphansAsync = null,
            Func<OrphanCleanOptions, Task<OrphanCleanResult>> cleanOrphansAsync = null) =>
            PreloadBatchRunner.RunCatalogAndOrphanCli(options, catalogAsync, analyzeOrphansAsync, cleanOrphansAsync);
    }
}
