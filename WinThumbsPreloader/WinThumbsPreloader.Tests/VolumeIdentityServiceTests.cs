using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using WinThumbsPreloader.Services;
using Xunit;
using Xunit.Abstractions;

namespace WinThumbsPreloader.Tests
{
    public sealed class VolumeIdentityServiceTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly ITestOutputHelper _output;

        public VolumeIdentityServiceTests(ITestOutputHelper output)
        {
            _output = output;
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_VolTests_" + Guid.NewGuid().ToString("N"));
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
        public void TryParseStorageDeviceDescriptor_IdentifiesUsbSd1394RemovableAndFixedBusesAccurately()
        {
            byte[] MakeDescriptor(byte removableMedia, int busType)
            {
                byte[] buf = new byte[40];
                BitConverter.TryWriteBytes(buf.AsSpan(0, 4), 40u); // Version
                BitConverter.TryWriteBytes(buf.AsSpan(4, 4), 40u); // Size
                buf[10] = removableMedia;
                BitConverter.TryWriteBytes(buf.AsSpan(28, 4), busType);
                return buf;
            }

            // External USB HDD that reports RemovableMedia = 0 but BusTypeUsb = 7
            Assert.True(VolumeIdentityService.TryParseStorageDeviceDescriptor(
                MakeDescriptor(0, VolumeIdentityService.BusTypeUsb),
                out bool remUsb,
                out int busUsb));
            Assert.False(remUsb);
            Assert.Equal(VolumeIdentityService.BusTypeUsb, busUsb);
            Assert.True(VolumeIdentityService.IsExternalBusType(busUsb));

            // SD / MMC / IEEE 1394 external buses
            Assert.True(VolumeIdentityService.IsExternalBusType(VolumeIdentityService.BusTypeSd));
            Assert.True(VolumeIdentityService.IsExternalBusType(VolumeIdentityService.BusTypeMmc));
            Assert.True(VolumeIdentityService.IsExternalBusType(VolumeIdentityService.BusType1394));

            // Internal NVMe (17) / SATA (11) fixed drive
            Assert.True(VolumeIdentityService.TryParseStorageDeviceDescriptor(
                MakeDescriptor(0, 17),
                out bool remNvme,
                out int busNvme));
            Assert.False(remNvme);
            Assert.Equal(17, busNvme);
            Assert.False(VolumeIdentityService.IsExternalBusType(busNvme));

            // Truncated descriptor must fail safely
            Assert.False(VolumeIdentityService.TryParseStorageDeviceDescriptor(
                new byte[20],
                out _,
                out _));
        }

        [Fact]
        public void TryNormalizeUncRoot_ExtractsCanonicalServerShareFromStandardAndExtendedUnc()
        {
            Assert.True(VolumeIdentityService.TryNormalizeUncRoot(@"\\NasBox\Media\Photos\2026\a.jpg", out string? unc1));
            Assert.Equal(@"\\NasBox\Media", unc1);
            Assert.Equal(@"unc:\\nasbox\media", VolumeIdentityService.BuildVolumeIdForUncRoot(unc1!));

            Assert.True(VolumeIdentityService.TryNormalizeUncRoot(@"\\?\UNC\FILESERVER\Share\Sub\doc.pdf", out string? unc2));
            Assert.Equal(@"\\FILESERVER\Share", unc2);

            Assert.False(VolumeIdentityService.TryNormalizeUncRoot(@"\\ServerOnly", out _));
            Assert.False(VolumeIdentityService.TryNormalizeUncRoot(@"\\?\Volume{1234}\test", out _));
            Assert.False(VolumeIdentityService.TryNormalizeUncRoot(@"C:\Local\Path", out _));
        }

        [Fact]
        public void GetVolumesSnapshot_And_ResolvePathToVolume_ResolvesSystemDriveByVolumeGuid()
        {
            string presetsOverride = Path.Combine(_tempDir, "empty-presets.json");
            var svc = new VolumeIdentityService(networkProbeTimeoutMs: 250, presetsFilePathOverride: presetsOverride);

            IReadOnlyList<VolumeDescriptor> snapshot = svc.GetVolumesSnapshot();
            Assert.NotEmpty(snapshot);

            string systemRoot = Path.GetPathRoot(Environment.SystemDirectory)!;
            string probeFile = Path.Combine(_tempDir, "sample.txt");
            File.WriteAllText(probeFile, "ok");

            ResolvedVolumePath? resolved = svc.ResolvePathToVolume(probeFile, snapshot);
            Assert.NotNull(resolved);
            Assert.Equal(VolumeProbeStatus.Online, resolved!.Volume.Status);
            Assert.StartsWith(@"vol:\\?\VOLUME{", resolved.Volume.VolumeId, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(resolved.Volume.VolumeGuid);
            Assert.NotNull(resolved.Volume.VolumeSerialNumber);
            Assert.Equal(Path.GetFullPath(probeFile).Substring(Path.GetPathRoot(probeFile)!.Length), resolved.RelativePath);

            // Remount check via ResolveRelativePathOnMountedVolume (must reconstruct exact full path safely)
            string? reconstructed = svc.ResolveRelativePathOnMountedVolume(resolved.Volume, resolved.RelativePath);
            Assert.Equal(Path.GetFullPath(probeFile), reconstructed, ignoreCase: true);

            // Traversal / rooted injection must be rejected
            Assert.Null(svc.ResolveRelativePathOnMountedVolume(resolved.Volume, @"..\Windows\System32\cmd.exe"));
            Assert.Null(svc.ResolveRelativePathOnMountedVolume(resolved.Volume, @"C:\Windows\System32\cmd.exe"));

            _output.WriteLine($"System root {systemRoot} -> {resolved.Volume.VolumeId}, Kind={resolved.Volume.Kind}, Bus={resolved.Volume.StorageBusType}");
        }

        [Fact]
        public void ResolveRelativePathOnMountedVolume_ReturnsNullWhenVolumeIsOfflineOrDisconnected()
        {
            var svc = new VolumeIdentityService(networkProbeTimeoutMs: 150);

            var offlineUsb = new VolumeDescriptor
            {
                VolumeId = @"vol:\\?\VOLUME{00000000-0000-0000-0000-000000000001}\",
                Kind = VolumeKind.ExternalRemovable,
                Status = VolumeProbeStatus.OfflineDisconnected,
                CurrentMountRoot = @"E:\"
            };

            Assert.Null(svc.ResolveRelativePathOnMountedVolume(offlineUsb, @"DCIM\IMG_001.JPG"));

            var offlineUnc = new VolumeDescriptor
            {
                VolumeId = @"unc:\\nonexistent-nas\archive",
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.OfflineError,
                UncRoot = @"\\nonexistent-nas\archive",
                CurrentMountRoot = null
            };

            Assert.Null(svc.ResolveRelativePathOnMountedVolume(offlineUnc, @"2026\photo.png"));
        }

        [Fact]
        public void ResolvePathToVolume_UnreachableNonRoutableUnc_FailsClosedWithinBoundedTimeout()
        {
            string presetsOverride = Path.Combine(_tempDir, "empty-presets.json");
            var svc = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: presetsOverride);

            // TEST-NET-1 non-routable IP share (RFC 5737)
            string unreachablePath = @"\\192.0.2.254\OfflineShare\Photos\img.jpg";
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ResolvedVolumePath? resolved = svc.ResolvePathToVolume(unreachablePath, Array.Empty<VolumeDescriptor>());
            sw.Stop();

            Assert.NotNull(resolved);
            Assert.Equal(VolumeKind.NetworkShare, resolved!.Volume.Kind);
            Assert.NotEqual(VolumeProbeStatus.Online, resolved.Volume.Status);
            Assert.Equal(@"unc:\\192.0.2.254\offlineshare", resolved.Volume.VolumeId);
            Assert.Equal(@"Photos\img.jpg", resolved.RelativePath);
            Assert.True(sw.ElapsedMilliseconds < 4000, $"Expected fast bounded timeout, took {sw.ElapsedMilliseconds}ms");
        }

        [Fact]
        public void GetProtectedOfflineHints_IncludesOfflinePresetTargetsFailClosed()
        {
            string presetsFile = Path.Combine(_tempDir, "presets.json");
            File.WriteAllText(presetsFile, "[{\"Name\":\"Offline NAS\",\"Paths\":[\"\\\\\\\\192.0.2.253\\\\BackupShare\\\\Media\"],\"Recursive\":true,\"MultiThreaded\":true,\"Method\":\"Sequentially\"}]");

            var svc = new VolumeIdentityService(networkProbeTimeoutMs: 200, presetsFilePathOverride: presetsFile);
            IReadOnlyList<ProtectedVolumeHint> hints = svc.GetProtectedOfflineHints();

            Assert.Contains(hints, h =>
                h.VolumeId == @"unc:\\192.0.2.253\backupshare" &&
                h.Status != VolumeProbeStatus.Online);
        }

        [Fact]
        public void IsLikelyVirtualOrCloudVolume_DistinguishesCloudVirtualDrivesFromPhysicalDisks()
        {
            Assert.True(VolumeIdentityService.IsLikelyVirtualOrCloudVolume(
                dosDeviceTarget: @"\Device\Volume{042dcf0d-1a8f-3c45-87b7-1a3469d2a54b}",
                hasPhysicalStorageBus: false,
                fileSystem: "FAT32",
                label: "user@gmail.com - Google Drive",
                volumeSerialNumber: 0x19831116u));

            Assert.True(VolumeIdentityService.IsLikelyVirtualOrCloudVolume(
                dosDeviceTarget: @"\Device\Dokan1\{abc}",
                hasPhysicalStorageBus: false,
                fileSystem: "Dokan",
                label: "Cloud",
                volumeSerialNumber: 0x12345678u));

            Assert.True(VolumeIdentityService.IsLikelyVirtualOrCloudVolume(
                dosDeviceTarget: @"\??\C:\Users\demo\SyncedFolder",
                hasPhysicalStorageBus: false,
                fileSystem: "NTFS",
                label: "MappedFolder",
                volumeSerialNumber: 0x11112222u));

            Assert.False(VolumeIdentityService.IsLikelyVirtualOrCloudVolume(
                dosDeviceTarget: @"\Device\HarddiskVolume3",
                hasPhysicalStorageBus: true,
                fileSystem: "NTFS",
                label: "Sistema",
                volumeSerialNumber: 0x1C9496E6u));

            Assert.False(VolumeIdentityService.IsLikelyVirtualOrCloudVolume(
                dosDeviceTarget: @"\Device\HarddiskVolume7",
                hasPhysicalStorageBus: true,
                fileSystem: "exFAT",
                label: "MyPassport USB",
                volumeSerialNumber: 0xAABBCCDDu));
        }

        [Fact]
        public void IsWNetEnumerationRangeSafe_RejectsOverflowOrOutOfBoundsCounts()
        {
            Assert.True(WinThumbsPreloader.Services.VolumeIdentityService.IsWNetEnumerationRangeSafe(10u, 48, 16384u));
            Assert.False(WinThumbsPreloader.Services.VolumeIdentityService.IsWNetEnumerationRangeSafe(0xFFFFFFFFu, 48, 16384u));
            Assert.False(WinThumbsPreloader.Services.VolumeIdentityService.IsWNetEnumerationRangeSafe(400u, 48, 16384u));
            Assert.False(WinThumbsPreloader.Services.VolumeIdentityService.IsWNetEnumerationRangeSafe(1u, 0, 16384u));
        }

        [Fact]
        public void ResolvePathToVolume_UsesFastPathForOnlineLocalSnapshotVolumeWithoutWin32Calls()
        {
            string presetsOverride = Path.Combine(_tempDir, "fastpath-presets.json");
            int probeCalls = 0;
            var svc = new VolumeIdentityService(
                networkProbeTimeoutMs: 200,
                presetsFilePathOverride: presetsOverride,
                pathReachabilityProbe: (_, _) =>
                {
                    Interlocked.Increment(ref probeCalls);
                    return (false, 3);
                },
                mappedDriveUncResolver: _ => (false, null));

            // Q:\ is not mounted locally; without snapshot fast-path, ResolvePathToVolume falls back to OfflineDisconnected.
            var snapshot = new[]
            {
                new VolumeDescriptor
                {
                    VolumeId = @"vol:\\?\VOLUME{FASTPATH-1111-2222-3333-444444444444}\",
                    Kind = VolumeKind.FixedLocal,
                    Status = VolumeProbeStatus.Online,
                    CurrentMountRoot = @"Q:\",
                    DriveLetter = "Q:"
                }
            };

            ResolvedVolumePath? resolved = svc.ResolvePathToVolume(@"Q:\Photos\2026\a.jpg", snapshot);
            Assert.NotNull(resolved);
            Assert.Equal(VolumeProbeStatus.Online, resolved!.Volume.Status);
            Assert.Equal(snapshot[0].VolumeId, resolved.Volume.VolumeId);
            Assert.Equal(@"Photos\2026\a.jpg", resolved.RelativePath);
            Assert.Equal(0, probeCalls);

            // When a nested mount point exists under Q:\, fast-path must NOT swallow Q:\Mount\... blindly
            var nestedSnapshot = new[]
            {
                snapshot[0],
                new VolumeDescriptor
                {
                    VolumeId = @"vol:\\?\VOLUME{NESTED-1111-2222-3333-444444444444}\",
                    Kind = VolumeKind.FixedLocal,
                    Status = VolumeProbeStatus.Online,
                    CurrentMountRoot = @"Q:\Mount\"
                }
            };

            ResolvedVolumePath? nestedResolved = svc.ResolvePathToVolume(@"Q:\Mount\sub.jpg", nestedSnapshot);
            Assert.NotNull(nestedResolved);
            Assert.Equal(nestedSnapshot[1].VolumeId, nestedResolved!.Volume.VolumeId);
            Assert.Equal("sub.jpg", nestedResolved.RelativePath);
        }

        [Fact]
        public void IsVolumeStillMountedAndMatching_MappedDriveWithRemappedUncRoot_ReturnsFalse()
        {
            string presetsOverride = Path.Combine(_tempDir, "remapped-presets.json");
            var svc = new VolumeIdentityService(
                networkProbeTimeoutMs: 200,
                presetsFilePathOverride: presetsOverride,
                pathReachabilityProbe: (path, _) =>
                {
                    // Mapped drive letter Z:\ is still reachable, so naive attribute check alone would say true!
                    return (string.Equals(path, @"Z:\", StringComparison.OrdinalIgnoreCase), 0);
                },
                mappedDriveUncResolver: path =>
                    path.StartsWith(@"Z:", StringComparison.OrdinalIgnoreCase)
                        ? (true, @"\\other-nas\different-share")
                        : (false, null));

            var originalMappedVol = new VolumeDescriptor
            {
                VolumeId = @"unc:\\primary-nas\photos",
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.Online,
                UncRoot = @"\\primary-nas\photos",
                CurrentMountRoot = @"Z:\",
                DriveLetter = "Z:"
            };

            Assert.False(svc.IsVolumeStillMountedAndMatching(originalMappedVol));
        }

        [Fact]
        public void GetProtectedOfflineHints_DeduplicatesRepeatedUncRootsBeforeProbing()
        {
            string presetsFile = Path.Combine(_tempDir, "dedup-presets.json");
            File.WriteAllText(
                presetsFile,
                """
                [
                  {"Name":"Set A","Paths":["\\\\192.0.2.250\\ShareOne\\Dir1","\\\\192.0.2.250\\ShareOne\\Dir2","\\\\192.0.2.250\\ShareOne\\Dir3"]},
                  {"Name":"Set B","Paths":["\\\\192.0.2.250\\ShareOne\\Dir4","\\\\192.0.2.249\\ShareTwo\\Dir1"]}
                ]
                """);

            int shareOneProbes = 0;
            int shareTwoProbes = 0;
            var svc = new VolumeIdentityService(
                networkProbeTimeoutMs: 200,
                presetsFilePathOverride: presetsFile,
                pathReachabilityProbe: (path, _) =>
                {
                    if (path.Contains("192.0.2.250", StringComparison.Ordinal))
                        Interlocked.Increment(ref shareOneProbes);
                    else if (path.Contains("192.0.2.249", StringComparison.Ordinal))
                        Interlocked.Increment(ref shareTwoProbes);
                    return (false, 53);
                },
                mappedDriveUncResolver: _ => (false, null));

            IReadOnlyList<ProtectedVolumeHint> hints = svc.GetProtectedOfflineHints(Array.Empty<VolumeDescriptor>());
            Assert.Contains(hints, h => h.VolumeId == @"unc:\\192.0.2.250\shareone");
            Assert.Contains(hints, h => h.VolumeId == @"unc:\\192.0.2.249\sharetwo");
            Assert.Equal(1, shareOneProbes);
            Assert.Equal(1, shareTwoProbes);
        }
    }
}
