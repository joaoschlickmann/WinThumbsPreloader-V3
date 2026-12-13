#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    internal sealed class CodecBackupManifest
    {
        public int Version { get; set; } = 1;
        public Dictionary<string, CodecBackupEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class CodecBackupEntry
    {
        public string Hive { get; set; } = "HKCU";
        public string SubKey { get; set; } = string.Empty;
        public string Kind { get; set; } = "ShellEx";
        public bool KeyExistedBefore { get; set; }
        public string? PreviousDefaultValue { get; set; }
        public bool PreviousTreatmentExisted { get; set; }
        public int? PreviousTreatment { get; set; }
        public bool PreviousCutoffExisted { get; set; }
        public int? PreviousCutoff { get; set; }
        public string? InstalledClsid { get; set; }
    }

    [SupportedOSPlatform("windows")]
    internal static class CodecBackupStore
    {
        private const int MaxBackupFileBytes = 1_048_576;

        private static readonly JsonSerializerOptions BackupJsonOptions = new()
        {
            WriteIndented = true,
            MaxDepth = 16
        };

        public static string GetDefaultBackupFilePath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "WinThumbsPreloader", "codecs-backup.json");
        }

        public static CodecBackupManifest LoadBackupManifest(string backupPath)
        {
            try
            {
                if (!File.Exists(backupPath))
                    return new CodecBackupManifest();

                if (PathSecurity.HasReparsePointOrJunctionInPath(backupPath, rejectAnyLeafOrParentReparsePoint: true))
                {
                    WriteLine($"Refusing to load codec backup from unsafe path: {backupPath}", LoggingFrequency.AllLogging);
                    return new CodecBackupManifest();
                }

                var fi = new FileInfo(backupPath);
                if (fi.Length == 0 || fi.Length > MaxBackupFileBytes)
                {
                    WriteLine($"Codec backup file size out of safe bounds ({fi.Length} bytes); ignoring.", LoggingFrequency.AllLogging);
                    return new CodecBackupManifest();
                }

                string json = File.ReadAllText(backupPath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<CodecBackupManifest>(json, BackupJsonOptions);
                if (parsed?.Entries != null)
                {
                    return new CodecBackupManifest
                    {
                        Version = parsed.Version,
                        Entries = new Dictionary<string, CodecBackupEntry>(parsed.Entries, StringComparer.OrdinalIgnoreCase)
                    };
                }
            }
            catch (Exception ex)
            {
                WriteLine($"Failed reading codec backup manifest: {ex.Message}", LoggingFrequency.AllLogging);
            }

            return new CodecBackupManifest();
        }

        public static void SaveOrDeleteBackupManifest(string backupPath, CodecBackupManifest manifest)
        {
            if (manifest.Entries.Count == 0)
            {
                try
                {
                    if (File.Exists(backupPath) && !PathSecurity.HasReparsePointOrJunctionInPath(backupPath, rejectAnyLeafOrParentReparsePoint: true))
                    {
                        File.Delete(backupPath);
                    }
                }
                catch { }
                return;
            }

            string? dir = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                PathSecurity.EnsureSafeDirectoryExists(dir, rejectAnyLeafOrParentReparsePoint: true);
            }

            if (PathSecurity.HasReparsePointOrJunctionInPath(backupPath, rejectAnyLeafOrParentReparsePoint: true))
            {
                throw new InvalidOperationException($"Refusing to write codec backup to unsafe path: {backupPath}");
            }

            string json = JsonSerializer.Serialize(manifest, BackupJsonOptions);
            string tempPath = backupPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                File.Move(tempPath, backupPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
            }
        }

        public static bool HasMachineLevelBackupEntries(string backupPath)
        {
            var manifest = LoadBackupManifest(backupPath);
            foreach (var entry in manifest.Entries.Values)
            {
                if (string.Equals(entry.Hive, "HKLM", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static void WriteExtensionMetadataWithBackup(
            RegistryHiveTarget target,
            string extClassKey,
            CodecFamilyInfo family,
            RegistryHiveScope scope,
            CodecBackupManifest manifest)
        {
            string hiveName = target == RegistryHiveTarget.Machine ? "HKLM" : "HKCU";
            string entryKey = $"{hiveName}|META|{extClassKey}";
            if (!manifest.Entries.ContainsKey(entryKey))
            {
                using var existing = scope.OpenTargetKey(target, extClassKey, writable: false);
                bool existed = existing != null;
                int? prevTreatment = TryReadIntValue(existing, "Treatment", out bool hasTreatment);
                int? prevCutoff = TryReadIntValue(existing, "ThumbnailCutoff", out bool hasCutoff);

                manifest.Entries[entryKey] = new CodecBackupEntry
                {
                    Hive = hiveName,
                    SubKey = extClassKey,
                    Kind = "ExtensionMetadata",
                    KeyExistedBefore = existed,
                    PreviousTreatmentExisted = hasTreatment,
                    PreviousTreatment = prevTreatment,
                    PreviousCutoffExisted = hasCutoff,
                    PreviousCutoff = prevCutoff,
                    InstalledClsid = family.Clsid
                };
            }

            using var key = scope.OpenTargetKey(target, extClassKey, writable: true);
            if (key != null)
            {
                key.SetValue("Treatment", family.Treatment, RegistryValueKind.DWord);
                key.SetValue("ThumbnailCutoff", family.ThumbnailCutoff, RegistryValueKind.DWord);
            }
        }

        public static void WriteShellExWithBackup(
            RegistryHiveTarget target,
            string shellExSubKey,
            string clsid,
            RegistryHiveScope scope,
            CodecBackupManifest manifest)
        {
            string hiveName = target == RegistryHiveTarget.Machine ? "HKLM" : "HKCU";
            string entryKey = $"{hiveName}|SHELLEX|{shellExSubKey}";

            using var existing = scope.OpenTargetKey(target, shellExSubKey, writable: false);
            string? currentDefault = existing?.GetValue(string.Empty)?.ToString();

            // Idempotency: preserve the original backup even across repeated Apply calls.
            if (!manifest.Entries.ContainsKey(entryKey) && !CodecCatalog.IsOurClsid(currentDefault))
            {
                manifest.Entries[entryKey] = new CodecBackupEntry
                {
                    Hive = hiveName,
                    SubKey = shellExSubKey,
                    Kind = "ShellEx",
                    KeyExistedBefore = existing != null,
                    PreviousDefaultValue = currentDefault,
                    InstalledClsid = clsid
                };
            }

            using var key = scope.OpenTargetKey(target, shellExSubKey, writable: true);
            key?.SetValue(string.Empty, clsid, RegistryValueKind.String);
        }

        public static void RestoreFamilyEntries(
            CodecFamilyInfo family,
            RegistryHiveScope scope,
            CodecBackupManifest manifest,
            CodecApplyResult result)
        {
            var keysToRemove = new List<string>();

            foreach (var kvp in manifest.Entries)
            {
                var entry = kvp.Value;
                if (!string.Equals(entry.InstalledClsid, family.Clsid, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isMachine = string.Equals(entry.Hive, "HKLM", StringComparison.OrdinalIgnoreCase);
                if (isMachine && !scope.MachineWritable)
                    continue;

                RestoreEntry(entry, scope, isMachine ? RegistryHiveTarget.Machine : RegistryHiveTarget.User);
                result.BackupRestored = true;
                keysToRemove.Add(kvp.Key);
            }

            foreach (string k in keysToRemove)
                manifest.Entries.Remove(k);
        }

        public static void CleanIfStillOurClsid(
            string shellExSubKey,
            string clsid,
            RegistryHiveScope scope,
            RegistryHiveTarget target)
        {
            using var existing = scope.OpenTargetKey(target, shellExSubKey, writable: false);
            string? val = existing?.GetValue(string.Empty)?.ToString();
            if (string.Equals(val, clsid, StringComparison.OrdinalIgnoreCase))
                DeleteKeyAndEmptyParentShellEx(shellExSubKey, scope, target);
        }

        private static void RestoreEntry(CodecBackupEntry entry, RegistryHiveScope scope, RegistryHiveTarget target)
        {
            if (string.Equals(entry.Kind, "ShellEx", StringComparison.OrdinalIgnoreCase))
            {
                if (entry.KeyExistedBefore)
                {
                    using var key = scope.OpenTargetKey(target, entry.SubKey, writable: true);
                    if (key != null)
                    {
                        if (entry.PreviousDefaultValue != null)
                            key.SetValue(string.Empty, entry.PreviousDefaultValue, RegistryValueKind.String);
                        else
                            key.DeleteValue(string.Empty, throwOnMissingValue: false);
                    }
                }
                else
                {
                    DeleteKeyAndEmptyParentShellEx(entry.SubKey, scope, target);
                }
                return;
            }

            if (string.Equals(entry.Kind, "ExtensionMetadata", StringComparison.OrdinalIgnoreCase))
            {
                using (var key = scope.OpenTargetKey(target, entry.SubKey, writable: true))
                {
                    if (key != null)
                    {
                        if (entry.PreviousTreatmentExisted && entry.PreviousTreatment.HasValue)
                            key.SetValue("Treatment", entry.PreviousTreatment.Value, RegistryValueKind.DWord);
                        else
                            key.DeleteValue("Treatment", throwOnMissingValue: false);

                        if (entry.PreviousCutoffExisted && entry.PreviousCutoff.HasValue)
                            key.SetValue("ThumbnailCutoff", entry.PreviousCutoff.Value, RegistryValueKind.DWord);
                        else
                            key.DeleteValue("ThumbnailCutoff", throwOnMissingValue: false);
                    }
                }

                if (!entry.KeyExistedBefore)
                    DeleteSubKeyIfCompletelyEmpty(entry.SubKey, scope, target);
            }
        }

        private static void DeleteKeyAndEmptyParentShellEx(
            string shellExSubKey,
            RegistryHiveScope scope,
            RegistryHiveTarget target)
        {
            scope.DeleteTargetSubKey(target, shellExSubKey);
            int lastSlash = shellExSubKey.LastIndexOf('\\');
            if (lastSlash > 0)
            {
                string parentShellEx = shellExSubKey.Substring(0, lastSlash);
                if (parentShellEx.EndsWith(@"\ShellEx", StringComparison.OrdinalIgnoreCase))
                    DeleteSubKeyIfCompletelyEmpty(parentShellEx, scope, target);
            }
        }

        private static void DeleteSubKeyIfCompletelyEmpty(
            string subKey,
            RegistryHiveScope scope,
            RegistryHiveTarget target)
        {
            bool empty = false;
            using (var key = scope.OpenTargetKey(target, subKey, writable: false))
            {
                if (key != null && key.SubKeyCount == 0 && key.ValueCount == 0)
                    empty = true;
            }

            if (empty)
                scope.DeleteTargetSubKey(target, subKey);
        }

        private static int? TryReadIntValue(RegistryKey? key, string name, out bool exists)
        {
            exists = false;
            if (key == null)
                return null;

            object? raw = key.GetValue(name);
            if (raw == null)
                return null;

            exists = true;
            if (raw is int i)
                return i;
            return int.TryParse(raw.ToString(), out int parsed) ? parsed : null;
        }
    }
}
