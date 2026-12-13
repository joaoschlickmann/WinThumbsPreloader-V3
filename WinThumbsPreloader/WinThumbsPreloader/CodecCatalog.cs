#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using WinThumbsPreloader.Properties;

namespace WinThumbsPreloader
{
    [Flags]
    public enum CodecFamilyId
    {
        None = 0,
        PsdPsb = 1 << 0,
        Pdf = 1 << 1,
        Illustrator = 1 << 2,
        Eps = 1 << 3,
        InDesign = 1 << 4,
        AdobeXd = 1 << 5,
        Svg = 1 << 6,
        CorelDraw = 1 << 7,
        Affinity = 1 << 8,
        CameraRaw = 1 << 9,
        All = 0x3FF
    }

    public sealed class CodecFamilyInfo
    {
        public CodecFamilyId Id { get; init; }
        public int BitIndex { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string Clsid { get; init; } = string.Empty;
        public string[] Extensions { get; init; } = Array.Empty<string>();
        public int Treatment { get; init; }
        public int ThumbnailCutoff { get; init; }
        public bool DefaultRecommended { get; init; } = true;
    }

    public sealed class ExtensionHandlerStatus
    {
        public string Extension { get; init; } = string.Empty;
        public string? ActiveClsid { get; init; }
        public string ActiveHandlerName { get; init; } = "None";
        public string? ActiveDllPath { get; init; }
        public string? UserChoiceProgId { get; init; }
        public bool IsWinThumbsPreloader { get; init; }
        public bool IsConflict { get; init; }
    }

    public sealed class CodecFamilyStatus
    {
        public CodecFamilyInfo Family { get; init; } = null!;
        public IReadOnlyList<ExtensionHandlerStatus> ExtensionStatuses { get; init; } = Array.Empty<ExtensionHandlerStatus>();
        public bool IsEnabled { get; init; }
        public bool IsPartiallyEnabled { get; init; }
        public bool HasExternalHandler { get; init; }
        public string SummaryHandlerName { get; init; } = "None";
    }

    public sealed class CodecApplyResult
    {
        public int AppliedMask { get; set; }
        public int EnabledFamiliesCount { get; set; }
        public int DisabledFamiliesCount { get; set; }
        public bool MachineScopeApplied { get; set; }
        public bool UserScopeApplied { get; set; }
        public bool BackupRestored { get; set; }
        public bool RequiresElevationForMachineScope { get; set; }
    }

    [SupportedOSPlatform("windows")]
    internal static class CodecCatalog
    {
        public const int AllCodecsMask = (int)CodecFamilyId.All;
        public const string ThumbnailProviderIid = "{E357FCCD-A995-4576-B01F-234630154E96}";

