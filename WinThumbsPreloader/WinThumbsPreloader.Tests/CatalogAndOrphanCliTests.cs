using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using WinThumbsPreloader.Properties;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class CatalogAndOrphanCliTests : IDisposable
    {
        private readonly string _tempDir;

        public CatalogAndOrphanCliTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_CliTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        [Fact]
        public void RunCatalogAndOrphanCli_NullOrNonCliOptions_ReturnsExitCodeOne()
        {
            Assert.Equal(1, Program.RunCatalogAndOrphanCli(null!));
            Assert.Equal(1, Program.RunCatalogAndOrphanCli(new Options([])));
            Assert.Equal(1, Program.RunCatalogAndOrphanCli(new Options([_tempDir])));
        }

        [Fact]
        public void RunCatalogAndOrphanCli_InvalidPathAndUnknownFlags_FailClosedWithoutInvokingServices()
        {
            bool catalogCalled = false;
            bool analyzeCalled = false;
            bool cleanCalled = false;

            Task<CatalogIndexResult> StubCatalog(IReadOnlyList<string> _)
            {
                catalogCalled = true;
                return Task.FromResult(new CatalogIndexResult { Ok = true });
            }

            Task<OrphanAnalysisReport> StubAnalyze()
            {
                analyzeCalled = true;
                return Task.FromResult(new OrphanAnalysisReport { Valid = true });
            }

            Task<OrphanCleanResult> StubClean(OrphanCleanOptions _)
            {
                cleanCalled = true;
                return Task.FromResult(new OrphanCleanResult { Ok = true });
            }

            string missingPath = Path.Combine(_tempDir, "NonExistentRoot");

            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", missingPath]),
                StubCatalog,
                StubAnalyze,
                StubClean));

            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", "-unknown-flag"]),
                StubCatalog,
                StubAnalyze,
                StubClean));

            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-unknown-flag"]),
                StubCatalog,
                StubAnalyze,
                StubClean));

            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", missingPath]),
                StubCatalog,
                StubAnalyze,
                StubClean));

            // Passing a directory path to -clean-orphans without -catalog must fail closed
            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", _tempDir]),
                StubCatalog,
                StubAnalyze,
                StubClean));

            Assert.False(catalogCalled);
            Assert.False(analyzeCalled);
            Assert.False(cleanCalled);
        }

        [Fact]
        public void RunCatalogAndOrphanCli_CatalogPaths_ForwardExplicitOrDefaultRootsAndPropagateFailures()
        {
            IReadOnlyList<string>? capturedRoots = new[] { "sentinel" };

            int defaultExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", "-s"]),
                catalogAsync: roots =>
                {
                    capturedRoots = roots;
                    return Task.FromResult(new CatalogIndexResult { Ok = true, ItemsScanned = 5, ItemsCataloged = 5 });
                });
            Assert.Equal(0, defaultExit);
            Assert.Null(capturedRoots);

            int explicitExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", _tempDir, "-s"]),
                catalogAsync: roots =>
                {
                    capturedRoots = roots;
                    return Task.FromResult(new CatalogIndexResult { Ok = true, ItemsScanned = 1, ItemsCataloged = 1 });
                });
            Assert.Equal(0, explicitExit);
            Assert.NotNull(capturedRoots);
            Assert.Equal(Path.GetFullPath(_tempDir), Assert.Single(capturedRoots!));

            int failedResultExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", _tempDir]),
                catalogAsync: _ => Task.FromResult(new CatalogIndexResult { Ok = false, FailureReason = "Disk offline" }));
            Assert.Equal(1, failedResultExit);

            int exceptionExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", _tempDir]),
                catalogAsync: _ => throw new InvalidOperationException("Simulated catalog failure"));
            Assert.Equal(1, exceptionExit);
        }

        [Fact]
        public void RunCatalogAndOrphanCli_CleanOrphansDryRun_IsStrictlyNonDestructiveAndChecksValidity()
        {
            bool cleanInvoked = false;
            bool analyzeInvoked = false;

            int validExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-dry-run", "-s"]),
                analyzeOrphansAsync: () =>
                {
                    analyzeInvoked = true;
                    return Task.FromResult(new OrphanAnalysisReport { Valid = true, ConfirmedOrphanCount = 3 });
                },
                cleanOrphansAsync: _ =>
                {
                    cleanInvoked = true;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });

            Assert.Equal(0, validExit);
            Assert.True(analyzeInvoked);
            Assert.False(cleanInvoked);

            int invalidReportExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-dry-run"]),
                analyzeOrphansAsync: () => Task.FromResult(new OrphanAnalysisReport { Valid = false, FailureReason = "Corrupt idx" }),
                cleanOrphansAsync: _ =>
                {
                    cleanInvoked = true;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });
            Assert.Equal(1, invalidReportExit);
            Assert.False(cleanInvoked);

            int analyzeExceptionExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-dry-run"]),
                analyzeOrphansAsync: () => throw new IOException("Read error"),
                cleanOrphansAsync: _ =>
                {
                    cleanInvoked = true;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });
            Assert.Equal(1, analyzeExceptionExit);
            Assert.False(cleanInvoked);
        }

        [Fact]
        public void RunCatalogAndOrphanCli_CleanOrphansFlags_RespectModeSyncBackupAndFailClosedLegacyRule()
        {
            OrphanCleanOptions? capturedOptions = null;

            // Default: Compact mode, SyncBackupAfterClean = true, IncludeUnattributedLegacy = false
            int compactExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-s"]),
                cleanOrphansAsync: opts =>
                {
                    capturedOptions = opts;
                    return Task.FromResult(new OrphanCleanResult { Ok = true, RemovedEntriesCount = 2 });
                });

            Assert.Equal(0, compactExit);
            Assert.NotNull(capturedOptions);
            Assert.Equal(OrphanCleanupMode.Compact, capturedOptions!.Mode);
            Assert.True(capturedOptions.SyncBackupAfterClean);
            Assert.False(capturedOptions.IncludeUnattributedLegacy);

            // LogicalOnly + NoSyncBackup
            int logicalExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-logical-only", "-no-sync-backup", "-s"]),
                cleanOrphansAsync: opts =>
                {
                    capturedOptions = opts;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });

            Assert.Equal(0, logicalExit);
            Assert.Equal(OrphanCleanupMode.LogicalOnly, capturedOptions!.Mode);
            Assert.False(capturedOptions.SyncBackupAfterClean);
            Assert.False(capturedOptions.IncludeUnattributedLegacy);

            // Last mode flag wins (-logical-only then -compact)
            int compactOverrideExit = Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans", "-logical-only", "-compact"]),
                cleanOrphansAsync: opts =>
                {
                    capturedOptions = opts;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });
            Assert.Equal(0, compactOverrideExit);
            Assert.Equal(OrphanCleanupMode.Compact, capturedOptions!.Mode);

            // Failure and exception return exit code 1
            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans"]),
                cleanOrphansAsync: _ => Task.FromResult(new OrphanCleanResult { Ok = false, FailureReason = "Lock held" })));

            Assert.Equal(1, Program.RunCatalogAndOrphanCli(
                new Options(["-clean-orphans"]),
                cleanOrphansAsync: _ => throw new UnauthorizedAccessException("Denied")));
        }

        [Fact]
        public void RunCatalogAndOrphanCli_CombinedCatalogAndClean_AbortsCleanWhenCatalogFails()
        {
            bool cleanInvoked = false;

            int failedCatalogExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", _tempDir, "-clean-orphans", "-s"]),
                catalogAsync: _ => Task.FromResult(new CatalogIndexResult { Ok = false, FailureReason = "Canceled" }),
                cleanOrphansAsync: _ =>
                {
                    cleanInvoked = true;
                    return Task.FromResult(new OrphanCleanResult { Ok = true });
                });

            Assert.Equal(1, failedCatalogExit);
            Assert.False(cleanInvoked);

            bool catalogInvoked = false;
            int bothSucceededExit = Program.RunCatalogAndOrphanCli(
                new Options(["-catalog", _tempDir, "-clean-orphans", "-logical-only", "-no-sync-backup", "-s"]),
                catalogAsync: roots =>
                {
                    catalogInvoked = true;
                    Assert.Equal(Path.GetFullPath(_tempDir), Assert.Single(roots));
                    return Task.FromResult(new CatalogIndexResult { Ok = true, ItemsCataloged = 4 });
                },
                cleanOrphansAsync: opts =>
                {
                    cleanInvoked = true;
                    Assert.Equal(OrphanCleanupMode.LogicalOnly, opts.Mode);
                    Assert.False(opts.SyncBackupAfterClean);
                    Assert.False(opts.IncludeUnattributedLegacy);
                    return Task.FromResult(new OrphanCleanResult { Ok = true, RemovedEntriesCount = 1 });
                });

            Assert.Equal(0, bothSucceededExit);
            Assert.True(catalogInvoked);
            Assert.True(cleanInvoked);
        }

        [Fact]
        public void ExecutableCli_CatalogWithNonExistentPath_ExitsWithNonZeroCodeWithoutScanningDrives()
        {
            string exePath = typeof(Program).Assembly.Location;
            if (exePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                string candidateExe = Path.ChangeExtension(exePath, ".exe");
                if (File.Exists(candidateExe))
                    exePath = candidateExe;
            }
            Assert.True(File.Exists(exePath), $"Executable not found at {exePath}");

            string missingRoot = Path.Combine(_tempDir, "MissingCatalogRoot_" + Guid.NewGuid().ToString("N"));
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
                psi.ArgumentList.Add("-catalog");
                psi.ArgumentList.Add(missingRoot);

                proc = Process.Start(psi);
                Assert.NotNull(proc);
                bool exited = proc!.WaitForExit(15000);
                Assert.True(exited, "WinThumbsPreloader.exe -catalog <missing> did not exit within 15s.");
                Assert.Equal(1, proc.ExitCode);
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
