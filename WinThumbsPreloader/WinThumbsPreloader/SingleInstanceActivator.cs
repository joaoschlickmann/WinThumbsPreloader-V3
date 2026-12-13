using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    internal static class SingleInstanceActivator
    {
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;

        private static SingleInstanceCoordinator _singleInstanceCoordinator;
        private static readonly object _pendingActivationLock = new object();
        private static SingleInstanceActivationKind? _pendingExternalActivation;
        private static bool _uiStartupReady;
        private static SynchronizationContext _uiSyncContext;

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        public static bool TryAcquireOrNotifyExisting(Options options)
        {
            return SingleInstanceCoordinator.TryAcquireOrNotifyExisting(
                options,
                out _singleInstanceCoordinator,
                OnExternalActivationSignal);
        }

        public static bool TryReleaseForRelaunch()
        {
            bool released = _singleInstanceCoordinator != null;
            if (released)
            {
                Release();
            }
            return released;
        }

        public static void ReacquireAfterFailedRelaunch()
        {
            _singleInstanceCoordinator = SingleInstanceCoordinator.TryAcquire(onActivate: OnExternalActivationSignal);
        }

        public static void Release()
        {
            try
            {
                _singleInstanceCoordinator?.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
            finally
            {
                _singleInstanceCoordinator = null;
            }
        }

        public static void CaptureUiSynchronizationContext()
        {
            if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
                return;

            SynchronizationContext current = SynchronizationContext.Current;
            if (current == null)
            {
                current = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(current);
            }
            Volatile.Write(ref _uiSyncContext, current);
        }

        public static void FlushDeferredExternalActivation()
        {
            CaptureUiSynchronizationContext();
            SingleInstanceActivationKind? pending;
            lock (_pendingActivationLock)
            {
                _uiStartupReady = true;
                pending = _pendingExternalActivation;
                _pendingExternalActivation = null;
            }

            if (pending.HasValue)
            {
                WriteLine($"Flushing deferred external activation signal ({pending.Value}).", LoggingFrequency.GUILogging);
                RestoreAndActivateExistingInstance(pending.Value);
            }
        }

        public static Form GetUiInvokeTargetForm()
        {
            if (Program.MainShell != null && !Program.MainShell.IsDisposed && Program.MainShell.IsHandleCreated)
                return Program.MainShell;

            if (Program.ActiveMissingDialog != null && !Program.ActiveMissingDialog.IsDisposed && Program.ActiveMissingDialog.IsHandleCreated)
                return Program.ActiveMissingDialog;

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                foreach (Form form in Application.OpenForms)
                {
                    if (form != null && !form.IsDisposed && form.IsHandleCreated)
                        return form;
                }
            }

            return null;
        }

        public static void RestoreAndActivateExistingInstance(SingleInstanceActivationKind kind = SingleInstanceActivationKind.ShowMainWindow)
        {
            WriteLine($"Restoring and activating existing instance (Kind: {kind})", LoggingFrequency.GUILogging);

            string targetView = kind switch
            {
                SingleInstanceActivationKind.ReopenSettings => "settings",
                SingleInstanceActivationKind.ReopenOptimizer => "optimizer",
                SingleInstanceActivationKind.ReopenCodecs => "codecs",
                SingleInstanceActivationKind.OpenBulkPreloader => "preload",
                _ => null
            };
            ShellHostLifecycle.ShowMainShell(targetView);
        }

        public static void RestoreFormWindowState(Form form)
        {
            if (form == null || form.IsDisposed)
                return;

            if (!form.Visible)
                form.Show();

            if (form.WindowState == FormWindowState.Minimized)
            {
                if (form.IsHandleCreated)
                    ShowWindow(form.Handle, SW_RESTORE);

                form.WindowState = FormWindowState.Normal;
            }

            if (form.Owner == null && !form.Modal)
            {
                form.ShowInTaskbar = true;
            }
        }

        public static void BringWindowToFront(Form form)
        {
            if (form == null || form.IsDisposed)
                return;

            try
            {
                RestoreFormWindowState(form);

                if (form.IsHandleCreated)
                {
                    if (IsIconic(form.Handle))
                        ShowWindow(form.Handle, SW_RESTORE);
                    else
                        ShowWindow(form.Handle, SW_SHOW);

                    BringWindowToTop(form.Handle);
                    SetForegroundWindow(form.Handle);
                }

                bool wasTopMost = form.TopMost;
                form.TopMost = true;
                form.Activate();
                form.BringToFront();
                form.TopMost = wasTopMost;
                form.Focus();
            }
            catch (Exception ex)
            {
                WriteLine("Failed to bring window to front: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        private static void OnExternalActivationSignal(SingleInstanceActivationKind kind)
        {
            if (kind == SingleInstanceActivationKind.Shutdown)
            {
                WriteLine("Received shutdown signal from external process.", LoggingFrequency.AllLogging);
                try
                {
                    InvokeOnUiThread(() => ShellHostLifecycle.ExitApplication(0));
                }
                catch
                {
                    ShellHostLifecycle.ExitApplication(0);
                }
                return;
            }

            lock (_pendingActivationLock)
            {
                if (!_uiStartupReady)
                {
                    _pendingExternalActivation = kind;
                    WriteLine($"Deferring external activation signal ({kind}) until UI host startup completes.", LoggingFrequency.GUILogging);
                    return;
                }
            }

            InvokeOnUiThread(() => RestoreAndActivateExistingInstance(kind));
        }

        private static void InvokeOnUiThread(Action action)
        {
            SynchronizationContext uiSync = Volatile.Read(ref _uiSyncContext);
            if (uiSync != null)
            {
                if (ReferenceEquals(SynchronizationContext.Current, uiSync))
                    action();
                else
                    uiSync.Post(_ => action(), null);
                return;
            }

            if (Program.TrayHost != null)
            {
                Program.TrayHost.InvokeOnUiThread(action);
                return;
            }

            Form target = GetUiInvokeTargetForm();
            if (target != null && !target.IsDisposed && target.IsHandleCreated)
            {
                if (target.InvokeRequired)
                    target.BeginInvoke(action);
                else
                    action();
                return;
            }

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                action();
            }
        }
    }
}