        public static readonly IReadOnlyList<CodecFamilyInfo> Families =
        [
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.PsdPsb,
                BitIndex = 0,
                DisplayName = "Adobe Photoshop (PSD, PSB)",
                Description = "Embedded 1036/1033 preview + lazy PSB row-skipping + ICC CMYK/RGB/Lab",
                Clsid = "{A7F3C101-6B4E-4D28-9E15-8C4A2F01B301}",
                Extensions = [".psd", ".psb"],
                Treatment = 0,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.Pdf,
                BitIndex = 1,
                DisplayName = "PDF Documents (PDFium)",
                Description = "High-fidelity CMYK & transparency rendering via PDFium",
                Clsid = "{A7F3C102-6B4E-4D28-9E15-8C4A2F01B302}",
                Extensions = [".pdf"],
                Treatment = 1,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.Illustrator,
                BitIndex = 2,
                DisplayName = "Adobe Illustrator (AI)",
                Description = "PDF-compatible AI via PDFium + legacy PostScript AI fallback",
                Clsid = "{A7F3C103-6B4E-4D28-9E15-8C4A2F01B303}",
                Extensions = [".ai"],
                Treatment = 1,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.Eps,
                BitIndex = 3,
                DisplayName = "Encapsulated PostScript (EPS)",
                Description = "DOS TIFF/WMF + EPSI + clean-room PostScript Level 3 fallback",
                Clsid = "{A7F3C104-6B4E-4D28-9E15-8C4A2F01B304}",
                Extensions = [".eps"],
                Treatment = 1,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.InDesign,
                BitIndex = 4,
                DisplayName = "Adobe InDesign (INDD, IDML)",
                Description = "Streaming XMP page preview extraction + IDML archive preview",
                Clsid = "{A7F3C105-6B4E-4D28-9E15-8C4A2F01B305}",
                Extensions = [".indd", ".idml"],
                Treatment = 1,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.AdobeXd,
                BitIndex = 5,
                DisplayName = "Adobe XD (XD)",
                Description = "ZIP thumbnail.png extraction with zip-bomb cap",
                Clsid = "{A7F3C106-6B4E-4D28-9E15-8C4A2F01B306}",
                Extensions = [".xd"],
                Treatment = 0,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.Svg,
                BitIndex = 6,
                DisplayName = "SVG & SVGZ Vector Graphics",
                Description = "Fast resvg vector rasterizer (external URLs blocked)",
                Clsid = "{A7F3C107-6B4E-4D28-9E15-8C4A2F01B307}",
                Extensions = [".svg", ".svgz"],
                Treatment = 0,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.CorelDraw,
                BitIndex = 7,
                DisplayName = "CorelDRAW (CDR)",
                Description = "RIFF DISP BMP & ZIP package thumbnail extraction (v4-v27)",
                Clsid = "{A7F3C108-6B4E-4D28-9E15-8C4A2F01B308}",
                Extensions = [".cdr"],
                Treatment = 0,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.Affinity,
                BitIndex = 8,
                DisplayName = "Affinity Suite (AF, AFPHOTO, AFDESIGN, AFPUB)",
                Description = "Native Affinity container Thmb PNG preview extraction",
                Clsid = "{A7F3C109-6B4E-4D28-9E15-8C4A2F01B309}",
                Extensions = [".afphoto", ".afdesign", ".afpub", ".af"],
                Treatment = 0,
                ThumbnailCutoff = 0
            },
            new CodecFamilyInfo
            {
                Id = CodecFamilyId.CameraRaw,
                BitIndex = 9,
                DisplayName = "Camera RAW (DNG, CR2, CR3, NEF, ARW, RAF...)",
                Description = "Embedded JPEG/TIFF/JXL preview + EXIF orientation across 20 RAW formats",
                Clsid = "{A7F3C10A-6B4E-4D28-9E15-8C4A2F01B30A}",
                Extensions =
                [
                    ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".raf", ".orf", ".rw2",
                    ".pef", ".srw", ".3fr", ".fff", ".mrw", ".x3f", ".erf", ".mef", ".rwl", ".iiq"
                ],
                Treatment = 0,
                ThumbnailCutoff = 0
            }
        ];

        private static readonly HashSet<string> OurClsids = new(
            Families.Select(f => f.Clsid),
            StringComparer.OrdinalIgnoreCase);

        public static bool IsOurClsid(string? clsid)
        {
            return !string.IsNullOrWhiteSpace(clsid) && OurClsids.Contains(clsid.Trim());
        }

        public static string MergeEnabledCodecExtensionsIntoSettings(int mask, string? currentExtensionsText = null)
        {
            int sanitizedMask = mask & AllCodecsMask;
            string baseText = currentExtensionsText ?? Settings.Default.ExtensionsText ?? string.Empty;

            var existing = baseText
                .Split([',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Select(ext => ext.Trim().TrimStart('.').ToLowerInvariant())
                .Where(ext => ext.Length > 0)
                .ToList();

            var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            foreach (var family in Families)
            {
                if ((sanitizedMask & (1 << family.BitIndex)) == 0)
                    continue;

                foreach (string ext in family.Extensions)
                {
                    string clean = ext.TrimStart('.').ToLowerInvariant();
                    if (seen.Add(clean))
                        existing.Add(clean);
                }
            }

            existing.Sort(StringComparer.OrdinalIgnoreCase);
            string merged = string.Join(", ", existing);
            if (currentExtensionsText == null)
            {
                Settings.Default.ExtensionsText = merged;
                Settings.Default.Save();
            }

            return merged;
        }
    }
}
