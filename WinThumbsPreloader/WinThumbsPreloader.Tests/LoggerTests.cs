using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using WinThumbsPreloader.Properties;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    public sealed class LoggerTests : IDisposable
    {
        private readonly string _tempDir;

        public LoggerTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_LoggerTests_" + Guid.NewGuid().ToString("N"));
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
        public void GetLogFolderStatusInfo_WithEmptyString_ReturnsNotSelected()
        {
            // Act
            var status = Logger.GetLogFolderStatusInfo("");

            // Assert
            Assert.Equal(Logger.LogFolderStatus.NotSelected, status.Status);
            Assert.False(status.CanUseForLogging);
        }

        [Fact]
        public void GetLogFolderStatusInfo_WithWritableTempFolder_ReturnsWritableAndCanUseForLogging()
        {
            // Act
            var status = Logger.GetLogFolderStatusInfo(_tempDir);

            // Assert
            Assert.True(status.CanUseForLogging);
            Assert.Equal(Path.GetFullPath(_tempDir), status.NormalizedPath);
        }

        [Fact]
        public void GetLogFolderStatusInfo_WithNonExistentChildUnderWritableParent_ReturnsWillBeCreated()
        {
            // Arrange
            string newChild = Path.Combine(_tempDir, "NewLogsSubfolder");

            // Act
            var status = Logger.GetLogFolderStatusInfo(newChild);

            // Assert
            Assert.True(
                status.Status == Logger.LogFolderStatus.WillBeCreated ||
                status.Status == Logger.LogFolderStatus.WillBeCreatedAdmin);
            Assert.True(status.CanUseForLogging);
        }

        [Fact]
        public void GetRecommendedDefaultLogPath_ReturnsValidRootedPath()
        {
            // Act
            string path = Logger.GetRecommendedDefaultLogPath();

            // Assert
            Assert.False(string.IsNullOrWhiteSpace(path));
            Assert.True(Path.IsPathRooted(path));
        }

        [Fact]
        public void LogFrequency_AndCurrentLoggingFrequency_StaySynchronizedWithLockFreeFastPathAndOpenBackoff()
        {
            Logger.LoggingFrequency origFreq = Logger.LogFrequency;
            int origSettingFreq = Settings.Default.LoggingFrequency;
            string origFolder = Settings.Default.LoggerFolderPath;

            try
            {
                Logger.ResetFailureBackoffForTests();

                // Synchronizing currentLoggingFrequency and LogFrequency via unified Volatile backing
                Logger.currentLoggingFrequency = Logger.LoggingFrequency.NoLogging;
                Assert.Equal(Logger.LoggingFrequency.NoLogging, Logger.LogFrequency);
                Assert.False(Logger.ShouldLog(Logger.LoggingFrequency.PreloaderLogging));
                Assert.False(Logger.ShouldLog(Logger.LoggingFrequency.DebugLogging));

                Logger.LogFrequency = Logger.LoggingFrequency.GUILogging;
                Assert.Equal(Logger.LoggingFrequency.GUILogging, Logger.currentLoggingFrequency);
                Assert.True(Logger.ShouldLog(Logger.LoggingFrequency.GUILogging));
                Assert.True(Logger.ShouldLog(Logger.LoggingFrequency.AllLogging));
                Assert.False(Logger.ShouldLog(Logger.LoggingFrequency.DebugLogging));

                // Open-failure backoff: attempting WriteLine against a junction folder fails once and backs off for 30s
                string targetDir = Path.Combine(_tempDir, "LoggerTarget");
                string junctionDir = Path.Combine(_tempDir, "LoggerJunction");
                Directory.CreateDirectory(targetDir);
                using (var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                }))
                {
                    proc?.WaitForExit(5000);
                }

                Settings.Default.LoggerFolderPath = junctionDir;
                Settings.Default.LoggingFrequency = (int)Logger.LoggingFrequency.GUILogging;
                Logger.LogFrequency = Logger.LoggingFrequency.GUILogging;

                Logger.WriteLine("First failing log attempt", Logger.LoggingFrequency.GUILogging);
                int attemptsAfterFirst = Logger.OpenFailureAttemptsInWindowForTests;
                Assert.True(attemptsAfterFirst >= 1);

                Logger.WriteLine("Second immediate log attempt", Logger.LoggingFrequency.GUILogging);
                Logger.WriteLine("Third immediate log attempt", Logger.LoggingFrequency.GUILogging);
                Assert.Equal(attemptsAfterFirst, Logger.OpenFailureAttemptsInWindowForTests);
            }
            finally
            {
                Logger.ResetFailureBackoffForTests();
                Settings.Default.LoggerFolderPath = origFolder;
                Settings.Default.LoggingFrequency = origSettingFreq;
                Logger.LogFrequency = origFreq;
                Logger.InitializeLogger();
            }
        }
    }
}
