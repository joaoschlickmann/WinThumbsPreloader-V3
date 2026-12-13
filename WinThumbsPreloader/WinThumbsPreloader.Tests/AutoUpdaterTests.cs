using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class AutoUpdaterTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly List<string> _createdJunctions = new();

        public AutoUpdaterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_AutoUpdaterTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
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
            catch
            {
            }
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
            proc!.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
            _createdJunctions.Add(junctionPath);
        }

        private static byte[] CreateValidMockPePayload(int size = 2048)
        {
            byte[] payload = new byte[size];
            payload[0] = (byte)'M';
            payload[1] = (byte)'Z';
            BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0x3C, 4), 0x80);
            payload[0x80] = (byte)'P';
            payload[0x81] = (byte)'E';
            payload[0x82] = 0;
            payload[0x83] = 0;
            return payload;
        }

        [Fact]
        public void ParseReleasesJson_WhenSameVersion_ReturnsUpdated()
        {
            string json = """
            [
              {
                "tag_name": "v3.0.0",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/tag/v3.0.0",
                "assets": [
                  {
                    "name": "WinThumbsPreloader-3.0.0-setup.exe",
                    "size": 4500000,
                    "browser_download_url": "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.0.0/WinThumbsPreloader-3.0.0-setup.exe"
                  }
                ]
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(json, "3.0.0");

            Assert.Equal(UpdateState.Updated, result.State);
            Assert.False(result.IsUpdateAvailable);
            Assert.Equal("3.0.0", result.LatestVersion);
            Assert.True(result.HasInstallerAsset);
        }

        [Fact]
        public void ParseReleasesJson_WhenNewerVersionAvailable_ExtractsInstallerAssetAndDigest()
        {
            string expectedHash = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
            string json = $$"""
            [
              {
                "tag_name": "v3.1.0",
                "draft": false,
                "prerelease": false,
                "html_url": "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/tag/v3.1.0",
                "assets": [
                  {
                    "name": "WinThumbsPreloader-3.1.0-portable.zip",
                    "size": 1200000,
                    "browser_download_url": "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-portable.zip"
                  },
                  {
                    "name": "WinThumbsPreloader-3.1.0-setup.exe",
                    "size": 4812345,
                    "digest": "sha256:{{expectedHash}}",
                    "browser_download_url": "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe"
                  }
                ]
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(json, "3.0.0");

            Assert.Equal(UpdateState.UpdateAvailable, result.State);
            Assert.True(result.IsUpdateAvailable);
            Assert.Equal("3.1.0", result.LatestVersion);
            Assert.Equal("WinThumbsPreloader-3.1.0-setup.exe", result.InstallerFileName);
            Assert.Equal(4812345, result.InstallerSize);
            Assert.Equal(expectedHash, result.InstallerSha256);
            Assert.Equal(
                "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe",
                result.InstallerDownloadUrl);
        }

        [Fact]
        public void ParseReleasesJson_SkipsDraftReleases()
        {
            string json = """
            [
              {
                "tag_name": "v3.2.0",
                "draft": true,
                "prerelease": false
              },
              {
                "tag_name": "v3.0.0",
                "draft": false,
                "prerelease": false
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(json, "3.0.0");

            Assert.Equal(UpdateState.Updated, result.State);
            Assert.Equal("3.0.0", result.LatestVersion);
        }

        [Fact]
        public void ParseReleasesJson_WhenCurrentIsBetaAndLatestIsSameStable_ReturnsUpdateAvailable()
        {
            string json = """
            [
              {
                "tag_name": "v3.0.0",
                "draft": false,
                "prerelease": false
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(json, "3.0.0-beta2");

            Assert.Equal(UpdateState.UpdateAvailable, result.State);
            Assert.Equal("3.0.0", result.LatestVersion);
        }

        [Fact]
        public void ParseReleasesJson_WhenNewerBetaAvailable_ReturnsBetaAvailable()
        {
            string json = """
            [
              {
                "tag_name": "v3.1.0-beta2",
                "draft": false,
                "prerelease": true
              }
            ]
            """;

            var resultFromBeta1 = AutoUpdater.ParseReleasesJson(json, "3.1.0-beta1");
            Assert.Equal(UpdateState.BetaAvailable, resultFromBeta1.State);

            var resultFromStable300 = AutoUpdater.ParseReleasesJson(json, "3.0.0");
            Assert.Equal(UpdateState.BetaAvailable, resultFromStable300.State);
        }

        [Fact]
        public void ParseReleasesJson_WithInvalidJson_ReturnsError()
        {
            var result = AutoUpdater.ParseReleasesJson("{ invalid json", "3.0.0");
            Assert.Equal(UpdateState.Error, result.State);
        }

        [Fact]
        public void Security_RejectsUntrustedDownloadUrlsAndReleasePageUrls()
        {
            Assert.True(AutoUpdater.IsTrustedGitHubDownloadUrl(
                "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe",
                allowCdnRedirectHost: false));
            Assert.True(AutoUpdater.IsTrustedGitHubDownloadUrl(
                "https://objects.githubusercontent.com/github-production-release-asset-123/WinThumbsPreloader-3.1.0-setup.exe"));
            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl(
                "https://objects.githubusercontent.com/github-production-release-asset-123/WinThumbsPreloader-3.1.0-setup.exe",
                allowCdnRedirectHost: false));

            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl("http://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/setup.exe"));
            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl("https://evil.example.com/WinThumbsPreloader-3.1.0-setup.exe"));
            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl("https://github.com/otheruser/WinThumbsPreloader-V3/releases/download/v3.1.0/setup.exe"));
            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl("https://user:pass@github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/setup.exe"));
            Assert.False(AutoUpdater.IsTrustedGitHubDownloadUrl("https://github.com:8443/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/setup.exe"));

            string jsonWithUntrustedUrls = """
            [
              {
                "tag_name": "v3.1.0",
                "draft": false,
                "prerelease": false,
                "html_url": "https://phishing.example.com/fake-release",
                "assets": [
                  {
                    "name": "WinThumbsPreloader-3.1.0-setup.exe",
                    "size": 4500000,
                    "browser_download_url": "https://malware.example.com/WinThumbsPreloader-3.1.0-setup.exe"
                  }
                ]
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(jsonWithUntrustedUrls, "3.0.0");
            Assert.Equal(AutoUpdater.ReleasesWebUrl, result.ReleasePageUrl);
            Assert.False(result.HasInstallerAsset);
        }

        [Fact]
        public void Security_SanitizeInstallerFileName_BlocksTraversalAndSpecialChars()
        {
            Assert.Equal("WinThumbsPreloader-3.0.0-setup.exe", AutoUpdater.SanitizeInstallerFileName("WinThumbsPreloader-3.0.0-setup.exe"));
            Assert.Empty(AutoUpdater.SanitizeInstallerFileName(@"..\..\evil-setup.exe"));
            Assert.Empty(AutoUpdater.SanitizeInstallerFileName("../evil-setup.exe"));
            Assert.Empty(AutoUpdater.SanitizeInstallerFileName("setup&calc.exe"));
            Assert.Empty(AutoUpdater.SanitizeInstallerFileName("payload.bat"));
        }

        [Fact]
        public void ValidateDownloadedExecutable_VerifiesPeHeaderSizeAndSha256()
        {
            string validExe = Path.Combine(_tempDir, "valid-setup.exe");
            byte[] payload = CreateValidMockPePayload(2048);
            File.WriteAllBytes(validExe, payload);

            string actualSha256 = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string wrongSha256 = new string('0', 64);

            AutoUpdater.ValidateDownloadedExecutable(validExe, expectedSize: 2048, expectedSha256: actualSha256, requireSha256: true);

            Assert.Throws<InvalidDataException>(() =>
                AutoUpdater.ValidateDownloadedExecutable(validExe, expectedSize: 2048, expectedSha256: null));

            Assert.Throws<InvalidDataException>(() =>
                AutoUpdater.ValidateDownloadedExecutable(validExe, expectedSize: 2048, expectedSha256: wrongSha256));

            Assert.Throws<InvalidDataException>(() =>
                AutoUpdater.ValidateDownloadedExecutable(validExe, expectedSize: 9999, expectedSha256: actualSha256));

            string htmlErrorFile = Path.Combine(_tempDir, "error-setup.exe");
            byte[] htmlBytes = new byte[2048];
            htmlBytes[0] = (byte)'<';
            htmlBytes[1] = (byte)'!';
            File.WriteAllBytes(htmlErrorFile, htmlBytes);
            string htmlSha256 = Convert.ToHexString(SHA256.HashData(htmlBytes)).ToLowerInvariant();

            Assert.Throws<InvalidDataException>(() =>
                AutoUpdater.ValidateDownloadedExecutable(htmlErrorFile, expectedSha256: htmlSha256));
        }

        [Fact]
        public void ValidateDownloadedExecutable_RejectsZeroAndOutOfBoundsPeOffsets_AndJunctionPaths()
        {
            foreach (int badOffset in new[] { 0, 32, -4, 2046 })
            {
                string badPePath = Path.Combine(_tempDir, $"bad_pe_{badOffset}.exe");
                byte[] badPayload = new byte[2048];
                badPayload[0] = (byte)'M';
                badPayload[1] = (byte)'Z';
                BinaryPrimitives.WriteInt32LittleEndian(badPayload.AsSpan(0x3C, 4), badOffset);
                File.WriteAllBytes(badPePath, badPayload);
                string sha = Convert.ToHexString(SHA256.HashData(badPayload)).ToLowerInvariant();

                Assert.Throws<InvalidDataException>(() =>
                    AutoUpdater.ValidateDownloadedExecutable(badPePath, expectedSize: 2048, expectedSha256: sha));
            }

            string victimDir = Path.Combine(_tempDir, "VictimExeDir");
            Directory.CreateDirectory(victimDir);
            byte[] validBytes = CreateValidMockPePayload(2048);
            File.WriteAllBytes(Path.Combine(victimDir, "setup.exe"), validBytes);
            string validSha = Convert.ToHexString(SHA256.HashData(validBytes)).ToLowerInvariant();

            string junctionDir = Path.Combine(_tempDir, "JunctionExeDir");
            CreateNtfsJunction(junctionDir, victimDir);

            Assert.ThrowsAny<IOException>(() =>
                AutoUpdater.ValidateDownloadedExecutable(
                    Path.Combine(junctionDir, "setup.exe"),
                    expectedSize: 2048,
                    expectedSha256: validSha));
        }

        [Fact]
        public void ParseReleasesJson_OversizedBetaNumber_DoesNotThrowOverflowException()
        {
            string json = """
            [
              {
                "tag_name": "v9.0.0-beta99999999999999999999",
                "draft": false,
                "prerelease": true
              }
            ]
            """;

            var result = AutoUpdater.ParseReleasesJson(json, "3.0.0-beta1");
            Assert.NotNull(result);
        }

        private sealed class StubRedirectHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
            public List<Uri> RequestedUris { get; } = new();

            public StubRedirectHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder)
            {
                _responder = responder;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                RequestedUris.Add(request.RequestUri!);
                return Task.FromResult(_responder(request, RequestedUris.Count));
            }
        }

        [Fact]
        public async Task SendWithValidatedRedirectsAsync_BlocksUntrustedOrHttpRedirectBeforeConnecting_AndFollowsTrustedCdn()
        {
            var initialUri = new Uri("https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe");

            // 1. Untrusted external host redirect must be blocked before connecting to second hop
            var evilHandler = new StubRedirectHandler((_, _) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                r.Headers.Location = new Uri("https://evil.example.com/payload.exe");
                return r;
            });
            using (var client = new HttpClient(evilHandler))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    AutoUpdater.SendWithValidatedRedirectsAsync(
                        client,
                        initialUri,
                        uri => AutoUpdater.IsTrustedGitHubDownloadUrl(uri.AbsoluteUri, allowCdnRedirectHost: true)));
                Assert.Single(evilHandler.RequestedUris);
            }

            // 2. Downgrade to plain http:// must be blocked before connecting
            var httpDowngradeHandler = new StubRedirectHandler((_, _) =>
            {
                var r = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
                r.Headers.Location = new Uri("http://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe");
                return r;
            });
            using (var client = new HttpClient(httpDowngradeHandler))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    AutoUpdater.SendWithValidatedRedirectsAsync(
                        client,
                        initialUri,
                        uri => AutoUpdater.IsTrustedGitHubDownloadUrl(uri.AbsoluteUri, allowCdnRedirectHost: true)));
                Assert.Single(httpDowngradeHandler.RequestedUris);
            }

            // 3. Trusted GitHub CDN redirect succeeds
            var trustedHandler = new StubRedirectHandler((_, hop) =>
            {
                if (hop == 1)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Redirect);
                    r.Headers.Location = new Uri("https://objects.githubusercontent.com/github-production-release-asset-123/setup.exe");
                    return r;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4])
                };
            });
            using (var client = new HttpClient(trustedHandler))
            {
                using var response = await AutoUpdater.SendWithValidatedRedirectsAsync(
                    client,
                    initialUri,
                    uri => AutoUpdater.IsTrustedGitHubDownloadUrl(uri.AbsoluteUri, allowCdnRedirectHost: true));
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(2, trustedHandler.RequestedUris.Count);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task DownloadInstallerAsync_AbuseCases_FailsClosedOnMissingSha256OrDirectCdnUrl()
        {
            var missingShaResult = new UpdateCheckResult
            {
                State = UpdateState.UpdateAvailable,
                LatestVersion = "3.1.0",
                InstallerFileName = "WinThumbsPreloader-3.1.0-setup.exe",
                InstallerDownloadUrl = "https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases/download/v3.1.0/WinThumbsPreloader-3.1.0-setup.exe",
                InstallerSha256 = string.Empty
            };

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                AutoUpdater.DownloadInstallerAsync(missingShaResult));

            var directCdnUrlResult = new UpdateCheckResult
            {
                State = UpdateState.UpdateAvailable,
                LatestVersion = "3.1.0",
                InstallerFileName = "WinThumbsPreloader-3.1.0-setup.exe",
                InstallerDownloadUrl = "https://objects.githubusercontent.com/github-production-release-asset-123/WinThumbsPreloader-3.1.0-setup.exe",
                InstallerSha256 = new string('a', 64)
            };

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                AutoUpdater.DownloadInstallerAsync(directCdnUrlResult));
        }

        [Fact]
        public void PostUpdateLaunchMarker_PreservesMinimizedAndNormalStateAndExpires()
        {
            string markerPath = Path.Combine(_tempDir, ".post_update_launch");

            AutoUpdater.WritePostUpdateLaunchMarker(restartMinimized: true, markerFilePath: markerPath);
            Assert.True(File.Exists(markerPath));
            Assert.True(AutoUpdater.ConsumePostUpdateLaunchMinimized(markerFilePath: markerPath));
            Assert.False(File.Exists(markerPath));

            AutoUpdater.WritePostUpdateLaunchMarker(restartMinimized: false, markerFilePath: markerPath);
            Assert.True(File.Exists(markerPath));
            Assert.False(AutoUpdater.ConsumePostUpdateLaunchMinimized(markerFilePath: markerPath));
            Assert.False(File.Exists(markerPath));

            AutoUpdater.WritePostUpdateLaunchMarker(restartMinimized: true, markerFilePath: markerPath);
            DateTime expiredFuture = DateTime.UtcNow.AddMinutes(15);
            Assert.False(AutoUpdater.ConsumePostUpdateLaunchMinimized(markerFilePath: markerPath, nowUtc: expiredFuture));
            Assert.False(File.Exists(markerPath));
        }

        [Fact]
        public void SettingsMigration_RestoresSettingsFromPriorVersionsInAscendingOrder()
        {
            string appConfigRoot = Path.Combine(_tempDir, "WinThumbsPreloader");
            string hashDir = Path.Combine(appConfigRoot, "WinThumbsPreloader_Url_test123");
            string v300Dir = Path.Combine(hashDir, "3.0.0.0");
            string v310Dir = Path.Combine(hashDir, "3.1.0.0");
            string v311Dir = Path.Combine(hashDir, "3.1.1.0");
            Directory.CreateDirectory(v300Dir);
            Directory.CreateDirectory(v310Dir);
            Directory.CreateDirectory(v311Dir);

            File.WriteAllText(Path.Combine(v300Dir, "user.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
                <userSettings>
                    <WinThumbsPreloader.Properties.Settings>
                        <setting name="ThreadCount" serializeAs="String">
                            <value>4</value>
                        </setting>
                        <setting name="AutoBackupThumbs" serializeAs="String">
                            <value>False</value>
                        </setting>
                    </WinThumbsPreloader.Properties.Settings>
                </userSettings>
            </configuration>
            """);

            File.WriteAllText(Path.Combine(v310Dir, "user.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
                <userSettings>
                    <WinThumbsPreloader.Properties.Settings>
                        <setting name="ThreadCount" serializeAs="String">
                            <value>8</value>
                        </setting>
                        <setting name="AutoBackupThumbs" serializeAs="String">
                            <value>True</value>
                        </setting>
                        <setting name="AutoRestoreThumbs" serializeAs="String">
                            <value>True</value>
                        </setting>
                        <setting name="BackupCacheFolderPath" serializeAs="String">
                            <value>C:\TestBackupFolder</value>
                        </setting>
                        <setting name="LoggingFrequency" serializeAs="String">
                            <value>4</value>
                        </setting>
                    </WinThumbsPreloader.Properties.Settings>
                </userSettings>
            </configuration>
            """);

            // Version equal to currentAssemblyVersion (3.1.1.0) must not override prior version migration
            File.WriteAllText(Path.Combine(v311Dir, "user.config"), """
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
                <userSettings>
                    <WinThumbsPreloader.Properties.Settings>
                        <setting name="ThreadCount" serializeAs="String">
                            <value>0</value>
                        </setting>
                        <setting name="LoggingFrequency" serializeAs="String">
                            <value>0</value>
                        </setting>
                    </WinThumbsPreloader.Properties.Settings>
                </userSettings>
            </configuration>
            """);

            var settingsInstance = new WinThumbsPreloader.Properties.Settings();
            int migratedCount = settingsInstance.MigrateFromPreviousUserConfigs(appConfigRoot, new Version(3, 1, 1, 0));

            Assert.True(migratedCount >= 5);
            Assert.Equal(8, settingsInstance.ThreadCount);
            Assert.True(settingsInstance.AutoBackupThumbs);
            Assert.True(settingsInstance.AutoRestoreThumbs);
            Assert.Equal(@"C:\TestBackupFolder", settingsInstance.BackupCacheFolderPath);
            Assert.Equal(4, settingsInstance.LoggingFrequency);
        }

        [Fact]
        public void MainShellForm_WhenClosedByUser_CancelsCloseAndHidesToTray()
        {
            Exception? threadException = null;
            var thread = new Thread(() =>
            {
                try
                {
                    using var trayHost = new TrayHostController(new CacheService(), new UpdateService(), _ => { });
                    using var form = new MainShellForm(
                        trayHost,
                        "overview",
                        explicitUserDataFolderOverride: Path.Combine(_tempDir, "wv2_udf"));

                    _ = form.Handle;
                    form.Show();
                    Assert.True(form.Visible);

                    // Closing MainShellForm without Shift/explicit exit should cancel FormClosing and hide to tray
                    form.Close();

                    Assert.False(form.IsDisposed);
                    Assert.False(form.ShowInTaskbar);
                    Assert.False(form.Visible);
                    Assert.True(trayHost.IsTrayIconVisible);

                    // Restoring from tray brings the form back to Normal visible state and hides tray icon
                    form.ShowFromTray();
                    Assert.Equal(System.Windows.Forms.FormWindowState.Normal, form.WindowState);
                    Assert.True(form.ShowInTaskbar);
                    Assert.True(form.Visible);
                    Assert.False(trayHost.IsTrayIconVisible);
                }
                catch (Exception ex)
                {
                    threadException = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (threadException != null)
                throw threadException;
        }
    }
}
