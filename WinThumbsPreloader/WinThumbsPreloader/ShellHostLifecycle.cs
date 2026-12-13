using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Forms;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    internal static class ShellHostLifecycle
    {
        private static ApplicationContext _shellContext;

        public static void ExitApplication(int exitCode = 0)
        {
            ThumbnailCatalogWriterQueue.TryDisposeDefault();
            CleanupTrayIconsOnExit();
            SingleInstanceActivator.Release();
            Environment.Exit(exitCode);
        }

        public static void CleanupTrayIconsOnExit()
        {
            try
            {
                if (Program.TrayHost != null)
                {
                    Program.TrayHost.SetVisible(false);
                    Program.TrayHost.Dispose();
                    Program.TrayHost = null;
                }

                if (Program.MainShell != null && !Program.MainShell.IsDisposed)
                {
                    Program.MainShell.Dispose();
                    Program.MainShell = null;
                }

                if (Program.ActiveMissingDialog != null && !Program.ActiveMissingDialog.IsDisposed)
                {
                    Program.ActiveMissingDialog.Dispose();
                    Program.ActiveMissingDialog = null;
                }
            }
            catch
            {
                // Best effort tray icon cleanup
            }
        }

        public static string ConsumeInitialShellView()
        {
            Options options = Program.AppOptions;
            if (options == null)
                return "overview";

            if (options.reopenSettings)
            {
                options.reopenSettings = false;
                return "settings";
            }
            if (options.reopenOptimizer)
            {
                options.reopenOptimizer = false;
                return "optimizer";
            }
            if (options.reopenCodecs)
            {
                options.reopenCodecs = false;
                return "codecs";
            }
            if (options.openBulkPreloader)
            {
                options.openBulkPreloader = false;
                return "preload";
            }

            return "overview";
        }

        public static void StartMinimized()
        {
            Program.formOpen = true;
            Program.ConfigureWinFormsApplication();

            if (Program.AppOptions != null)
                Program.AppOptions.startMinimized = false;

            Program.TrayHost = EnsureTrayHost();
            Program.TrayHost.SetVisible(true);
            _ = Program.TrayHost.InitializeMinimizedSessionAsync();

            _shellContext = new ApplicationContext();
            SingleInstanceActivator.FlushDeferredExternalActivation();
            Application.Run(_shellContext);
        }

        public static void OpenMainGui()
        {
            Program.formOpen = true;
            Program.ConfigureWinFormsApplication();

            _shellContext = new ApplicationContext();
            ShowMainShell(ConsumeInitialShellView());
            SingleInstanceActivator.FlushDeferredExternalActivation();
            Application.Run(_shellContext);
        }

        public static void ShowMainShell(string view = null)
        {
            SingleInstanceActivator.CaptureUiSynchronizationContext();
            if (MainShellForm.CanUseWebViewShell())
            {
                if (Program.ActiveMissingDialog != null && !Program.ActiveMissingDialog.IsDisposed)
                {
                    Program.ActiveMissingDialog.Close();
                    Program.ActiveMissingDialog.Dispose();
                    Program.ActiveMissingDialog = null;
                }

                Program.TrayHost = EnsureTrayHost();
                if (Program.MainShell == null || Program.MainShell.IsDisposed)
                {
                    Program.MainShell = new MainShellForm(Program.TrayHost, view ?? ConsumeInitialShellView());
                    Program.MainShell.WebViewFallbackRequested += (_, _) => FallbackToWebViewMissingDialog(Program.MainShell);
                }

                Program.MainShell.ShowFromTray(view);
                return;
            }

            ShowWebViewMissingDialog(view);
        }

        public static void FallbackToWebViewMissingDialog(MainShellForm failedShell)
        {
            string pendingView = failedShell?.CurrentInitialView ?? ConsumeInitialShellView();
            try
            {
                if (failedShell != null && !failedShell.IsDisposed)
                {
                    failedShell.Hide();
                    failedShell.Dispose();
                }

                if (ReferenceEquals(Program.MainShell, failedShell))
                {
                    Program.MainShell = null;
                }
            }
            catch
            {
                // Ignore disposal issues during fallback
            }

            ShowWebViewMissingDialog(pendingView);
        }

        public static void ShowWebViewMissingDialog(string pendingView = null)
        {
            if (Program.ActiveMissingDialog != null && !Program.ActiveMissingDialog.IsDisposed)
            {
                SingleInstanceActivator.RestoreFormWindowState(Program.ActiveMissingDialog);
                SingleInstanceActivator.BringWindowToFront(Program.ActiveMissingDialog);
                return;
            }

            var dialog = new WebView2MissingDialog();
            Program.ActiveMissingDialog = dialog;
            dialog.FormClosed += (_, _) =>
            {
                bool retrySucceeded = (dialog.RetrySucceeded || dialog.DialogResult == DialogResult.Retry) && MainShellForm.CanUseWebViewShell();
                if (ReferenceEquals(Program.ActiveMissingDialog, dialog))
                {
                    Program.ActiveMissingDialog = null;
                }

                if (!dialog.IsDisposed)
                {
                    dialog.Dispose();
                }

                if (retrySucceeded)
                {
                    ShowMainShell(pendingView);
                    return;
                }

                if (_shellContext != null &&
                    (Program.TrayHost == null || !Program.TrayHost.IsTrayIconVisible) &&
                    (Program.MainShell == null || Program.MainShell.IsDisposed))
                {
                    _shellContext.ExitThread();
                }
            };

            dialog.Show();
            SingleInstanceActivator.BringWindowToFront(dialog);
        }

        public static void HandleElevationState(string[] args)
        {
            bool shouldBeAdmin = Settings.Default.Admin;
            bool isAdmin = Program.IsRunningAsAdministrator();

            if (shouldBeAdmin && !isAdmin)
            {
                RestartAsAdmin(args, showDialogs: true);
            }
        }

        public static bool RestartAsAdmin(string[] args, bool showDialogs)
        {
            Form uiTarget = SingleInstanceActivator.GetUiInvokeTargetForm();
            if (uiTarget != null && !uiTarget.IsDisposed && uiTarget.IsHandleCreated && uiTarget.InvokeRequired)
            {
                return (bool)uiTarget.Invoke(new Func<bool>(() => RestartAsAdmin(args, showDialogs)));
            }

            var psi = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Environment.CurrentDirectory
            };

            if (args != null)
            {
                foreach (string arg in args)
                {
                    psi.ArgumentList.Add(arg);
                }
            }

            bool releasedCoordinator = SingleInstanceActivator.TryReleaseForRelaunch();

            try
            {
                WriteLine("Attempting to restart as administrator.", LoggingFrequency.GUILogging);
                using var proc = Process.Start(psi);
                ExitApplication(0);
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                if (releasedCoordinator)
                    SingleInstanceActivator.ReacquireAfterFailedRelaunch();

                // User cancelled the UAC prompt
                WriteLine("User cancelled admin elevation: " + ex.Message, LoggingFrequency.GUILogging);
                if (showDialogs)
                {
                    MessageBox.Show(
                        "Administrator elevation was cancelled.\nThe program will continue without elevation.",
                        "Elevation Cancelled",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                return false;
            }
            catch (Exception ex)
            {
                if (releasedCoordinator)
                    SingleInstanceActivator.ReacquireAfterFailedRelaunch();

                WriteLine("Failed to restart as administrator: " + ex.Message, LoggingFrequency.GUILogging);
                if (showDialogs)
                {
                    MessageBox.Show(
                        "Failed to restart as administrator.\n" + ex.Message,
                        "Elevation Error",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                return false;
            }
        }

        private static TrayHostController EnsureTrayHost()
        {
            if (Program.TrayHost != null)
                return Program.TrayHost;

            var cacheService = new CacheService();
            var updateService = new UpdateService();
            Program.TrayHost = new TrayHostController(cacheService, updateService, view => ShowMainShell(view));
            return Program.TrayHost;
        }
    }
}
