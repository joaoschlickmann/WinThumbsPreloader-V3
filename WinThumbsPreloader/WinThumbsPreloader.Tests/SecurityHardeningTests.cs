using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WinThumbsPreloader.Forms;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class SecurityHardeningTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly List<string> _createdJunctions = new();
        private readonly string? _originalScopeEnv;

        public SecurityHardeningTests()
        {
            _originalScopeEnv = Environment.GetEnvironmentVariable("WTP_SINGLE_INSTANCE_SCOPE");
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_SecHardening_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("WTP_SINGLE_INSTANCE_SCOPE", _originalScopeEnv);

            for (int i = _createdJunctions.Count - 1; i >= 0; i--)
            {
                string junction = _createdJunctions[i];
                try
                {
                    if (Directory.Exists(junction))
                        Directory.Delete(junction, recursive: false);
                }
                catch { }
            }

            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private static string FindRepoRoot()
        {
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "InnoSetup", "installer.iss")))
            {
                dir = dir.Parent;
            }

            Assert.NotNull(dir);
            return dir!.FullName;
        }

        [Fact]
        public void InnoSetupInstaller_ShutdownEventName_MatchesSingleInstanceCoordinatorDefaultScope()
        {
            string issPath = Path.Combine(FindRepoRoot(), "InnoSetup", "installer.iss");
            string issContent = File.ReadAllText(issPath);

            Match appNameMatch = Regex.Match(issContent, @"#define\s+MyAppName\s+""([^""]+)""");
            Match appIdMatch = Regex.Match(issContent, @"#define\s+MyAppId\s+""([^""]+)""");
            Assert.True(appNameMatch.Success, "Could not parse MyAppName from installer.iss");
            Assert.True(appIdMatch.Success, "Could not parse MyAppId from installer.iss");

            string appName = appNameMatch.Groups[1].Value;
            string appId = appIdMatch.Groups[1].Value.Replace("{{", "{");

            Match openEventMatch = Regex.Match(issContent, @"OpenEventW\s*\([^,]+,\s*[^,]+,\s*'([^']+)'\s*\)");
            Assert.True(openEventMatch.Success, "Could not find OpenEventW call in installer.iss");

            string resolvedIssEventName = openEventMatch.Groups[1].Value
                .Replace("{#MyAppName}", appName)
                .Replace("{#MyAppId}", appId);

            string expectedManagedEventName = $"Local\\{SingleInstanceCoordinator.DefaultScopeId}_Shutdown";
            Assert.Equal(expectedManagedEventName, resolvedIssEventName);
        }

        [Fact]
        public void InnoSetupInstaller_PrepareToInstall_NeverExecutesUserUninsOrDelTreesHkcuPaths_AndChecksReparsePoints()
        {
            string issPath = Path.Combine(FindRepoRoot(), "InnoSetup", "installer.iss");
            string issContent = File.ReadAllText(issPath);

            // Must never execute unins000.exe from user-writable or registry-derived candidate directories while elevated
            Assert.DoesNotContain("unins000.exe", issContent, StringComparison.OrdinalIgnoreCase);

            // Must never recursively DelTree paths read from HKCU Uninstall keys
            Assert.DoesNotContain("CheckAndRemoveUninstallLocation(HKCU", issContent, StringComparison.OrdinalIgnoreCase);

            // Must inspect FILE_ATTRIBUTE_REPARSE_POINT ($0400) via GetFileAttributesW before cleaning legacy per-user directory
            Assert.Contains("GetFileAttributesW", issContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$0400", issContent, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void InnoSetupInstaller_AppMutexAndSecurityRules_EnforceSafeShutdownAndNoElevatedUserAreaDeletion()
        {
            string issPath = Path.Combine(FindRepoRoot(), "InnoSetup", "installer.iss");
            string issContent = File.ReadAllText(issPath);

            Match appNameMatch = Regex.Match(issContent, @"#define\s+MyAppName\s+""([^""]+)""");
            Match appIdMatch = Regex.Match(issContent, @"#define\s+MyAppId\s+""([^""]+)""");
            Assert.True(appNameMatch.Success);
            Assert.True(appIdMatch.Success);

            string appName = appNameMatch.Groups[1].Value;
            string appId = appIdMatch.Groups[1].Value.Replace("{{", "{");

            Match appMutexMatch = Regex.Match(issContent, @"^AppMutex\s*=\s*(.+)$", RegexOptions.Multiline);
            Assert.True(appMutexMatch.Success, "Could not find AppMutex directive in installer.iss");
            string resolvedAppMutex = appMutexMatch.Groups[1].Value.Trim()
                .Replace("{#MyAppName}", appName)
                .Replace("{#MyAppId}", appId);
            Assert.Equal($"Local\\{SingleInstanceCoordinator.DefaultScopeId}_Mutex", resolvedAppMutex);

            // Never suppress Inno Setup user-area warnings or touch HKCU while elevated
            Assert.DoesNotContain("UsedUserAreasWarning", issContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(new Regex(@"^\s*Root:\s*""HKCU""", RegexOptions.Multiline | RegexOptions.IgnoreCase), issContent);

            // Graceful shutdown wait polls CheckForMutexes rather than blindly sleeping 600ms
            Assert.Contains("CheckForMutexes(", issContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Sleep(600);", issContent, StringComparison.OrdinalIgnoreCase);

            // Elevated alternate directory cleanup is strictly confined to machine-owned Program Files paths and avoids wildcard *
            Assert.Contains("IsUnderMachineProgramFiles", issContent, StringComparison.Ordinal);
            Assert.DoesNotContain("CleanupLegacyUserStartMenuFolder", issContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("AssetsDir) + '*'", issContent, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void SingleInstanceCoordinator_GetEffectiveScopeId_RejectsDotsOverlengthAndNamespaceInjection()
        {
            Environment.SetEnvironmentVariable("WTP_SINGLE_INSTANCE_SCOPE", null);

            Assert.Equal("WTP_Valid-Scope_01", SingleInstanceCoordinator.GetEffectiveScopeId("WTP_Valid-Scope_01"));

            // Reject namespace separators, path traversal, dots, spaces, and >80 char identifiers
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId(@"Global\EvilScope"));
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId(@"Local\Nested"));
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId("a..b"));
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId("scope.with.dots"));
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId(new string('A', 81)));

            Environment.SetEnvironmentVariable("WTP_SINGLE_INSTANCE_SCOPE", @"Global\InjectedEnv");
            Assert.Equal(SingleInstanceCoordinator.DefaultScopeId, SingleInstanceCoordinator.GetEffectiveScopeId());
        }

        [Fact]
        public void SingleInstanceCoordinator_UserAccessRights_FollowLeastPrivilegeWithoutChangePermissionsOrTakeOwnership()
        {
            string testScope = "WTP_AclCheck_" + Guid.NewGuid().ToString("N");
            using var coordinator = SingleInstanceCoordinator.TryAcquire(testScope);
            Assert.NotNull(coordinator);

            using Mutex existingMutex = Mutex.OpenExisting($"Local\\{testScope}_Mutex");
            MutexSecurity security = existingMutex.GetAccessControl();

            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new WindowsPrincipal(identity);
            bool isElevatedAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);

            if (!isElevatedAdmin && identity.User != null)
            {
                AuthorizationRuleCollection rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier));
                bool foundUserRule = false;
                foreach (MutexAccessRule rule in rules)
                {
                    if (rule.IdentityReference.Equals(identity.User) && rule.AccessControlType == AccessControlType.Allow)
                    {
                        foundUserRule = true;
                        Assert.Equal(MutexRights.Synchronize | MutexRights.Modify, rule.MutexRights);
                        Assert.Equal((MutexRights)0, rule.MutexRights & (MutexRights.ChangePermissions | MutexRights.TakeOwnership));
                    }
                }

                Assert.True(foundUserRule, "Expected explicit least-privilege MutexAccessRule for current user SID.");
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

        [Fact]
        public async Task DirectoryScanner_WithCyclicNtfsJunction_TerminatesWithoutInfiniteLoopInSequentialAndParallelModes()
        {
            string scanRoot = Path.Combine(_tempDir, "ScanRoot");
            string nestedDir = Path.Combine(scanRoot, "Nested");
            string externalTarget = Path.Combine(_tempDir, "ExternalMountTarget");
            Directory.CreateDirectory(nestedDir);
            Directory.CreateDirectory(externalTarget);

            File.WriteAllBytes(Path.Combine(scanRoot, "root_image.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);
            File.WriteAllBytes(Path.Combine(externalTarget, "mounted_image.png"), [0x89, 0x50, 0x4E, 0x47]);

            string cyclicJunction = Path.Combine(nestedDir, "LoopBackToRoot");
            string validMountJunction = Path.Combine(scanRoot, "MountedDriveFolder");
            CreateNtfsJunction(cyclicJunction, scanRoot);
            CreateNtfsJunction(validMountJunction, externalTarget);

            // 1. Sequential nested scan
            var seqScanner = new DirectoryScanner(scanRoot, includeNestedDirectories: true, multiThreaded: false, threadCount: 1);
            Task<ScannedItem[]> seqTask = Task.Run(() => seqScanner.GetScannedItems());
            Task completedSeq = await Task.WhenAny(seqTask, Task.Delay(TimeSpan.FromSeconds(4)));
            if (completedSeq != seqTask)
            {
                seqScanner.cancelled = true;
                await Task.WhenAny(seqTask, Task.Delay(TimeSpan.FromSeconds(2)));
                Assert.Fail("Sequential DirectoryScanner hung in an infinite loop on a cyclic NTFS junction.");
            }

            ScannedItem[] seqItems = await seqTask;
            Assert.Contains(seqItems, i => i.FullPath.EndsWith("root_image.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(seqItems, i => i.FullPath.EndsWith("mounted_image.png", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, seqItems.Count(i => i.FullPath.EndsWith("root_image.jpg", StringComparison.OrdinalIgnoreCase)));

            // 2. Parallel nested scan
            var parScanner = new DirectoryScanner(scanRoot, includeNestedDirectories: true, multiThreaded: true, threadCount: 4);
            Task<ScannedItem[]> parTask = Task.Run(() => parScanner.GetScannedItems());
            Task completedPar = await Task.WhenAny(parTask, Task.Delay(TimeSpan.FromSeconds(4)));
            if (completedPar != parTask)
            {
                parScanner.cancelled = true;
                await Task.WhenAny(parTask, Task.Delay(TimeSpan.FromSeconds(2)));
                Assert.Fail("Parallel DirectoryScanner hung in an infinite loop on a cyclic NTFS junction.");
            }

            ScannedItem[] parItems = await parTask;
            Assert.Contains(parItems, i => i.FullPath.EndsWith("root_image.jpg", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(parItems, i => i.FullPath.EndsWith("mounted_image.png", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(1, parItems.Count(i => i.FullPath.EndsWith("root_image.jpg", StringComparison.OrdinalIgnoreCase)));
        }

        [Fact]
        public void SanitizeThumbCacheDirectory_WhenIdxExceeds256MbCap_FailsClosedWithoutAllocatingBuffer()
        {
            string cacheDir = Path.Combine(_tempDir, "OversizedCache");
            Directory.CreateDirectory(cacheDir);
            string idxPath = Path.Combine(cacheDir, "thumbcache_idx.db");

            using (var fs = new FileStream(idxPath, FileMode.Create, FileAccess.Write))
            {
                byte[] header = new byte[256];
                header[4] = (byte)'I';
                header[5] = (byte)'M';
                header[6] = (byte)'M';
                header[7] = (byte)'M';
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), 1u);
                fs.Write(header);
                fs.SetLength(260L * 1024 * 1024); // 260 MB > 256 MB safety cap
            }

            long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            bool modified = ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(cacheDir);
            long allocatedDelta = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;

            Assert.False(modified);
            Assert.True(allocatedDelta < 16L * 1024 * 1024, $"Expected bounded memory usage (<16 MB), but allocated {allocatedDelta / (1024 * 1024)} MB.");
        }

        [Fact]
        public void AutoUpdater_PostUpdateMarker_RefusesJunctionDirectoryAndOversizedFile()
        {
            string victimDir = Path.Combine(_tempDir, "VictimMarkerDir");
            Directory.CreateDirectory(victimDir);
            string victimMarker = Path.Combine(victimDir, ".post_update_launch");
            File.WriteAllText(victimMarker, $"minimized|{DateTime.UtcNow.Ticks}", Encoding.UTF8);

            string junctionDir = Path.Combine(_tempDir, "JunctionMarkerDir");
            CreateNtfsJunction(junctionDir, victimDir);
            string markerThroughJunction = Path.Combine(junctionDir, ".post_update_launch");

            // Must refuse to read or delete through a reparse point directory
            Assert.False(AutoUpdater.ConsumePostUpdateLaunchMinimized(markerThroughJunction));
            Assert.True(File.Exists(victimMarker), "Marker inside junction target must not be deleted through reparse point.");

            AutoUpdater.DeletePostUpdateLaunchMarker(markerThroughJunction);
            Assert.True(File.Exists(victimMarker), "DeletePostUpdateLaunchMarker must not delete through reparse point.");

            // Oversized marker (> 4 KB) in a normal directory must be rejected safely
            string normalDir = Path.Combine(_tempDir, "NormalMarkerDir");
            Directory.CreateDirectory(normalDir);
            string oversizedMarker = Path.Combine(normalDir, ".post_update_launch");
            File.WriteAllText(oversizedMarker, $"minimized|{DateTime.UtcNow.Ticks}|" + new string('X', 8192), Encoding.UTF8);

            Assert.False(AutoUpdater.ConsumePostUpdateLaunchMinimized(oversizedMarker));
        }

        [Fact]
        public void CacheBackupEngineAndOptimizer_RefuseToWriteOrDeleteThroughNtfsJunction()
        {
            string victimTarget = Path.Combine(_tempDir, "VictimExplorerDir");
            Directory.CreateDirectory(victimTarget);

            string victimThumbDb = Path.Combine(victimTarget, "thumbcache_256.db");
            string victimIconDb = Path.Combine(victimTarget, "iconcache_32.db");
            File.WriteAllText(victimThumbDb, "ORIGINAL_THUMBCACHE");
            File.WriteAllText(victimIconDb, "ORIGINAL_ICONCACHE");

            string sourceDb = Path.Combine(_tempDir, "source_thumbcache_256.db");
            File.WriteAllText(sourceDb, "OVERWRITTEN_PAYLOAD");

            string junctionExplorer = Path.Combine(_tempDir, "JunctionExplorerDir");
            CreateNtfsJunction(junctionExplorer, victimTarget);

            // 1. WindowsOptimizer.ClearIconCacheFilesOnly must refuse to delete through a junction directory
            int deleted = WindowsOptimizer.ClearIconCacheFilesOnly(junctionExplorer, invokeIe4uinit: false);
            Assert.Equal(0, deleted);
            Assert.True(File.Exists(victimIconDb));

            // 2. CacheBackupEngine.CopyFileToDestinationSharedReadWrite must throw IOException rather than overwriting through a junction
            Assert.Throws<IOException>(() =>
                CacheBackupEngine.CopyFileToDestinationSharedReadWrite(sourceDb, Path.Combine(junctionExplorer, "thumbcache_256.db")));
            Assert.Equal("ORIGINAL_THUMBCACHE", File.ReadAllText(victimThumbDb));
        }

        [Fact]
        public void CacheBackupEngine_TryOpenCacheFolder_RefusesNtfsJunction()
        {
            string victimTarget = Path.Combine(_tempDir, "VictimOpenCacheDir");
            Directory.CreateDirectory(victimTarget);
            string junctionCacheDir = Path.Combine(_tempDir, "JunctionOpenCacheDir");
            CreateNtfsJunction(junctionCacheDir, victimTarget);

            string? originalOverride = Services.CacheInventory.ExplorerCacheDirectoryOverride;
            try
            {
                Services.CacheInventory.ExplorerCacheDirectoryOverride = junctionCacheDir;
                bool opened = CacheBackupEngine.TryOpenCacheFolder(out string message);
                Assert.False(opened);
                Assert.Equal("Refusing to open cache folder through a reparse point or junction.", message);
            }
            finally
            {
                Services.CacheInventory.ExplorerCacheDirectoryOverride = originalOverride;
            }
        }

        [Fact]
        public void SettingsMigration_RejectsDtdPayloadOversizedXmlAndJunctionConfig()
        {
            int originalThreadCount = Properties.Settings.Default.ThreadCount;
            try
            {
                string settingsDir = Path.Combine(_tempDir, "SettingsMigration");
                Directory.CreateDirectory(settingsDir);

                // 0. Valid XML must still migrate normally
                string validXmlPath = Path.Combine(settingsDir, "valid_user.config");
                File.WriteAllText(validXmlPath, """
                    <?xml version="1.0" encoding="utf-8"?>
                    <configuration>
                      <userSettings>
                        <WinThumbsPreloader.Properties.Settings>
                          <setting name="ThreadCount" serializeAs="String">
                            <value>6</value>
                          </setting>
                        </WinThumbsPreloader.Properties.Settings>
                      </userSettings>
                    </configuration>
                    """, Encoding.UTF8);

                Assert.Equal(1, Properties.Settings.Default.ApplyUserConfigXmlFile(validXmlPath));
                Assert.Equal(6, Properties.Settings.Default.ThreadCount);

                // 1. DTD / XXE payload must be rejected (0 applied)
                string dtdXmlPath = Path.Combine(settingsDir, "dtd_user.config");
                File.WriteAllText(dtdXmlPath, """
                    <?xml version="1.0" encoding="utf-8"?>
                    <!DOCTYPE configuration [
                      <!ENTITY injected "999">
                    ]>
                    <configuration>
                      <userSettings>
                        <WinThumbsPreloader.Properties.Settings>
                          <setting name="ThreadCount" serializeAs="String">
                            <value>7</value>
                          </setting>
                        </WinThumbsPreloader.Properties.Settings>
                      </userSettings>
                    </configuration>
                    """, Encoding.UTF8);

                Assert.Equal(0, Properties.Settings.Default.ApplyUserConfigXmlFile(dtdXmlPath));

                // 2. Oversized (> 1 MB) XML file must be rejected before parsing
                string oversizedXmlPath = Path.Combine(settingsDir, "oversized_user.config");
                string padding = new string('A', 1_100_000);
                File.WriteAllText(oversizedXmlPath, $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <configuration>
                      <!-- {padding} -->
                      <userSettings>
                        <WinThumbsPreloader.Properties.Settings>
                          <setting name="ThreadCount" serializeAs="String">
                            <value>7</value>
                          </setting>
                        </WinThumbsPreloader.Properties.Settings>
                      </userSettings>
                    </configuration>
                    """, Encoding.UTF8);

                Assert.Equal(0, Properties.Settings.Default.ApplyUserConfigXmlFile(oversizedXmlPath));

                // 3. Config file inside an NTFS junction version directory must be skipped during migration
                string victimConfigDir = Path.Combine(_tempDir, "VictimConfigVersionDir");
                Directory.CreateDirectory(victimConfigDir);
                File.WriteAllText(Path.Combine(victimConfigDir, "user.config"), """
                    <?xml version="1.0" encoding="utf-8"?>
                    <configuration>
                      <userSettings>
                        <WinThumbsPreloader.Properties.Settings>
                          <setting name="ThreadCount" serializeAs="String">
                            <value>11</value>
                          </setting>
                        </WinThumbsPreloader.Properties.Settings>
                      </userSettings>
                    </configuration>
                    """, Encoding.UTF8);

                string appConfigRoot = Path.Combine(_tempDir, "MockLocalAppDataWTP");
                string hashDir = Path.Combine(appConfigRoot, "WinThumbsPreloader_Url_test");
                Directory.CreateDirectory(hashDir);
                string junctionVersionDir = Path.Combine(hashDir, "3.1.0.0");
                CreateNtfsJunction(junctionVersionDir, victimConfigDir);

                int migratedFromJunction = Properties.Settings.Default.MigrateFromPreviousUserConfigs(appConfigRoot, new Version(3, 2, 0, 0));
                Assert.Equal(0, migratedFromJunction);
            }
            finally
            {
                Properties.Settings.Default.ThreadCount = originalThreadCount;
            }
        }

        [Fact]
        public void OptimizationProfile_CliFlags_RoundTripAcrossElevatedHelperArguments()
        {
            var sourceProfile = new WindowsOptimizer.OptimizationProfile
            {
                EnforceOnStartup = false,
                PreventThumbCacheCleanup = true,
                ClearDiskCleanupFlags = false,
                DisableSilentCleanupTask = true,
                DisableNetworkThumbsDb = true,
                ForceThumbnailPreviews = false,
                DisableFolderTypeDiscovery = true,
                ExpandBagMruSize = false,
                ExpandIconCache = true,
                IconCacheSizeKb = 16384
            };

            string cliArgs = sourceProfile.BuildElevatedCliArguments();
            string[] tokens = cliArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);

            var parsedOptions = new Options(tokens);
            Assert.True(parsedOptions.applyOptimizations);
            Assert.False(parsedOptions.IsGuiLaunch);
            Assert.False(parsedOptions.unknownFlagProvided);
            Assert.True(parsedOptions.hasExplicitOptimizationProfile);

            var reconstructed = WindowsOptimizer.OptimizationProfile.FromBitMask(
                parsedOptions.optimizationProfileMask,
                parsedOptions.optimizationIconCacheKb);

            Assert.Equal(sourceProfile.EnforceOnStartup, reconstructed.EnforceOnStartup);
            Assert.Equal(sourceProfile.PreventThumbCacheCleanup, reconstructed.PreventThumbCacheCleanup);
            Assert.Equal(sourceProfile.ClearDiskCleanupFlags, reconstructed.ClearDiskCleanupFlags);
            Assert.Equal(sourceProfile.DisableSilentCleanupTask, reconstructed.DisableSilentCleanupTask);
            Assert.Equal(sourceProfile.DisableNetworkThumbsDb, reconstructed.DisableNetworkThumbsDb);
            Assert.Equal(sourceProfile.ForceThumbnailPreviews, reconstructed.ForceThumbnailPreviews);
            Assert.Equal(sourceProfile.DisableFolderTypeDiscovery, reconstructed.DisableFolderTypeDiscovery);
            Assert.Equal(sourceProfile.ExpandBagMruSize, reconstructed.ExpandBagMruSize);
            Assert.Equal(sourceProfile.ExpandIconCache, reconstructed.ExpandIconCache);
            Assert.Equal(16384, reconstructed.IconCacheSizeKb);

            // Out-of-bounds icon cache size must clamp safely to [1024, 65536]
            var clamped = WindowsOptimizer.OptimizationProfile.FromBitMask(sourceProfile.ToBitMask(), 999999);
            Assert.Equal(65536, clamped.IconCacheSizeKb);

            // Bare -apply-optimizations remains backward-compatible
            var legacyOptions = new Options(["-apply-optimizations"]);
            Assert.True(legacyOptions.applyOptimizations);
            Assert.False(legacyOptions.hasExplicitOptimizationProfile);
        }

        [Fact]
        public void BuildWorkflowAndCsproj_EnforceLockedRestoreNuGetAuditAndNoComInteropRegistration()
        {
            string repoRoot = FindRepoRoot();
            string workflowContent = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "build-and-release.yml"));
            string csprojContent = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "WinThumbsPreloader.csproj"));

            Assert.DoesNotContain("--force-evaluate", workflowContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DOTNET_CLI_UI_LANGUAGE", workflowContent, StringComparison.Ordinal);
            Assert.Contains("Get-AuthenticodeSignature", workflowContent, StringComparison.OrdinalIgnoreCase);

            Assert.DoesNotContain("<RegisterForComInterop>true</RegisterForComInterop>", csprojContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<NuGetAudit>true</NuGetAudit>", csprojContent, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void LockFiles_DoNotCoupleToFloatingSdkServicingPacks()
        {
            string repoRoot = FindRepoRoot();
            string csprojContent = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "WinThumbsPreloader.csproj"));
            string appLockFile = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "packages.lock.json"));
            string testLockFile = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader.Tests", "packages.lock.json"));

            // Inno Setup packages the multi-file Release\win-x64 output directory directly.
            // Keeping PublishSingleFile enabled triggers EnableSingleFileAnalyzer -> _RequiresILLinkPack,
            // injecting an SDK-servicing-bound Microsoft.NET.ILLink.Tasks entry into packages.lock.json
            // that breaks `dotnet restore --locked-mode` (NU1004) whenever CI advances to a newer .NET 10.0.x patch SDK.
            Assert.DoesNotContain("<PublishSingleFile>true</PublishSingleFile>", csprojContent, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Microsoft.NET.ILLink.Tasks", appLockFile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Microsoft.DotNet.ILCompiler", appLockFile, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Microsoft.NET.ILLink.Tasks", testLockFile, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void BuildWorkflowAndCodecScript_EnforcePinnedRustBuildLockedCargoAndPdfiumSha256()
        {
            string repoRoot = FindRepoRoot();
            string workflowContent = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "build-and-release.yml"));
            string buildCodecsScript = File.ReadAllText(Path.Combine(repoRoot, "scripts", "build-codecs.ps1"));
            string cargoToml = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsCodecs", "Cargo.toml"));
            string codecManagerCs = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "CodecManager.cs"));

            // CI workflow builds & tests native codecs with pinned actions and built-in rustup
            Assert.Contains("rustup toolchain install", workflowContent, StringComparison.Ordinal);
            Assert.Contains("build-codecs.ps1", workflowContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("-RunTests", workflowContent, StringComparison.Ordinal);
            Assert.Contains("-CopyToOutput", workflowContent, StringComparison.Ordinal);

            MatchCollection usesMatches = Regex.Matches(workflowContent, @"^\s*(?:-\s*)?uses:\s*([^\s#]+)", RegexOptions.Multiline);
            Assert.NotEmpty(usesMatches);
            foreach (Match usesMatch in usesMatches)
            {
                string actionRef = usesMatch.Groups[1].Value;
                Assert.Matches(@"@[0-9a-f]{40}$", actionRef);
            }

            // Codec build script locks Cargo dependencies and verifies PDFium binary SHA-256
            Assert.Contains("--locked", buildCodecsScript, StringComparison.Ordinal);
            Assert.Contains("Assert-Sha256", buildCodecsScript, StringComparison.Ordinal);
            Assert.Matches(@"\$pdfiumExpectedSha256\s*=\s*""[0-9a-f]{64}""", buildCodecsScript);

            // Cargo features forbid filesystem "paths" in craft-eps and keep "cr2" active in craft-raw
            Match craftEpsLine = Regex.Match(cargoToml, @"^craft-eps\s*=.*$", RegexOptions.Multiline);
            Assert.True(craftEpsLine.Success);
            Assert.DoesNotContain("\"paths\"", craftEpsLine.Value, StringComparison.Ordinal);

            Match craftRawLine = Regex.Match(cargoToml, @"^craft-raw\s*=.*$", RegexOptions.Multiline);
            Assert.True(craftRawLine.Success);
            Assert.Contains("\"cr2\"", craftRawLine.Value, StringComparison.Ordinal);

            // Shell COM registration must stay out-of-process in dllhost.exe (never write DisableProcessIsolation)
            Assert.DoesNotMatch(new Regex(@"SetValue\s*\(\s*""DisableProcessIsolation""", RegexOptions.IgnoreCase), codecManagerCs);

            // Dependabot monitors cargo crates in /WinThumbsCodecs
            string dependabotYml = File.ReadAllText(Path.Combine(repoRoot, ".github", "dependabot.yml"));
            Assert.Contains("package-ecosystem: \"cargo\"", dependabotYml, StringComparison.Ordinal);
            Assert.Contains("directory: \"/WinThumbsCodecs\"", dependabotYml, StringComparison.Ordinal);

            // CI pipeline enforces cargo audit, npm ci --ignore-scripts, single Rust build (-StageOnly),
            // Inno Setup >= 6.7.3 signer validation, and release SHA-256 verification before upload
            Assert.Contains("cargo audit", workflowContent, StringComparison.Ordinal);
            Assert.Contains("npm ci --ignore-scripts", workflowContent, StringComparison.Ordinal);
            Assert.Contains("-StageOnly", workflowContent, StringComparison.Ordinal);
            Assert.DoesNotContain("innosetup --version=6.3.3", workflowContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("6.7.3", workflowContent, StringComparison.Ordinal);
            Assert.Contains("Pyrsys", workflowContent, StringComparison.Ordinal);
            Assert.Contains("https://github.com/jrsoftware/issrc/releases/download/is-6_7_3/innosetup-6.7.3.exe", workflowContent, StringComparison.Ordinal);
            Assert.Contains("9c73c3bae7ed48d44112a0f48e66742c00090bdb5bef71d9d3c056c66e97b732", workflowContent, StringComparison.Ordinal);
            Assert.DoesNotContain("choco upgrade innosetup --version=6.7.3", workflowContent, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Verify downloaded installer SHA-256", workflowContent, StringComparison.Ordinal);

            // Codec build script pins and unconditionally checks pdfium.dll SHA-256 and supports -StageOnly
            Assert.Matches(@"\$pdfiumDllExpectedSha256\s*=\s*""[0-9a-f]{64}""", buildCodecsScript);
            Assert.Contains("-ExpectedHash $pdfiumDllExpectedSha256", buildCodecsScript, StringComparison.Ordinal);
            Assert.Contains("[switch]$StageOnly", buildCodecsScript, StringComparison.Ordinal);
            Assert.DoesNotContain("($CopyToOutput -or -not $NoCopyToOutput) -and -not $NoCopyToOutput", buildCodecsScript, StringComparison.Ordinal);

            // Rust audit config has empty ignore list once zip >= 9.9 resolved all zip 2.6.1 advisories
            string auditTomlPath = Path.Combine(repoRoot, "WinThumbsCodecs", ".cargo", "audit.toml");
            Assert.True(File.Exists(auditTomlPath), "Expected WinThumbsCodecs/.cargo/audit.toml to exist.");
            string auditToml = File.ReadAllText(auditTomlPath);
            Assert.Contains("ignore = []", auditToml, StringComparison.Ordinal);
            Assert.DoesNotContain("RUSTSEC-2026-", auditToml, StringComparison.Ordinal);

            Match zipSpec = Regex.Match(cargoToml, @"^zip\s*=\s*\{[^}]+\}", RegexOptions.Multiline);
            Assert.True(zipSpec.Success, "Expected zip dependency declaration in WinThumbsCodecs/Cargo.toml.");
            Assert.Contains("version = \"9.", zipSpec.Value, StringComparison.Ordinal);
            Assert.Contains("default-features = false", zipSpec.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("version = \"2\"", zipSpec.Value, StringComparison.Ordinal);

            string cargoLock = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsCodecs", "Cargo.lock"));
            MatchCollection zipLockMatches = Regex.Matches(
                cargoLock,
                @"\[\[package\]\]\s*name\s*=\s*""zip""\s*version\s*=\s*""([^""]+)""",
                RegexOptions.CultureInvariant);
            Assert.NotEmpty(zipLockMatches);
            foreach (Match zipLockMatch in zipLockMatches)
            {
                string zipVersion = zipLockMatch.Groups[1].Value;
                Assert.StartsWith("9.", zipVersion, StringComparison.Ordinal);
                Assert.NotEqual("2.6.1", zipVersion);
            }
        }

        [Fact]
        public void Assembly_EnforcesDefaultDllImportSearchPathsSystem32()
        {
            DefaultDllImportSearchPathsAttribute? attr =
                typeof(Program).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>();
            Assert.NotNull(attr);
            Assert.Equal(DllImportSearchPath.System32, attr!.Paths);

            MethodInfo? findWindowExMethod = typeof(ProgressDialog).GetMethod(
                "FindWindowEx",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(findWindowExMethod);

            DllImportAttribute? dllImport = findWindowExMethod!.GetCustomAttribute<DllImportAttribute>();
            Assert.NotNull(dllImport);
            Assert.Equal(CharSet.Unicode, dllImport!.CharSet);
        }

        [Fact]
        public void PathSecurity_TrailingSlash_StillInspectsImmediateParent_AndFailsClosedOnNonNotFoundErrors()
        {
            string victimDir = Path.Combine(_tempDir, "PathSecVictim");
            string childInVictim = Path.Combine(victimDir, "Child");
            Directory.CreateDirectory(childInVictim);
            string regularFile = Path.Combine(victimDir, "sample.txt");
            File.WriteAllText(regularFile, "safe-content", Encoding.UTF8);

            string junctionParent = Path.Combine(_tempDir, "PathSecJunctionParent");
            CreateNtfsJunction(junctionParent, victimDir);

            // Trailing slash must be stripped before GetDirectoryName so the immediate parent junction is caught
            string childWithTrailingSlash = Path.Combine(junctionParent, "NonExistentChild") + Path.DirectorySeparatorChar;
            Assert.True(PathSecurity.HasReparsePointOrJunctionInPath(childWithTrailingSlash, rejectAnyLeafOrParentReparsePoint: true));

            string leafJunctionWithTrailingSlash = junctionParent + Path.DirectorySeparatorChar;
            Assert.True(PathSecurity.HasReparsePointOrJunctionInPath(leafJunctionWithTrailingSlash, rejectAnyLeafOrParentReparsePoint: true));

            // Fail-closed Win32 error policy: only missing file/path (2, 3) are non-reparse missing targets
            Assert.False(PathSecurity.ShouldFailClosedOnGetFileAttributesError(2));
            Assert.False(PathSecurity.ShouldFailClosedOnGetFileAttributesError(3));
            Assert.True(PathSecurity.ShouldFailClosedOnGetFileAttributesError(5));
            Assert.True(PathSecurity.ShouldFailClosedOnGetFileAttributesError(1921));
            Assert.True(PathSecurity.ShouldFailClosedOnGetFileAttributesError(4392));

            // EnsureSafeDirectoryExists creates clean subdirs and refuses junctions
            string cleanSubdir = Path.Combine(victimDir, "CleanNested", "Sub");
            DirectoryInfo created = PathSecurity.EnsureSafeDirectoryExists(cleanSubdir, rejectAnyLeafOrParentReparsePoint: true);
            Assert.True(created.Exists);
            Assert.Throws<IOException>(() =>
                PathSecurity.EnsureSafeDirectoryExists(Path.Combine(junctionParent, "ForbiddenDir"), rejectAnyLeafOrParentReparsePoint: false));
            Assert.False(Directory.Exists(Path.Combine(victimDir, "ForbiddenDir")));

            // OpenSafeRegularFileForRead succeeds on regular file and refuses junction traversal
            using (FileStream fs = PathSecurity.OpenSafeRegularFileForRead(regularFile))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
            {
                Assert.Equal("safe-content", reader.ReadToEnd());
            }

            Assert.Throws<IOException>(() =>
                PathSecurity.OpenSafeRegularFileForRead(Path.Combine(junctionParent, "sample.txt")));
        }

        [Fact]
        public void CodecManager_SanitizeProgId_RejectsSlashesControlCharsAndTraversal_AndRefusesJunctionBackupDirectory()
        {
            Assert.Equal("Photoshop.Image.25", CodecManager.SanitizeProgId(" Photoshop.Image.25 "));
            Assert.Null(CodecManager.SanitizeProgId(null));
            Assert.Null(CodecManager.SanitizeProgId("   "));
            Assert.Null(CodecManager.SanitizeProgId(@"Bad\Key"));
            Assert.Null(CodecManager.SanitizeProgId("Bad/Key"));
            Assert.Null(CodecManager.SanitizeProgId("Bad\0Key"));
            Assert.Null(CodecManager.SanitizeProgId("Bad\r\nKey"));
            Assert.Null(CodecManager.SanitizeProgId(".."));
            Assert.Null(CodecManager.SanitizeProgId("Foo..Bar"));
            Assert.Null(CodecManager.SanitizeProgId(new string('A', 257)));

            string victimDir = Path.Combine(_tempDir, "CodecBackupVictim");
            Directory.CreateDirectory(victimDir);
            string junctionDir = Path.Combine(_tempDir, "CodecBackupJunction");
            CreateNtfsJunction(junctionDir, victimDir);

            string fakeDll = Path.Combine(_tempDir, "FakeWinThumbsCodecs.dll");
            File.WriteAllBytes(fakeDll, [0x4D, 0x5A, 0x90, 0x00]);

            string nestedSubDir = Path.Combine(junctionDir, "NewSubDir");
            string unsafeBackupPath = Path.Combine(nestedSubDir, "codecs-backup.json");
            string scopeKeyPath = @"Software\WinThumbsPreloader_SecTests\" + Guid.NewGuid().ToString("N");

            try
            {
                var scope = WindowsOptimizer.RegistryHiveScope.CreateIsolatedForTesting(
                    Registry.CurrentUser,
                    scopeKeyPath,
                    simulateMachineWritable: false);

                Assert.ThrowsAny<Exception>(() => CodecManager.ApplyCodecSelection(
                    mask: 1,
                    scope: scope,
                    backupPathOverride: unsafeBackupPath,
                    dllPathOverride: fakeDll,
                    broadcastShellChange: false));

                Assert.False(Directory.Exists(Path.Combine(victimDir, "NewSubDir")),
                    "CodecManager must not create subdirectories inside a junction before failing path security.");
            }
            finally
            {
                Registry.CurrentUser.DeleteSubKeyTree(scopeKeyPath, throwOnMissingSubKey: false);
            }
        }

        private static Task RunOnStaThreadAsync(Action action)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    System.Windows.Forms.Application.EnableVisualStyles();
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

        [Fact]
        public async Task MainShellForm_DirectDispose_CleansUpSubscriptionsAndCancelsLifetimeToken()
        {
            string udfDir = Path.Combine(_tempDir, "MainShellDisposeUdf");
            await RunOnStaThreadAsync(() =>
            {
                using var trayHost = new Services.TrayHostController(
                    new Services.CacheService(),
                    new Services.UpdateService(),
                    _ => { });
                var shellForm = new MainShellForm(trayHost, "overview", udfDir);
                try
                {
                    Assert.False(shellForm.IsCleanedUp);
                    Assert.False(shellForm.LifetimeToken.IsCancellationRequested);

                    shellForm.Dispose();

                    Assert.True(shellForm.IsCleanedUp);
                    Assert.True(shellForm.LifetimeToken.IsCancellationRequested);

                    // Idempotent second Dispose must not throw
                    shellForm.Dispose();
                }
                finally
                {
                    trayHost.SetVisible(false);
                }
            });
        }

        [Fact]
        public async Task MainShellForm_FallbackTrigger_SetsStickyFlagAndDisablesCanUseWebViewShell()
        {
            try
            {
                MainShellForm.ResetWebViewShellFallbackForTests();
                string udfDir = Path.Combine(_tempDir, "MainShellFallbackUdf");

                await RunOnStaThreadAsync(() =>
                {
                    using var trayHost = new Services.TrayHostController(
                        new Services.CacheService(),
                        new Services.UpdateService(),
                        _ => { });
                    using var shellForm = new MainShellForm(trayHost, "overview", udfDir);
                    try
                    {
                        _ = shellForm.Handle;
                        bool fallbackInvoked = false;
                        shellForm.WebViewFallbackRequested += (_, _) => fallbackInvoked = true;

                        shellForm.TriggerFallbackForTests();
                        System.Windows.Forms.Application.DoEvents();

                        Assert.True(fallbackInvoked);
                        Assert.True(MainShellForm.IsWebViewShellFallbackSticky);
                        Assert.False(MainShellForm.CanUseWebViewShell());
                    }
                    finally
                    {
                        trayHost.SetVisible(false);
                    }
                });
            }
            finally
            {
                MainShellForm.ResetWebViewShellFallbackForTests();
            }
        }

        [Fact]
        public void MainShellForm_EnforcesWebView2HardeningInternalPreviewMethodsAndPerMonitorV2Dpi()
        {
            MethodInfo? captureMethod = typeof(MainShellForm).GetMethod(
                "CaptureWebViewPreviewAsync",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(captureMethod);
            Assert.False(captureMethod!.IsPublic);
            Assert.True(captureMethod.IsAssembly);

            MethodInfo? scrollMethod = typeof(MainShellForm).GetMethod(
                "ScrollHeadingIntoViewAsync",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(scrollMethod);
            Assert.False(scrollMethod!.IsPublic);
            Assert.True(scrollMethod.IsAssembly);

            Assert.True(MainShellForm.IsAllowedWebResourceRequestUri("https://app.winthumbspreloader.local/index.html"));
            Assert.False(MainShellForm.IsAllowedWebResourceRequestUri("https://evil.example/payload.js"));
            Assert.False(MainShellForm.IsAllowedWebResourceRequestUri("http://app.winthumbspreloader.local/index.html"));
            Assert.False(MainShellForm.IsAllowedWebResourceRequestUri("file:///C:/Windows/win.ini"));

            string repoRoot = FindRepoRoot();
            string mainShellCs = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "Forms", "MainShellForm.cs"));
            string programCs = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "Program.cs"));
            string manifestXml = File.ReadAllText(Path.Combine(repoRoot, "WinThumbsPreloader", "WinThumbsPreloader", "app.manifest"));

            Assert.Contains("ProcessFailed", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("FrameNavigationStarting", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("WebResourceRequested", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("AddWebResourceRequestedFilter", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("IsZoomControlEnabled = false", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("IsPinchZoomEnabled = false", mainShellCs, StringComparison.Ordinal);
            Assert.Contains("IsReputationCheckingRequired = false", mainShellCs, StringComparison.Ordinal);

            int untrustedGuardIdx = mainShellCs.IndexOf("IsTrustedWebOrigin(e.Source)", StringComparison.Ordinal);
            int additionalObjectsIdx = mainShellCs.IndexOf("e.AdditionalObjects", StringComparison.Ordinal);
            Assert.True(untrustedGuardIdx >= 0 && additionalObjectsIdx > untrustedGuardIdx,
                "Core_WebMessageReceived must reject untrusted e.Source before inspecting e.AdditionalObjects.");

            Assert.Contains("HighDpiMode.PerMonitorV2", programCs, StringComparison.Ordinal);
            Assert.DoesNotContain("HighDpiMode.SystemAware", programCs, StringComparison.Ordinal);
            Assert.DoesNotContain("<dpiAwareness", manifestXml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<dpiAware", manifestXml, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("<longPathAware", manifestXml, StringComparison.OrdinalIgnoreCase);
        }
    }
}
