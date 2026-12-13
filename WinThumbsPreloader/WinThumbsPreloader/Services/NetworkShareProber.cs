#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Handles UNC root canonicalization, mapped/WNet network share enumeration,
    /// bounded-timeout SMB/UNC reachability probing, and offline preset protection hints.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class NetworkShareProber
    {
        private readonly int _networkProbeTimeoutMs;
        private readonly string? _presetsFilePathOverride;
        private readonly Func<string, int, (bool Success, int Win32Error)>? _pathReachabilityProbeOverride;
        private readonly Func<string, (bool Success, string? UncPath)>? _mappedDriveUncResolverOverride;

        public NetworkShareProber(
            int networkProbeTimeoutMs,
            string? presetsFilePathOverride,
            Func<string, int, (bool Success, int Win32Error)>? pathReachabilityProbeOverride,
            Func<string, (bool Success, string? UncPath)>? mappedDriveUncResolverOverride)
        {
            _networkProbeTimeoutMs = networkProbeTimeoutMs;
            _presetsFilePathOverride = presetsFilePathOverride;
            _pathReachabilityProbeOverride = pathReachabilityProbeOverride;
            _mappedDriveUncResolverOverride = mappedDriveUncResolverOverride;
        }

        internal static bool TryNormalizeUncRoot(string? rawPath, [NotNullWhen(true)] out string? uncRoot)
        {
            uncRoot = null;
            if (string.IsNullOrWhiteSpace(rawPath))
                return false;

            string trimmed = rawPath.Trim();
            if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                trimmed = @"\\" + trimmed.Substring(8);

            if (!trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                return false;
            }

            string withoutLeadingSlashes = trimmed.TrimStart('\\');
            string[] parts = withoutLeadingSlashes.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                return false;

            string server = parts[0].Trim();
            string share = parts[1].Trim();
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(share))
                return false;

            uncRoot = $@"\\{server}\{share}";
            return true;
        }

        internal static string BuildVolumeIdForUncRoot(string uncRoot) =>
            "unc:" + uncRoot.Trim().TrimEnd('\\').ToLowerInvariant();

        internal void EnumerateNetworkAndMappedVolumes(
            List<VolumeDescriptor> target,
            HashSet<string> seenVolumeIds,
            CancellationToken cancellationToken)
        {
            var discoveredShares = new Dictionary<string, (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError)>(
                StringComparer.OrdinalIgnoreCase);

            static void AddOrMergeShare(
                Dictionary<string, (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError)> map,
                string uncRoot,
                string? driveLetter,
                bool? connectedHint,
                string? error = null)
            {
                string key = uncRoot.TrimEnd('\\');
                if (map.TryGetValue(key, out var existing))
                {
                    map[key] = (
                        existing.DisplayUncRoot,
                        existing.DriveLetter ?? driveLetter,
                        existing.RememberedConnectedHint ?? connectedHint,
                        existing.ProviderError ?? error);
                }
                else
                {
                    map[key] = (key, driveLetter, connectedHint, error);
                }
            }

            // 1. User mapped drives persisted in HKCU\Network
            foreach (KeyValuePair<char, string> kvp in NetworkPathResolver.GetUserMappedDrives())
            {
                if (TryNormalizeUncRoot(kvp.Value, out string? uncRoot))
                {
                    string dl = $"{char.ToUpperInvariant(kvp.Key)}:";
                    int netState = VolumeNativeMethods.SafeIsNetDrive(kvp.Key);
                    bool? hint = netState == 1 ? true : (netState == 2 ? false : null);
                    AddOrMergeShare(discoveredShares, uncRoot, dl, hint);
                }
            }

            // 2. WNet remembered connections (captures disconnected persistent mappings even when Explorer is off)
            foreach (var wnet in VolumeNativeMethods.EnumerateWNetRememberedShares())
            {
                if (TryNormalizeUncRoot(wnet.RemoteName, out string? uncRoot))
                {
                    string? dl = VolumeNativeMethods.ExtractDriveLetterColon(wnet.LocalName);
                    bool? hint = dl != null && VolumeNativeMethods.SafeIsNetDrive(dl[0]) == 1 ? true : (bool?)null;
                    AddOrMergeShare(discoveredShares, uncRoot, dl, hint);
                }
            }

            // 3. Active DriveInfo network drives (catches session-only `net use` mappings)
            try
            {
                foreach (DriveInfo di in DriveInfo.GetDrives())
                {
                    if (di.DriveType != DriveType.Network)
                        continue;

                    string dl = di.Name.TrimEnd('\\');
                    if (dl.Length >= 2 && char.IsLetter(dl[0]) &&
                        NetworkPathResolver.TryResolveMappedDriveToUnc(di.Name, out string? remote) &&
                        TryNormalizeUncRoot(remote, out string? uncRoot))
                    {
                        bool? hint = VolumeNativeMethods.SafeIsNetDrive(dl[0]) == 1 ? true : null;
                        AddOrMergeShare(discoveredShares, uncRoot, $"{char.ToUpperInvariant(dl[0])}:", hint);
                    }
                }
            }
            catch
            {
                // Best effort; WNet & HKCU still provide persistent mappings
            }

            if (discoveredShares.Count == 0)
                return;

            // Probe all unique network shares concurrently with bounded concurrency and timeout (single Task level)
            var shareItems = discoveredShares.Values.ToArray();
            var probeTasks = new Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)>[shareItems.Length];
            using var gate = new SemaphoreSlim(4, 4);

            for (int i = 0; i < shareItems.Length; i++)
            {
                probeTasks[i] = ProbeDiscoveredShareAsync(shareItems[i], gate, cancellationToken);
            }

            try
            {
                Task.WhenAll(probeTasks).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Inspect individual completed/faulted tasks below and fail closed on any faulted probe
            }

            for (int i = 0; i < shareItems.Length; i++)
            {
                Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)> task = probeTasks[i];
                string uncRoot = shareItems[i].DisplayUncRoot;
                string? dl = shareItems[i].DriveLetter;
                VolumeProbeStatus status;
                string? errReason;

                if (task.Status == TaskStatus.RanToCompletion)
                {
                    status = task.Result.Status;
                    errReason = task.Result.ErrorReason;
                }
                else
                {
                    status = VolumeProbeStatus.OfflineError;
                    errReason = task.Exception?.GetBaseException().Message ?? "Network probe failed.";
                }

                string volumeId = BuildVolumeIdForUncRoot(uncRoot);
                if (seenVolumeIds.Add(volumeId))
                {
                    target.Add(new VolumeDescriptor
                    {
                        VolumeId = volumeId,
                        Kind = VolumeKind.NetworkShare,
                        Status = status,
                        UncRoot = uncRoot,
                        CurrentMountRoot = status == VolumeProbeStatus.Online
                            ? (dl != null ? $"{dl}\\" : VolumeNativeMethods.EnsureTrailingBackslash(uncRoot))
                            : null,
                        DriveLetter = dl,
                        Label = uncRoot,
                        FileSystem = null,
                        StorageBusType = -1,
                        RemovableMedia = false,
                        ErrorReason = errReason
                    });
                }
            }
        }

        private async Task<(string UncRoot, string? DriveLetter, VolumeProbeStatus Status, string? ErrorReason)> ProbeDiscoveredShareAsync(
            (string DisplayUncRoot, string? DriveLetter, bool? RememberedConnectedHint, string? ProviderError) item,
            SemaphoreSlim concurrencyGate,
            CancellationToken ct)
        {
            await concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                string probeTarget = VolumeNativeMethods.EnsureTrailingBackslash(item.DisplayUncRoot);
                (bool online, int err) = await ProbePathReachableAsync(probeTarget, _networkProbeTimeoutMs, ct).ConfigureAwait(false);
                if (online)
                    return (item.DisplayUncRoot, item.DriveLetter, VolumeProbeStatus.Online, null);

                VolumeProbeStatus status = err == 1460 /* ERROR_TIMEOUT */
                    ? VolumeProbeStatus.OfflineError
                    : VolumeProbeStatus.OfflineDisconnected;

                string reason = !string.IsNullOrWhiteSpace(item.ProviderError)
                    ? item.ProviderError!
                    : (err == 1460
                        ? $"Network share did not respond within {_networkProbeTimeoutMs} ms."
                        : new Win32Exception(err != 0 ? err : 53 /* ERROR_BAD_NETPATH */).Message);

                return (item.DisplayUncRoot, item.DriveLetter, status, reason);
            }
            finally
            {
                concurrencyGate.Release();
            }
        }

        internal ResolvedVolumePath? TryResolveUncPath(string normalizedPath, IReadOnlyList<VolumeDescriptor> volumes)
        {
            if (!TryNormalizeUncRoot(normalizedPath, out string? uncRoot))
                return null;

            string uncId = BuildVolumeIdForUncRoot(uncRoot);
            VolumeDescriptor? matchedUnc = volumes.FirstOrDefault(v =>
                string.Equals(v.VolumeId, uncId, StringComparison.OrdinalIgnoreCase));

            if (matchedUnc == null)
            {
                bool online = IsPathReachableWithinTimeout(
                    VolumeNativeMethods.EnsureTrailingBackslash(uncRoot),
                    _networkProbeTimeoutMs,
                    CancellationToken.None,
                    out int err);

                matchedUnc = new VolumeDescriptor
                {
                    VolumeId = uncId,
                    Kind = VolumeKind.NetworkShare,
                    Status = online ? VolumeProbeStatus.Online : VolumeProbeStatus.OfflineDisconnected,
                    UncRoot = uncRoot,
                    CurrentMountRoot = online ? VolumeNativeMethods.EnsureTrailingBackslash(uncRoot) : null,
                    Label = uncRoot,
                    ErrorReason = online ? null : new Win32Exception(err != 0 ? err : 53).Message
                };
            }

            return new ResolvedVolumePath
            {
                Volume = matchedUnc,
                RelativePath = VolumeNativeMethods.ExtractRelativePath(normalizedPath, uncRoot),
                FullPath = normalizedPath
            };
        }

        internal ResolvedVolumePath? TryResolveMappedDrivePath(
            string normalizedPath,
            string driveLetter,
            string driveRoot,
            IReadOnlyList<VolumeDescriptor> volumes)
        {
            if (!TryResolveMappedDriveUnc(driveRoot, out string? mappedUnc) ||
                !TryNormalizeUncRoot(mappedUnc, out string? mappedUncRoot))
            {
                return null;
            }

            string mappedId = BuildVolumeIdForUncRoot(mappedUncRoot);
            VolumeDescriptor? matchedMapped = volumes.FirstOrDefault(v =>
                string.Equals(v.VolumeId, mappedId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(v.DriveLetter, driveLetter, StringComparison.OrdinalIgnoreCase));

            matchedMapped ??= new VolumeDescriptor
            {
                VolumeId = mappedId,
                Kind = VolumeKind.NetworkShare,
                Status = VolumeProbeStatus.OfflineDisconnected,
                UncRoot = mappedUncRoot,
                DriveLetter = driveLetter,
                Label = mappedUncRoot,
                ErrorReason = "Mapped network drive is disconnected."
            };

            return new ResolvedVolumePath
            {
                Volume = matchedMapped,
                RelativePath = VolumeNativeMethods.ExtractRelativePath(normalizedPath, driveRoot),
                FullPath = normalizedPath
            };
        }

        internal bool IsMappedNetworkShareStillMatching(VolumeDescriptor volume, string root)
        {
            if (!IsPathReachableWithinTimeout(root, _networkProbeTimeoutMs, CancellationToken.None, out _))
                return false;

            if (root.Length >= 2 && root[1] == ':' && char.IsLetter(root[0]) &&
                !string.IsNullOrWhiteSpace(volume.UncRoot))
            {
                if (!TryResolveMappedDriveUnc(root, out string? liveMappedUnc) ||
                    !TryNormalizeUncRoot(liveMappedUnc, out string? liveUncRoot) ||
                    !string.Equals(liveUncRoot.TrimEnd('\\'), volume.UncRoot.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        internal IReadOnlyList<ProtectedVolumeHint> GetProtectedOfflineHints(
            IReadOnlyList<VolumeDescriptor> snapshot,
            Func<string, IReadOnlyList<VolumeDescriptor>?, ResolvedVolumePath?> resolvePathToVolume,
            CancellationToken cancellationToken)
        {
            var hints = new List<ProtectedVolumeHint>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (VolumeDescriptor vol in snapshot)
            {
                if (vol.Status != VolumeProbeStatus.Online && seenIds.Add(vol.VolumeId))
                {
                    hints.Add(new ProtectedVolumeHint
                    {
                        VolumeId = vol.VolumeId,
                        DisplayName = vol.UncRoot ?? vol.Label ?? vol.DriveLetter ?? vol.VolumeId,
                        Kind = vol.Kind,
                        Status = vol.Status,
                        DriveLetter = vol.DriveLetter,
                        UncRoot = vol.UncRoot,
                        SourceHint = vol.Kind == VolumeKind.NetworkShare ? "MappedOrRememberedNetworkShare" : "UnmountedVolume",
                        ErrorReason = vol.ErrorReason
                    });
                }
            }

            try
            {
                List<BulkPreset> presets = PreloadService.LoadPresetsFromDisk(_presetsFilePathOverride);
                var pendingUncRoots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var seenOtherTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var otherPresetPaths = new List<string>();
                var onlineUncIds = new HashSet<string>(
                    snapshot.Where(v => v.Status == VolumeProbeStatus.Online && v.Kind == VolumeKind.NetworkShare)
                            .Select(v => v.VolumeId),
                    StringComparer.OrdinalIgnoreCase);

                foreach (BulkPreset preset in presets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (preset.Paths == null)
                        continue;

                    foreach (string rawPath in preset.Paths)
                    {
                        if (string.IsNullOrWhiteSpace(rawPath))
                            continue;

                        string normalizedPreset = NormalizePresetInput(rawPath);
                        if (string.IsNullOrWhiteSpace(normalizedPreset))
                            continue;

                        if (TryNormalizeUncRoot(normalizedPreset, out string? uncRoot))
                        {
                            string uncId = BuildVolumeIdForUncRoot(uncRoot);
                            if (!seenIds.Contains(uncId) && !onlineUncIds.Contains(uncId))
                                pendingUncRoots.TryAdd(uncId, uncRoot);
                            continue;
                        }

                        if (seenOtherTargets.Add(normalizedPreset))
                            otherPresetPaths.Add(normalizedPreset);
                    }
                }

                if (pendingUncRoots.Count > 0)
                {
                    using var gate = new SemaphoreSlim(4, 4);
                    var probeTasks = pendingUncRoots.Select(async kvp =>
                    {
                        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            (bool online, int err) = await ProbePathReachableAsync(
                                VolumeNativeMethods.EnsureTrailingBackslash(kvp.Value),
                                _networkProbeTimeoutMs,
                                cancellationToken).ConfigureAwait(false);

                            return (VolumeId: kvp.Key, UncRoot: kvp.Value, Online: online, Err: err);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    }).ToArray();

                    var probedResults = Task.WhenAll(probeTasks).GetAwaiter().GetResult();
                    foreach (var r in probedResults)
                    {
                        if (!r.Online && seenIds.Add(r.VolumeId))
                        {
                            hints.Add(new ProtectedVolumeHint
                            {
                                VolumeId = r.VolumeId,
                                DisplayName = r.UncRoot,
                                Kind = VolumeKind.NetworkShare,
                                Status = r.Err == 1460 ? VolumeProbeStatus.OfflineError : VolumeProbeStatus.OfflineDisconnected,
                                UncRoot = r.UncRoot,
                                SourceHint = "BulkPreset",
                                ErrorReason = new Win32Exception(r.Err != 0 ? r.Err : 53).Message
                            });
                        }
                    }
                }

                foreach (string presetPath in otherPresetPaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ResolvedVolumePath? resolved = resolvePathToVolume(presetPath, snapshot);
                    if (resolved != null &&
                        resolved.Volume.Status != VolumeProbeStatus.Online &&
                        seenIds.Add(resolved.Volume.VolumeId))
                    {
                        hints.Add(new ProtectedVolumeHint
                        {
                            VolumeId = resolved.Volume.VolumeId,
                            DisplayName = resolved.Volume.UncRoot ?? resolved.Volume.Label ?? resolved.Volume.DriveLetter ?? presetPath,
                            Kind = resolved.Volume.Kind,
                            Status = resolved.Volume.Status,
                            DriveLetter = resolved.Volume.DriveLetter,
                            UncRoot = resolved.Volume.UncRoot,
                            SourceHint = "BulkPreset",
                            ErrorReason = resolved.Volume.ErrorReason
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Preset reading is strictly best-effort informational protection hints
            }

            return hints;
        }

        internal bool IsPathReachableWithinTimeout(string path, int timeoutMs, CancellationToken cancellationToken, out int win32Error)
        {
            win32Error = 0;
            if (string.IsNullOrWhiteSpace(path))
            {
                win32Error = 3; // ERROR_PATH_NOT_FOUND
                return false;
            }

            if (_pathReachabilityProbeOverride != null)
            {
                (bool ok, int err) = _pathReachabilityProbeOverride(path, timeoutMs);
                win32Error = err;
                return ok;
            }

            int boundedMs = Math.Clamp(timeoutMs, 50, 15000);
            Task<(bool Success, int Err)> probeTask = StartAttributeProbeTask(path);

            try
            {
                if (!probeTask.Wait(boundedMs, cancellationToken))
                {
                    win32Error = 1460; // ERROR_TIMEOUT
                    return false;
                }

                win32Error = probeTask.Result.Err;
                return probeTask.Result.Success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                win32Error = 1460;
                return false;
            }
        }

        internal async Task<(bool Success, int Win32Error)> ProbePathReachableAsync(
            string path,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
                return (false, 3);

            if (_pathReachabilityProbeOverride != null)
                return _pathReachabilityProbeOverride(path, timeoutMs);

            int boundedMs = Math.Clamp(timeoutMs, 50, 15000);
            Task<(bool Success, int Err)> probeTask = StartAttributeProbeTask(path);

            try
            {
                return await probeTask.WaitAsync(TimeSpan.FromMilliseconds(boundedMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return (false, 1460);
            }
        }

        private static Task<(bool Success, int Err)> StartAttributeProbeTask(string path) =>
            Task.Run(() =>
            {
                bool ok = VolumeNativeMethods.TryGetFileAttributes(path, out int lastErr);
                return (Success: ok, Err: lastErr);
            }, CancellationToken.None);

        private bool TryResolveMappedDriveUnc(string path, out string? uncPath)
        {
            if (_mappedDriveUncResolverOverride != null)
            {
                (bool ok, string? resolved) = _mappedDriveUncResolverOverride(path);
                uncPath = resolved;
                return ok && !string.IsNullOrWhiteSpace(resolved);
            }

            return NetworkPathResolver.TryResolveMappedDriveToUnc(path, out uncPath);
        }

        private static string NormalizePresetInput(string rawPath)
        {
            string candidate = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"')).Replace('/', '\\');
            if (candidate.Length == 2 && char.IsLetter(candidate[0]) && candidate[1] == ':')
                candidate += "\\";

            return candidate;
        }
    }
}
