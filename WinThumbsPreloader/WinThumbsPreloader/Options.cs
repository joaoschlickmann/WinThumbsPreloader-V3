using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    sealed class Options
    {
        public bool badOrNoArguments;
        public bool includeNestedDirectories;
        public bool silentMode;
        public bool isScheduled;
        public bool multiThreaded;
        public bool startMinimized;
        public bool reopenSettings;
        public bool reopenOptimizer;
        public bool reopenCodecs;
        public bool openBulkPreloader;
        public bool applyOptimizations;
        public bool hasExplicitOptimizationProfile;
        public int optimizationProfileMask;
        public int optimizationIconCacheKb = 8192;
        public bool restoreDefaults;
        public bool applyCodecs;
        public int codecsMask;
        public bool uninstallCodecs;
        public bool shutdownExisting;
        public bool catalogDrives;
        public bool cleanOrphans;
        public bool dryRunOrphans;
        public bool logicalOnlyOrphans;
        public bool compactOrphans;
        public bool noSyncBackupOrphans;
        public bool unknownFlagProvided;
        public bool invalidPathProvided;
        public string invalidPath = string.Empty;
        public int threadCount;
        public int maxParallelInstances = 0;
        public List<string> paths = new List<string>();

        public bool IsGuiLaunch =>
            !applyOptimizations &&
            !restoreDefaults &&
            !applyCodecs &&
            !uninstallCodecs &&
            !shutdownExisting &&
            !catalogDrives &&
            !cleanOrphans &&
            !unknownFlagProvided &&
            (startMinimized || openBulkPreloader || badOrNoArguments || paths == null || paths.Count == 0);

        public Options(string[] arguments)
        {
            WriteLine("Starting to parse arguments. - Options(string[] arguments)", LoggingFrequency.AllLogging);

            // Default options
            if (arguments == null || arguments.Length == 0)
            {
                badOrNoArguments = true;
                WriteLine("No arguments provided.", LoggingFrequency.AllLogging);
                return;
            }

            includeNestedDirectories = false;
            silentMode = false;
            isScheduled = false;
            multiThreaded = Properties.Settings.Default.Multithreaded;
            startMinimized = false;
            threadCount = -1;
            maxParallelInstances = 0;

            for (int i = 0; i < arguments.Length; i++)
            {
                string arg = arguments[i]?.Trim() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(arg))
                {
                    WriteLine("Empty argument provided.", LoggingFrequency.AllLogging);
                    badOrNoArguments = true;
                    return;
                }

                // Terminal / mode-switching flags
                if (arg.Equals("-startminimized", StringComparison.OrdinalIgnoreCase))
                {
                    startMinimized = true;
                    break;
                }
                if (arg.Equals("-reopensettings", StringComparison.OrdinalIgnoreCase))
                {
                    reopenSettings = true;
                    break;
                }
                if (arg.Equals("-reopenoptimizer", StringComparison.OrdinalIgnoreCase))
                {
                    reopenOptimizer = true;
                    break;
                }
                if (arg.Equals("-reopencodecs", StringComparison.OrdinalIgnoreCase))
                {
                    reopenCodecs = true;
                    break;
                }
                if (arg.Equals("-b", StringComparison.OrdinalIgnoreCase))
                {
                    openBulkPreloader = true;
                    break;
                }
                if (arg.Equals("-apply-codecs", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseApplyCodecsArgs(arguments, i))
                        return;
                    break;
                }
                if (arg.Equals("-uninstall-codecs", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < arguments.Length)
                    {
                        FailWithUnknownFlag();
                        return;
                    }
                    uninstallCodecs = true;
                    break;
                }
                if (arg.Equals("-apply-optimizations", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryParseApplyOptimizationsArgs(arguments, i))
                        return;
                    break;
                }
                if (arg.Equals("-restore-defaults", StringComparison.OrdinalIgnoreCase))
                {
                    restoreDefaults = true;
                    break;
                }
                if (arg.Equals("-shutdown", StringComparison.OrdinalIgnoreCase))
                {
                    shutdownExisting = true;
                    break;
                }

                // Preloader / catalog / orphan modifier flags
                if (TryParseStandardFlag(arg))
                {
                    continue;
                }

                // Paths
                if (TryAddPath(arg) || TryAddCommaSeparatedPaths(arg))
                {
                    continue;
                }

                string trimmedArg = arg.Trim().Trim('"');
                if (trimmedArg.StartsWith("-", StringComparison.Ordinal))
                {
                    WriteLine("Unrecognized CLI flag: " + trimmedArg, LoggingFrequency.AllLogging);
                    FailWithUnknownFlag();
                    return;
                }

                WriteLine("Invalid path argument: " + arg, LoggingFrequency.AllLogging);
                invalidPathProvided = true;
                invalidPath = trimmedArg;
                badOrNoArguments = true;
                return;
            }

            bool hasOrphanModifier = dryRunOrphans || logicalOnlyOrphans || compactOrphans || noSyncBackupOrphans;
            if (hasOrphanModifier && !cleanOrphans)
            {
                WriteLine("Orphan cleanup modifier flag provided without -clean-orphans.", LoggingFrequency.AllLogging);
                dryRunOrphans = false;
                logicalOnlyOrphans = false;
                compactOrphans = false;
                noSyncBackupOrphans = false;
                FailWithUnknownFlag();
                return;
            }

            if (paths.Count == 0 && !catalogDrives && !cleanOrphans && !openBulkPreloader)
                badOrNoArguments = true;
        }

        private bool TryParseApplyCodecsArgs(string[] arguments, int startIndex)
        {
            applyCodecs = true;
            bool hasMask = false;

            for (int j = startIndex + 1; j < arguments.Length; j++)
            {
                string subArg = arguments[j]?.Trim() ?? string.Empty;
                if (subArg.StartsWith("-codecs-mask:", StringComparison.OrdinalIgnoreCase) &&
                    TryParseIntMask(subArg.AsSpan("-codecs-mask:".Length), CodecManager.AllCodecsMask, out codecsMask))
                {
                    hasMask = true;
                    continue;
                }

                applyCodecs = false;
                return FailWithUnknownFlag();
            }

            if (!hasMask)
            {
                applyCodecs = false;
                return FailWithUnknownFlag();
            }

            return true;
        }

        private bool TryParseApplyOptimizationsArgs(string[] arguments, int startIndex)
        {
            applyOptimizations = true;

            for (int j = startIndex + 1; j < arguments.Length; j++)
            {
                string subArg = arguments[j]?.Trim() ?? string.Empty;
                if (subArg.StartsWith("-profile-mask:", StringComparison.OrdinalIgnoreCase) &&
                    TryParseIntMask(subArg.AsSpan("-profile-mask:".Length), 0xFFFF, out optimizationProfileMask))
                {
                    hasExplicitOptimizationProfile = true;
                    continue;
                }

                if (subArg.StartsWith("-icon-cache-kb:", StringComparison.OrdinalIgnoreCase) &&
                    TryParseInvariantInt(subArg.AsSpan("-icon-cache-kb:".Length), out int parsedKb) &&
                    parsedKb > 0)
                {
                    optimizationIconCacheKb = Math.Clamp(parsedKb, 1024, 65536);
                    continue;
                }

                applyOptimizations = false;
                return FailWithUnknownFlag();
            }

            return true;
        }

        private bool TryParseStandardFlag(string arg)
        {
            if (arg.Equals("-r", StringComparison.OrdinalIgnoreCase))
            {
                includeNestedDirectories = true;
                return true;
            }
            if (arg.Equals("-s", StringComparison.OrdinalIgnoreCase))
            {
                silentMode = true;
                return true;
            }
            if (arg.Equals("-scheduled", StringComparison.OrdinalIgnoreCase))
            {
                isScheduled = true;
                return true;
            }
            if (arg.Equals("-catalog", StringComparison.OrdinalIgnoreCase))
            {
                catalogDrives = true;
                return true;
            }
            if (arg.Equals("-clean-orphans", StringComparison.OrdinalIgnoreCase))
            {
                cleanOrphans = true;
                return true;
            }
            if (arg.Equals("-dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRunOrphans = true;
                return true;
            }
            if (arg.Equals("-logical-only", StringComparison.OrdinalIgnoreCase))
            {
                logicalOnlyOrphans = true;
                compactOrphans = false;
                return true;
            }
            if (arg.Equals("-compact", StringComparison.OrdinalIgnoreCase))
            {
                compactOrphans = true;
                logicalOnlyOrphans = false;
                return true;
            }
            if (arg.Equals("-no-sync-backup", StringComparison.OrdinalIgnoreCase))
            {
                noSyncBackupOrphans = true;
                return true;
            }
            if (arg.Equals("-m", StringComparison.OrdinalIgnoreCase))
            {
                multiThreaded = true;
                threadCount = -1; // auto
                return true;
            }
            if (arg.StartsWith("-m:", StringComparison.OrdinalIgnoreCase))
            {
                multiThreaded = true;
                if (TryParseInvariantInt(arg.AsSpan(3), out int n))
                    threadCount = n;
                return true;
            }
            if (arg.StartsWith("-m", StringComparison.OrdinalIgnoreCase) && arg.Length > 2 && char.IsDigit(arg[2]))
            {
                multiThreaded = true;
                if (TryParseInvariantInt(arg.AsSpan(2), out int n))
                    threadCount = n;
                return true;
            }

            return TryParseMaxInstancesArg(arg);
        }

        private bool TryParseMaxInstancesArg(string arg)
        {
            ReadOnlySpan<char> valueSpan;
            if (arg.StartsWith("-maxinstances:", StringComparison.OrdinalIgnoreCase))
                valueSpan = arg.AsSpan("-maxinstances:".Length);
            else if (arg.StartsWith("-p:", StringComparison.OrdinalIgnoreCase))
                valueSpan = arg.AsSpan("-p:".Length);
            else
                return false;

            if (TryParseInvariantInt(valueSpan, out int maxInst) && maxInst > 0)
                maxParallelInstances = maxInst;

            return true;
        }

        private bool FailWithUnknownFlag()
        {
            unknownFlagProvided = true;
            badOrNoArguments = true;
            return false;
        }

        private static bool TryParseIntMask(ReadOnlySpan<char> rawSpan, int maxValue, out int mask)
        {
            ReadOnlySpan<char> span = rawSpan.Trim();
            bool parsed = span.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? int.TryParse(span.Slice(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out mask)
                : int.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out mask);
            return parsed && mask >= 0 && mask <= maxValue;
        }

        private static bool TryParseInvariantInt(ReadOnlySpan<char> rawSpan, out int value) =>
            int.TryParse(rawSpan.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        private bool TryAddPath(string rawPath)
        {
            string cleaned = rawPath.Trim().Trim('"');

            string normalized = NormalizePath(cleaned);
            if (normalized == null)
                return false;

            WriteLine("Valid path: " + normalized, LoggingFrequency.PreloaderLogging);
            paths.Add(normalized);
            return true;
        }

        private bool TryAddCommaSeparatedPaths(string rawArg)
        {
            if (!rawArg.Contains(','))
                return false;

            string[] pathParts = rawArg.Split([','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            if (pathParts.Length <= 1)
                return false;

            List<string> normalizedPaths = new List<string>();

            foreach (string part in pathParts)
            {
                string cleaned = part.Trim().Trim('"');

                string normalized = NormalizePath(cleaned);
                if (normalized == null)
                    return false;

                normalizedPaths.Add(normalized);
            }

            foreach (string normalized in normalizedPaths)
            {
                WriteLine("Valid path: " + normalized, LoggingFrequency.PreloaderLogging);
                paths.Add(normalized);
            }

            return true;
        }

        public static string NormalizePath(string p)
        {
            return NetworkPathResolver.NormalizeAndResolvePath(p);
        }
    }
}
