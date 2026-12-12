using System;
using System.Diagnostics;
using System.Drawing;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    public partial class AboutForm : Form
    {
        public AboutForm()
        {
            InitializeComponent();
            this.KeyDown += AboutForm_KeyDown;
            this.KeyUp += AboutForm_KeyUp;
            this.Activated += AboutForm_Activated;
            this.FormClosing += AboutForm_FormClosing;
            this.KeyPreview = true;
            this.Shown += AboutForm_Shown;
            InitializePreloadContextMenu();
        }

        private void InitializePreloadContextMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Preload Folder", null, (_, __) => StartFolderSelectionPreload(recursive: false));
            menu.Items.Add("Preload Recursively (Shift+Click)", null, (_, __) => StartFolderSelectionPreload(recursive: true));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Bulk Preloader... (Ctrl+Click)", null, (_, __) => OpenBulkPreloader());
            PreloadButton.ContextMenuStrip = menu;

            PreloadTooltip.SetToolTip(
                PreloadButton,
                "Click: Preload Folder\r\nShift+Click: Preload Recursively\r\nCtrl+Click (or Right-Click): Open Bulk Preloader");
            PreloadTooltip.SetToolTip(
                CloseButton,
                "Minimizes WinThumbsPreloader to the system tray.\r\nHolding \"SHIFT\" will exit the application.");
            PreloadTooltip.SetToolTip(
                OptimizeButton,
                "Open Windows Optimizer to protect thumbnail cache, disable SMB Thumbs.db, and speed up Windows Explorer.");
            PreloadTooltip.SetToolTip(
                CodecsButton,
                "Install or manage built-in open-source thumbnail codecs (PSD, PSB, PDF, AI, EPS, INDD, XD, SVG, CDR, Affinity, RAW).");
        }

        private void AboutForm_Load(object sender, EventArgs e)
        {
            AppNameLabel.Text += " " + Application.ProductVersion;
            this.Icon = Resources.MainIcon;
            using (var icon = new Icon(Resources.MainIcon, 48, 48))
            {
                AppIconPictureBox.Image = icon.ToBitmap();
            }
            CheckForUpdates();

            WriteLine($"AboutForm loaded with product version: {Application.ProductVersion}", LoggingFrequency.GUILogging);
            if (Program.AppOptions.reopenSettings)
            {
                Program.AppOptions.reopenSettings = false;
                SettingsButton_Click(sender, e);
            }
            else if (Program.AppOptions.reopenOptimizer)
            {
                Program.AppOptions.reopenOptimizer = false;
                this.OpenSecondaryFormCentered(new WindowsOptimizerForm());
            }
            else if (Program.AppOptions.reopenCodecs)
            {
                Program.AppOptions.reopenCodecs = false;
                this.OpenSecondaryFormCentered(new CodecsForm());
            }
            else if (Program.AppOptions.openBulkPreloader)
            {
                Program.AppOptions.openBulkPreloader = false;
                this.OpenSecondaryFormCentered(new BulkPreloaderForm());
            }
        }

        private bool invalidLaunchPathMessageShown;

        private async void AboutForm_Shown(object sender, EventArgs e)
        {
            await Task.Yield();
            if (IsDisposed || Disposing)
                return;

            ShowInvalidLaunchPathMessage();

            await CheckForCacheReset(true, false);
        }

        private void ShowInvalidLaunchPathMessage()
        {
            if (invalidLaunchPathMessageShown)
                return;

            Options options = Program.AppOptions;

            if (options == null || !options.invalidPathProvided || string.IsNullOrWhiteSpace(options.invalidPath))
            {
                return;
            }

            invalidLaunchPathMessageShown = true;

            string displayPath = options.invalidPath
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();

            WriteLine("Displaying invalid launch path warning for path: " + displayPath, LoggingFrequency.GUILogging);

            MessageBox.Show(this, "The provided path is invalid or does not exist." + Environment.NewLine + Environment.NewLine + "Path: " + displayPath, "Invalid Path", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        private UpdateCheckResult _latestUpdateResult;
        private bool _isUpdating;

        private async void CheckForUpdates()
        {
            WriteLine("Checking for updates", LoggingFrequency.DebugLogging);
            _latestUpdateResult = await AutoUpdater.CheckForUpdatesAsync();

            if (IsDisposed || Disposing)
                return;

            ApplyUpdateLabelState(_latestUpdateResult);
        }

        private void ApplyUpdateLabelState(UpdateCheckResult result)
        {
            if (result == null)
                return;

            switch (result.State)
            {
                case UpdateState.Updated:
                    UpdateLabel.Text = Resources.AboutForm_WinThumbsPreloader_IsUpToDate;
                    UpdateLabel.ForeColor = SystemColors.ControlDarkDark;
                    UpdateLabel.Font = new Font(UpdateLabel.Font.Name, UpdateLabel.Font.SizeInPoints, FontStyle.Regular);
                    UpdateLabel.Cursor = Cursors.Default;
                    break;
                case UpdateState.Error:
                    UpdateLabel.Text = Resources.AboutForm_WinThumbsPreloader_UpdateCheckFailed;
                    UpdateLabel.ForeColor = SystemColors.ControlDarkDark;
                    UpdateLabel.Font = new Font(UpdateLabel.Font.Name, UpdateLabel.Font.SizeInPoints, FontStyle.Regular);
                    UpdateLabel.Cursor = Cursors.Default;
                    break;
                case UpdateState.UpdateAvailable:
                    UpdateLabel.Text = $"{Resources.AboutForm_WinThumbsPreloader_NewVersionAvailable} (v{result.LatestVersion})";
                    UpdateLabel.ForeColor = Color.FromArgb(0, 102, 204);
                    UpdateLabel.Font = new Font(UpdateLabel.Font.Name, UpdateLabel.Font.SizeInPoints, FontStyle.Underline);
                    UpdateLabel.Cursor = Cursors.Hand;
                    PreloadTooltip.SetToolTip(UpdateLabel, "Click to download and install the update automatically");
                    break;
                case UpdateState.BetaAvailable:
                    UpdateLabel.Text = $"{Resources.AboutForm_WinThumbsPreloader_BetaVersionAvailable} (v{result.LatestVersion})";
                    UpdateLabel.ForeColor = Color.FromArgb(0, 102, 204);
                    UpdateLabel.Font = new Font(UpdateLabel.Font.Name, UpdateLabel.Font.SizeInPoints, FontStyle.Underline);
                    UpdateLabel.Cursor = Cursors.Hand;
                    PreloadTooltip.SetToolTip(UpdateLabel, "Click to download and install the beta update automatically");
                    break;
            }
        }

        private void CloseButton_Click(object sender, EventArgs e)
        {
            if (CloseButton.Text == "Exit" || (Control.ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                WriteLine("Exiting application from AboutForm", LoggingFrequency.GUILogging);
                if (Program.activeInstances > 0)
                {
                    this.Hide();
                    Program.formOpen = false;
                }
                else
                {
                    Program.ExitApplication(0);
                }
                return;
            }

            Close();
        }

        private void AboutForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.UserClosing)
                return;

            if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift)
            {
                WriteLine("Exiting application from AboutForm", LoggingFrequency.GUILogging);
                if (Program.activeInstances > 0)
                {
                    e.Cancel = true;
                    this.Hide();
                    Program.formOpen = false;
                }
                else
                {
                    Program.ExitApplication(0);
                }
                return;
            }

            WriteLine("Minimizing application to system tray from AboutForm", LoggingFrequency.GUILogging);
            e.Cancel = true;
            Program.MinimizeAboutFormToTray(this);
        }

        private void LicenceButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening LicenseForm", LoggingFrequency.GUILogging);
            LicenseForm licenseForm = new LicenseForm();
            this.OpenSecondaryFormCentered(licenseForm);
        }

        private void RichTextBox_LinkClicked(object sender, LinkClickedEventArgs e)
        {
            WriteLine("Link clicked: " + e.LinkText, LoggingFrequency.GUILogging);
            try
            {
                if (!string.IsNullOrWhiteSpace(e.LinkText) &&
                    Uri.TryCreate(e.LinkText, UriKind.Absolute, out Uri uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = uri.AbsoluteUri,
                        UseShellExecute = true
                    });
                    WriteLine("Opened link: " + uri.AbsoluteUri, LoggingFrequency.GUILogging);
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to open link: " + e.LinkText + " with error: " + ex.Message, LoggingFrequency.GUILogging);
                MessageBox.Show($"Failed to open link: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private async void UpdateLabel_Click(object sender, EventArgs e)
        {
            if (_isUpdating || _latestUpdateResult == null || !_latestUpdateResult.IsUpdateAvailable)
                return;

            WriteLine("Triggering auto-update from UpdateLabel", LoggingFrequency.GUILogging);
            _isUpdating = true;
            UpdateLabel.Enabled = false;

            try
            {
                await AutoUpdater.PromptAndInstallUpdateAsync(
                    this,
                    _latestUpdateResult,
                    restartMinimized: false,
                    status =>
                    {
                        if (!IsDisposed && !Disposing)
                        {
                            UpdateLabel.Text = status;
                        }
                    });
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                {
                    UpdateLabel.Enabled = true;
                    _isUpdating = false;
                    ApplyUpdateLabelState(_latestUpdateResult);
                }
            }
        }

        private void SettingsButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening SettingsForm from AboutForm", LoggingFrequency.GUILogging);
            SettingsForm settingsForm = new SettingsForm();
            this.OpenFormCentered(settingsForm);
        }

        private void OptimizeButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening WindowsOptimizerForm from AboutForm", LoggingFrequency.GUILogging);
            this.OpenSecondaryFormCentered(new WindowsOptimizerForm());
        }

        private void CodecsButton_Click(object sender, EventArgs e)
        {
            WriteLine("Opening CodecsForm from AboutForm", LoggingFrequency.GUILogging);
            this.OpenSecondaryFormCentered(new CodecsForm());
        }

        private void PreloadButton_Click(object sender, EventArgs e)
        {
            WriteLine("PreloadButton clicked", LoggingFrequency.GUILogging);

            if (PreloadButton.Text == "Bulk Preload" || (Control.ModifierKeys & Keys.Control) == Keys.Control)
            {
                OpenBulkPreloader();
                return;
            }

            bool recursive = PreloadButton.Text == "Recursively" || (Control.ModifierKeys & Keys.Shift) == Keys.Shift;
            StartFolderSelectionPreload(recursive);
        }

        private void OpenBulkPreloader()
        {
            WriteLine("Opening BulkPreloaderForm from AboutForm", LoggingFrequency.GUILogging);
            BulkPreloaderForm bulkForm = new BulkPreloaderForm();
            this.OpenFormCentered(bulkForm);
        }

        private void StartFolderSelectionPreload(bool recursive)
        {
            string preloadMode = recursive ? "Recursively" : "Preload";
            WriteLine("Preload mode: " + preloadMode, LoggingFrequency.GUILogging);

            string folderName = PathFromFolderBrowser();

            if (string.IsNullOrWhiteSpace(folderName))
                return;

            string resolvedFolder = NetworkPathResolver.NormalizeAndResolvePath(folderName) ?? folderName;
            WriteLine("Selected folder: " + resolvedFolder, LoggingFrequency.GUILogging);

            try
            {
                LaunchPreloaderInstance(resolvedFolder, recursive);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to start WinThumbsPreloader: " + ex.Message, LoggingFrequency.GUILogging);
                MessageBox.Show($"Failed to start WinThumbsPreloader: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void LaunchPreloaderInstance(string folderPath, bool recursive)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                UseShellExecute = true,
                WorkingDirectory = Environment.CurrentDirectory
            };

            if (recursive)
                psi.ArgumentList.Add("-r");

            if (Settings.Default.Multithreaded)
            {
                psi.ArgumentList.Add(Settings.Default.ThreadCount > 0
                    ? $"-m:{Settings.Default.ThreadCount}"
                    : "-m");
            }

            psi.ArgumentList.Add(folderPath);

            WriteLine("Launching new preloader process for: " + folderPath, LoggingFrequency.GUILogging);
            Process.Start(psi);
        }

        private string PathFromFolderBrowser()
        {
            using FolderBrowserDialog folderBrowserDialog = new FolderBrowserDialog();

            if (folderBrowserDialog.ShowDialog(this) != DialogResult.OK)
                return null;

            return folderBrowserDialog.SelectedPath;
        }

        private void AboutForm_Activated(object sender, EventArgs e)
        {
            UpdateModifierButtonText();
        }

        private void AboutForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.ControlKey)
            {
                UpdateModifierButtonText();
            }
        }

        private void AboutForm_KeyUp(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.ShiftKey || e.KeyCode == Keys.ControlKey)
            {
                UpdateModifierButtonText();
            }
        }

        private void UpdateModifierButtonText()
        {
            bool shiftPressed = (Control.ModifierKeys & Keys.Shift) == Keys.Shift;
            bool ctrlPressed = (Control.ModifierKeys & Keys.Control) == Keys.Control;

            if (shiftPressed)
            {
                PreloadButton.Text = "Recursively";
                CloseButton.Text = "Exit";
            }
            else if (ctrlPressed)
            {
                PreloadButton.Text = "Bulk Preload";
                CloseButton.Text = "Close";
            }
            else
            {
                PreloadButton.Text = "Preload";
                CloseButton.Text = "Close";
            }
        }

        private static volatile bool recognizedLogged = false;
        private static volatile bool cacheResetLogged = false;
        private static int _cacheResetCheckInProgress = 0;

        public static bool IsCacheResetCheckInProgress =>
            System.Threading.Volatile.Read(ref _cacheResetCheckInProgress) != 0;

        public static void ResetCacheResetFlags()
        {
            recognizedLogged = false;
            cacheResetLogged = false;
        }

        public static async Task CheckForCacheReset(bool checkResetRecognized, bool logOnly)
        {
            var outcome = await DetectCacheResetCoreAsync(checkResetRecognized, autoRestore: false, logOnly: logOnly);
            if (!outcome.Detected || logOnly || !outcome.TriggeredAlert)
                return;

            DialogResult dialogResult = MessageBox.Show(
                "The Explorer cache has reset. Would you like to restore the backup?",
                "Restore Backup",
                MessageBoxButtons.YesNo);

            if (dialogResult == DialogResult.Yes)
            {
                CacheForm.Success restoreResult = await CacheForm.RestoreThumbsCache(null, true);
                if (restoreResult != CacheForm.Success.Failure && CacheForm.CompareThumbsCacheSize())
                {
                    lock (CacheService.SettingsSync)
                    {
                        OrphanMaintenanceLock.ClearCompactionSuppression();
                        Settings.Default.ResetRecognized = false;
                        Settings.Default.Save();
                        ResetCacheResetFlags();
                    }
                    WriteLine("Explorer cache successfully restored", LoggingFrequency.DebugLogging);
                    MessageBox.Show("Explorer cache successfully restored.", "Restore Successful", MessageBoxButtons.OK);
                }
                else
                {
                    WriteLine("Failed to restore Explorer cache", LoggingFrequency.DebugLogging);
                    MessageBox.Show("Failed to restore Explorer cache.", "Restore Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        internal static async Task<(bool Detected, bool TriggeredAlert, bool Restored, bool RestoreSucceeded)> DetectCacheResetCoreAsync(
            bool checkResetRecognized,
            bool autoRestore,
            bool logOnly = false)
        {
            if (OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                return (false, false, false, false);

            if (!CacheForm.TryGetBackupPath(out string configuredBackupCheck) ||
                !System.IO.Directory.Exists(configuredBackupCheck) ||
                (CacheForm.BackupCacheSizeNullable() ?? 0) <= 0)
            {
                return (false, false, false, false);
            }

            bool currentResetRecognized;
            lock (CacheService.SettingsSync)
            {
                currentResetRecognized = Settings.Default.ResetRecognized;
            }

            if (checkResetRecognized && currentResetRecognized)
            {
                if (!recognizedLogged)
                {
                    WriteLine("Cache reset already recognized, skipping check", LoggingFrequency.DebugLogging);
                    recognizedLogged = true;
                }
                return (false, false, false, false);
            }

            if (System.Threading.Interlocked.CompareExchange(ref _cacheResetCheckInProgress, 1, 0) != 0)
                return (false, false, false, false);

            try
            {
                bool isReset = await Task.Run(() =>
                    !OrphanThumbnailService.IsMaintenanceActiveAnywhere() &&
                    !CacheBackupLock.IsHeldByThisProcess &&
                    Settings.Default.ThumbsResetAlert &&
                    !CacheForm.CompareThumbsCacheSize());

                if (!isReset || OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                    return (false, false, false, false);

                string backupPath = CacheForm.TryGetBackupPath(out string configuredBackup) ? configuredBackup : null;
                long explorerBytes = CacheForm.ExplorerCacheSize();
                if (OrphanMaintenanceLock.ShouldSuppressFalseResetAfterCompaction(backupPath, explorerBytes))
                    return (false, false, false, false);

                if (!cacheResetLogged)
                {
                    WriteLine("WARNING: Cache Reset Detected", LoggingFrequency.DebugLogging);
                    cacheResetLogged = true;
                }

                lock (CacheService.SettingsSync)
                {
                    currentResetRecognized = Settings.Default.ResetRecognized;
                }

                if (logOnly || currentResetRecognized)
                    return (true, false, false, false);

                if (checkResetRecognized)
                {
                    lock (CacheService.SettingsSync)
                    {
                        Settings.Default.ResetRecognized = true;
                        Settings.Default.Save();
                    }
                    WriteLine("cacheResetRecognized set to true", LoggingFrequency.DebugLogging);
                }

                if (!autoRestore || OrphanThumbnailService.IsMaintenanceActiveAnywhere() || CacheBackupLock.IsHeldByThisProcess)
                    return (true, true, false, false);

                CacheForm.Success restoreResult = await CacheForm.RestoreThumbsCacheAsync(null, forceRestore: true);
                bool restoredOk = restoreResult != CacheForm.Success.Failure && CacheForm.CompareThumbsCacheSize();
                if (restoredOk)
                {
                    lock (CacheService.SettingsSync)
                    {
                        OrphanMaintenanceLock.ClearCompactionSuppression();
                        Settings.Default.ResetRecognized = false;
                        Settings.Default.Save();
                        ResetCacheResetFlags();
                    }
                    WriteLine("Explorer cache successfully restored", LoggingFrequency.DebugLogging);
                }
                else
                {
                    WriteLine("Failed to restore Explorer cache", LoggingFrequency.DebugLogging);
                }

                return (true, true, true, restoredOk);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _cacheResetCheckInProgress, 0);
            }
        }
    }
}
