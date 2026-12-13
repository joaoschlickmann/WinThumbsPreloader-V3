#nullable enable
using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Forms
{
    /// <summary>
    /// Fallback recovery dialog shown when Microsoft Edge WebView2 Runtime (or wwwroot bundle) is unavailable.
    /// Provides HTTPS runtime download, live Retry probe, and basic CacheService backup/restore actions.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class WebView2MissingDialog : Form
    {
        public const string OfficialWebView2DownloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

        private readonly CacheService _cacheService;
        private readonly Func<bool> _retryWebViewProbe;
        private readonly Action<ProcessStartInfo> _processLauncher;
        private readonly Label _cacheSummaryLabel;
        private readonly Label _statusLabel;
        private readonly Button _downloadButton, _retryButton, _backupButton, _restoreButton, _closeButton;
        private bool _isBusy;

        public bool RetrySucceeded { get; private set; }

        public WebView2MissingDialog() : this(new CacheService(), null, null) { }

        internal WebView2MissingDialog(
            CacheService cacheService,
            Func<bool>? retryWebViewProbe = null,
            Action<ProcessStartInfo>? processLauncher = null)
        {
            _cacheService = cacheService ?? throw new ArgumentNullException(nameof(cacheService));
            _retryWebViewProbe = retryWebViewProbe ?? DefaultRetryProbe;
            _processLauncher = processLauncher ?? (psi => Process.Start(psi));

            bool isDark = ThemeHelper.ResolveEffectiveDarkMode(ThemeHelper.GetSavedTheme());
            Color fg = isDark ? Color.FromArgb(241, 245, 249) : Color.FromArgb(15, 23, 42);
            Color mutedFg = isDark ? Color.FromArgb(148, 163, 184) : Color.FromArgb(71, 85, 105);
            Color cardBg = isDark ? Color.FromArgb(24, 24, 27) : Color.FromArgb(241, 245, 249);
            Color btnBg = isDark ? Color.FromArgb(39, 39, 42) : Color.White;
            Color accentBg = Color.FromArgb(37, 99, 235);

            SuspendLayout();
            Name = nameof(WebView2MissingDialog);
            Text = "WinThumbsPreloader — WebView2 Runtime Required";
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(640, 410);
            MinimumSize = new Size(620, 400);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            Icon = Resources.MainIcon;
            ForeColor = fg;
            ThemeHelper.ApplyWindowTheme(this);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20, 18, 20, 18), ColumnCount = 1, RowCount = 6 };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            for (int i = 0; i < 6; i++)
                root.RowStyles.Add(new RowStyle(i == 4 ? SizeType.Percent : SizeType.AutoSize, i == 4 ? 100f : 0f));

            var titleLabel = CreateLabel("TitleLabel", "Microsoft Edge WebView2 Runtime is required", fg, new Padding(0, 0, 0, 8),
                new Font("Segoe UI", 13f, FontStyle.Bold, GraphicsUnit.Point));
            var messageLabel = CreateLabel("MessageLabel",
                "WinThumbsPreloader's desktop interface requires Microsoft Edge WebView2 Runtime, which is missing or failed to initialize.\r\n\r\n" +
                "Command-line preloading and Explorer context-menu operations continue to work normally. Install the WebView2 Evergreen Runtime below and click Retry, or run basic thumbnail cache recovery now.",
                mutedFg, new Padding(0, 0, 0, 14));

            _cacheSummaryLabel = CreateLabel("CacheSummaryLabel", string.Empty, fg, new Padding(0), maxWidth: 560);
            var summaryCard = new Panel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(12), BackColor = cardBg, Margin = new Padding(0, 0, 0, 12) };
            summaryCard.Controls.Add(_cacheSummaryLabel);

            _downloadButton = CreateButton("DownloadWebView2Button", "Download WebView2 Runtime", 220, accentBg, Color.White);
            _retryButton = CreateButton("RetryButton", "Retry", 110, btnBg, fg);
            _closeButton = CreateButton("CloseDialogButton", "Close", 100, btnBg, fg, marginRight: 0);
            var primaryActions = CreateActionRow(_downloadButton, _retryButton, _closeButton);

            _backupButton = CreateButton("BackupCacheButton", "Backup Cache", 145, btnBg, fg);
            _restoreButton = CreateButton("RestoreCacheButton", "Restore Cache", 145, btnBg, fg, marginRight: 0);
            var recoveryActions = CreateActionRow(_backupButton, _restoreButton);

            _statusLabel = CreateLabel("StatusLabel", "Ready.", mutedFg, new Padding(0, 4, 0, 0));

            root.Controls.Add(titleLabel, 0, 0);
            root.Controls.Add(messageLabel, 0, 1);
            root.Controls.Add(summaryCard, 0, 2);
            root.Controls.Add(primaryActions, 0, 3);
            root.Controls.Add(recoveryActions, 0, 4);
            root.Controls.Add(_statusLabel, 0, 5);
            Controls.Add(root);

            AcceptButton = _retryButton;
            CancelButton = _closeButton;
            _downloadButton.Click += DownloadButton_Click;
            _retryButton.Click += RetryButton_Click;
            _backupButton.Click += async (_, _) => await RunCacheActionAsync(isRestore: false);
            _restoreButton.Click += async (_, _) => await RunCacheActionAsync(isRestore: true);
            _closeButton.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

            RefreshCacheSummary();
            ResumeLayout(false);
            PerformLayout();
        }

        public static bool IsSafeHttpsUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ThemeHelper.ApplyWindowTheme(this);
        }

        private static bool DefaultRetryProbe()
        {
            MainShellForm.ResetWebViewShellFallback();
            return MainShellForm.CanUseWebViewShell();
        }

        private static Label CreateLabel(string name, string text, Color foreColor, Padding margin, Font? font = null, int maxWidth = 580)
        {
            var label = new Label { Name = name, AutoSize = true, MaximumSize = new Size(maxWidth, 0), ForeColor = foreColor, Text = text, Margin = margin };
            if (font != null) label.Font = font;
            return label;
        }

        private static Button CreateButton(string name, string text, int width, Color backColor, Color foreColor, int marginRight = 10) => new()
        {
            Name = name, Text = text, Size = new Size(width, 34), FlatStyle = FlatStyle.Flat,
            BackColor = backColor, ForeColor = foreColor, UseVisualStyleBackColor = false, Margin = new Padding(0, 0, marginRight, 0)
        };

        private static FlowLayoutPanel CreateActionRow(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = new Padding(0, 0, 0, 10) };
            row.Controls.AddRange(controls);
            return row;
        }

        private void DownloadButton_Click(object? sender, EventArgs e)
        {
            if (!IsSafeHttpsUrl(OfficialWebView2DownloadUrl)) { _statusLabel.Text = "Blocked unsafe download link."; return; }
            try
            {
                _processLauncher(new ProcessStartInfo { FileName = OfficialWebView2DownloadUrl, UseShellExecute = true });
                _statusLabel.Text = "Opened Microsoft Edge WebView2 Runtime download page in your browser.";
            }
            catch (Exception ex)
            {
                WriteLine("Failed to launch WebView2 download URL: " + ex.Message, LoggingFrequency.GUILogging);
                _statusLabel.Text = "Unable to open browser automatically: " + ex.Message;
            }
        }

        private void RetryButton_Click(object? sender, EventArgs e)
        {
            if (_isBusy) return;
            try
            {
                if (_retryWebViewProbe())
                {
                    RetrySucceeded = true;
                    DialogResult = DialogResult.Retry;
                    Close();
                    return;
                }
                _statusLabel.Text = MainShellForm.TryResolveWwwRootDir(out _)
                    ? "Microsoft Edge WebView2 Runtime is still unavailable. Install it and try again."
                    : "Web UI assets (wwwroot) are unavailable in this installation.";
            }
            catch (Exception ex)
            {
                WriteLine("WebView2 availability retry failed: " + ex.Message, LoggingFrequency.GUILogging);
                _statusLabel.Text = "Retry failed: " + ex.Message;
            }
        }

        private async Task RunCacheActionAsync(bool isRestore)
        {
            if (_isBusy) return;
            SetBusy(true);
            _statusLabel.Text = isRestore ? "Restoring thumbnail cache..." : "Backing up thumbnail cache...";
            try
            {
                var progress = new Progress<int>(pct => { if (!IsDisposed) _statusLabel.Text = isRestore ? $"Restoring thumbnail cache... {pct}%" : $"Backing up thumbnail cache... {pct}%"; });
                CacheOperationSummary summary = isRestore ? await _cacheService.RestoreAsync(force: false, progress) : await _cacheService.BackupAsync(progress);
                if (!IsDisposed) { _statusLabel.Text = summary.Message; RefreshCacheSummary(); }
            }
            catch (Exception ex)
            {
                WriteLine("WebView2MissingDialog cache recovery failed: " + ex.Message, LoggingFrequency.GUILogging);
                if (!IsDisposed) _statusLabel.Text = "Cache operation failed: " + ex.Message;
            }
            finally { if (!IsDisposed) SetBusy(false); }
        }

        private void RefreshCacheSummary()
        {
            try
            {
                CacheSnapshot snapshot = _cacheService.GetSnapshot();
                string folder = string.IsNullOrWhiteSpace(snapshot.BackupFolderPath) ? "Not configured" : snapshot.BackupFolderPath;
                _cacheSummaryLabel.Text = $"Explorer Cache: {snapshot.ExplorerSizeFormatted}    |    Backup Cache: {snapshot.BackupSizeFormatted}\r\nBackup Folder: {folder}";
            }
            catch (Exception ex) { _cacheSummaryLabel.Text = "Unable to read cache summary: " + ex.Message; }
        }

        private void SetBusy(bool busy)
        {
            _isBusy = busy;
            _downloadButton.Enabled = _retryButton.Enabled = _backupButton.Enabled = _restoreButton.Enabled = _closeButton.Enabled = !busy;
        }
    }
}
