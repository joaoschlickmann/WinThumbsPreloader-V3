using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    public partial class CacheForm : Form
    {
        /*TODO:
         * add list of folders to preload as batch, add saving of list of folders
         * prevent thumbs cache backup from occurring when explorer cache size is being updated, 
         * add advanced preloader button to add list of paths to preload, watch out for admin manifest requirements 
         * add setting to toggle whether preload button automatically starts a folder selector or if it opens the advanced preload form
         * add a setting to minimize the application to tray no matter what form it's on and whether to open cacheform when its reopened
         * fix schedule form bugging out settings form when opened and closed while preloading
         * maybe check for high resolution timer when using stopwatch and log it
         * fix schedule form lag/stuttering when opening
         * allow changing of startup window such as starting on cache form
         * Make minimize button send to taskbar and exit button send to tray icon
         */
        public int cacheUpdateInterval;
        public int autoBackupInterval;
        public int autoRestoreInterval;
        private ToolStripMenuItem mainWindowToolStripMenuItem;
        private ToolStripMenuItem windowsOptimizerToolStripMenuItem;
        private ToolStripMenuItem codecsToolStripMenuItem;
        private ToolStripMenuItem checkForUpdatesToolStripMenuItem;
        private UpdateCheckResult _trayUpdateResult;
        private bool _startedMinimizedSession;

        public CacheForm()
        {
            InitializeComponent();
            this.Icon = Resources.MainIcon;
            notifyIcon1.Icon = Resources.MainIcon;
            notifyIcon1.Visible = false;
            InitializeTrayUpdateMenu();
            RefreshSettingsState();
            CheckForStartMinimized(null, null);
            OutputTextBox_Initialize(null, null);
            this.KeyDown += CacheForm_KeyDown;
            this.KeyUp += CacheForm_KeyUp;
            this.Activated += CacheForm_Activated;
            this.KeyPreview = true;
            this.FormClosing += CacheForm_FormClosing;
            this.Resize += CacheForm_Resize;
            this.Shown += CacheForm_Shown;
            notifyIcon1.DoubleClick += notifyIcon1_DoubleClick;
            notifyIcon1.BalloonTipClicked += notifyIcon1_BalloonTipClicked;
            CacheForm.BackupInfoChanged += CacheForm_BackupInfoChanged;

            SetIntervals();
            UpdateCacheSizeTimer();
            AutoBackupThumbsCache();
            AutoRestoreThumbsCache();
        }

        private void InitializeTrayUpdateMenu()
        {
            startWithWindowsToolStripMenuItem.Click -= startWithWindowsToolStripMenuItem_Click;
            startWithWindowsToolStripMenuItem.Click += startWithWindowsToolStripMenuItem_Click;

            mainWindowToolStripMenuItem = new ToolStripMenuItem("Main Window...");
            mainWindowToolStripMenuItem.Click += mainWindowToolStripMenuItem_Click;
            windowsOptimizerToolStripMenuItem = new ToolStripMenuItem("Windows Optimizer...");
            windowsOptimizerToolStripMenuItem.Click += OptimizeButton_Click;
            codecsToolStripMenuItem = new ToolStripMenuItem("Thumbnail Codecs...");
            codecsToolStripMenuItem.Click += CodecsToolStripMenuItem_Click;

            int openIndex = contextMenuStrip1.Items.IndexOf(openToolStripMenuItem);
            if (openIndex >= 0)
            {
                contextMenuStrip1.Items.Insert(openIndex + 1, mainWindowToolStripMenuItem);
                contextMenuStrip1.Items.Insert(openIndex + 2, windowsOptimizerToolStripMenuItem);
                contextMenuStrip1.Items.Insert(openIndex + 3, codecsToolStripMenuItem);
            }
            else
            {
                contextMenuStrip1.Items.Insert(0, mainWindowToolStripMenuItem);
            }

            checkForUpdatesToolStripMenuItem = new ToolStripMenuItem("Check for Updates...");
            checkForUpdatesToolStripMenuItem.Click += checkForUpdatesToolStripMenuItem_Click;

            int exitIndex = contextMenuStrip1.Items.IndexOf(exitToolStripMenuItem);
            if (exitIndex >= 0)
            {
                contextMenuStrip1.Items.Insert(exitIndex, checkForUpdatesToolStripMenuItem);
                contextMenuStrip1.Items.Insert(exitIndex + 1, new ToolStripSeparator());
            }
            else
            {
                contextMenuStrip1.Items.Add(new ToolStripSeparator());
                contextMenuStrip1.Items.Add(checkForUpdatesToolStripMenuItem);
            }
        }

        private void mainWindowToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Program.ShowMainAboutForm();
        }

        private void OptimizeButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening Windows Optimizer form from CacheForm.", LoggingFrequency.GUILogging);
            var optimizerForm = new WindowsOptimizerForm();
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                this.OpenSecondaryFormCentered(optimizerForm);
            }
            else
            {
                optimizerForm.StartPosition = FormStartPosition.CenterScreen;
                optimizerForm.Show();
                optimizerForm.Activate();
            }
        }

        private void CodecsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            WriteLine("Opening CodecsForm from CacheForm.", LoggingFrequency.GUILogging);
            var codecsForm = new CodecsForm();
            if (Visible && WindowState != FormWindowState.Minimized)
            {
                this.OpenSecondaryFormCentered(codecsForm);
            }
            else
            {
                codecsForm.StartPosition = FormStartPosition.CenterScreen;
                codecsForm.Show();
                codecsForm.Activate();
            }
        }

        private void startWithWindowsToolStripMenuItem_Click(object sender, EventArgs e)
        {
            StartWithWindowsCheckBox.Checked = !StartWithWindowsCheckBox.Checked;
            startWithWindowsToolStripMenuItem.Checked = StartWithWindowsCheckBox.Checked;
        }

        private async void CacheForm_Shown(object sender, EventArgs e)
        {
            if (_startedMinimizedSession && WindowState == FormWindowState.Minimized)
            {
                MinimizeToTray();
            }

            await AboutForm.CheckForCacheReset(true, false);

            if (_startedMinimizedSession)
            {
                await CheckForTrayUpdatesAsync(silentIfUpToDate: true);
            }
        }

        private async Task CheckForTrayUpdatesAsync(bool silentIfUpToDate)
        {
            _trayUpdateResult = await AutoUpdater.CheckForUpdatesAsync();
            if (IsDisposed || Disposing || _trayUpdateResult == null)
                return;

            if (_trayUpdateResult.IsUpdateAvailable)
            {
                checkForUpdatesToolStripMenuItem.Text = $"Install Update (v{_trayUpdateResult.LatestVersion})...";
                checkForUpdatesToolStripMenuItem.Font = new System.Drawing.Font(
                    checkForUpdatesToolStripMenuItem.Font,
                    System.Drawing.FontStyle.Bold);

                if (silentIfUpToDate && notifyIcon1 != null && notifyIcon1.Visible)
                {
                    notifyIcon1.ShowBalloonTip(
                        8000,
                        "WinThumbsPreloader Update Available",
                        $"Version {_trayUpdateResult.LatestVersion} is available. Click to download and install.",
                        ToolTipIcon.Info);
                }
                else if (!silentIfUpToDate)
                {
                    await AutoUpdater.PromptAndInstallUpdateAsync(
                        Visible ? this : null,
                        _trayUpdateResult,
                        restartMinimized: WindowState == FormWindowState.Minimized || !Visible,
                        status => SetCacheOutput(status));
                }
            }
            else if (!silentIfUpToDate)
            {
                if (_trayUpdateResult.State == UpdateState.Error)
                {
                    MessageBox.Show(
                        Visible ? this : null,
                        Resources.AboutForm_WinThumbsPreloader_UpdateCheckFailed,
                        "Update Check",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                else
                {
                    MessageBox.Show(
                        Visible ? this : null,
                        $"{Resources.AboutForm_WinThumbsPreloader_IsUpToDate} (v{Application.ProductVersion}).",
                        "Update Check",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
        }

        private async void notifyIcon1_BalloonTipClicked(object sender, EventArgs e)
        {
            if (_trayUpdateResult != null && _trayUpdateResult.IsUpdateAvailable)
            {
                await AutoUpdater.PromptAndInstallUpdateAsync(
                    Visible ? this : null,
                    _trayUpdateResult,
                    restartMinimized: WindowState == FormWindowState.Minimized || !Visible,
                    status => SetCacheOutput(status));
            }
        }

        private async void checkForUpdatesToolStripMenuItem_Click(object sender, EventArgs e)
        {
            if (_trayUpdateResult != null && _trayUpdateResult.IsUpdateAvailable)
            {
                await AutoUpdater.PromptAndInstallUpdateAsync(
                    Visible ? this : null,
                    _trayUpdateResult,
                    restartMinimized: WindowState == FormWindowState.Minimized || !Visible,
                    status => SetCacheOutput(status));
            }
            else
            {
                await CheckForTrayUpdatesAsync(silentIfUpToDate: false);
            }
        }

        private void CacheForm_Load(object sender, EventArgs e)
        {
            this.Icon = Resources.MainIcon;
            RefreshSettingsState();
        }

        public void RefreshSettingsState()
        {
            AlertCheckBox.CheckedChanged -= AlertCheckBox_CheckedChanged;
            AutoBackupCheckBox.CheckedChanged -= AutoBackupCheckBox_CheckedChanged;
            AutoRestoreCheckBox.CheckedChanged -= AutoRestoreCheckBox_CheckedChanged;
            StartWithWindowsCheckBox.CheckedChanged -= StartWithWindowsCheckBox_CheckedChanged;

            try
            {
                AlertCheckBox.Checked = Settings.Default.ThumbsResetAlert;
                AutoBackupCheckBox.Checked = Settings.Default.AutoBackupThumbs;
                AutoRestoreCheckBox.Checked = Settings.Default.AutoRestoreThumbs;
                StartWithWindowsCheckBox.Checked = Settings.Default.StartWithWindows;
                toggleAutoBackupToolStripMenuItem.Checked = AutoBackupCheckBox.Checked;
                toggleAutoRestoreToolStripMenuItem.Checked = AutoRestoreCheckBox.Checked;
                toggleCacheResetAlertToolStripMenuItem.Checked = AlertCheckBox.Checked;
                startWithWindowsToolStripMenuItem.Checked = StartWithWindowsCheckBox.Checked;
            }
            finally
            {
                AlertCheckBox.CheckedChanged += AlertCheckBox_CheckedChanged;
                AutoBackupCheckBox.CheckedChanged += AutoBackupCheckBox_CheckedChanged;
                AutoRestoreCheckBox.CheckedChanged += AutoRestoreCheckBox_CheckedChanged;
                StartWithWindowsCheckBox.CheckedChanged += StartWithWindowsCheckBox_CheckedChanged;
            }

            UpdateAutoBackupRestoreAvailability();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            CacheForm.BackupInfoChanged -= CacheForm_BackupInfoChanged;

            if (updateTimer != null)
            {
                updateTimer.Stop();
                updateTimer.Tick -= UpdateTimer_Tick;
                updateTimer.Dispose();
                updateTimer = null;
            }

            if (autoBackupTimer != null)
            {
                autoBackupTimer.Stop();
                autoBackupTimer.Tick -= AutoBackupThumbsCache_Tick;
                autoBackupTimer.Dispose();
                autoBackupTimer = null;
            }

            if (autoRestoreTimer != null)
            {
                autoRestoreTimer.Stop();
                autoRestoreTimer.Tick -= AutoRestoreThumbsCache_Tick;
                autoRestoreTimer.Dispose();
                autoRestoreTimer = null;
            }

            if (notifyIcon1 != null)
            {
                notifyIcon1.Visible = false;
                notifyIcon1.Dispose();
            }

            base.OnFormClosed(e);
        }

        private void CacheForm_BackupInfoChanged(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing)
                return;

            if (InvokeRequired)
            {
                BeginInvoke(new Action(UpdateAutoBackupRestoreAvailability));
                return;
            }

            UpdateAutoBackupRestoreAvailability();
        }

        private void UpdateAutoBackupRestoreAvailability()
        {
            bool hasBackupPath = TryGetBackupPath(out _);

            if (!hasBackupPath)
            {
                if (AutoBackupCheckBox.Checked)
                    AutoBackupCheckBox.Checked = false;

                if (AutoRestoreCheckBox.Checked)
                    AutoRestoreCheckBox.Checked = false;
            }

            AutoBackupCheckBox.Enabled = hasBackupPath;
            AutoRestoreCheckBox.Enabled = hasBackupPath;

            toggleAutoBackupToolStripMenuItem.Enabled = hasBackupPath;
            toggleAutoRestoreToolStripMenuItem.Enabled = hasBackupPath;

            toggleAutoBackupToolStripMenuItem.Checked = AutoBackupCheckBox.Checked;
            toggleAutoRestoreToolStripMenuItem.Checked = AutoRestoreCheckBox.Checked;
        }


        public void UpdateAutoBackupRestoreCheckboxes()
        {
            AutoBackupCheckBox.Checked = Settings.Default.AutoBackupThumbs;
            AutoRestoreCheckBox.Checked = Settings.Default.AutoRestoreThumbs;
            UpdateAutoBackupRestoreAvailability();
        }

        private void OutputTextBox_Initialize(object sender, EventArgs e)
        {
            long explorerSize = ExplorerCacheSize();
            long? backupSize = BackupCacheSizeNullable();

            if (!backupSize.HasValue)
            {
                OutputTextBox.Text = "No backup folder selected.";
                return;
            }

            if (backupSize.Value == 0)
            {
                OutputTextBox.Text = "Backup doesn't exist or is empty.";
            }

            bool resetRecognized;
            lock (Services.CacheService.SettingsSync)
            {
                resetRecognized = Settings.Default.ResetRecognized;
            }

            if (explorerSize < backupSize.Value && !resetRecognized)
            {
                OutputTextBox.Text = "Explorer cache has been reset.";
            }
            else if (explorerSize < backupSize.Value && resetRecognized)
            {
                if (OutputTextBox.Text != "Explorer cache cleared.")
                    OutputTextBox.Text = "Backup cache larger than explorer cache.";
            }
            else if (explorerSize >= backupSize.Value &&
                     resetRecognized &&
                     !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                     !CacheBackupLock.IsHeldByThisProcess)
            {
                lock (Services.CacheService.SettingsSync)
                {
                    if (Settings.Default.ResetRecognized)
                    {
                        Settings.Default.ResetRecognized = false;
                        Settings.Default.Save();
                    }
                }
            }
        }

        private void SetIntervals()
        {
            bool settingsUpdated = false;

            if (Settings.Default.CacheUpdateInterval == 0)
            {
                Settings.Default.CacheUpdateInterval = 250;
                settingsUpdated = true;
            }
            cacheUpdateInterval = Settings.Default.CacheUpdateInterval;
            WriteLine("Cache Update Interval: " + cacheUpdateInterval, LoggingFrequency.DebugLogging);

            if (Settings.Default.AutoBackupInterval == 0)
            {
                Settings.Default.AutoBackupInterval = 5000;
                settingsUpdated = true;
            }
            autoBackupInterval = Settings.Default.AutoBackupInterval;
            WriteLine("Auto Backup Interval: " + autoBackupInterval, LoggingFrequency.DebugLogging);

            if (Settings.Default.AutoRestoreInterval == 0)
            {
                Settings.Default.AutoRestoreInterval = 5000;
                settingsUpdated = true;
            }
            autoRestoreInterval = Settings.Default.AutoRestoreInterval;
            WriteLine("Auto Restore Interval: " + autoRestoreInterval, LoggingFrequency.DebugLogging);

            if (settingsUpdated)
            {
                Settings.Default.Save();
            }
        }

        private System.Windows.Forms.Timer updateTimer = new System.Windows.Forms.Timer();

        private void UpdateCacheSizeTimer()
        {
            updateTimer.Interval = cacheUpdateInterval;
            updateTimer.Tick += UpdateTimer_Tick;
            updateTimer.Start();
        }

        private System.Windows.Forms.Timer autoBackupTimer = new System.Windows.Forms.Timer();

        private void AutoBackupThumbsCache()
        {
            autoBackupTimer.Interval = autoBackupInterval;
            autoBackupTimer.Tick += AutoBackupThumbsCache_Tick;
            autoBackupTimer.Start();
        }

        private System.Windows.Forms.Timer autoRestoreTimer = new System.Windows.Forms.Timer();

        private void AutoRestoreThumbsCache()
        {
            autoRestoreTimer.Interval = autoRestoreInterval;
            autoRestoreTimer.Tick += AutoRestoreThumbsCache_Tick;
            autoRestoreTimer.Start();
        }

        public void UpdateCacheSizeUpdateInterval(int newInterval)
        {
            cacheUpdateInterval = newInterval;
            WriteLine("Cache Update Interval set to: " + cacheUpdateInterval, LoggingFrequency.DebugLogging);
            if (updateTimer != null)
                updateTimer.Interval = newInterval;
        }

        public void UpdateAutoBackupInterval(int newInterval)
        {
            autoBackupInterval = newInterval;
            WriteLine("Auto Backup Interval set to: " + autoBackupInterval, LoggingFrequency.DebugLogging);
            if (autoBackupTimer != null)
                autoBackupTimer.Interval = newInterval;
        }

        public void UpdateAutoRestoreInterval(int newInterval)
        {
            autoRestoreInterval = newInterval;
            WriteLine("Auto Restore Interval set to: " + autoRestoreInterval, LoggingFrequency.DebugLogging);
            if (autoRestoreTimer != null)
                autoRestoreTimer.Interval = newInterval;
        }

        private async void UpdateTimer_Tick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing || updateTimer == null)
                return;

            UpdateCacheSizeLabels();
            if (AlertCheckBox.Checked == true &&
                !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                !CacheBackupLock.IsHeldByThisProcess)
            {
                updateTimer.Stop();
                await AboutForm.CheckForCacheReset(true, false);
                if (!IsDisposed && !Disposing)
                    updateTimer?.Start();
            }
        }

        private static bool _autoRestoreFailedUntilCacheGrows = false;
        internal static bool AutoRestoreFailedUntilCacheGrows
        {
            get => _autoRestoreFailedUntilCacheGrows;
            set => _autoRestoreFailedUntilCacheGrows = value;
        }

        private async void AutoBackupThumbsCache_Tick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing || autoBackupTimer == null)
                return;

            autoBackupTimer.Stop();
            if (!AboutForm.IsCacheResetCheckInProgress &&
                !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                !CacheBackupLock.IsHeldByThisProcess &&
                AutoBackupCheckBox.Checked &&
                TryGetBackupPath(out _) &&
                ExplorerCacheSize() > BackupCacheSize())
            {
                WriteLine("Auto-backup triggered", LoggingFrequency.DebugLogging);
                await BackupThumbsCacheAsync(null);
            }
            if (!IsDisposed && !Disposing)
                autoBackupTimer?.Start();
        }

        private async void AutoRestoreThumbsCache_Tick(object sender, EventArgs e)
        {
            if (IsDisposed || Disposing || autoRestoreTimer == null)
                return;

            autoRestoreTimer.Stop();
            long backupSize = BackupCacheSize();
            long explorerSize = ExplorerCacheSize();
            bool resetRecognized;
            lock (Services.CacheService.SettingsSync)
            {
                resetRecognized = Settings.Default.ResetRecognized;
            }
            if (explorerSize >= backupSize)
            {
                _autoRestoreFailedUntilCacheGrows = false;
            }
            else if (!AboutForm.IsCacheResetCheckInProgress &&
                     !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                     !CacheBackupLock.IsHeldByThisProcess &&
                     !resetRecognized &&
                     !_autoRestoreFailedUntilCacheGrows &&
                     AutoRestoreCheckBox.Checked &&
                     backupSize > explorerSize &&
                     !Services.OrphanMaintenanceLock.ShouldSuppressFalseResetAfterCompaction(
                         TryGetBackupPath(out string bp) ? bp : null,
                         explorerSize))
            {
                WriteLine("Auto-restore triggered", LoggingFrequency.DebugLogging);
                Success restoreResult = await RestoreThumbsCache(progressBarRestore, false);
                if (restoreResult == Success.Failure || ExplorerCacheSize() < BackupCacheSize())
                {
                    _autoRestoreFailedUntilCacheGrows = true;
                }
            }
            if (!IsDisposed && !Disposing)
                autoRestoreTimer?.Start();
        }

        public static event EventHandler BackupInfoChanged;
        public static event EventHandler BackupPathChanged;

        public static void NotifyBackupInfoChanged()
        {
            BackupInfoChanged?.Invoke(null, EventArgs.Empty);
        }

        public static void NotifyBackupPathChanged()
        {
            BackupPathChanged?.Invoke(null, EventArgs.Empty);
            NotifyBackupInfoChanged();
        }

        long oldExplorerSize = 0;
        long? oldBackupSize = null;

        public void UpdateCacheSizeLabels()
        {
            long explorerSize = ExplorerCacheSize();

            if (explorerSize != oldExplorerSize)
            {
                WriteLine("Explorer cache size: " + explorerSize, LoggingFrequency.DebugLogging);
            }

            oldExplorerSize = explorerSize;

            long? backupSize = BackupCacheSizeNullable();

            if (backupSize != oldBackupSize)
            {
                WriteLine(backupSize.HasValue ? "Backup cache size: " + backupSize.Value : "Backup cache size: N/A", LoggingFrequency.DebugLogging);
            }

            oldBackupSize = backupSize;

            if (backupSize.HasValue &&
                explorerSize >= backupSize.Value &&
                !CacheBackupLock.IsHeldByThisProcess &&
                !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                !AboutForm.IsCacheResetCheckInProgress)
            {
                lock (Services.CacheService.SettingsSync)
                {
                    _autoRestoreFailedUntilCacheGrows = false;
                    Services.OrphanMaintenanceLock.ClearCompactionSuppression();
                    if (Settings.Default.ResetRecognized)
                    {
                        Settings.Default.ResetRecognized = false;
                        Settings.Default.Save();
                    }
                    AboutForm.ResetCacheResetFlags();
                }
            }

            CacheSizeLabel.Text = $"Cache Size: {FormatSize(explorerSize)}";

            BackupSizeLabel.Text = backupSize.HasValue
                ? $"Backup Size: {FormatSize(backupSize.Value)}"
                : "Backup Size: N/A";
        }

        public string format = Properties.Settings.Default.CacheSizeFormat;

        private string FormatSize(long bytes)
        {
            return FormatByteSize(bytes, format);
        }

        internal static string FormatByteSize(long bytes, string sizeFormat = null)
        {
            string individualFormat = string.IsNullOrWhiteSpace(sizeFormat)
                ? Properties.Settings.Default.CacheSizeFormat
                : sizeFormat;
            // Choose the format based on the size if format is set to "auto"
            if (individualFormat == "Auto")
            {
                if (bytes < 1024 * 1024) // Less than 1 MB
                {
                    individualFormat = "KB";
                }
                else if (bytes < 1024 * 1024 * 1024) // Less than 1 GB
                {
                    individualFormat = "MB";
                }
                else
                {
                    individualFormat = "GB";
                }
            }

            switch (individualFormat)
            {
                case "KB":
                    double kilobytes = bytes / 1024.0;
                    string kbFormat = kilobytes < 10 ? "N2" : kilobytes < 100 ? "N2" : "N0";
                    return $"{kilobytes.ToString(kbFormat)} KB";

                case "GB":
                    double gigabytes = bytes / (1024.0 * 1024.0 * 1024.0);
                    string gbFormat = gigabytes < 10 ? "N2" : gigabytes < 100 ? "N1" : "N0";
                    return $"{gigabytes.ToString(gbFormat)} GB";

                default: // "MB"
                    double megabytes = bytes / (1024.0 * 1024.0);
                    string mbFormat = megabytes < 10 ? "N2" : megabytes < 100 ? "N1" : "N0";
                    return $"{megabytes.ToString(mbFormat)} MB";
            }
        }

        public enum BackupFolderStatus
        {
            NotSelected,
            Writable,
            WritableAdmin,
            WillBeCreated,
            WillBeCreatedAdmin,
            NotWritable,
            InvalidPath
        }

        public sealed class BackupFolderStatusInfo
        {
            public BackupFolderStatus Status { get; init; }
            public string Message { get; init; }
            public string NormalizedPath { get; init; }
            public bool IsRunningAsAdmin { get; init; }
            public bool CanUseForBackup =>
                Status == BackupFolderStatus.Writable ||
                Status == BackupFolderStatus.WritableAdmin ||
                Status == BackupFolderStatus.WillBeCreated ||
                Status == BackupFolderStatus.WillBeCreatedAdmin;
        }

        public static bool IsRunningAsAdministrator()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public static BackupFolderStatusInfo GetBackupFolderStatusInfo(string selectedPath)
        {
            bool runningAsAdmin = IsRunningAsAdministrator();

            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.NotSelected,
                    Message = "Status: No backup folder selected.",
                    NormalizedPath = string.Empty,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            string normalizedPath;

            try
            {
                normalizedPath = NormalizeFolderPath(selectedPath);
            }
            catch
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Invalid path.",
                    NormalizedPath = selectedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            if (IsSameOrUnder(normalizedPath, explorerPath))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Cannot use the Explorer cache folder.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(normalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(normalizedPath))
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.InvalidPath,
                    Message = "Status: Refusing reparse-point or junction path.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }

            bool restricted = IsRestrictedPath(normalizedPath);

            try
            {
                if (Directory.Exists(normalizedPath))
                {
                    if (CanWriteToExistingDirectory(normalizedPath, out string writeMessage))
                    {
                        if (runningAsAdmin && restricted)
                        {
                            return new BackupFolderStatusInfo
                            {
                                Status = BackupFolderStatus.WritableAdmin,
                                Message = "Status: Writable (admin).",
                                NormalizedPath = normalizedPath,
                                IsRunningAsAdmin = runningAsAdmin
                            };
                        }

                        return new BackupFolderStatusInfo
                        {
                            Status = BackupFolderStatus.Writable,
                            Message = "Status: Writable.",
                            NormalizedPath = normalizedPath,
                            IsRunningAsAdmin = runningAsAdmin
                        };
                    }

                    return new BackupFolderStatusInfo
                    {
                        Status = BackupFolderStatus.NotWritable,
                        Message = "Status: Not writable.",
                        NormalizedPath = normalizedPath,
                        IsRunningAsAdmin = runningAsAdmin
                    };
                }

                string parent = FindExistingParentDirectory(normalizedPath);

                if (string.IsNullOrWhiteSpace(parent) ||
                    PathSecurity.HasReparsePointOrJunctionInPath(parent, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(parent))
                {
                    return new BackupFolderStatusInfo
                    {
                        Status = BackupFolderStatus.InvalidPath,
                        Message = "Status: Invalid path.",
                        NormalizedPath = normalizedPath,
                        IsRunningAsAdmin = runningAsAdmin
                    };
                }

                bool parentRestricted = IsRestrictedPath(parent);

                if (CanWriteToExistingDirectory(parent, out string parentWriteMessage))
                {
                    if (runningAsAdmin && (restricted || parentRestricted))
                    {
                        return new BackupFolderStatusInfo
                        {
                            Status = BackupFolderStatus.WillBeCreatedAdmin,
                            Message = "Status: Folder will be created (admin).",
                            NormalizedPath = normalizedPath,
                            IsRunningAsAdmin = runningAsAdmin
                        };
                    }

                    return new BackupFolderStatusInfo
                    {
                        Status = BackupFolderStatus.WillBeCreated,
                        Message = "Status: Folder will be created.",
                        NormalizedPath = normalizedPath,
                        IsRunningAsAdmin = runningAsAdmin
                    };
                }

                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.NotWritable,
                    Message = "Status: Not writable.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }
            catch
            {
                return new BackupFolderStatusInfo
                {
                    Status = BackupFolderStatus.NotWritable,
                    Message = "Status: Not writable.",
                    NormalizedPath = normalizedPath,
                    IsRunningAsAdmin = runningAsAdmin
                };
            }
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

        private const string BackupFolderName = "Explorer Backup";
        private const string AppDataFolderName = "WinThumbsPreloader";
        private const string BackupInfoFileName = ".WinThumbsPreloader_BackupInfo.txt";

        internal static string ExplorerCacheDirectoryOverride { get; set; }
        private static string EffectiveExplorerPath =>
            string.IsNullOrWhiteSpace(ExplorerCacheDirectoryOverride) ? explorerPath : ExplorerCacheDirectoryOverride;

        static readonly string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Windows\Explorer");
        internal static string ExplorerCacheDirectory => EffectiveExplorerPath;

        private static string PortableBackupPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, BackupFolderName);

        private static string LocalAppDataBackupPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppDataFolderName, BackupFolderName);

        private static string GetBackupInfoFilePath(string backupFolder)
        {
            return Path.Combine(backupFolder, BackupInfoFileName);
        }

        private static void SaveLastBackupDateTimeForFolder(string backupFolder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(backupFolder))
                    return;

                Directory.CreateDirectory(backupFolder);

                string infoFile = GetBackupInfoFilePath(backupFolder);

                File.WriteAllText(infoFile, DateTimeOffset.Now.ToString("O"));

                WriteLine("Last backup date saved for folder: " + backupFolder, LoggingFrequency.GUILogging);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to save last backup date: " + ex.Message, LoggingFrequency.GUILogging);
            }
        }

        private static void DeleteLastBackupDateTimeForFolder(string backupFolder)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(backupFolder))
                    return;

                string infoFile = GetBackupInfoFilePath(backupFolder);

                if (File.Exists(infoFile))
                    File.Delete(infoFile);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to delete last backup date file: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static DateTimeOffset? GetLastBackupDateTimeForFolder(string backupFolder)
        {
            if (string.IsNullOrWhiteSpace(backupFolder))
                return null;

            string normalizedFolder;

            try
            {
                normalizedFolder = NormalizeFolderPath(backupFolder);
            }
            catch
            {
                return null;
            }

            if (!Directory.Exists(normalizedFolder))
                return null;

            string[] backupFiles;

            try
            {
                backupFiles = Directory.GetFiles(normalizedFolder, "thumbcache_*.db", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                return null;
            }

            if (backupFiles.Length == 0)
                return null;

            string infoFile = GetBackupInfoFilePath(normalizedFolder);

            try
            {
                if (File.Exists(infoFile))
                {
                    string text = File.ReadAllText(infoFile).Trim();

                    if (DateTimeOffset.TryParse(text, out DateTimeOffset parsed))
                        return parsed.ToLocalTime();
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to read last backup date file: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            try
            {
                DateTime newestWriteTimeUtc = backupFiles
                    .Select(File.GetLastWriteTimeUtc)
                    .OrderByDescending(x => x)
                    .FirstOrDefault();

                if (newestWriteTimeUtc != default)
                    return new DateTimeOffset(newestWriteTimeUtc, TimeSpan.Zero).ToLocalTime();
            }
            catch (Exception ex)
            {
                WriteLine("Failed to infer last backup date from backup files: " + ex.Message, LoggingFrequency.DebugLogging);
            }

            return null;
        }

        public static DateTimeOffset? GetLastBackupDateTimeForSelectedBackupFolder()
        {
            if (!TryGetBackupPath(out string currentBackupPath))
                return null;

            return GetLastBackupDateTimeForFolder(currentBackupPath);
        }

        public static string GetBackupPathForDisplay()
        {
            return TryGetBackupPath(out string path) ? path : "N/A";
        }

        public static bool TryGetBackupPath(out string backupFolder)
        {
            backupFolder = null;

            string savedPath = Settings.Default.BackupCacheFolderPath;

            if (string.IsNullOrWhiteSpace(savedPath))
                return false;

            try
            {
                backupFolder = NormalizeFolderPath(savedPath);
                return true;
            }
            catch
            {
                backupFolder = null;
                return false;
            }
        }

        public static string GetRecommendedDefaultBackupPath()
        {
            string baseDirectory =
                AppDomain.CurrentDomain.BaseDirectory;

            if (!IsRestrictedPath(baseDirectory) &&
                CanWriteToExistingDirectory(baseDirectory, out _))
            {
                return PortableBackupPath;
            }

            return LocalAppDataBackupPath;
        }

        public static bool TrySetBackupFolderPath(string selectedPath, IWin32Window owner, out string message)
        {
            if (TrySetBackupFolderPath(
                selectedPath,
                confirmAdminWarning: false,
                out message,
                out bool requiresAdminConfirmation,
                out _))
            {
                return true;
            }

            if (!requiresAdminConfirmation)
            {
                return false;
            }

            DialogResult choice = MessageBox.Show(
                owner,
                message + "\n\n" +
                "This folder works while the app is running as administrator, but backups may fail when the app is launched normally.\n\n" +
                "Do you still want to use this folder?",
                "Backup Folder",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning
            );

            if (choice != DialogResult.Yes)
            {
                message = "Backup folder selection cancelled.";
                return false;
            }

            return TrySetBackupFolderPath(
                selectedPath,
                confirmAdminWarning: true,
                out message,
                out _,
                out _);
        }

        internal static bool TrySetBackupFolderPath(
            string selectedPath,
            bool confirmAdminWarning,
            out string message,
            out bool requiresAdminConfirmation,
            out BackupFolderStatusInfo statusInfo)
        {
            message = string.Empty;
            requiresAdminConfirmation = false;
            statusInfo = GetBackupFolderStatusInfo(selectedPath);

            string normalizedPath;

            try
            {
                normalizedPath = NormalizeFolderPath(selectedPath);
            }
            catch (Exception ex)
            {
                message = "Invalid backup folder path: " + ex.Message;
                return false;
            }

            if (string.IsNullOrWhiteSpace(normalizedPath))
            {
                message = "No backup folder path was selected.";
                return false;
            }

            if (IsSameOrUnder(normalizedPath, explorerPath))
            {
                message = "The backup folder cannot be inside the Explorer thumbnail cache folder.";
                return false;
            }

            if (!statusInfo.CanUseForBackup)
            {
                message = statusInfo.Message;
                return false;
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(statusInfo.NormalizedPath, rejectAnyLeafOrParentReparsePoint: false) ||
                PathSecurity.IsReparsePoint(statusInfo.NormalizedPath))
            {
                message = "The backup folder cannot be or traverse a reparse point or junction.";
                return false;
            }

            if ((statusInfo.Status == BackupFolderStatus.WritableAdmin ||
                 statusInfo.Status == BackupFolderStatus.WillBeCreatedAdmin) &&
                !confirmAdminWarning)
            {
                requiresAdminConfirmation = true;
                message = statusInfo.Message;
                return false;
            }

            try
            {
                DirectoryInfo dirInfo = Directory.CreateDirectory(statusInfo.NormalizedPath);
                if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    message = "The backup folder cannot be a reparse point.";
                    return false;
                }
            }
            catch (Exception ex)
            {
                message = "Failed to create backup folder: " + ex.Message;
                return false;
            }

            Settings.Default.BackupCacheFolderPath = statusInfo.NormalizedPath;
            Settings.Default.Save();

            NotifyBackupPathChanged();

            message = "Backup folder set to: " + statusInfo.NormalizedPath + ".";
            WriteLine(message, LoggingFrequency.GUILogging);

            return true;
        }

        private bool EnsureBackupFolderForManualBackup()
        {
            if (TryGetBackupPath(out _))
                return true;

            string suggestedPath = GetRecommendedDefaultBackupPath();

            using FolderBrowserDialog dialog = new FolderBrowserDialog
            {
                UseDescriptionForTitle = true,
                Description = "Select Backup Folder",
                ShowNewFolderButton = true
            };

            if (Directory.Exists(suggestedPath))
            {
                dialog.SelectedPath = suggestedPath;
            }
            else
            {
                string suggestedParent = Path.GetDirectoryName(suggestedPath);

                if (!string.IsNullOrWhiteSpace(suggestedParent) && Directory.Exists(suggestedParent))
                {
                    dialog.SelectedPath = suggestedParent;
                }
            }

            SetCacheOutput("Choose a backup folder.");

            if (dialog.ShowDialog(this) != DialogResult.OK)
            {
                SetCacheOutput("Folder selection cancelled.");
                return false;
            }

            if (!TrySetBackupFolderPath(dialog.SelectedPath, this, out string selectedMessage))
            {
                WriteLine("Backup folder selection failed: " + selectedMessage, LoggingFrequency.GUILogging);

                SetCacheOutput("Backup folder unavailable.");
                return false;
            }

            SetCacheOutput("Backup folder selected.");
            UpdateCacheSizeLabels();

            return true;
        }

        private static string NormalizeFolderPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
            return Path.GetFullPath(expanded);
        }

        private static bool TryEnsureWritableBackupFolder(string folder, out string message)
        {
            message = string.Empty;

            try
            {
                Directory.CreateDirectory(folder);

                string testFile = Path.Combine(folder, ".WinThumbsPreloader_WriteTest_" + Guid.NewGuid().ToString("N") + ".tmp");

                File.WriteAllText(testFile, "test");
                File.Delete(testFile);

                return true;
            }
            catch (Exception ex)
            {
                if (IsLikelyPermissionDenied(ex))
                {
                    message =
                        "Windows denied permission to write to the selected backup folder. \n\n" +
                        "Choose a different folder, such as your AppData folder, Documents folder, or another writable location. \n\n" +
                        "Folder:\n" + folder;
                }
                else
                {
                    message =
                        "The selected backup folder could not be created or written to.\n\n" +
                        "Folder:\n" + folder + "\n\n" +
                        "Error:\n" + ex.Message;
                }

                WriteLine("Backup folder write test failed: " + ex.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        private static bool CanWriteToExistingDirectory(string folder, out string message)
        {
            message = string.Empty;

            try
            {
                if (!Directory.Exists(folder))
                {
                    message = "Folder does not exist.";
                    return false;
                }

                string testFile = Path.Combine(folder, ".WinThumbsPreloader_WriteTest_" + Guid.NewGuid().ToString("N") + ".tmp");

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
                string normalizedPath = NormalizeForCompare(path);
                string normalizedRoot = NormalizeForCompare(root);

                return normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                       normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeForCompare(string path)
        {
            return Path.GetFullPath(path)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsLikelyPermissionDenied(Exception ex)
        {
            return ex is UnauthorizedAccessException ||
                   ex is SecurityException ||
                   ((uint)ex.HResult == 0x80070005);
        }

        // Soft ceiling per individual thumbcache_*.db file (~1.6 GB) to prevent hitting Windows' 32-bit offset limit (~2 GB)
        public const long SingleDbSoftLimitBytes = 1_600L * 1024 * 1024;

        private static readonly EnumerationOptions DbSizeEnumerationOptions = new()
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            RecurseSubdirectories = false
        };

        internal static bool IsThumbCacheDbFileName(ReadOnlySpan<char> fileName)
        {
            return fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) &&
                   fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase);
        }

        internal static void RemoveLegacyIconCacheFilesFromBackup(string backupDirectory)
        {
            if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
                return;

            try
            {
                string normalizedBackup = NormalizeFolderPath(backupDirectory);
                string normalizedExplorer = NormalizeFolderPath(explorerPath);
                if (string.Equals(normalizedBackup, normalizedExplorer, StringComparison.OrdinalIgnoreCase))
                    return;

                foreach (string iconCacheFile in Directory.EnumerateFiles(backupDirectory, "iconcache_*.db", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        File.Delete(iconCacheFile);
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Failed to delete legacy iconcache file from backup: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to enumerate legacy iconcache files in backup: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        internal static long SumDbFilesSize(string directoryPath, out long maxSingleDbBytes)
        {
            var sizes = new System.IO.Enumeration.FileSystemEnumerable<long>(
                directoryPath,
                static (ref System.IO.Enumeration.FileSystemEntry entry) => entry.Length,
                DbSizeEnumerationOptions)
            {
                ShouldIncludePredicate = static (ref System.IO.Enumeration.FileSystemEntry entry) =>
                    !entry.IsDirectory && IsThumbCacheDbFileName(entry.FileName)
            };

            long total = 0;
            long maxSingle = 0;
            foreach (long len in sizes)
            {
                total += len;
                if (len > maxSingle)
                    maxSingle = len;
            }
            maxSingleDbBytes = maxSingle;
            return total;
        }

        public static void GetExplorerCacheStats(out long totalBytes, out long maxSingleDbBytes)
        {
            totalBytes = 0;
            maxSingleDbBytes = 0;
            try
            {
                totalBytes = SumDbFilesSize(EffectiveExplorerPath, out maxSingleDbBytes);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get explorer cache stats: " + e.Message, LoggingFrequency.GUILogging);
            }
        }

        public static long GetExplorerDbFileSize(uint size)
        {
            return GetExplorerDbFileSizeByName(size.ToString());
        }

        internal static long GetExplorerDbFileSizeByName(string streamName)
        {
            if (string.IsNullOrWhiteSpace(streamName))
                return 0;

            try
            {
                string dbPath = Path.Combine(EffectiveExplorerPath, $"thumbcache_{streamName}.db");
                var info = new FileInfo(dbPath);
                return info.Exists ? info.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        public static long ExplorerCacheSize()
        {
            long explorerCacheSize = 0;
            try
            {
                explorerCacheSize = SumDbFilesSize(EffectiveExplorerPath, out _);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get explorer cache size: " + e.Message, LoggingFrequency.GUILogging);
            }
            return explorerCacheSize;
        }

        public static long? BackupCacheSizeNullable()
        {
            if (!TryGetBackupPath(out string currentBackupPath))
                return null;

            long backupCacheSize = 0;

            if (!Directory.Exists(currentBackupPath))
                return 0;

            try
            {
                backupCacheSize = SumDbFilesSize(currentBackupPath, out _);
            }
            catch (Exception e)
            {
                WriteLine("Failed to get backup cache size: " + e.Message, LoggingFrequency.GUILogging);
            }

            return backupCacheSize;
        }

        public static long BackupCacheSize()
        {
            return BackupCacheSizeNullable() ?? 0;
        }

        private static bool resetLogged = false;

        public static bool CompareThumbsCacheSize()
        {
            long? backupCacheSizeNullable = BackupCacheSizeNullable();

            if (!backupCacheSizeNullable.HasValue)
            {
                resetLogged = false;
                return false;
            }

            long backupCacheSize = backupCacheSizeNullable.Value;
            long explorerCacheSize = ExplorerCacheSize();

            bool isCacheSizeLargerThanBackup = false;

            if (explorerCacheSize >= backupCacheSize)
            {
                isCacheSizeLargerThanBackup = true;
                resetLogged = false;
                if (!CacheBackupLock.IsHeldByThisProcess &&
                    !Services.OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                    !AboutForm.IsCacheResetCheckInProgress)
                {
                    lock (Services.CacheService.SettingsSync)
                    {
                        _autoRestoreFailedUntilCacheGrows = false;
                        Services.OrphanMaintenanceLock.ClearCompactionSuppression();
                        if (Settings.Default.ResetRecognized)
                        {
                            Settings.Default.ResetRecognized = false;
                            Settings.Default.Save();
                        }
                        AboutForm.ResetCacheResetFlags();
                    }
                }
            }
            else if (explorerCacheSize < backupCacheSize)
            {
                isCacheSizeLargerThanBackup = false;

                if (!resetLogged)
                {
                    WriteLine("Backup Cache Size: " + backupCacheSize, LoggingFrequency.DebugLogging);
                    WriteLine("Explorer Cache Size: " + explorerCacheSize, LoggingFrequency.DebugLogging);
                    WriteLine("Cache Size Larger Than Backup: " + isCacheSizeLargerThanBackup, LoggingFrequency.DebugLogging);
                    resetLogged = true;
                }
            }

            return isCacheSizeLargerThanBackup;
        }

        public enum Success
        {
            Success,
            PartialSuccess,
            Failure
        }

        public enum CacheOperationFailureReason
        {
            None,
            BackupPathNotConfigured,
            InvalidBackupPath,
            PermissionDenied,
            NoSourceFiles,
            NoFilesCopied,
            AlreadyInProgress,
            Unknown
        }

        public sealed class CacheOperationResult
        {
            public Success Status { get; private set; }
            public CacheOperationFailureReason FailureReason { get; private set; }
            public string Message { get; private set; }
            public Exception Exception { get; private set; }

            public bool Succeeded => Status == Success.Success;
            public bool PartiallySucceeded => Status == Success.PartialSuccess;
            public bool Failed => Status == Success.Failure;

            public static CacheOperationResult Complete(string message)
            {
                return new CacheOperationResult
                {
                    Status = Success.Success,
                    FailureReason = CacheOperationFailureReason.None,
                    Message = message
                };
            }

            public static CacheOperationResult Partial(CacheOperationFailureReason reason, string message, Exception exception = null)
            {
                return new CacheOperationResult
                {
                    Status = Success.PartialSuccess,
                    FailureReason = reason,
                    Message = message,
                    Exception = exception
                };
            }

            public static CacheOperationResult Fail(CacheOperationFailureReason reason, string message, Exception exception = null)
            {
                return new CacheOperationResult
                {
                    Status = Success.Failure,
                    FailureReason = reason,
                    Message = message,
                    Exception = exception
                };
            }
        }

        private static async Task UpdateProgressBarAsync(ProgressBar progressBar, int value)
        {
            if (progressBar == null) return;

            if (!progressBar.IsHandleCreated)
            {
                var form = progressBar.FindForm();

                if (form != null)
                {
                    if (form.InvokeRequired)
                    {
                        await form.InvokeAsync(() => _ = progressBar.Handle);
                    }
                    else
                    {
                        _ = progressBar.Handle;
                    }
                }
            }

            value = Math.Clamp(value, 0, 100);

            await progressBar.InvokeAsync(() =>
            {
                if (!progressBar.Visible)
                    progressBar.Visible = true;

                progressBar.Value = value;
            });

            if (value == 100)
            {
                await progressBar.InvokeAsync(() =>
                {
                    progressBar.Value = 99;
                    progressBar.Value = 100;
                });
                await Task.Delay(33);
            }
        }

        private static void HideProgressBar(ProgressBar progressBar)
        {
            if (progressBar == null) return;

            progressBar.Invoke((MethodInvoker)(() =>
            {
                progressBar.Visible = false;
            }));
        }

        private async void BackupButton_Click(object sender, EventArgs e)
        {
            if (!EnsureBackupFolderForManualBackup())
                return;

            long src = ExplorerCacheSize();
            long dst = BackupCacheSize();

            if (src <= dst)
            {

                string message = src < dst
                    ? "The current thumbcache size is smaller than the backup size. Overwrite the backup?"
                    : "The current thumbcache size is equal to the backup size. Overwrite the backup?";

                DialogResult overwriteChoice = MessageBox.Show(this, message, "Confirm Backup Overwrite", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

                if (overwriteChoice != DialogResult.Yes)
                {
                    SetCacheOutput("Backup cancelled.");
                    return;
                }
            }

            SetActionButtonsEnabled(false);

            try
            {
                SetCacheOutput("Backing up thumbnail cache...");

                autoBackupTimer.Stop();

                CacheOperationResult result = await BackupThumbsCacheDetailedAsync(progressBarRestore);

                autoBackupTimer.Start();

                OutputBackupSuccessText(result);
                UpdateCacheSizeLabels();
            }
            finally
            {
                SetActionButtonsEnabled(true);
            }
        }

        private void OutputBackupSuccessText(CacheOperationResult result)
        {
            string message = result?.Message ?? "Thumbnail cache backup failed.";

            WriteLine("Backup result: " + message, LoggingFrequency.GUILogging);

            SetCacheOutput(message);
        }

        private sealed class ProgressBarReporter : IProgress<int>
        {
            private readonly ProgressBar _bar;
            private readonly object _sync = new();
            private Task _pending = Task.CompletedTask;

            public ProgressBarReporter(ProgressBar bar)
            {
                _bar = bar;
            }

            public void Report(int value)
            {
                lock (_sync)
                {
                    _pending = ChainUpdateAsync(_pending, _bar, value);
                }
            }

            private static async Task ChainUpdateAsync(Task previous, ProgressBar bar, int value)
            {
                try { await previous.ConfigureAwait(false); } catch { }
                try { await UpdateProgressBarAsync(bar, value).ConfigureAwait(false); } catch { }
            }

            public async Task FinishAndHideAsync()
            {
                Task pending;
                lock (_sync)
                {
                    pending = _pending;
                }
                try { await pending.ConfigureAwait(false); } catch { }
                HideProgressBar(_bar);
            }
        }

        public static async Task<Success> BackupThumbsCacheAsync(ProgressBar progressBar)
        {
            CacheOperationResult result = await BackupThumbsCacheDetailedAsync(progressBar);
            return result.Status;
        }

        public static async Task<CacheOperationResult> BackupThumbsCacheDetailedAsync(ProgressBar progressBar)
        {
            if (progressBar == null)
                return await BackupThumbsCacheDetailedAsync((IProgress<int>)null, CancellationToken.None);

            var reporter = new ProgressBarReporter(progressBar);
            try
            {
                return await BackupThumbsCacheDetailedAsync(reporter, CancellationToken.None);
            }
            finally
            {
                await reporter.FinishAndHideAsync();
            }
        }

        internal static async Task<CacheOperationResult> BackupThumbsCacheDetailedAsync(
            IProgress<int> progress,
            CancellationToken cancellationToken = default,
            bool acquireLock = true)
        {
            if (!TryGetBackupPath(out string currentBackupPath))
            {
                return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected. Choose a backup folder before backing up.");
            }

            Services.CacheMaintenanceLock.Lease maintenanceLock = null;
            if (acquireLock)
            {
                Services.CacheMaintenanceLock.AcquireStatus lockStatus = Services.CacheMaintenanceLock.TryAcquire(
                    currentBackupPath,
                    out maintenanceLock,
                    out Exception lockException,
                    out string lockError);

                if (lockStatus != Services.CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    return MapMaintenanceLockFailure(lockStatus, lockException, lockError, "backup");
                }
            }

            try
            {
                return await Task.Run(() =>
                {
                    Success result = Success.Success;
                    bool allowPartial = Settings.Default.BackupRestoreClearSafety == "Allow Partial Copy";
                    bool sawPermissionFailure = false;

                    var movedOldBackupFileNames = new List<string>();
                    var newBackupFileNamesWritten = new List<string>();
                    string tempPath = null;
                    string restorePath = null;
                    bool swapCommitted = false;

                    try
                    {
                        if (!TryEnsureWritableBackupFolder(currentBackupPath, out string writableMessage))
                        {
                            return CacheOperationResult.Fail(CacheOperationFailureReason.PermissionDenied, writableMessage);
                        }

                        string runSuffix = Guid.NewGuid().ToString("N")[..8];
                        tempPath = Path.Combine(currentBackupPath, $"_staging_{DateTime.Now:yyyyMMdd_HHmmss}_{runSuffix}");

                        restorePath = Path.Combine(currentBackupPath, $"_restore_{DateTime.Now:yyyyMMdd_HHmmss}_{runSuffix}");

                        var tempDirInfo = Directory.CreateDirectory(tempPath);
                        if ((tempDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || PathSecurity.HasReparsePointOrJunctionInPath(tempPath))
                            throw new IOException("Backup staging directory cannot be or traverse a reparse point.");

                        string[] sourceFiles = Directory.GetFiles(EffectiveExplorerPath, "thumbcache_*.db");

                        string[] existingFiles = Directory
                            .EnumerateFiles(currentBackupPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly)
                            .Where(static f => IsThumbCacheDbFileName(Path.GetFileName(f)))
                            .ToArray();

                        if (sourceFiles.Length == 0)
                        {
                            DeleteDirectory(tempPath);
                            return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No Explorer thumbnail cache files were found to back up.");
                        }

                        int totalSteps = sourceFiles.Length + existingFiles.Length + sourceFiles.Length;
                        int completed = 0;

                        progress?.Report(0);

                        int copyFailures = 0;
                        int thumbCacheCopyFailures = 0;

                        // Copy thumbcache_*.db stream files before thumbcache_idx.db to minimize tear window
                        string[] orderedSourceFiles = sourceFiles
                            .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                            .ToArray();

                        foreach (string src in orderedSourceFiles)
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                DeleteDirectory(tempPath);
                                return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Thumbnail cache backup cancelled.");
                            }

                            string fileName = Path.GetFileName(src);
                            string dest = Path.Combine(tempPath, fileName);

                            try
                            {
                                CopyFileSharedRead(src, dest);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to copy to staging: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                copyFailures++;
                                if (fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase))
                                    thumbCacheCopyFailures++;

                                if (!allowPartial)
                                {
                                    DeleteDirectory(tempPath);
                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to copy one or more cache files."
                                            : "Backup failed while copying cache files to the staging folder.",
                                        ex
                                    );
                                }
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        int totalFiles = sourceFiles.Length;
                        int successfulCopies = totalFiles - copyFailures;

                        if (allowPartial)
                        {
                            if (successfulCopies == 0 || thumbCacheCopyFailures > 0)
                            {
                                WriteLine(
                                    thumbCacheCopyFailures > 0
                                        ? "One or more thumbcache_*.db files could not be copied; aborting backup to prevent desynchronized cache backup."
                                        : "No files could be copied. Backup failed.",
                                    LoggingFrequency.GUILogging);

                                DeleteDirectory(tempPath);
                                DeleteDirectory(restorePath);

                                return CacheOperationResult.Fail(
                                    sawPermissionFailure
                                        ? CacheOperationFailureReason.PermissionDenied
                                        : CacheOperationFailureReason.NoFilesCopied,
                                    sawPermissionFailure
                                        ? "Backup failed because Windows denied permission to copy the cache files."
                                        : "Backup failed because a complete set of thumbnail cache files could not be copied."
                                );
                            }

                            if (copyFailures > 0)
                                result = Success.PartialSuccess;
                        }

                        // Reconcile headers and index pointers in staged backup to eliminate any live-copy torn writes
                        SanitizeThumbCacheDirectory(tempPath);

                        if (existingFiles.Length > 0)
                        {
                            var restoreDirInfo = Directory.CreateDirectory(restorePath);
                            if ((restoreDirInfo.Attributes & FileAttributes.ReparsePoint) != 0 || PathSecurity.HasReparsePointOrJunctionInPath(restorePath))
                                throw new IOException("Backup restore directory cannot be or traverse a reparse point.");
                        }

                        foreach (string oldFile in existingFiles)
                        {
                            string fileName = Path.GetFileName(oldFile);

                            try
                            {
                                File.Move(oldFile, Path.Combine(restorePath, fileName), true);
                                movedOldBackupFileNames.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to move old backup to restore folder: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                if (!allowPartial)
                                {
                                    RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);

                                    DeleteDirectory(tempPath);

                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to replace the old backup."
                                            : "Backup failed while moving the old backup into the restore folder.",
                                        ex
                                    );
                                }

                                result = Success.PartialSuccess;
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        foreach (string tempCache in Directory.EnumerateFiles(tempPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly).Where(static f => IsThumbCacheDbFileName(Path.GetFileName(f))))
                        {
                            string fileName = Path.GetFileName(tempCache);
                            string dest = Path.Combine(currentBackupPath, fileName);

                            try
                            {
                                File.Move(tempCache, dest, true);
                                newBackupFileNamesWritten.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed final move: " + ex.Message, LoggingFrequency.DebugLogging);

                                if (IsLikelyPermissionDenied(ex))
                                    sawPermissionFailure = true;

                                if (!allowPartial)
                                {
                                    RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);

                                    DeleteDirectory(tempPath);

                                    return CacheOperationResult.Fail(
                                        sawPermissionFailure
                                            ? CacheOperationFailureReason.PermissionDenied
                                            : CacheOperationFailureReason.Unknown,
                                        sawPermissionFailure
                                            ? "Backup failed because Windows denied permission to write to the backup folder."
                                            : "Backup failed while moving staged files into the backup folder.",
                                        ex
                                    );
                                }

                                result = Success.PartialSuccess;
                            }

                            completed++;
                            progress?.Report(completed * 100 / totalSteps);
                        }

                        // In partial mode, preserve any previous backup files that were not replaced in this pass
                        if (allowPartial && Directory.Exists(restorePath))
                        {
                            var writtenSet = new HashSet<string>(newBackupFileNamesWritten, StringComparer.OrdinalIgnoreCase);
                            foreach (string oldName in movedOldBackupFileNames)
                            {
                                if (!writtenSet.Contains(oldName) && IsThumbCacheDbFileName(oldName))
                                {
                                    string restoreFile = Path.Combine(restorePath, oldName);
                                    string destFile = Path.Combine(currentBackupPath, oldName);
                                    try
                                    {
                                        if (File.Exists(restoreFile) && !File.Exists(destFile))
                                            File.Move(restoreFile, destFile, overwrite: false);
                                    }
                                    catch { }
                                }
                            }
                        }

                        swapCommitted = true;
                        DeleteDirectory(tempPath);
                        DeleteDirectory(restorePath);

                        progress?.Report(100);

                        if (result == Success.PartialSuccess)
                        {
                            SaveLastBackupDateTimeForFolder(currentBackupPath);
                            NotifyBackupInfoChanged();
                            return CacheOperationResult.Partial(
                                sawPermissionFailure
                                    ? CacheOperationFailureReason.PermissionDenied
                                    : CacheOperationFailureReason.Unknown,
                                sawPermissionFailure
                                    ? "Thumbnail cache backup partially complete. Some files could not be copied because Windows denied permission."
                                    : "Thumbnail cache backup partially complete."
                            );
                        }
                        lock (Services.CacheService.SettingsSync)
                        {
                            Services.OrphanMaintenanceLock.ClearCompactionSuppression();
                            _autoRestoreFailedUntilCacheGrows = false;
                            if (Settings.Default.ResetRecognized)
                            {
                                Settings.Default.ResetRecognized = false;
                                Settings.Default.Save();
                            }
                            AboutForm.ResetCacheResetFlags();
                        }
                        SaveLastBackupDateTimeForFolder(currentBackupPath);
                        NotifyBackupInfoChanged();
                        return CacheOperationResult.Complete("Thumbnail cache backup complete.");
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Backup exception: " + ex.Message, LoggingFrequency.GUILogging);

                        if (!swapCommitted &&
                            !string.IsNullOrEmpty(restorePath) &&
                            (movedOldBackupFileNames.Count > 0 || newBackupFileNamesWritten.Count > 0))
                        {
                            RollbackBackup(currentBackupPath, restorePath, movedOldBackupFileNames, newBackupFileNamesWritten);
                        }

                        return CacheOperationResult.Fail(
                            IsLikelyPermissionDenied(ex)
                                ? CacheOperationFailureReason.PermissionDenied
                                : CacheOperationFailureReason.Unknown,
                            IsLikelyPermissionDenied(ex)
                                ? "Thumbnail cache backup failed because Windows denied permission to the backup folder. Choose a different folder or run as administrator."
                                : "Thumbnail cache backup failed: " + ex.Message,
                            ex
                        );
                    }
                    finally
                    {
                        if (!string.IsNullOrEmpty(tempPath))
                            DeleteDirectory(tempPath);
                        if (!string.IsNullOrEmpty(restorePath))
                            DeleteDirectory(restorePath);
                    }
                });
            }
            finally
            {
                maintenanceLock?.Dispose();
            }
        }

        private static CacheOperationResult MapMaintenanceLockFailure(
            Services.CacheMaintenanceLock.AcquireStatus status,
            Exception lockException,
            string lockError,
            string operationNoun)
        {
            return status switch
            {
                Services.CacheMaintenanceLock.AcquireStatus.AlreadyHeldByThisProcess =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.AlreadyInProgress,
                        $"Skipped: another cache or maintenance operation is already running in this process."),

                Services.CacheMaintenanceLock.AcquireStatus.AlreadyHeldByAnotherProcess =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.AlreadyInProgress,
                        $"Skipped: another WinThumbsPreloader instance is already performing a {operationNoun} or maintenance operation."),

                Services.CacheMaintenanceLock.AcquireStatus.PermissionDenied =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.PermissionDenied,
                        $"Operation failed because Windows denied permission to acquire the maintenance/backup lock. Choose a writable folder or run as administrator.",
                        lockException),

                Services.CacheMaintenanceLock.AcquireStatus.InvalidPath =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.InvalidBackupPath,
                        "Operation failed because the selected backup folder path is invalid or unavailable.",
                        lockException),

                _ =>
                    CacheOperationResult.Fail(
                        CacheOperationFailureReason.Unknown,
                        lockError ?? ("Operation failed because the lock could not be acquired: " + (lockException?.Message ?? "Unknown lock error.")),
                        lockException)
            };
        }

        private static string TryGetExistingBackupPathForLock()
        {
            if (TryGetBackupPath(out string backupPath) && Directory.Exists(backupPath))
                return backupPath;
            return null;
        }

        private static void DeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path) && !PathSecurity.HasReparsePointOrJunctionInPath(path))
                    Directory.Delete(path, true);
            }
            catch { }
        }

        private static void RollbackBackup(string backupPath, string restorePath, IEnumerable<string> movedOldBackupFileNames, IEnumerable<string> newBackupFileNamesWritten)
        {
            WriteLine("Rolling back backup...", LoggingFrequency.GUILogging);

            try
            {
                Directory.CreateDirectory(backupPath);

                foreach (string fileName in newBackupFileNamesWritten)
                {
                    string backupFile = Path.Combine(backupPath, fileName);

                    try
                    {
                        if (File.Exists(backupFile))
                        {
                            File.Delete(backupFile);
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Rollback failed to delete new backup file: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }

                foreach (string fileName in movedOldBackupFileNames)
                {
                    string restoreFile = Path.Combine(restorePath, fileName);
                    string backupFile = Path.Combine(backupPath, fileName);

                    try
                    {
                        if (File.Exists(restoreFile))
                        {
                            File.Move(restoreFile, backupFile, overwrite: true);
                        }
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Rollback failed to restore file: " + ex.Message, LoggingFrequency.DebugLogging);
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("RollbackBackup exception: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public const int sagesetNumber = 100;
        private const string ThumbnailCacheKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache";
        private const string ThumbnailCacheWow64Key = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches\Thumbnail Cache";

        /// <summary>
        /// Ensures Windows Automatic Maintenance (SilentCleanup) does not wipe the thumbnail cache,
        /// even after Windows Feature Updates reset VolumeCaches registry keys.
        /// </summary>
        public static void EnsureThumbnailCacheProtection()
        {
            try
            {
                using RegistryKey hkcuKey = Registry.CurrentUser.CreateSubKey(ThumbnailCacheKey, writable: true);
                if (hkcuKey != null && (hkcuKey.GetValue("Autorun") is not int hkcuVal || hkcuVal != 0))
                {
                    hkcuKey.SetValue("Autorun", 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // Ignore if restricted in sandboxed environment
            }

            EnsureLocalMachineAutorunDisabled(ThumbnailCacheKey);
            EnsureLocalMachineAutorunDisabled(ThumbnailCacheWow64Key);
            WindowsOptimizer.EnsureStartupOptimizations();
            SyncStartupIfEnabledForCurrentExecutable();

            if (TryGetBackupPath(out string currentBackupPath))
            {
                RemoveLegacyIconCacheFilesFromBackup(currentBackupPath);
            }
        }

        private static void SyncStartupIfEnabledForCurrentExecutable()
        {
            try
            {
                string exePath = Application.ExecutablePath;
                if (string.IsNullOrWhiteSpace(exePath) ||
                    !Path.GetFileName(exePath).Equals("WinThumbsPreloader.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                using RegistryKey runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
                if (runKey == null)
                    return;

                if (Settings.Default.StartWithWindows)
                {
                    string expectedValue = $"\"{exePath}\" -startminimized";
                    if (!string.Equals(runKey.GetValue(RunKeyName) as string, expectedValue, StringComparison.OrdinalIgnoreCase))
                    {
                        runKey.SetValue(RunKeyName, expectedValue);
                    }
                    EnsureStartupApprovedInWindows();
                }
                else
                {
                    if (runKey.GetValue(RunKeyName) != null)
                    {
                        runKey.DeleteValue(RunKeyName, false);
                    }
                }
            }
            catch
            {
                // Ignore if registry access is restricted
            }
        }

        private static void EnsureStartupApprovedInWindows()
        {
            try
            {
                using RegistryKey approvedKey = Registry.CurrentUser.OpenSubKey(StartupApprovedRunKeyPath, writable: true);
                if (approvedKey == null)
                    return;

                if (approvedKey.GetValue(RunKeyName) is byte[] existingBytes &&
                    existingBytes.Length > 0 &&
                    existingBytes[0] != 2 &&
                    existingBytes[0] != 6)
                {
                    byte[] enabledBytes = new byte[12];
                    enabledBytes[0] = 2;
                    approvedKey.SetValue(RunKeyName, enabledBytes, RegistryValueKind.Binary);
                }
            }
            catch
            {
                // Ignore if StartupApproved registry key is not accessible
            }
        }

        private static void EnsureLocalMachineAutorunDisabled(string subKeyPath)
        {
            try
            {
                using (RegistryKey readKey = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: false))
                {
                    if (readKey == null || (readKey.GetValue("Autorun") is int currentVal && currentVal == 0))
                        return;
                }

                using (RegistryKey writeKey = Registry.LocalMachine.OpenSubKey(subKeyPath, writable: true))
                {
                    writeKey?.SetValue("Autorun", 0, RegistryValueKind.DWord);
                }
            }
            catch
            {
                // Standard user without elevation cannot write to HKLM; HKCU and installer handle non-elevated cases
            }
        }

        public void ConfigureDiskCleanupSageset()
        {
            if (!TryConfigureDiskCleanupSageset(out _))
            {
                OutputTextBox.Text = "Failed to configure disk cleanup. Retry as Admin.";
            }
        }

        internal static bool TryConfigureDiskCleanupSageset(out string errorMessage)
        {
            errorMessage = string.Empty;
            WriteLine("Configuring disk cleanup sageset...", LoggingFrequency.DebugLogging);
            try
            {
                using (RegistryKey regKey = Registry.LocalMachine.OpenSubKey(ThumbnailCacheKey, writable: true))
                {
                    if (regKey != null)
                    {
                        WriteLine("ThumbnailCacheKey: " + ThumbnailCacheKey, LoggingFrequency.DebugLogging);
                        WriteLine("SagesetNumber: " + sagesetNumber, LoggingFrequency.DebugLogging);
                        regKey.SetValue($"StateFlags{sagesetNumber:D4}", 2, RegistryValueKind.DWord);
                        return true;
                    }
                    else
                    {
                        throw new Exception("Failed to open registry key.");
                    }
                }
            }
            catch (Exception e)
            {
                errorMessage = "Failed to configure disk cleanup. Retry as Admin.";
                WriteLine("Failed to configure disk cleanup: " + e.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        public static async Task<Success> RunThumbnailDiskCleanupAsync()
        {
            return (await RunThumbnailDiskCleanupDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> RunThumbnailDiskCleanupDetailedAsync()
        {
            return await Task.Run(() =>
            {
                Services.CacheMaintenanceLock.Lease maintenanceLock = null;
                try
                {
                    Services.CacheMaintenanceLock.AcquireStatus lockStatus = Services.CacheMaintenanceLock.TryAcquire(
                        TryGetExistingBackupPathForLock(),
                        out maintenanceLock,
                        out Exception lockEx,
                        out string lockErr);

                    if (lockStatus != Services.CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        WriteLine($"Skipped Disk Cleanup: lock is not available ({lockStatus}).", LoggingFrequency.GUILogging);
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "disk cleanup");
                    }

                    WriteLine("Running disk cleanup...", LoggingFrequency.GUILogging);

                    var info = new ProcessStartInfo()
                    {
                        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cleanmgr.exe"),
                        Arguments = $"/sagerun:{sagesetNumber}",
                        UseShellExecute = false
                    };

                    using (var p = Process.Start(info))
                    {
                        p?.WaitForExit();
                    }

                    WriteLine("Disk cleanup complete.", LoggingFrequency.GUILogging);
                    return CacheOperationResult.Complete("Explorer cache cleared via Disk Cleanup.");
                }
                catch (Exception ex)
                {
                    WriteLine("Disk cleanup failed: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Disk cleanup failed: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }

        private async void RestoreButton_Click(object sender, EventArgs e)
        {
            if (!TryGetBackupPath(out string currentBackupPath))
            {
                SetCacheOutput("No backup folder selected.");
                return;
            }

            if (!Directory.Exists(currentBackupPath))
            {
                SetCacheOutput("Backup not found.");
                return;
            }

            if (!Directory.Exists(explorerPath))
            {
                SetCacheOutput("Explorer cache folder not found.");
                return;
            }

            bool force = RestoreButton.Text == "Force Restore";

            string question = force
                ? "Are you sure you want to force restore from backup?" +
                  Environment.NewLine +
                  Environment.NewLine +
                  "Explorer will be closed."
                : "Are you sure you want to restore from backup?";

            DialogResult restoreChoice = MessageBox.Show(this, question, "Confirm Restore", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            if (restoreChoice != DialogResult.Yes)
            {
                SetCacheOutput(force ? "Force restore cancelled." : "Restore cancelled.");

                return;
            }

            SetActionButtonsEnabled(false);

            try
            {
                autoRestoreTimer.Stop();

                Success result = await RestoreThumbsCache(progressBarRestore, force);

                autoRestoreTimer.Start();

                string resultMessage = result switch
                {
                    Success.Success => force
                        ? "Thumbnail cache force-restored."
                        : "Thumbnail cache restored.",

                    Success.PartialSuccess => force
                        ? "Thumbnail cache partially force-restored."
                        : "Thumbnail cache partially restored.",

                    _ => force
                        ? "Force restore failed. Retry as admin."
                        : "Restore failed. Try force restore or admin."
                };

                SetCacheOutput(resultMessage);
            }
            finally
            {
                SetActionButtonsEnabled(true);
            }
        }

        public static async Task<Success> RestoreThumbsCache(ProgressBar progressBar, bool forceRestore)
        {
            if (progressBar == null)
                return await RestoreThumbsCacheAsync(null, forceRestore);

            var reporter = new ProgressBarReporter(progressBar);
            try
            {
                return await RestoreThumbsCacheAsync(reporter, forceRestore);
            }
            finally
            {
                await reporter.FinishAndHideAsync();
            }
        }

        internal static async Task<Success> RestoreThumbsCacheAsync(IProgress<int> progress, bool forceRestore)
        {
            return (await RestoreThumbsCacheDetailedAsync(progress, forceRestore).ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> RestoreThumbsCacheDetailedAsync(IProgress<int> progress, bool forceRestore)
        {
            return await Task.Run(async () =>
            {
                WriteLine("Restoring thumbnail cache...", LoggingFrequency.GUILogging);

                if (!TryGetBackupPath(out string currentBackupPath))
                {
                    WriteLine("No backup folder selected.", LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected.");
                }

                Services.CacheMaintenanceLock.AcquireStatus lockStatus = Services.CacheMaintenanceLock.TryAcquire(
                    currentBackupPath,
                    out Services.CacheMaintenanceLock.Lease maintenanceLock,
                    out Exception lockEx,
                    out string lockErr);
                if (lockStatus != Services.CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                {
                    WriteLine($"Skipped restore: lock is not available ({lockStatus}).", LoggingFrequency.GUILogging);
                    return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "restore");
                }

                string targetExplorerPath = EffectiveExplorerPath;
                Success result = Success.Success;
                bool allowPartial = (Properties.Settings.Default.BackupRestoreClearSafety == "Allow Partial Copy");

                string baseLocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(baseLocalAppData)) baseLocalAppData = Path.GetTempPath();
                string rollbackPath = Path.Combine(baseLocalAppData, "WinThumbsPreloader", "RestoreRollback_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N"));

                var restoredFileNames = new List<string>();

                try
                {
                    RemoveLegacyIconCacheFilesFromBackup(currentBackupPath);

                    long backupSize = BackupCacheSize();
                    if (backupSize == 0)
                    {
                        WriteLine("No backup found.", LoggingFrequency.GUILogging);
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found.");
                    }

                    string[] backupFiles = Directory.GetFiles(currentBackupPath, "thumbcache_*.db");
                    if (backupFiles.Length == 0)
                    {
                        WriteLine("No backup files found.", LoggingFrequency.GUILogging);
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found.");
                    }

                    // Sanitize backup directory headers and index pointers before restoring to Explorer
                    SanitizeThumbCacheDirectory(currentBackupPath);

                    if (forceRestore)
                    {
                        await CloseExplorerAsync();
                    }

                    // Always save a rollback snapshot of current Explorer cache using shared read access
                    var rollbackDirInfo = Directory.CreateDirectory(rollbackPath);
                    if ((rollbackDirInfo.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Rollback directory cannot be a reparse point.");

                    if (Directory.Exists(targetExplorerPath))
                    {
                        foreach (string explorerFile in Directory.GetFiles(targetExplorerPath, "thumbcache_*.db"))
                        {
                            string fileName = Path.GetFileName(explorerFile);
                            string rollbackFile = Path.Combine(rollbackPath, fileName);

                            try
                            {
                                CopyFileSharedRead(explorerFile, rollbackFile);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Failed to create restore rollback copy: " + ex.Message, LoggingFrequency.GUILogging);
                                if (!allowPartial)
                                {
                                    DeleteDirectory(rollbackPath);
                                    if (forceRestore)
                                    {
                                        await Task.Delay(1000);
                                        await RestartExplorerAsync();
                                    }
                                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to snapshot current Explorer cache before restore.", ex);
                                }
                            }
                        }
                    }

                    // Ensure explorer cache folder exists
                    Directory.CreateDirectory(targetExplorerPath);

                    // Restore files: write thumbcache_*.db stream files first and thumbcache_idx.db last
                    string[] orderedBackupFiles = backupFiles
                        .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ToArray();

                    int totalFiles = orderedBackupFiles.Length;
                    int failureCount = 0;
                    int thumbCacheFailureCount = 0;

                    progress?.Report(0);

                    foreach (string file in orderedBackupFiles)
                    {
                        bool copied = false;
                        int retryCount = 0;
                        string fileName = Path.GetFileName(file);
                        string destination = Path.Combine(targetExplorerPath, fileName);

                        while (!copied && retryCount < 3)
                        {
                            try
                            {
                                if (forceRestore &&
                                    Properties.Settings.Default.ExplorerCloseFrequency == "On Every File" &&
                                    IsExplorerRunningInSession(Process.GetCurrentProcess().SessionId))
                                {
                                    await CloseExplorerAsync();
                                }

                                CopyFileToDestinationSharedReadWrite(file, destination);
                                copied = true;
                                restoredFileNames.Add(fileName);
                            }
                            catch (Exception ex)
                            {
                                retryCount++;
                                WriteLine($"Retry {retryCount} - Failed to copy {fileName}: {ex.Message}", LoggingFrequency.DebugLogging);
                                await Task.Delay(500);
                            }
                        }

                        if (!copied)
                        {
                            WriteLine($"Failed to restore {fileName} after 3 retries.", LoggingFrequency.GUILogging);
                            failureCount++;

                            bool isThumbCacheFile = fileName.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase);
                            if (isThumbCacheFile)
                                thumbCacheFailureCount++;

                            // Never allow a partial thumbcache_*.db restore: a desynchronized thumbcache_idx.db / thumbcache_*.db
                            // set causes Windows thumbcache.dll to immediately reset all 14 cache files to 24 bytes.
                            if (!allowPartial || isThumbCacheFile)
                            {
                                RollbackRestore(targetExplorerPath, rollbackPath, restoredFileNames);

                                if (forceRestore)
                                {
                                    await Task.Delay(1000);
                                    await RestartExplorerAsync();
                                }

                                DeleteDirectory(rollbackPath);
                                return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, $"Failed to restore {fileName}.");
                            }
                        }

                        long currentSize = ExplorerCacheSize();
                        int progressPct = (int)((currentSize * 100) / backupSize);
                        progress?.Report(Math.Clamp(progressPct, 0, 100));
                    }

                    progress?.Report(100);

                    // Restart Explorer
                    if (forceRestore)
                    {
                        await Task.Delay(1000);
                        await RestartExplorerAsync();
                        await Task.Delay(1500);
                    }

                    DeleteDirectory(rollbackPath);

                    // Set result based on failures
                    if (failureCount == totalFiles || thumbCacheFailureCount > 0)
                    {
                        result = Success.Failure;
                    }
                    else if (failureCount > 0)
                    {
                        if (result != Success.Failure)
                            result = Success.PartialSuccess;
                    }
                    else
                    {
                        if (result != Success.Failure && result != Success.PartialSuccess)
                            result = Success.Success;
                    }

                    WriteLine($"Restore complete. Status: {result}", LoggingFrequency.GUILogging);
                    return result switch
                    {
                        Success.Success => CacheOperationResult.Complete("Thumbnail cache restore complete."),
                        Success.PartialSuccess => CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Thumbnail cache restore partially complete."),
                        _ => CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Thumbnail cache restore failed.")
                    };
                }
                catch (Exception ex)
                {
                    WriteLine("Restore exception: " + ex.Message, LoggingFrequency.GUILogging);

                    RollbackRestore(targetExplorerPath, rollbackPath, restoredFileNames);

                    if (forceRestore)
                    {
                        try
                        {
                            await Task.Delay(1000);
                            await RestartExplorerAsync();
                        }
                        catch { }
                    }

                    DeleteDirectory(rollbackPath);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Restore exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock.Dispose();
                }
            });
        }

        private static void RollbackRestore(string explorerPath, string rollbackPath, IEnumerable<string> restoredFileNames)
        {
            WriteLine("Rolling back restore...", LoggingFrequency.GUILogging);

            try
            {
                Directory.CreateDirectory(explorerPath);

                // Restore original Explorer cache files from rollback folder using shared ReadWrite
                if (Directory.Exists(rollbackPath))
                {
                    string[] rollbackFiles = Directory.GetFiles(rollbackPath, "thumbcache_*.db")
                        .OrderBy(static f => Path.GetFileName(f).Equals("thumbcache_idx.db", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                        .ToArray();

                    var rollbackFileNames = new HashSet<string>(
                        rollbackFiles.Select(Path.GetFileName),
                        StringComparer.OrdinalIgnoreCase);

                    foreach (string fileName in restoredFileNames)
                    {
                        if (!rollbackFileNames.Contains(fileName))
                        {
                            string explorerFile = Path.Combine(explorerPath, fileName);
                            try
                            {
                                if (File.Exists(explorerFile))
                                    File.Delete(explorerFile);
                            }
                            catch (Exception ex)
                            {
                                WriteLine("Rollback restore failed to delete restored file: " + ex.Message, LoggingFrequency.DebugLogging);
                            }
                        }
                    }

                    foreach (string rollbackFile in rollbackFiles)
                    {
                        string fileName = Path.GetFileName(rollbackFile);
                        string explorerFile = Path.Combine(explorerPath, fileName);

                        try
                        {
                            CopyFileToDestinationSharedReadWrite(rollbackFile, explorerFile);
                        }
                        catch (Exception ex)
                        {
                            WriteLine("Rollback restore failed to restore original file: " + ex.Message, LoggingFrequency.DebugLogging);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("RollbackRestore exception: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        public static void CopyFileSharedRead(string sourcePath, string destinationPath)
        {
            PathSecurity.EnsureSafeFileForRead(sourcePath);
            PathSecurity.EnsureSafeFileForWrite(destinationPath);

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourcePath);

            using (var srcStream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576,
                FileOptions.SequentialScan))
            using (var dstStream = new FileStream(
                destinationPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1048576))
            {
                srcStream.CopyTo(dstStream, 1048576);
                dstStream.Flush();
            }

            try
            {
                File.SetLastWriteTimeUtc(destinationPath, lastWriteUtc);
            }
            catch { }
        }

        public static void CopyFileToDestinationSharedReadWrite(string sourcePath, string destinationPath)
        {
            PathSecurity.EnsureSafeFileForRead(sourcePath);
            PathSecurity.EnsureSafeFileForWrite(destinationPath);

            DateTime lastWriteUtc = File.GetLastWriteTimeUtc(sourcePath);

            using (var srcStream = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576,
                FileOptions.SequentialScan))
            using (var dstStream = new FileStream(
                destinationPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1048576))
            {
                dstStream.Position = 0;
                srcStream.CopyTo(dstStream, 1048576);
                long bytesCopied = dstStream.Position;
                if (dstStream.Length != bytesCopied)
                {
                    dstStream.SetLength(bytesCopied);
                }
                dstStream.Flush();
            }

            try
            {
                File.SetLastWriteTimeUtc(destinationPath, lastWriteUtc);
            }
            catch { }
        }

        internal static readonly string[] ThumbCacheStreamNames =
            WinThumbsPreloader.Services.ThumbCacheBinaryCodec.ThumbCacheStreamNames;

        internal static ulong ComputeThumbCacheCrc64(ReadOnlySpan<byte> buffer) =>
            WinThumbsPreloader.Services.ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(buffer);

        internal const long MaxThumbCacheIdxBytes =
            WinThumbsPreloader.Services.ThumbCacheBinaryCodec.MaxThumbCacheIdxBytes;

        /// <summary>
        /// Validates and repairs Windows 10/11 <c>thumbcache_*.db</c> headers and <c>thumbcache_idx.db</c> stream pointers
        /// so that live-copy torn writes (stale <c>FirstFreeEntryOffset</c> or out-of-sync index pointers/counts) cannot
        /// trigger <c>thumbcache.dll</c> to reset the cache (<c>0x80041221</c>).
        /// </summary>
        public static bool SanitizeThumbCacheDirectory(string directoryPath) =>
            WinThumbsPreloader.Services.ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(directoryPath);

        private static async Task<Success> DeleteExplorerThumbsCacheAsync(bool forceRestore)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    if (!Directory.Exists(explorerPath) || PathSecurity.HasReparsePointOrJunctionInPath(explorerPath))
                        return Success.Failure;

                    string[] files = Directory.GetFiles(explorerPath, "thumbcache_*.db");
                    if (files.Length == 0)
                        return Success.Success;

                    int failed = 0;

                    WriteLine("Deleting Explorer cache manually...", LoggingFrequency.GUILogging);

                    foreach (string file in files)
                    {
                        try
                        {
                            if (PathSecurity.IsReparsePoint(file))
                            {
                                failed++;
                                continue;
                            }

                            if (forceRestore && Properties.Settings.Default.ExplorerCloseFrequency == "On Every File")
                            {
                                await CloseExplorerAsync();
                            }

                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            WriteLine($"Failed to delete {file}: {ex.Message}", LoggingFrequency.DebugLogging);
                        }
                    }

                    if (failed == 0)
                        return Success.Success;

                    if (failed < files.Length)
                        return Success.PartialSuccess;

                    return Success.Failure;
                }
                catch (Exception ex)
                {
                    WriteLine("DeleteExplorerThumbsCacheAsync exception: " + ex.Message, LoggingFrequency.GUILogging);
                    return Success.Failure;
                }
            });
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        private const string TempRestartExplorerTaskName = "WinThumbsPreloader_RestartExplorer_Temp";

        private static bool IsProcessInSession(Process process, int sessionId)
        {
            try
            {
                return process.SessionId == sessionId;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsExplorerRunningInSession(int sessionId)
        {
            Process[] existing = Process.GetProcessesByName("explorer");
            try
            {
                foreach (Process p in existing)
                {
                    if (IsProcessInSession(p, sessionId))
                        return true;
                }
                return false;
            }
            finally
            {
                foreach (Process p in existing)
                    p.Dispose();
            }
        }

        private static async Task CloseExplorerAsync()
        {
            bool anyClosed = false;
            int currentSessionId = Process.GetCurrentProcess().SessionId;

            await Task.Run(() =>
            {
                var processes = Process.GetProcessesByName("explorer");
                try
                {
                    var sessionExplorers = processes.Where(p => IsProcessInSession(p, currentSessionId)).ToArray();
                    if (sessionExplorers.Length > 0)
                    {
                        WriteLine("Closing Explorer...", LoggingFrequency.GUILogging);
                    }

                    foreach (var process in sessionExplorers)
                    {
                        try
                        {
                            // Exit code 1 prevents winlogon.exe from treating the termination as an unexpected crash (Event ID 1002)
                            // and immediately respawning explorer.exe mid-restore via userinit.exe.
                            if (!TerminateProcess(process.Handle, 1))
                            {
                                process.Kill();
                            }
                            anyClosed = true;
                        }
                        catch (Exception ex)
                        {
                            WriteLine("Failed to kill explorer: " + ex.Message, LoggingFrequency.GUILogging);
                        }
                    }

                    foreach (var process in sessionExplorers)
                    {
                        try
                        {
                            process.WaitForExit(5000);
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }

                // Also stop any COM surrogate dllhost.exe instances in the current session hosting thumbcache.dll
                var dllHosts = Process.GetProcessesByName("dllhost");
                try
                {
                    foreach (var dllHost in dllHosts)
                    {
                        if (!IsProcessInSession(dllHost, currentSessionId))
                            continue;

                        try
                        {
                            bool hasThumbCache = false;
                            foreach (ProcessModule module in dllHost.Modules)
                            {
                                if (string.Equals(module.ModuleName, "thumbcache.dll", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasThumbCache = true;
                                    break;
                                }
                            }

                            if (hasThumbCache)
                            {
                                dllHost.Kill();
                                dllHost.WaitForExit(2000);
                                anyClosed = true;
                            }
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var dllHost in dllHosts)
                    {
                        dllHost.Dispose();
                    }
                }
            });

            if (anyClosed)
            {
                // Allow OS to clean up COM shell components
                await Task.Delay(300);
            }
        }

        private static bool TryLaunchExplorerUnelevatedViaTaskScheduler(string explorerExe, int currentSessionId)
        {
            string tempTaskName = $"{TempRestartExplorerTaskName}_{Guid.NewGuid():N}";
            try
            {
                using var ts = new Microsoft.Win32.TaskScheduler.TaskService();
                try
                {
                    var td = ts.NewTask();
                    td.RegistrationInfo.Description = "Temporary non-elevated Explorer restart helper";
                    td.Principal.LogonType = Microsoft.Win32.TaskScheduler.TaskLogonType.InteractiveToken;
                    td.Principal.RunLevel = Microsoft.Win32.TaskScheduler.TaskRunLevel.LUA;
                    td.Settings.AllowDemandStart = true;
                    td.Settings.DisallowStartIfOnBatteries = false;
                    td.Settings.StopIfGoingOnBatteries = false;
                    td.Settings.ExecutionTimeLimit = TimeSpan.FromMinutes(1);
                    td.Actions.Add(new Microsoft.Win32.TaskScheduler.ExecAction(explorerExe, null, null));

                    var registered = ts.RootFolder.RegisterTaskDefinition(tempTaskName, td);
                    registered.Run();

                    for (int i = 0; i < 20; i++)
                    {
                        if (IsExplorerRunningInSession(currentSessionId))
                            return true;
                        Thread.Sleep(100);
                    }

                    return IsExplorerRunningInSession(currentSessionId);
                }
                finally
                {
                    try { ts.RootFolder.DeleteTask(tempTaskName, exceptionOnNotExists: false); } catch { }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Unelevated Explorer restart task failed: " + ex.Message, LoggingFrequency.DebugLogging);
                return false;
            }
        }

        private static async Task RestartExplorerAsync()
        {
            try
            {
                int currentSessionId = Process.GetCurrentProcess().SessionId;
                bool explorerRunning = IsExplorerRunningInSession(currentSessionId);

                if (!explorerRunning)
                {
                    string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    string explorerExe = string.IsNullOrWhiteSpace(windowsDir)
                        ? string.Empty
                        : Path.Combine(windowsDir, "explorer.exe");

                    if (string.IsNullOrWhiteSpace(explorerExe) ||
                        !File.Exists(explorerExe) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(explorerExe))
                    {
                        WriteLine("Refusing Explorer restart: invalid or unsafe explorer.exe path.", LoggingFrequency.GUILogging);
                        return;
                    }

                    WriteLine("Restarting Explorer...", LoggingFrequency.GUILogging);

                    await Task.Run(() =>
                    {
                        if (Program.IsRunningAsAdministrator() &&
                            TryLaunchExplorerUnelevatedViaTaskScheduler(explorerExe, currentSessionId))
                        {
                            return;
                        }

                        if (!IsExplorerRunningInSession(currentSessionId))
                        {
                            Process.Start(new ProcessStartInfo { FileName = explorerExe, UseShellExecute = true });
                        }
                    });
                }
                else
                {
                    WriteLine("Explorer already running, restarting cancelled.", LoggingFrequency.GUILogging);
                }
            }
            catch (Exception e)
            {
                WriteLine("Failed to restart explorer: " + e.Message, LoggingFrequency.GUILogging);
            }
        }

        internal static Task CloseExplorerForMaintenanceAsync() => CloseExplorerAsync();

        internal static Task RestartExplorerAfterMaintenanceAsync() => RestartExplorerAsync();

        private void AutoBackupCheckBox_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.AutoBackupThumbs = AutoBackupCheckBox.Checked;
            Settings.Default.Save();
            toggleAutoBackupToolStripMenuItem.Checked = AutoBackupCheckBox.Checked;
        }

        private void AlertCheckBox_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.ThumbsResetAlert = AlertCheckBox.Checked;
            Settings.Default.Save();
            toggleCacheResetAlertToolStripMenuItem.Checked = AlertCheckBox.Checked;
        }

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_MAXIMIZE = 3;

        private async void ClearButton_Click(object sender, EventArgs e)
        {
            if (ClearButton.Text == "Open Backup")
            {
                if (OpenBackupFolder(null, null))
                    SetCacheOutput("Backup folder opened.");

                return;
            }

            DialogResult clearBackupChoice = MessageBox.Show(this, "Are you sure you want to clear the backup?", "Confirm Clear Backup", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            if (clearBackupChoice != DialogResult.Yes)
            {
                SetCacheOutput("Clear backup cancelled.");
                return;
            }

            SetActionButtonsEnabled(false);

            Success result;

            try
            {
                result = await ClearBackupCacheAsync();
            }
            finally
            {
                SetActionButtonsEnabled(true);
            }

            ClearButton.Enabled = true;
            ClearCacheButton.Enabled = true;

            SetCacheOutput(result switch
            {
                Success.Success => "Backup cleared.",
                Success.PartialSuccess => "Backup partially cleared.",
                _ => "Failed to clear backup."
            });
        }

        private bool OpenBackupFolder(object sender, EventArgs e)
        {
            bool ok = TryOpenBackupFolder(out string message);
            if (!ok && !string.IsNullOrEmpty(message))
                SetCacheOutput(message);
            return ok;
        }

        internal static bool TryOpenBackupFolder(out string message)
        {
            message = string.Empty;
            WriteLine("Opening backup folder...", LoggingFrequency.GUILogging);

            if (!TryGetBackupPath(out string currentBackupPath))
            {
                message = "No backup folder selected.";
                return false;
            }

            try
            {
                if (PathSecurity.HasReparsePointOrJunctionInPath(currentBackupPath, rejectAnyLeafOrParentReparsePoint: false) ||
                    PathSecurity.IsReparsePoint(currentBackupPath))
                {
                    message = "Backup folder cannot be or traverse a reparse point.";
                    return false;
                }

                var processes = Process.GetProcessesByName("explorer");

                bool backupFolderWindowFound = false;

                IntPtr foregroundWindow = GetForegroundWindow();

                try
                {
                    foreach (var process in processes)
                    {
                        if (process.MainWindowTitle == "Explorer Backup")
                        {
                            if (process.MainWindowHandle != foregroundWindow || IsIconic(process.MainWindowHandle))
                            {
                                ShowWindowAsync(process.MainWindowHandle, SW_MAXIMIZE);
                                SetForegroundWindow(process.MainWindowHandle);
                            }

                            backupFolderWindowFound = true;
                            break;
                        }
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }

                if (!backupFolderWindowFound)
                {
                    if (!Directory.Exists(currentBackupPath))
                        Directory.CreateDirectory(currentBackupPath);

                    Process.Start(new ProcessStartInfo
                    {
                        FileName = currentBackupPath,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }

                message = "Backup folder opened.";
                return true;
            }
            catch (Exception ex)
            {
                WriteLine("Failed to open backup folder: " + ex.Message, LoggingFrequency.GUILogging);
                message = "Failed to open backup folder.";
                return false;
            }
        }

        public static async Task<Success> ClearBackupCacheAsync()
        {
            return (await ClearBackupCacheDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> ClearBackupCacheDetailedAsync()
        {
            return await Task.Run(() =>
            {
                Services.CacheMaintenanceLock.Lease maintenanceLock = null;
                try
                {
                    if (!TryGetBackupPath(out string currentBackupPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.BackupPathNotConfigured, "No backup folder selected.");

                    Services.CacheMaintenanceLock.AcquireStatus lockStatus = Services.CacheMaintenanceLock.TryAcquire(
                        currentBackupPath,
                        out maintenanceLock,
                        out Exception lockEx,
                        out string lockErr);
                    if (lockStatus != Services.CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "clear backup");
                    }

                    if (!Directory.Exists(currentBackupPath) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(currentBackupPath, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(currentBackupPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.InvalidBackupPath, "Backup folder is missing or unsafe.");

                    var files = Directory
                        .EnumerateFiles(currentBackupPath, "thumbcache_*.db", SearchOption.TopDirectoryOnly)
                        .Where(static f => IsThumbCacheDbFileName(Path.GetFileName(f)))
                        .ToArray();
                    int failed = 0;

                    foreach (var file in files)
                    {
                        try
                        {
                            if (PathSecurity.IsReparsePoint(file))
                            {
                                failed++;
                                WriteLine("Refusing to delete reparse-point backup file.", LoggingFrequency.DebugLogging);
                                continue;
                            }
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            WriteLine($"Failed to delete backup file: {ex.Message}", LoggingFrequency.DebugLogging);
                        }
                    }

                    if (files.Length == 0)
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No backup files found to clear.");

                    if (failed == 0)
                    {
                        DeleteLastBackupDateTimeForFolder(currentBackupPath);
                        NotifyBackupInfoChanged();
                        return CacheOperationResult.Complete("Backup cleared.");
                    }

                    if (failed < files.Length)
                    {
                        DeleteLastBackupDateTimeForFolder(currentBackupPath);
                        NotifyBackupInfoChanged();
                        return CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Backup partially cleared.");
                    }

                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to clear backup.");
                }
                catch (Exception ex)
                {
                    WriteLine("ClearBackupCacheAsync exception: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Clear backup exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }

        private async void ClearCacheButton_Click(object sender, EventArgs e)
        {
            if (ClearCacheButton.Text == "Open Cache")
            {
                OpenCacheFolder(null, null);
                SetCacheOutput("Explorer cache opened.");
                return;
            }

            DialogResult clearCacheChoice = MessageBox.Show(this, "Are you sure you want to clear the Explorer cache?", "Confirm Clear Cache", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);

            if (clearCacheChoice != DialogResult.Yes)
            {
                SetCacheOutput("Clear cache cancelled.");
                return;
            }

            Success result;

            SetActionButtonsEnabled(false);

            try
            {
                if (Settings.Default.ExplorerCacheDeletionMethod == "Disk Cleanup")
                {
                    result = await RunThumbnailDiskCleanupAsync();
                }
                else
                {
                    result = await ClearExplorerCacheAsync();
                }
            }
            finally
            {
                SetActionButtonsEnabled(true);
            }

            SetCacheOutput(result switch
            {
                Success.Success => "Explorer cache cleared.",
                Success.PartialSuccess => "Explorer cache partially cleared.",
                _ => "Failed to clear explorer cache."
            });
        }

        private void OpenCacheFolder(object sender, EventArgs e)
        {
            if (!TryOpenCacheFolder(out string message) && !string.IsNullOrEmpty(message))
            {
                OutputTextBox.Text = message;
            }
        }

        internal static bool TryOpenCacheFolder(out string message)
        {
            message = string.Empty;
            WriteLine("Opening cache folder...", LoggingFrequency.GUILogging);
            var processes = Process.GetProcessesByName("explorer");

            bool cacheFolderWindowFound = false;

            IntPtr foregroundWindow = GetForegroundWindow();

            try
            {
                foreach (var process in processes)
                {
                    if (process.MainWindowTitle == "Explorer")
                    {
                        if (process.MainWindowHandle != foregroundWindow)
                        {
                            if (process.MainWindowHandle != foregroundWindow || IsIconic(process.MainWindowHandle))
                            {
                                ShowWindowAsync(process.MainWindowHandle, SW_MAXIMIZE);

                                SetForegroundWindow(process.MainWindowHandle);
                            }
                        }
                        cacheFolderWindowFound = true;
                        break;
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }

            if (!cacheFolderWindowFound)
            {
                if (!Directory.Exists(explorerPath))
                {
                    WriteLine("Cache folder not found", LoggingFrequency.GUILogging);
                    message = "Cache folder not found";
                    return false;
                }

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = explorerPath,
                        UseShellExecute = true,
                        Verb = "open"
                    });
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to open cache folder: " + ex.Message, LoggingFrequency.GUILogging);
                    message = "Failed to open cache folder";
                    return false;
                }
            }

            message = "Explorer cache opened.";
            return true;
        }

        public static async Task<Success> ClearExplorerCacheAsync()
        {
            return (await ClearExplorerCacheDetailedAsync().ConfigureAwait(false)).Status;
        }

        internal static async Task<CacheOperationResult> ClearExplorerCacheDetailedAsync()
        {
            return await Task.Run(() =>
            {
                Services.CacheMaintenanceLock.Lease maintenanceLock = null;
                try
                {
                    Services.CacheMaintenanceLock.AcquireStatus lockStatus = Services.CacheMaintenanceLock.TryAcquire(
                        TryGetExistingBackupPathForLock(),
                        out maintenanceLock,
                        out Exception lockEx,
                        out string lockErr);
                    if (lockStatus != Services.CacheMaintenanceLock.AcquireStatus.Acquired || maintenanceLock == null)
                    {
                        return MapMaintenanceLockFailure(lockStatus, lockEx, lockErr, "clear cache");
                    }

                    string targetExplorerPath = EffectiveExplorerPath;
                    if (!Directory.Exists(targetExplorerPath) ||
                        PathSecurity.HasReparsePointOrJunctionInPath(targetExplorerPath, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(targetExplorerPath))
                        return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Explorer cache folder is missing or unsafe.");

                    var files = Directory.GetFiles(targetExplorerPath, "thumbcache_*.db");
                    int failed = 0;

                    foreach (var file in files)
                    {
                        try
                        {
                            if (PathSecurity.IsReparsePoint(file))
                            {
                                failed++;
                                WriteLine("Refusing to delete reparse-point cache file.", LoggingFrequency.DebugLogging);
                                continue;
                            }
                            File.Delete(file);
                        }
                        catch (Exception ex)
                        {
                            failed++;
                            WriteLine($"Failed to delete explorer cache file: {ex.Message}", LoggingFrequency.DebugLogging);
                        }
                    }

                    if (files.Length == 0)
                        return CacheOperationResult.Fail(CacheOperationFailureReason.NoSourceFiles, "No Explorer cache files found to clear.");

                    if (failed == 0)
                        return CacheOperationResult.Complete("Explorer cache cleared.");

                    if (failed < files.Length)
                        return CacheOperationResult.Partial(CacheOperationFailureReason.Unknown, "Explorer cache partially cleared.");

                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Failed to clear explorer cache.");
                }
                catch (Exception ex)
                {
                    WriteLine("ClearExplorerCacheAsync exception: " + ex.Message, LoggingFrequency.GUILogging);
                    return CacheOperationResult.Fail(CacheOperationFailureReason.Unknown, "Clear Explorer cache exception: " + ex.Message, ex);
                }
                finally
                {
                    maintenanceLock?.Dispose();
                }
            });
        }

        private void SetActionButtonsEnabled(bool enabled)
        {
            BackupButton.Enabled = enabled;
            RestoreButton.Enabled = enabled;
            ClearButton.Enabled = enabled;
            ClearCacheButton.Enabled = enabled;
        }

        private void CacheForm_Activated(object sender, EventArgs e)
        {
            if (Control.ModifierKeys == Keys.Shift)
            {
                // Shift key is currently pressed, so change the button text
                ClearButton.Text = "Clear Backup";
                ClearCacheButton.Text = "Clear Cache";
                CloseButton.Text = "Exit";
                RestoreButton.Text = "Force Restore";
            }
            else
            {
                // Shift key is not pressed, so set the button text to its original value
                ClearButton.Text = "Open Backup";
                ClearCacheButton.Text = "Open Cache";
                CloseButton.Text = "Close";
                RestoreButton.Text = "Restore";
            }
        }

        private void CacheForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.ShiftKey)
            {
                // Change the button text when Shift is pressed
                ClearButton.Text = "Clear Backup";
                ClearCacheButton.Text = "Clear Cache";
                CloseButton.Text = "Exit";
                RestoreButton.Text = "Force Restore";
            }
        }

        private void CacheForm_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.ShiftKey)
            {
                // Change the button text back when Shift is released
                ClearButton.Text = "Open Backup";
                ClearCacheButton.Text = "Open Cache";
                CloseButton.Text = "Close";
                RestoreButton.Text = "Restore";
            }
        }

        private void AutoRestoreCheckBox_CheckedChanged(object sender, EventArgs e)
        {
            Settings.Default.AutoRestoreThumbs = AutoRestoreCheckBox.Checked;
            Settings.Default.Save();
            toggleAutoRestoreToolStripMenuItem.Checked = AutoRestoreCheckBox.Checked;
        }

        private void toggleAutoBackupToolStripMenuItem_Click(object sender, EventArgs e)
        {
            AutoBackupCheckBox.Checked = !AutoBackupCheckBox.Checked;
            toggleAutoBackupToolStripMenuItem.Checked = AutoBackupCheckBox.Checked;
        }

        private void toggleAutoRestoreToolStripMenuItem_Click(object sender, EventArgs e)
        {
            AutoRestoreCheckBox.Checked = !AutoRestoreCheckBox.Checked;
            toggleAutoRestoreToolStripMenuItem.Checked = AutoRestoreCheckBox.Checked;
        }

        private void exitToolStripMenuItem_Click(object sender, EventArgs e)
        {
            WriteLine("Exiting application from icon tray", LoggingFrequency.DebugLogging);
            Program.ExitApplication(0);
        }

        private void openToolStripMenuItem_Click(object sender, EventArgs e)
        {
            notifyIcon1_DoubleClick(this, EventArgs.Empty);
        }

        private void StartWithWindowsCheckBox_CheckedChanged(object sender, EventArgs e)
        {
            StartWithWindowsCheckBox.CheckedChanged -= StartWithWindowsCheckBox_CheckedChanged;

            try
            {
                if (SetStartup(StartWithWindowsCheckBox.Checked))
                {
                    WriteLine("Startup setting updated successfully", LoggingFrequency.GUILogging);
                    Settings.Default.StartWithWindows = StartWithWindowsCheckBox.Checked;
                    Settings.Default.Save();
                }
                else
                {
                    WriteLine("Failed to update startup setting", LoggingFrequency.GUILogging);
                    OutputTextBox.Text = "Failed to update startup setting. Retry as admin.";
                    StartWithWindowsCheckBox.Checked = !StartWithWindowsCheckBox.Checked;
                }
            }
            finally
            {
                startWithWindowsToolStripMenuItem.Checked = StartWithWindowsCheckBox.Checked;
                StartWithWindowsCheckBox.CheckedChanged += StartWithWindowsCheckBox_CheckedChanged;
            }
        }

        private const string RunKeyName = "WinThumbsPreloader";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string StartupApprovedRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

        public static bool SetStartup(bool startWithWindows)
        {
            using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
            {
                if (runKey == null)
                {
                    WriteLine("Failed to open registry key for startup: " + RunKeyPath, LoggingFrequency.GUILogging);
                    return false;
                }

                if (startWithWindows)
                {
                    WriteLine("Setting startup", LoggingFrequency.DebugLogging);
                    try
                    {
                        string executablePath = $"\"{Application.ExecutablePath}\" -startminimized";
                        WriteLine("Executable Path: " + executablePath, LoggingFrequency.DebugLogging);
                        runKey.SetValue(RunKeyName, executablePath);
                        EnsureStartupApprovedInWindows();
                        return true;
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Failed to set startup: " + ex.Message, LoggingFrequency.GUILogging);
                        return false;
                    }
                }
                else
                {
                    WriteLine("Removing startup", LoggingFrequency.DebugLogging);
                    try
                    {
                        runKey.DeleteValue(RunKeyName, false);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        WriteLine("Failed to remove startup: " + ex.Message, LoggingFrequency.GUILogging);
                        return false;
                    }
                }
            }
        }

        private void toggleCacheResetAlertToolStripMenuItem_Click(object sender, EventArgs e)
        {
            AlertCheckBox.Checked = !AlertCheckBox.Checked;
            toggleCacheResetAlertToolStripMenuItem.Checked = AlertCheckBox.Checked;
        }

        private void AdvancedButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening advanced cache settings form", LoggingFrequency.DebugLogging);
            AdvancedCacheForm advancedCacheForm = new AdvancedCacheForm();
            this.OpenSecondaryFormCentered(advancedCacheForm);
        }

        private void CloseButton_Click(object sender, EventArgs e)
        {
            if (CloseButton.Text == "Exit" || (Control.ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                WriteLine("Exiting application from cache form", LoggingFrequency.GUILogging);
                Program.ExitApplication(0);
                return;
            }

            Close();
        }

        private void CacheForm_Resize(object sender, EventArgs e)
        {
            if (this.Modal || this.Owner != null)
                return;

            if (this.WindowState == FormWindowState.Minimized)
            {
                ShowInTaskbar = false;
                SetTrayIconVisible(true);
            }
            else if (this.WindowState == FormWindowState.Normal)
            {
                ShowInTaskbar = true;
                SetTrayIconVisible(false);
            }
        }

        public void SetTrayIconVisible(bool visible)
        {
            if (notifyIcon1 != null)
            {
                if (visible)
                {
                    if (Program.TrayCacheForm != null &&
                        !Program.TrayCacheForm.IsDisposed &&
                        !ReferenceEquals(Program.TrayCacheForm, this))
                    {
                        Program.TrayCacheForm.SetTrayIconVisible(false);
                    }

                    Program.TrayHost?.SetVisible(false);

                    if (notifyIcon1.Icon == null)
                        notifyIcon1.Icon = Resources.MainIcon;
                }

                notifyIcon1.Visible = visible;
            }
        }

        public void MinimizeToTray()
        {
            this.WindowState = FormWindowState.Minimized;
            this.ShowInTaskbar = false;
            SetTrayIconVisible(true);
            if (this.Visible && !this.Modal)
            {
                this.Hide();
            }
        }

        public void RestoreFromTray()
        {
            RefreshSettingsState();
            this.Show();
            this.WindowState = FormWindowState.Normal;
            this.ShowInTaskbar = true;
            this.Activate();
            SetTrayIconVisible(false);
        }

        private void notifyIcon1_DoubleClick(object sender, EventArgs e)
        {
            RestoreFromTray();
        }

        private void CacheForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.UserClosing)
                return;

            if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                WriteLine("Exiting application from cache form", LoggingFrequency.GUILogging);
                Program.ExitApplication(0); // Exit the entire application
                return;
            }

            if (!this.Modal && this.Owner == null)
            {
                WriteLine("Minimizing cache form to system tray", LoggingFrequency.GUILogging);
                e.Cancel = true;
                MinimizeToTray();
            }
        }

        private void CheckForStartMinimized(object sender, EventArgs e)
        {
            if (!this.Modal && this.Owner == null && Program.AppOptions?.startMinimized == true)
            {
                _startedMinimizedSession = true;
                Program.AppOptions.startMinimized = false;
                StartMinimized(null, null);
            }
        }

        private void StartMinimized(object sender, EventArgs e)
        {
            MinimizeToTray();
        }

        private void SetCacheOutput(string message)
        {
            string output = (message ?? string.Empty)
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();

            while (output.Contains("  "))
                output = output.Replace("  ", " ");

            OutputTextBox.Text = output;
        }

    }

    internal static class CacheBackupLock
    {
        private const string LockFileName = ".WinThumbsPreloader_BackupLock.lock";

        private const uint ErrorAccessDenied = 0x80070005;
        private const uint ErrorSharingViolation = 0x80070020;
        private const uint ErrorLockViolation = 0x80070021;

        private static FileStream _handle;
        private static readonly object _sync = new();

        public static bool IsHeldByThisProcess
        {
            get
            {
                lock (_sync)
                {
                    return _handle != null;
                }
            }
        }

        internal enum AcquireResult
        {
            Acquired,
            AlreadyHeldByThisProcess,
            AlreadyHeldByAnotherProcess,
            PermissionDenied,
            InvalidPath,
            Failed
        }

        public static AcquireResult TryAcquire(string backupFolder, out Exception exception)
        {
            lock (_sync)
            {
                exception = null;

                if (_handle != null)
                {
                    WriteLine("Backup lock is already held by this process.", LoggingFrequency.DebugLogging);

                    return AcquireResult.AlreadyHeldByThisProcess;
                }

                if (string.IsNullOrWhiteSpace(backupFolder))
                {
                    exception = new ArgumentException("No backup folder was provided.", nameof(backupFolder));

                    return AcquireResult.InvalidPath;
                }

                try
                {
                    if (PathSecurity.HasReparsePointOrJunctionInPath(backupFolder, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(backupFolder))
                    {
                        exception = new IOException("Backup lock refuses reparse-point or junction directories.");
                        return AcquireResult.InvalidPath;
                    }

                    DirectoryInfo lockDirInfo = Directory.CreateDirectory(backupFolder);
                    if ((lockDirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        exception = new IOException("Backup lock directory cannot be a reparse point.");
                        return AcquireResult.InvalidPath;
                    }

                    string lockFilePath = Path.Combine(backupFolder, LockFileName);
                    if (PathSecurity.IsReparsePoint(lockFilePath))
                    {
                        exception = new IOException("Backup lock file cannot be a reparse point.");
                        return AcquireResult.InvalidPath;
                    }

                    _handle = new FileStream(
                        lockFilePath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 4096,
                        FileOptions.DeleteOnClose
                    );

                    return AcquireResult.Acquired;
                }
                catch (IOException ex) when (IsSharingViolation(ex))
                {
                    exception = ex;

                    WriteLine("Backup lock is already held by another process.", LoggingFrequency.DebugLogging);

                    return AcquireResult.AlreadyHeldByAnotherProcess;
                }
                catch (UnauthorizedAccessException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Permission denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (SecurityException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Security permission denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (Exception ex) when (IsAccessDenied(ex))
                {
                    exception = ex;
                    LogAcquireFailure("Access denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (ArgumentException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Invalid backup lock path", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (NotSupportedException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Unsupported backup lock path", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (PathTooLongException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock path is too long", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (DirectoryNotFoundException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock directory was not found", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (Exception ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock acquisition failed", ex);
                    return AcquireResult.Failed;
                }
            }
        }

        private static bool IsSharingViolation(IOException exception)
        {
            uint hResult = unchecked((uint)exception.HResult);

            return hResult == ErrorSharingViolation ||
                   hResult == ErrorLockViolation;
        }

        private static bool IsAccessDenied(Exception exception)
        {
            return unchecked((uint)exception.HResult) == ErrorAccessDenied;
        }

        private static void LogAcquireFailure(string category, Exception exception)
        {
            WriteLine($"{category}: {exception.GetType().Name}: " + exception.Message, LoggingFrequency.GUILogging);
        }

        public static void Release()
        {
            lock (_sync)
            {
                try
                {
                    _handle?.Dispose();
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to release backup lock: " + ex.Message, LoggingFrequency.DebugLogging);
                }
                finally
                {
                    _handle = null;
                }
            }
        }
    }
}