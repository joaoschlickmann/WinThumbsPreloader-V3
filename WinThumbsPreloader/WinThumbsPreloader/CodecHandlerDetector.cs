#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace WinThumbsPreloader
{
    [SupportedOSPlatform("windows")]
    internal static class CodecHandlerDetector
    {
        private const string FileExtsBaseKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";
        private const string WindowsPhotoThumbnailClsid = "{C7657C4A-9F68-40FA-A4DF-96BC08EB3551}";

        private static readonly (string FriendlyName, string[] MatchTokens)[] KnownVendors =
        [
            ("Ardfry PSD Codec", ["Ardfry", "psdcodec"]),
            ("Microsoft PowerToys", ["PowerToys"]),
            ("Adobe Acrobat", ["Adobe", "Acrobat", "PDFPrevHndlr"]),
            ("SageThumbs", ["SageThumbs"]),
            ("MysticThumbs", ["MysticThumbs"]),
            ("SumatraPDF", ["SumatraPDF"])
        ];

        public static IReadOnlyList<CodecFamilyStatus> DetectAllStatuses(RegistryHiveScope scope)
        {
            var result = new List<CodecFamilyStatus>(CodecCatalog.Families.Count);

            foreach (var family in CodecCatalog.Families)
            {
                var extStatuses = new List<ExtensionHandlerStatus>(family.Extensions.Length);
                foreach (string ext in family.Extensions)
                {
                    extStatuses.Add(DetectExtensionStatus(ext, scope));
                }

                bool allOurs = extStatuses.All(s => s.IsWinThumbsPreloader);
                bool anyOurs = extStatuses.Any(s => s.IsWinThumbsPreloader);
                bool anyConflict = extStatuses.Any(s => s.IsConflict);

                result.Add(new CodecFamilyStatus
                {
                    Family = family,
                    ExtensionStatuses = extStatuses,
                    IsEnabled = allOurs,
                    IsPartiallyEnabled = anyOurs && !allOurs,
                    HasExternalHandler = anyConflict,
                    SummaryHandlerName = SummarizeHandlerNames(extStatuses, allOurs)
                });
            }

            return result;
        }

        public static string? SanitizeProgId(string? rawProgId)
        {
            if (string.IsNullOrWhiteSpace(rawProgId))
                return null;

            string trimmed = rawProgId.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 256)
                return null;

            if (trimmed.Contains("..", StringComparison.Ordinal))
                return null;

            foreach (char c in trimmed)
            {
                if (c == '\\' || c == '/' || c == '\0' || char.IsControl(c))
                    return null;
            }

            return trimmed;
        }

        public static string? ReadUserChoiceProgId(string ext, RegistryHiveScope scope)
        {
            using var key = scope.OpenUserKey($@"{FileExtsBaseKey}\{ext}\UserChoice", writable: false);
            return SanitizeProgId(key?.GetValue("ProgId")?.ToString());
        }

        private static string SummarizeHandlerNames(List<ExtensionHandlerStatus> extStatuses, bool allOurs)
        {
            if (allOurs)
                return "WinThumbsPreloader Codecs";

            var distinctNames = extStatuses
                .Select(s => s.ActiveHandlerName)
                .Where(n => !string.Equals(n, "None", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinctNames.Count == 0)
                return "None";
            if (distinctNames.Count == 1)
                return distinctNames[0];

            return string.Join(" / ", distinctNames.Take(2)) + (distinctNames.Count > 2 ? " ..." : string.Empty);
        }

        private static ExtensionHandlerStatus DetectExtensionStatus(string ext, RegistryHiveScope scope)
        {
            string? userChoiceProgId = ReadUserChoiceProgId(ext, scope);
            string? activeClsid = scope.IsSystemDefault
                ? QuerySystemAssociationThumbnailClsid(ext)
                : null;

            if (string.IsNullOrWhiteSpace(activeClsid))
            {
                activeClsid = ResolveThumbnailClsidFromScope(ext, userChoiceProgId, scope);
            }

            if (string.IsNullOrWhiteSpace(activeClsid))
            {
                return new ExtensionHandlerStatus
                {
                    Extension = ext,
                    ActiveClsid = null,
                    ActiveHandlerName = "None",
                    ActiveDllPath = null,
                    UserChoiceProgId = userChoiceProgId,
                    IsWinThumbsPreloader = false,
                    IsConflict = false
                };
            }

            bool isOurs = CodecCatalog.IsOurClsid(activeClsid);
            string? dllPath = ResolveInprocServerPath(activeClsid, scope);
            string handlerName = ResolveFriendlyHandlerName(activeClsid, dllPath, scope, isOurs);

            return new ExtensionHandlerStatus
            {
                Extension = ext,
                ActiveClsid = activeClsid,
                ActiveHandlerName = handlerName,
                ActiveDllPath = dllPath,
                UserChoiceProgId = userChoiceProgId,
                IsWinThumbsPreloader = isOurs,
                IsConflict = !isOurs
            };
        }

        private static string? ResolveThumbnailClsidFromScope(
            string ext,
            string? userChoiceProgId,
            RegistryHiveScope scope)
        {
            // Precedence mirrors Windows Shell Explorer resolution:
            // 1) UserChoice ProgId\ShellEx
            if (!string.IsNullOrWhiteSpace(userChoiceProgId))
            {
                string? val = ReadMergedClassDefault(
                    $@"Software\Classes\{userChoiceProgId}\ShellEx\{CodecCatalog.ThumbnailProviderIid}",
                    scope);
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }

            // 2) Direct .ext\ShellEx
            string? direct = ReadMergedClassDefault(
                $@"Software\Classes\{ext}\ShellEx\{CodecCatalog.ThumbnailProviderIid}",
                scope);
            if (!string.IsNullOrWhiteSpace(direct))
                return direct;

            // 3) Default ProgId of .ext -> <ProgId>\ShellEx
            string? defaultProgId = SanitizeProgId(ReadMergedClassDefault($@"Software\Classes\{ext}", scope));
            if (!string.IsNullOrWhiteSpace(defaultProgId))
            {
                string? progVal = ReadMergedClassDefault(
                    $@"Software\Classes\{defaultProgId}\ShellEx\{CodecCatalog.ThumbnailProviderIid}",
                    scope);
                if (!string.IsNullOrWhiteSpace(progVal))
                    return progVal;
            }

            // 4) SystemFileAssociations\.ext\ShellEx
            string? sfa = ReadMergedClassDefault(
                $@"Software\Classes\SystemFileAssociations\{ext}\ShellEx\{CodecCatalog.ThumbnailProviderIid}",
                scope);
            return !string.IsNullOrWhiteSpace(sfa) ? sfa : null;
        }

        private static string? ReadMergedClassDefault(string subKey, RegistryHiveScope scope)
        {
            using (var userKey = scope.OpenUserKey(subKey, writable: false))
            {
                string? val = userKey?.GetValue(string.Empty)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }

            using (var machineKey = scope.OpenMachineKey(subKey, writable: false))
            {
                string? val = machineKey?.GetValue(string.Empty)?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val))
                    return val;
            }

            return null;
        }

        private static string? ResolveInprocServerPath(string clsid, RegistryHiveScope scope)
        {
            string? raw = ReadMergedClassDefault($@"Software\Classes\CLSID\{clsid}\InprocServer32", scope);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return Environment.ExpandEnvironmentVariables(raw).Trim().Trim('"');
        }

        private static string ResolveFriendlyHandlerName(
            string clsid,
            string? dllPath,
            RegistryHiveScope scope,
            bool isOurs)
        {
            if (isOurs)
                return "WinThumbsPreloader Codecs";

            if (string.Equals(clsid, WindowsPhotoThumbnailClsid, StringComparison.OrdinalIgnoreCase))
                return "Windows Photo Thumbnail Provider";

            string? clsidLabel = ReadMergedClassDefault($@"Software\Classes\CLSID\{clsid}", scope);
            string combinedHint = $"{clsidLabel} {dllPath}";
            string? versionBestName = null;

            if (!string.IsNullOrWhiteSpace(dllPath) && File.Exists(dllPath) && !PathSecurity.IsReparsePoint(dllPath))
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(dllPath);
                    combinedHint = $"{combinedHint} {vi.CompanyName} {vi.ProductName} {vi.FileDescription}";
                    versionBestName = !string.IsNullOrWhiteSpace(vi.ProductName)
                        ? vi.ProductName.Trim()
                        : (!string.IsNullOrWhiteSpace(vi.FileDescription) ? vi.FileDescription.Trim() : null);
                }
                catch { }
            }

            string? knownVendor = TryMatchKnownVendor(combinedHint);
            if (knownVendor != null)
                return knownVendor;

            if (!string.IsNullOrWhiteSpace(versionBestName))
                return versionBestName;
            if (!string.IsNullOrWhiteSpace(clsidLabel))
                return clsidLabel.Trim();
            if (!string.IsNullOrWhiteSpace(dllPath))
                return Path.GetFileName(dllPath);

            return clsid;
        }

        private static string? TryMatchKnownVendor(string combinedHint)
        {
            foreach (var (friendlyName, tokens) in KnownVendors)
            {
                foreach (string token in tokens)
                {
                    if (combinedHint.Contains(token, StringComparison.OrdinalIgnoreCase))
                        return friendlyName;
                }
            }

            return null;
        }

        private static string? QuerySystemAssociationThumbnailClsid(string ext)
        {
            try
            {
                uint cch = 128;
                var sb = new StringBuilder((int)cch);
                int hr = AssocQueryStringW(
                    0, // ASSOCF_NONE
                    16, // ASSOCSTR_SHELLEXTENSION
                    ext,
                    CodecCatalog.ThumbnailProviderIid,
                    sb,
                    ref cch);

                if (hr == 0 && sb.Length > 0)
                    return sb.ToString().Trim();

                if (cch > 128 && cch <= 1024)
                {
                    sb = new StringBuilder((int)cch);
                    hr = AssocQueryStringW(0, 16, ext, CodecCatalog.ThumbnailProviderIid, sb, ref cch);
                    if (hr == 0 && sb.Length > 0)
                        return sb.ToString().Trim();
                }
            }
            catch { }
            return null;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int AssocQueryStringW(
            uint flags,
            uint str,
            string pszAssoc,
            string pszExtra,
            StringBuilder pszOut,
            ref uint pcchOut);
    }
}
