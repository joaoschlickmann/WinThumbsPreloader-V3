#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace WinThumbsPreloader
{
    [SupportedOSPlatform("windows")]
    public static class CodecManager
    {
        public const int AllCodecsMask = CodecCatalog.AllCodecsMask;
        public const string ThumbnailProviderIid = CodecCatalog.ThumbnailProviderIid;
        private const string SurrogateAppId = "{AB8902B4-09CA-4BB6-B78D-A8F59079A8D5}";
        private const string ShellApprovedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";

        public static readonly IReadOnlyList<CodecFamilyInfo> Families = CodecCatalog.Families;

        public static bool IsOurClsid(string? clsid) => CodecCatalog.IsOurClsid(clsid);

        public static string BuildApplyCliArguments(int mask)
        {
            return $"-apply-codecs -codecs-mask:0x{mask & AllCodecsMask:X3}";
        }

        public static string GetBundledCodecsDirectory()
        {
            return Path.Combine(AppContext.BaseDirectory, "Codecs");
        }

        public static string GetBundledCodecDllPath()
        {
            return Path.Combine(GetBundledCodecsDirectory(), "WinThumbsCodecs.dll");
        }

        public static bool AreBundledCodecsPresent(out string? errorMessage)
        {
            string codecsDir = GetBundledCodecsDirectory();
            string mainDll = GetBundledCodecDllPath();
            string pdfiumDll = Path.Combine(codecsDir, "pdfium.dll");

            if (!Directory.Exists(codecsDir) || PathSecurity.HasReparsePointOrJunctionInPath(codecsDir))
            {
                errorMessage = $"Bundled Codecs folder is missing or unsafe: {codecsDir}";
                return false;
            }

            if (!File.Exists(mainDll) || PathSecurity.IsReparsePoint(mainDll))
            {
                errorMessage = $"WinThumbsCodecs.dll was not found at {mainDll}";
                return false;
            }

            if (!File.Exists(pdfiumDll) || PathSecurity.IsReparsePoint(pdfiumDll))
            {
                errorMessage = $"pdfium.dll was not found at {pdfiumDll}";
                return false;
            }

            errorMessage = null;
            return true;
        }

        public static string GetDefaultBackupFilePath() => CodecBackupStore.GetDefaultBackupFilePath();

        public static IReadOnlyList<CodecFamilyStatus> DetectAllStatuses(RegistryHiveScope? scope = null)
        {
            return CodecHandlerDetector.DetectAllStatuses(scope ?? RegistryHiveScope.SystemDefault);
        }

        public static bool HasMachineLevelCodecsOrBackup(
            RegistryHiveScope? scope = null,
            string? backupPathOverride = null)
        {
            var effectiveScope = scope ?? RegistryHiveScope.SystemDefault;
            foreach (var family in Families)
            {
                using var clsidKey = effectiveScope.OpenMachineKey($@"Software\Classes\CLSID\{family.Clsid}", writable: false);
                if (clsidKey != null)
                    return true;
            }

            string backupPath = string.IsNullOrWhiteSpace(backupPathOverride)
                ? GetDefaultBackupFilePath()
                : backupPathOverride;
            return CodecBackupStore.HasMachineLevelBackupEntries(backupPath);
        }

        public static CodecApplyResult ApplyCodecSelection(
            int mask,
            RegistryHiveScope? scope = null,
            string? backupPathOverride = null,
            string? dllPathOverride = null,
            bool broadcastShellChange = true)
        {
            int sanitizedMask = mask & AllCodecsMask;
            var effectiveScope = scope ?? RegistryHiveScope.SystemDefault;
            string backupPath = string.IsNullOrWhiteSpace(backupPathOverride)
                ? GetDefaultBackupFilePath()
                : backupPathOverride;
            string dllPath = string.IsNullOrWhiteSpace(dllPathOverride)
                ? GetBundledCodecDllPath()
                : dllPathOverride;

            if (sanitizedMask != 0 &&
                (!File.Exists(dllPath) || PathSecurity.HasReparsePointOrJunctionInPath(dllPath)))
            {
                throw new InvalidOperationException($"Codec DLL missing or blocked by path security: {dllPath}");
            }

            var manifest = CodecBackupStore.LoadBackupManifest(backupPath);
            var applyResult = new CodecApplyResult
            {
                AppliedMask = sanitizedMask,
                RequiresElevationForMachineScope = !effectiveScope.MachineWritable
            };

            foreach (var family in Families)
            {
                bool enable = (sanitizedMask & (1 << family.BitIndex)) != 0;
                if (enable)
                {
                    EnableFamily(family, dllPath, effectiveScope, manifest, applyResult);
                    applyResult.EnabledFamiliesCount++;
                }
                else
                {
                    DisableFamily(family, effectiveScope, manifest, applyResult);
                    applyResult.DisabledFamiliesCount++;
                }
            }

            CodecBackupStore.SaveOrDeleteBackupManifest(backupPath, manifest);

            if (effectiveScope.IsSystemDefault)
            {
                RecycleThumbnailSurrogateHosts();
                if (broadcastShellChange)
                    RegistryHiveScope.BroadcastShellSettingsChange();
            }

            return applyResult;
        }

        public static CodecApplyResult UninstallAllCodecs(
            RegistryHiveScope? scope = null,
            string? backupPathOverride = null,
            bool broadcastShellChange = true)
        {
            return ApplyCodecSelection(
                mask: 0,
                scope: scope,
                backupPathOverride: backupPathOverride,
                dllPathOverride: null,
                broadcastShellChange: broadcastShellChange);
        }

        public static string MergeEnabledCodecExtensionsIntoSettings(int mask, string? currentExtensionsText = null)
        {
            return CodecCatalog.MergeEnabledCodecExtensionsIntoSettings(mask, currentExtensionsText);
        }

        internal static string? SanitizeProgId(string? rawProgId) => CodecHandlerDetector.SanitizeProgId(rawProgId);

        public static void RecycleThumbnailSurrogateHosts()
        {
            try
            {
                int currentSessionId = Process.GetCurrentProcess().SessionId;
                foreach (Process proc in Process.GetProcessesByName("dllhost"))
                {
                    try
                    {
                        if (proc.SessionId != currentSessionId)
                            continue;

                        string? cmdLine = TryGetProcessCommandLine(proc);
                        if (!string.IsNullOrWhiteSpace(cmdLine) &&
                            cmdLine.Contains(SurrogateAppId, StringComparison.OrdinalIgnoreCase))
                        {
                            proc.Kill();
                            proc.WaitForExit(2000);
                        }
                    }
                    catch { }
                    finally
                    {
                        proc.Dispose();
                    }
                }
            }
            catch { }
        }

        internal static string? ReadProcessCommandLineFromUnicodeStringBuffer(IntPtr buffer, int bufferSize)
        {
            int ptrOffset = IntPtr.Size == 8 ? 8 : 4;
            int minHeaderSize = IntPtr.Size == 8 ? 16 : 8;
            if (buffer == IntPtr.Zero || bufferSize < minHeaderSize)
                return null;

            ushort lengthBytes = (ushort)Marshal.ReadInt16(buffer, 0);
            IntPtr strPtr = Marshal.ReadIntPtr(buffer, ptrOffset);
            if (strPtr == IntPtr.Zero || lengthBytes == 0 || (lengthBytes & 1) != 0 || lengthBytes > bufferSize)
                return null;

            long baseAddr = buffer.ToInt64();
            long strAddr = strPtr.ToInt64();
            if (strAddr < baseAddr || strAddr - baseAddr > bufferSize - lengthBytes)
                return null;

            return Marshal.PtrToStringUni(strPtr, lengthBytes / 2);
        }

        private static void EnableFamily(
            CodecFamilyInfo family,
            string dllPath,
            RegistryHiveScope scope,
            CodecBackupManifest manifest,
            CodecApplyResult result)
        {
            // 1. Register COM InprocServer32 (HKCU + HKLM when elevated). NEVER set DisableProcessIsolation.
            if (RegisterFamilyComServer(family, dllPath, scope, RegistryHiveTarget.User))
                result.UserScopeApplied = true;

            if (scope.MachineWritable)
            {
                if (RegisterFamilyComServer(family, dllPath, scope, RegistryHiveTarget.Machine))
                    result.MachineScopeApplied = true;

                using var approvedKey = scope.OpenMachineKey(ShellApprovedKey, writable: true);
                approvedKey?.SetValue(family.Clsid, $"WinThumbsPreloader - {family.DisplayName}", RegistryValueKind.String);
            }

            // 2. Register per-extension ShellEx + Treatment + ThumbnailCutoff and UserChoice ProgId override (without modifying UserChoice!).
            foreach (string ext in family.Extensions)
            {
                string extClassKey = $@"Software\Classes\{ext}";
                CodecBackupStore.WriteExtensionMetadataWithBackup(RegistryHiveTarget.User, extClassKey, family, scope, manifest);
                CodecBackupStore.WriteShellExWithBackup(RegistryHiveTarget.User, $@"{extClassKey}\ShellEx\{ThumbnailProviderIid}", family.Clsid, scope, manifest);

                if (scope.MachineWritable)
                {
                    CodecBackupStore.WriteExtensionMetadataWithBackup(RegistryHiveTarget.Machine, extClassKey, family, scope, manifest);
                    CodecBackupStore.WriteShellExWithBackup(RegistryHiveTarget.Machine, $@"{extClassKey}\ShellEx\{ThumbnailProviderIid}", family.Clsid, scope, manifest);
                }

                string? userChoiceProgId = CodecHandlerDetector.ReadUserChoiceProgId(ext, scope);
                if (!string.IsNullOrWhiteSpace(userChoiceProgId))
                {
                    string progShellEx = $@"Software\Classes\{userChoiceProgId}\ShellEx\{ThumbnailProviderIid}";
                    CodecBackupStore.WriteShellExWithBackup(RegistryHiveTarget.User, progShellEx, family.Clsid, scope, manifest);
                }
            }
        }

        private static bool RegisterFamilyComServer(
            CodecFamilyInfo family,
            string dllPath,
            RegistryHiveScope scope,
            RegistryHiveTarget target)
        {
            string clsidRootSubKey = $@"Software\Classes\CLSID\{family.Clsid}";
            string inprocSubKey = $@"{clsidRootSubKey}\InprocServer32";

            using (var clsidKey = scope.OpenTargetKey(target, clsidRootSubKey, writable: true))
            {
                clsidKey?.SetValue(string.Empty, $"WinThumbsPreloader - {family.DisplayName}", RegistryValueKind.String);
            }

            using var inprocKey = scope.OpenTargetKey(target, inprocSubKey, writable: true);
            if (inprocKey == null)
                return false;

            inprocKey.SetValue(string.Empty, dllPath, RegistryValueKind.String);
            inprocKey.SetValue("ThreadingModel", "Apartment", RegistryValueKind.String);
            return true;
        }

        private static void DisableFamily(
            CodecFamilyInfo family,
            RegistryHiveScope scope,
            CodecBackupManifest manifest,
            CodecApplyResult result)
        {
            CodecBackupStore.RestoreFamilyEntries(family, scope, manifest, result);

            // Also defensively clean any dangling our-CLSID references on family extensions / UserChoice ProgIds even if backup was missing.
            foreach (string ext in family.Extensions)
            {
                CodecBackupStore.CleanIfStillOurClsid($@"Software\Classes\{ext}\ShellEx\{ThumbnailProviderIid}", family.Clsid, scope, RegistryHiveTarget.User);
                if (scope.MachineWritable)
                {
                    CodecBackupStore.CleanIfStillOurClsid($@"Software\Classes\{ext}\ShellEx\{ThumbnailProviderIid}", family.Clsid, scope, RegistryHiveTarget.Machine);
                }

                string? userChoiceProgId = CodecHandlerDetector.ReadUserChoiceProgId(ext, scope);
                if (!string.IsNullOrWhiteSpace(userChoiceProgId))
                {
                    CodecBackupStore.CleanIfStillOurClsid($@"Software\Classes\{userChoiceProgId}\ShellEx\{ThumbnailProviderIid}", family.Clsid, scope, RegistryHiveTarget.User);
                }
            }

            // Remove COM registration for this disabled family CLSID.
            scope.DeleteUserSubKeyTree($@"Software\Classes\CLSID\{family.Clsid}");
            if (scope.MachineWritable)
            {
                scope.DeleteMachineSubKeyTree($@"Software\Classes\CLSID\{family.Clsid}");
                try
                {
                    using var approvedKey = scope.OpenMachineKey(ShellApprovedKey, writable: true);
                    approvedKey?.DeleteValue(family.Clsid, throwOnMissingValue: false);
                }
                catch { }
            }
        }

        private static string? TryGetProcessCommandLine(Process process)
        {
            const int ProcessCommandLineInformation = 60;
            int bufferSize = 4096;
            IntPtr buffer = IntPtr.Zero;
            try
            {
                buffer = Marshal.AllocHGlobal(bufferSize);
                int status = NtQueryInformationProcess(
                    process.Handle,
                    ProcessCommandLineInformation,
                    buffer,
                    bufferSize,
                    out int needed);

                if (status != 0 && needed > bufferSize && needed <= 65536)
                {
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    bufferSize = needed;
                    buffer = Marshal.AllocHGlobal(bufferSize);
                    status = NtQueryInformationProcess(
                        process.Handle,
                        ProcessCommandLineInformation,
                        buffer,
                        bufferSize,
                        out _);
                }

                return status == 0
                    ? ReadProcessCommandLineFromUnicodeStringBuffer(buffer, bufferSize)
                    : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(buffer);
            }
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle,
            int processInformationClass,
            IntPtr processInformation,
            int processInformationLength,
            out int returnLength);
    }
}
