using System;
using System.IO;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    public sealed class OptionsTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _tempSubDir;
        private readonly string _tempFile;

        public OptionsTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_OptionsTests_" + Guid.NewGuid().ToString("N"));
            _tempSubDir = Path.Combine(_tempDir, "SubFolder With Spaces");
            Directory.CreateDirectory(_tempSubDir);
            _tempFile = Path.Combine(_tempDir, "sample.jpg");
            File.WriteAllBytes(_tempFile, [0xFF, 0xD8, 0xFF, 0xD9]);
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
        public void Constructor_WithEmptyArguments_MarksBadOrNoArguments()
        {
            // Arrange & Act
            var options = new Options([]);

            // Assert
            Assert.True(options.badOrNoArguments);
            Assert.Empty(options.paths);
        }

        [Fact]
        public void Constructor_WithWhitespaceOnlyArgument_MarksBadOrNoArguments()
        {
            // Arrange & Act
            var options = new Options(["   "]);

            // Assert
            Assert.True(options.badOrNoArguments);
            Assert.Empty(options.paths);
        }

        [Fact]
        public void Constructor_WithStartMinimizedFlag_SetsStartMinimizedAndStopsParsing()
        {
            // Arrange & Act
            var options = new Options(["-startminimized"]);

            // Assert
            Assert.True(options.startMinimized);
        }

        [Fact]
        public void Constructor_WithReopenSettingsFlag_SetsReopenSettingsAndStopsParsing()
        {
            // Arrange & Act
            var options = new Options(["-reopensettings"]);

            // Assert
            Assert.True(options.reopenSettings);
        }

        [Fact]
        public void Constructor_WithRecursiveSilentAndMultithreadedFlags_ParsesAllFlagsAndPath()
        {
            // Arrange & Act
            var options = new Options(["-r", "-s", "-m:8", "-maxinstances:3", _tempDir]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.True(options.includeNestedDirectories);
            Assert.True(options.silentMode);
            Assert.True(options.multiThreaded);
            Assert.Equal(8, options.threadCount);
            Assert.Equal(3, options.maxParallelInstances);
            Assert.Single(options.paths);
            Assert.Equal(Path.GetFullPath(_tempDir), options.paths[0]);
        }

        [Theory]
        [InlineData("-m", -1)]
        [InlineData("-m:0", 0)]
        [InlineData("-m:16", 16)]
        [InlineData("-m4", 4)]
        [InlineData("-m12", 12)]
        public void Constructor_WithMultithreadedVariants_SetsExpectedThreadCount(string flag, int expectedThreads)
        {
            // Arrange & Act
            var options = new Options([flag, _tempDir]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.True(options.multiThreaded);
            Assert.Equal(expectedThreads, options.threadCount);
        }

        [Fact]
        public void Constructor_WithMultiplePathsAndSpaces_NormalizesAllPaths()
        {
            // Arrange & Act
            var options = new Options([$"\"{_tempDir}\"", $"\"{_tempSubDir}\"", _tempFile]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.Equal(3, options.paths.Count);
            Assert.Contains(Path.GetFullPath(_tempDir), options.paths);
            Assert.Contains(Path.GetFullPath(_tempSubDir), options.paths);
            Assert.Contains(Path.GetFullPath(_tempFile), options.paths);
        }

        [Fact]
        public void Constructor_WithLegacyCommaSeparatedPaths_SplitsAndNormalizesEachPath()
        {
            // Arrange
            string combined = $"{_tempDir},{_tempSubDir}";

            // Act
            var options = new Options([combined]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.Equal(2, options.paths.Count);
            Assert.Equal(Path.GetFullPath(_tempDir), options.paths[0]);
            Assert.Equal(Path.GetFullPath(_tempSubDir), options.paths[1]);
        }

        [Fact]
        public void Constructor_WithDirectoryContainingCommaInName_PreservesSinglePathWithoutSplitting()
        {
            // Arrange
            string dirWithComma = Path.Combine(_tempDir, "Photos, 2026");
            Directory.CreateDirectory(dirWithComma);

            // Act
            var options = new Options([dirWithComma]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.Single(options.paths);
            Assert.Equal(Path.GetFullPath(dirWithComma), options.paths[0]);
        }

        [Fact]
        public void Constructor_WithNonExistentPath_SetsInvalidPathProvidedAndBadArguments()
        {
            // Arrange
            string missingPath = Path.Combine(_tempDir, "DoesNotExist_12345");

            // Act
            var options = new Options(["-r", missingPath]);

            // Assert
            Assert.True(options.badOrNoArguments);
            Assert.True(options.invalidPathProvided);
            Assert.Equal(missingPath, options.invalidPath);
        }

        [Fact]
        public void Constructor_WithOnlyFlagsAndNoPaths_MarksBadOrNoArguments()
        {
            // Arrange & Act
            var options = new Options(["-r", "-s", "-m:4"]);

            // Assert
            Assert.True(options.badOrNoArguments);
            Assert.Empty(options.paths);
        }

        [Fact]
        public void Constructor_WithParallelFlagAlias_SetsMaxParallelInstances()
        {
            // Arrange & Act
            var options = new Options(["-p:3", _tempDir]);

            // Assert
            Assert.False(options.badOrNoArguments);
            Assert.Equal(3, options.maxParallelInstances);
            Assert.Single(options.paths);
        }

        [Fact]
        public void Constructor_WithApplyOptimizationsFlag_SetsApplyOptimizationsAndStopsParsing()
        {
            // Arrange & Act
            var options = new Options(["-apply-optimizations"]);

            // Assert
            Assert.True(options.applyOptimizations);
        }

        [Fact]
        public void Constructor_WithRestoreDefaultsFlag_SetsRestoreDefaultsAndStopsParsing()
        {
            // Arrange & Act
            var options = new Options(["-restore-defaults"]);

            // Assert
            Assert.True(options.restoreDefaults);
        }

        [Fact]
        public void Constructor_WithReopenOptimizerFlag_SetsReopenOptimizerAndStopsParsing()
        {
            // Arrange & Act
            var options = new Options(["-reopenoptimizer"]);

            // Assert
            Assert.True(options.reopenOptimizer);
        }

        [Fact]
        public void Constructor_WithScheduledFlag_SetsIsScheduledAndSilentMode()
        {
            var options = new Options(["-r", "-s", "-scheduled", _tempDir]);

            Assert.False(options.badOrNoArguments);
            Assert.True(options.includeNestedDirectories);
            Assert.True(options.silentMode);
            Assert.True(options.isScheduled);
            Assert.Single(options.paths);
            Assert.Equal(Path.GetFullPath(_tempDir), options.paths[0]);
        }

        [Fact]
        public void Constructor_WithOrphanCatalogAndCleanFlags_ParsesNonGuiModeCleanly()
        {
            var catAll = new Options(["-catalog", "-s"]);
            Assert.True(catAll.catalogDrives);
            Assert.True(catAll.silentMode);
            Assert.False(catAll.badOrNoArguments);
            Assert.False(catAll.IsGuiLaunch);

            var catExplicit = new Options(["-catalog", _tempDir, "-s"]);
            Assert.True(catExplicit.catalogDrives);
            Assert.Single(catExplicit.paths);
            Assert.Equal(Path.GetFullPath(_tempDir), catExplicit.paths[0]);

            var cleanDry = new Options(["-clean-orphans", "-dry-run", "-s"]);
            Assert.True(cleanDry.cleanOrphans);
            Assert.True(cleanDry.dryRunOrphans);
            Assert.True(cleanDry.silentMode);
            Assert.False(cleanDry.badOrNoArguments);
            Assert.False(cleanDry.IsGuiLaunch);

            var cleanLogicalNoSync = new Options(["-clean-orphans", "-logical-only", "-no-sync-backup", "-s"]);
            Assert.True(cleanLogicalNoSync.cleanOrphans);
            Assert.True(cleanLogicalNoSync.logicalOnlyOrphans);
            Assert.False(cleanLogicalNoSync.compactOrphans);
            Assert.True(cleanLogicalNoSync.noSyncBackupOrphans);
            Assert.False(cleanLogicalNoSync.IsGuiLaunch);

            var cleanCompact = new Options(["-clean-orphans", "-compact", "-s"]);
            Assert.True(cleanCompact.compactOrphans);
            Assert.False(cleanCompact.logicalOnlyOrphans);
            Assert.False(cleanCompact.IsGuiLaunch);
        }

        [Fact]
        public void Constructor_WithBulkPreloaderFlag_SetsOpenBulkPreloaderAndGuiLaunch()
        {
            var options = new Options(["-b"]);
            Assert.True(options.openBulkPreloader);
            Assert.False(options.badOrNoArguments);
            Assert.False(options.unknownFlagProvided);
            Assert.True(options.IsGuiLaunch);
            Assert.Empty(options.paths);

            var upperOptions = new Options(["-B"]);
            Assert.True(upperOptions.openBulkPreloader);
            Assert.False(upperOptions.badOrNoArguments);
            Assert.True(upperOptions.IsGuiLaunch);
        }

        [Fact]
        public void Program_ConsumeInitialShellView_ReturnsOverviewByDefaultAndReservesPreloadForBulkFlag()
        {
            Options? prev = Program.AppOptions;
            try
            {
                Program.AppOptions = null;
                Assert.Equal("overview", Program.ConsumeInitialShellView());

                Program.AppOptions = new Options([]);
                Assert.Equal("overview", Program.ConsumeInitialShellView());

                Program.AppOptions = new Options(["-b"]);
                Assert.Equal("preload", Program.ConsumeInitialShellView());
                Assert.Equal("overview", Program.ConsumeInitialShellView());

                Program.AppOptions = new Options(["-reopensettings"]);
                Assert.Equal("settings", Program.ConsumeInitialShellView());

                Assert.False(Program.ShouldShowUnhandledPreloaderDialog(new Options(["-s", _tempDir])));
                Assert.False(Program.ShouldShowUnhandledPreloaderDialog(new Options(["-scheduled", _tempDir])));
                Assert.True(Program.ShouldShowUnhandledPreloaderDialog(new Options([_tempDir])));
            }
            finally
            {
                Program.AppOptions = prev;
            }
        }

        [Theory]
        [InlineData("-dry-run")]
        [InlineData("-compact")]
        [InlineData("-logical-only")]
        [InlineData("-no-sync-backup")]
        public void Constructor_WithOrphanModifierWithoutCleanOrphans_RejectsAsBadOptions(string orphanModifierFlag)
        {
            var standalone = new Options([orphanModifierFlag]);
            Assert.True(standalone.badOrNoArguments);
            Assert.True(standalone.unknownFlagProvided);
            Assert.False(standalone.IsGuiLaunch);

            var withSilent = new Options([orphanModifierFlag, "-s"]);
            Assert.True(withSilent.badOrNoArguments);
            Assert.True(withSilent.unknownFlagProvided);
            Assert.False(withSilent.IsGuiLaunch);

            var withPath = new Options([orphanModifierFlag, _tempDir]);
            Assert.True(withPath.badOrNoArguments);
            Assert.True(withPath.unknownFlagProvided);
            Assert.False(withPath.IsGuiLaunch);

            var withCatalogOnly = new Options(["-catalog", orphanModifierFlag, "-s"]);
            Assert.True(withCatalogOnly.badOrNoArguments);
            Assert.True(withCatalogOnly.unknownFlagProvided);
            Assert.False(withCatalogOnly.IsGuiLaunch);
        }
    }
}
