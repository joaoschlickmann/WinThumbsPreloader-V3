using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class VisualAndUserSimulationE2ETests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _screenshotsDir;
        private readonly bool _originalThumbsResetAlert;
        private readonly bool _originalAdmin;
        private readonly WindowsOptimizer.OptimizationProfile _originalOptimizationProfile;
        private readonly bool _originalFormOpen;
        private readonly Options? _originalAppOptions;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        public VisualAndUserSimulationE2ETests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_VisualE2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            string repoRoot = LocateRepositoryRoot();
            _screenshotsDir = Path.Combine(repoRoot, "artifacts", "e2e-visual");
            Directory.CreateDirectory(_screenshotsDir);

            _originalThumbsResetAlert = Settings.Default.ThumbsResetAlert;
            _originalAdmin = Settings.Default.Admin;
            _originalOptimizationProfile = WindowsOptimizer.OptimizationProfile.LoadFromSettings();
            _originalFormOpen = Program.formOpen;
            _originalAppOptions = Program.AppOptions;

            Settings.Default.ThumbsResetAlert = false;

            Program.formOpen = true;
            if (Program.AppOptions == null)
            {
                Program.AppOptions = new Options([]);
            }
        }

        public void Dispose()
        {
            _originalOptimizationProfile.SaveToSettings();
            Settings.Default.ThumbsResetAlert = _originalThumbsResetAlert;
            Settings.Default.Admin = _originalAdmin;
            Settings.Default.Save();
            Program.formOpen = _originalFormOpen;
            Program.AppOptions = _originalAppOptions;
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private static string LocateRepositoryRoot()
        {
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "README.md")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "WinThumbsPreloader")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            return Path.Combine(Path.GetTempPath(), "WTP_Artifacts");
        }

        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    action();
                    tcs.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            })
            {
                IsBackground = true
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return tcs.Task;
        }

        private string CaptureFormScreenshot(Form form, string fileName)
        {
            form.PerformLayout();
            form.Invalidate(invalidateChildren: true);
            form.Update();
            Application.DoEvents();
            form.Refresh();
            Application.DoEvents();

            int width = Math.Max(form.Width, 320);
            int height = Math.Max(form.Height, 240);

            using var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            bool capturedViaPrintWindow = false;

            if (form.IsHandleCreated)
            {
                using Graphics g = Graphics.FromImage(bmp);
                IntPtr hdc = g.GetHdc();
                try
                {
                    capturedViaPrintWindow = PrintWindow(form.Handle, hdc, PW_RENDERFULLCONTENT);
                }
                finally
                {
                    g.ReleaseHdc(hdc);
                }
            }

            if (!capturedViaPrintWindow)
            {
                form.DrawToBitmap(bmp, new Rectangle(0, 0, width, height));
            }

            string fullPath = Path.Combine(_screenshotsDir, fileName);
            bmp.Save(fullPath, ImageFormat.Png);

            FileInfo fi = new FileInfo(fullPath);
            Assert.True(fi.Exists && fi.Length > 1024, $"Screenshot {fileName} was not generated properly.");
            return fullPath;
        }

        private static void AssertNoSiblingButtonsOrCheckBoxesOverlap(Control parent, List<string> violations)
        {
            var interactiveSiblings = parent.Controls
                .Cast<Control>()
                .Where(c => c.Visible && (c is Button || c is CheckBox || c is ComboBox || c is NumericUpDown || c.Name.EndsWith("HelpLabel", StringComparison.Ordinal)))
                .ToList();

            for (int i = 0; i < interactiveSiblings.Count; i++)
            {
                Control a = interactiveSiblings[i];
                if (a.Right > parent.ClientSize.Width + 6 || a.Bottom > parent.ClientSize.Height + 6)
                {
                    violations.Add($"{parent.Name}.{a.Name} ({a.Bounds}) overflows parent ClientSize ({parent.ClientSize})");
                }

                for (int j = i + 1; j < interactiveSiblings.Count; j++)
                {
                    Control b = interactiveSiblings[j];
                    Rectangle intersection = Rectangle.Intersect(a.Bounds, b.Bounds);
                    if (intersection.Width > 2 && intersection.Height > 2)
                    {
                        violations.Add($"Overlap in {parent.Name}: {a.Name} ({a.Bounds}) overlaps {b.Name} ({b.Bounds})");
                    }
                }
            }

            foreach (Control child in parent.Controls)
            {
                if (child.Visible && child.HasChildren)
                {
                    AssertNoSiblingButtonsOrCheckBoxesOverlap(child, violations);
                }
            }
        }

        [Fact]
        public async Task WebView2MissingDialog_RendersCleanlyWithoutOverlapsAndValidatesDownloadUrl()
        {
            Assert.True(WebView2MissingDialog.IsSafeHttpsUrl(WebView2MissingDialog.OfficialWebView2DownloadUrl));
            Assert.False(WebView2MissingDialog.IsSafeHttpsUrl("http://go.microsoft.com/fwlink/p/?LinkId=2124703"));
            Assert.False(WebView2MissingDialog.IsSafeHttpsUrl("file:///C:/Windows/System32/cmd.exe"));
            Assert.False(WebView2MissingDialog.IsSafeHttpsUrl("javascript:alert(1)"));
            Assert.False(WebView2MissingDialog.IsSafeHttpsUrl(""));

            await RunOnStaThreadAsync(() =>
            {
                var layoutViolations = new List<string>();
                ProcessStartInfo? launchedPsi = null;

                using var dialog = new WebView2MissingDialog(
                    new CacheService(),
                    retryWebViewProbe: () => false,
                    processLauncher: psi => launchedPsi = psi);

                dialog.StartPosition = FormStartPosition.Manual;
                dialog.Location = new Point(100, 100);
                dialog.Show();
                Application.DoEvents();

                var messageLbl = dialog.Controls.Find("MessageLabel", searchAllChildren: true).Single();
                var summaryLbl = dialog.Controls.Find("CacheSummaryLabel", searchAllChildren: true).Single();
                var statusLbl = dialog.Controls.Find("StatusLabel", searchAllChildren: true).Single();
                var downloadBtn = (Button)dialog.Controls.Find("DownloadWebView2Button", searchAllChildren: true).Single();
                var retryBtn = (Button)dialog.Controls.Find("RetryButton", searchAllChildren: true).Single();
                var backupBtn = (Button)dialog.Controls.Find("BackupCacheButton", searchAllChildren: true).Single();
                var restoreBtn = (Button)dialog.Controls.Find("RestoreCacheButton", searchAllChildren: true).Single();
                var closeBtn = (Button)dialog.Controls.Find("CloseDialogButton", searchAllChildren: true).Single();

                Assert.True(messageLbl.Visible);
                Assert.True(summaryLbl.Visible);
                Assert.True(statusLbl.Visible);
                Assert.True(downloadBtn.Visible);
                Assert.True(retryBtn.Visible);
                Assert.True(backupBtn.Visible);
                Assert.True(restoreBtn.Visible);
                Assert.True(closeBtn.Visible);

                CaptureFormScreenshot(dialog, "01_WebView2MissingDialog.png");
                AssertNoSiblingButtonsOrCheckBoxesOverlap(dialog, layoutViolations);
                Assert.Empty(layoutViolations);

                downloadBtn.PerformClick();
                Application.DoEvents();

                Assert.NotNull(launchedPsi);
                Assert.True(launchedPsi!.UseShellExecute);
                Assert.Equal(WebView2MissingDialog.OfficialWebView2DownloadUrl, launchedPsi.FileName);

                dialog.Close();
            });
        }

        [Fact]
        public async Task WebView2MissingDialog_RetryAndCacheRecoveryButtons_DelegateToCacheServiceSafely()
        {
            string? originalExplorerOverride = CacheInventory.ExplorerCacheDirectoryOverride;
            string originalBackupPath = Settings.Default.BackupCacheFolderPath;
            string explorerDir = Path.Combine(_tempDir, "fake_explorer_wv2");
            string backupDir = Path.Combine(_tempDir, "backup_wv2");
            Directory.CreateDirectory(explorerDir);
            Directory.CreateDirectory(backupDir);

            byte[] sampleDb = [0x43, 0x4D, 0x4D, 0x4D, 0x20, 0x00, 0x00, 0x00, 1, 2, 3, 4];
            string explorerDbPath = Path.Combine(explorerDir, "thumbcache_256.db");
            File.WriteAllBytes(explorerDbPath, sampleDb);

            try
            {
                CacheInventory.ExplorerCacheDirectoryOverride = explorerDir;
                Settings.Default.BackupCacheFolderPath = backupDir;

                bool webViewAvailable = false;
                bool retryFailureFlag = false;
                bool retrySuccessFlag = false;
                DialogResult retrySuccessResult = DialogResult.None;

                await RunOnStaThreadAsync(() =>
                {
                    using var dialog = new WebView2MissingDialog(
                        new CacheService(),
                        retryWebViewProbe: () => webViewAvailable,
                        processLauncher: _ => { });

                    dialog.StartPosition = FormStartPosition.Manual;
                    dialog.Location = new Point(120, 120);
                    dialog.Show();
                    Application.DoEvents();

                    var retryBtn = (Button)dialog.Controls.Find("RetryButton", true).Single();
                    var backupBtn = (Button)dialog.Controls.Find("BackupCacheButton", true).Single();
                    var restoreBtn = (Button)dialog.Controls.Find("RestoreCacheButton", true).Single();
                    var statusLbl = dialog.Controls.Find("StatusLabel", true).Single();

                    // 1. Retry when still unavailable keeps dialog open with status message
                    retryBtn.PerformClick();
                    Application.DoEvents();
                    Assert.False(dialog.IsDisposed);
                    Assert.True(dialog.Visible);
                    Assert.Contains("unavailable", statusLbl.Text, StringComparison.OrdinalIgnoreCase);
                    retryFailureFlag = dialog.RetrySucceeded;

                    // 2. Backup cache button delegates to CacheService
                    backupBtn.PerformClick();
                    var sw = Stopwatch.StartNew();
                    while (!retryBtn.Enabled && sw.ElapsedMilliseconds < 10000)
                    {
                        Thread.Sleep(25);
                        Application.DoEvents();
                    }
                    Assert.True(retryBtn.Enabled, $"Backup timed out, status='{statusLbl.Text}'");
                    Assert.True(File.Exists(Path.Combine(backupDir, "thumbcache_256.db")), $"Backup failed, status='{statusLbl.Text}'");

                    // 3. Remove explorer DB and click Restore cache button
                    File.Delete(explorerDbPath);
                    restoreBtn.PerformClick();
                    sw.Restart();
                    while (!retryBtn.Enabled && sw.ElapsedMilliseconds < 10000)
                    {
                        Thread.Sleep(25);
                        Application.DoEvents();
                    }
                    Assert.True(retryBtn.Enabled, $"Restore timed out, status='{statusLbl.Text}'");
                    Assert.True(File.Exists(explorerDbPath), $"Expected restored explorer DB at '{explorerDbPath}', status='{statusLbl.Text}', retryEnabled={retryBtn.Enabled}");

                    // 4. Retry when WebView2 runtime becomes available sets RetrySucceeded / DialogResult.Retry and closes
                    webViewAvailable = true;
                    retryBtn.PerformClick();
                    Application.DoEvents();
                    retrySuccessFlag = dialog.RetrySucceeded;
                    retrySuccessResult = dialog.DialogResult;
                });

                Assert.False(retryFailureFlag);
                Assert.True(retrySuccessFlag);
                Assert.Equal(DialogResult.Retry, retrySuccessResult);
            }
            finally
            {
                CacheInventory.ExplorerCacheDirectoryOverride = originalExplorerOverride;
                Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Settings.Default.Save();
            }
        }

        [Fact]
        public void WindowsOptimizer_RegressionSuite_IndividualTweaksAndSettingsPersistenceRoundTrip()
        {
            string regRoot = @"Software\WinThumbsPreloader_UnitTests\E2E_" + Guid.NewGuid().ToString("N");
            var originalProfile = WindowsOptimizer.OptimizationProfile.LoadFromSettings();

            try
            {
                bool silentTaskDisabled = false;
                var scope = WindowsOptimizer.RegistryHiveScope.CreateIsolatedForTesting(
                    Microsoft.Win32.Registry.CurrentUser,
                    regRoot,
                    simulateMachineWritable: true,
                    querySilentCleanupDisabled: () => silentTaskDisabled,
                    setSilentCleanupDisabled: disable =>
                    {
                        silentTaskDisabled = disable;
                        return true;
                    });

                // 1. Settings persistence round-trip
                var customProfile = new WindowsOptimizer.OptimizationProfile
                {
                    EnforceOnStartup = true,
                    PreventThumbCacheCleanup = true,
                    ClearDiskCleanupFlags = true,
                    DisableSilentCleanupTask = false,
                    DisableNetworkThumbsDb = true,
                    ForceThumbnailPreviews = true,
                    DisableFolderTypeDiscovery = true,
                    ExpandBagMruSize = true,
                    ExpandIconCache = true,
                    IconCacheSizeKb = 16384
                };
                customProfile.SaveToSettings();
                var loadedProfile = WindowsOptimizer.OptimizationProfile.LoadFromSettings();

                Assert.Equal(customProfile.EnforceOnStartup, loadedProfile.EnforceOnStartup);
                Assert.Equal(customProfile.PreventThumbCacheCleanup, loadedProfile.PreventThumbCacheCleanup);
                Assert.Equal(customProfile.ClearDiskCleanupFlags, loadedProfile.ClearDiskCleanupFlags);
                Assert.Equal(customProfile.DisableSilentCleanupTask, loadedProfile.DisableSilentCleanupTask);
                Assert.Equal(customProfile.DisableNetworkThumbsDb, loadedProfile.DisableNetworkThumbsDb);
                Assert.Equal(customProfile.ForceThumbnailPreviews, loadedProfile.ForceThumbnailPreviews);
                Assert.Equal(customProfile.DisableFolderTypeDiscovery, loadedProfile.DisableFolderTypeDiscovery);
                Assert.Equal(customProfile.ExpandBagMruSize, loadedProfile.ExpandBagMruSize);
                Assert.Equal(customProfile.ExpandIconCache, loadedProfile.ExpandIconCache);
                Assert.Equal(16384, loadedProfile.IconCacheSizeKb);

                // 2. Startup enforcement hook test
                WindowsOptimizer.EnsureStartupOptimizations(scope);
                var stateAfterStartup = WindowsOptimizer.InspectSystemState(scope);
                Assert.Equal(WindowsOptimizer.OptimizationState.Optimized, stateAfterStartup.PreventThumbCacheCleanup);
                Assert.Equal(WindowsOptimizer.OptimizationState.Optimized, stateAfterStartup.DisableFolderTypeDiscovery);
                Assert.Equal(WindowsOptimizer.OptimizationState.Optimized, stateAfterStartup.ExpandBagMruSize);
                Assert.Equal(16384, stateAfterStartup.CurrentIconCacheSizeKb);

                // 3. Verify all 3 BagMRU Shell keys received 20000
                string[] bagKeys =
                [
                    @"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell",
                    @"Software\Microsoft\Windows\Shell",
                    @"Software\Microsoft\Windows\ShellNoRoam"
                ];
                foreach (string k in bagKeys)
                {
                    using var key = scope.OpenUserKey(k, writable: false);
                    Assert.NotNull(key);
                    Assert.Equal(20000, key!.GetValue("BagMRU Size"));
                }
            }
            finally
            {
                originalProfile.SaveToSettings();
                try
                {
                    Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(regRoot, throwOnMissingSubKey: false);
                }
                catch { }
            }
        }

        [Fact]
        [Trait("Category", "LiveHostCacheSpike")]
        public void EndToEndExecutableCli_SilentRecursiveMultithreadedPreload_ExitsZeroAndPreloadsRealMedia()
        {
            // Arrange: Create real sample media files (.bmp, .png, .jpg) in nested directories
            string nestedDir = Path.Combine(_tempDir, "SubAlbum_2026");
            Directory.CreateDirectory(nestedDir);

            string bmpPath = Path.Combine(_tempDir, "e2e_photo1.bmp");
            string pngPath = Path.Combine(nestedDir, "e2e_photo2.png");
            string jpgPath = Path.Combine(nestedDir, "e2e_photo3.jpg");

            using (var bmp = new Bitmap(128, 128))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.DarkSlateBlue);
                    g.FillEllipse(Brushes.Gold, 16, 16, 96, 96);
                }
                bmp.Save(bmpPath, ImageFormat.Bmp);
                bmp.Save(pngPath, ImageFormat.Png);
                bmp.Save(jpgPath, ImageFormat.Jpeg);
            }

            string exePath = typeof(Program).Assembly.Location;
            if (exePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string candidateExe = Path.ChangeExtension(exePath, ".exe");
                if (File.Exists(candidateExe))
                    exePath = candidateExe;
            }
            Assert.True(File.Exists(exePath), $"Executable not found at {exePath}");

            // Ensure Admin auto-restart is false during non-interactive CLI E2E test
            bool prevAdmin = Settings.Default.Admin;
            Settings.Default.Admin = false;
            Settings.Default.Save();

            Process? proc = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-r");
                psi.ArgumentList.Add("-s");
                psi.ArgumentList.Add("-m:2");
                psi.ArgumentList.Add(_tempDir);

                proc = Process.Start(psi);
                Assert.NotNull(proc);
                bool exited = proc!.WaitForExit(20000);

                Assert.True(exited, "WinThumbsPreloader.exe E2E CLI process did not exit within 20 seconds.");
                Assert.Equal(0, proc.ExitCode);
            }
            finally
            {
                if (proc != null)
                {
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                            proc.WaitForExit(3000);
                        }
                    }
                    catch { }
                    try { proc.Dispose(); } catch { }
                }

                Settings.Default.Admin = prevAdmin;
                Settings.Default.Save();
            }
        }
    }
}
