using System;
using System.IO;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class CacheBackupAndLockTests : IDisposable
    {
        private readonly string _tempDir;

        public CacheBackupAndLockTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "WTP_BackupTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            CacheBackupLock.Release();
        }

        public void Dispose()
        {
            CacheBackupLock.Release();
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        [Fact]
        public void CacheBackupLock_TryAcquire_WhenNotHeld_AcquiresAndPreventsReacquisitionUntilReleased()
        {
            // Act 1: First acquisition succeeds
            var firstResult = CacheBackupLock.TryAcquire(_tempDir, out Exception? firstEx);

            // Assert 1
            Assert.Equal(CacheBackupLock.AcquireResult.Acquired, firstResult);
            Assert.Null(firstEx);

            // Act 2: Second acquisition in same process returns AlreadyHeldByThisProcess
            var secondResult = CacheBackupLock.TryAcquire(_tempDir, out _);
            Assert.Equal(CacheBackupLock.AcquireResult.AlreadyHeldByThisProcess, secondResult);

            // Act 3: Release and re-acquire succeeds
            CacheBackupLock.Release();
            var thirdResult = CacheBackupLock.TryAcquire(_tempDir, out _);
            Assert.Equal(CacheBackupLock.AcquireResult.Acquired, thirdResult);
        }

        [Fact]
        public void CacheBackupLock_TryAcquire_WithEmptyPath_ReturnsInvalidPath()
        {
            // Act
            var result = CacheBackupLock.TryAcquire("", out Exception? ex);

            // Assert
            Assert.Equal(CacheBackupLock.AcquireResult.InvalidPath, result);
            Assert.NotNull(ex);
        }

        [Fact]
        public void GetBackupFolderStatusInfo_WithExplorerThumbcacheFolder_ReturnsInvalidPath()
        {
            // Arrange: Using the actual Explorer cache directory as a backup target must be rejected
            string explorerCacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Windows\Explorer");

            // Act
            var status = CacheBackupPathPolicy.GetBackupFolderStatusInfo(explorerCacheDir);

            // Assert
            Assert.Equal(BackupFolderStatus.InvalidPath, status.Status);
            Assert.False(status.CanUseForBackup);
        }

        [Fact]
        public void GetBackupFolderStatusInfo_WithWritableTempDirectory_ReturnsWritable()
        {
            // Act
            var status = CacheBackupPathPolicy.GetBackupFolderStatusInfo(_tempDir);

            // Assert
            Assert.True(status.CanUseForBackup);
            Assert.Equal(Path.GetFullPath(_tempDir), status.NormalizedPath);
        }

        [Fact]
        public void GetLastBackupDateTimeForFolder_WhenInfoFileAndDbFileExist_ReturnsSavedTimestamp()
        {
            // Arrange
            File.WriteAllBytes(Path.Combine(_tempDir, "thumbcache_256.db"), [1, 2, 3, 4]);
            var expectedTime = new DateTimeOffset(2026, 10, 29, 12, 30, 0, TimeSpan.Zero);
            File.WriteAllText(
                Path.Combine(_tempDir, ".WinThumbsPreloader_BackupInfo.txt"),
                expectedTime.ToString("O"));

            // Act
            DateTimeOffset? actual = CacheBackupPathPolicy.GetLastBackupDateTimeForFolder(_tempDir);

            // Assert
            Assert.NotNull(actual);
            Assert.Equal(expectedTime.ToLocalTime(), actual!.Value);
        }

        [Fact]
        public void GetLastBackupDateTimeForFolder_WhenOnlyDbFilesExist_InfersTimestampFromLastWriteTime()
        {
            // Arrange
            string dbFile = Path.Combine(_tempDir, "thumbcache_96.db");
            File.WriteAllBytes(dbFile, [1, 2, 3, 4]);
            DateTime expectedUtc = new DateTime(2026, 5, 15, 8, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(dbFile, expectedUtc);

            // Act
            DateTimeOffset? actual = CacheBackupPathPolicy.GetLastBackupDateTimeForFolder(_tempDir);

            // Assert
            Assert.NotNull(actual);
            Assert.Equal(new DateTimeOffset(expectedUtc, TimeSpan.Zero).ToLocalTime(), actual!.Value);
        }

        [Fact]
        public void CopyFileSharedRead_And_CopyFileToDestinationSharedReadWrite_SucceedWhileLockedForReadWrite()
        {
            // Arrange: Simulate thumbcache.dll holding both source and destination open with GENERIC_READ | GENERIC_WRITE and FILE_SHARE_READ | FILE_SHARE_WRITE
            string srcPath = Path.Combine(_tempDir, "thumbcache_256_src.db");
            string stagedPath = Path.Combine(_tempDir, "thumbcache_256_staged.db");
            string dstPath = Path.Combine(_tempDir, "thumbcache_256_dst.db");

            byte[] expectedPayload = [0x43, 0x4D, 0x4D, 0x4D, 0x20, 0x00, 0x00, 0x00, 1, 2, 3, 4, 5, 6, 7, 8];
            File.WriteAllBytes(srcPath, expectedPayload);
            File.WriteAllBytes(dstPath, [0x00, 0x01, 0x02]);

            using var srcHolder = new FileStream(srcPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var dstHolder = new FileStream(dstPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

            // Act
            CacheBackupEngine.CopyFileSharedRead(srcPath, stagedPath);
            CacheBackupEngine.CopyFileToDestinationSharedReadWrite(stagedPath, dstPath);

            // Assert
            Assert.Equal(expectedPayload, File.ReadAllBytes(stagedPath));

            byte[] dstActual = new byte[dstHolder.Length];
            dstHolder.Position = 0;
            int read = dstHolder.Read(dstActual, 0, dstActual.Length);
            Assert.Equal(expectedPayload.Length, read);
            Assert.Equal(expectedPayload, dstActual);
        }

        [Fact]
        public void SanitizeThumbCacheDirectory_RepairsStaleFreeOffsetTornIdxPointersAndUnreferencedBlocks()
        {
            // Arrange: Build a minimal synthetic thumbcache_256.db (stream index 4) with:
            // - Block 0 at 0x18 (size 0x38 = 56): active block (hash = 0x1122334455667788, referenced by slot 0)
            // - Block 1 at 0x50 (size 0x38 = 56): active block (hash = 0x99AABBCCDDEEFF00, unreferenced in idx -> should be reclaimed as free with valid CRC64)
            // - Block 2 at 0x88 (size 0x38 = 56): trailing free block (hash = 0, cbId = 0)
            // Header FirstFreeEntryOffset (offset 20) is intentionally stale (0x18 instead of 0x88).
            string stream256Path = Path.Combine(_tempDir, "thumbcache_256.db");
            byte[] streamBytes = new byte[24 + 0x38 * 3];
            "CMMM"u8.CopyTo(streamBytes.AsSpan(0, 4));
            BitConverter.TryWriteBytes(streamBytes.AsSpan(4, 4), 32u); // version
            BitConverter.TryWriteBytes(streamBytes.AsSpan(8, 4), 4u);  // stream 4 = 256
            BitConverter.TryWriteBytes(streamBytes.AsSpan(16, 4), 24u); // FirstEntryOffset = 0x18
            BitConverter.TryWriteBytes(streamBytes.AsSpan(20, 4), 24u); // Stale FirstFreeEntryOffset = 0x18 (points to active block!)

            static void WriteCmmmBlock(Span<byte> fileBuf, int offset, uint cbEntry, ulong hash, uint cbId)
            {
                Span<byte> blk = fileBuf.Slice(offset, (int)cbEntry);
                blk.Clear();
                "CMMM"u8.CopyTo(blk.Slice(0, 4));
                BitConverter.TryWriteBytes(blk.Slice(4, 4), cbEntry);
                BitConverter.TryWriteBytes(blk.Slice(8, 8), hash);
                BitConverter.TryWriteBytes(blk.Slice(16, 4), cbId);
                ulong hdrCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(blk.Slice(0, 0x30));
                BitConverter.TryWriteBytes(blk.Slice(0x30, 8), hdrCrc);
            }

            const ulong validHash = 0x1122334455667788UL;
            const ulong orphanHash = 0x99AABBCCDDEEFF00UL;
            const ulong tornSlotHash = 0xCAFEBABE12345678UL;

            WriteCmmmBlock(streamBytes, 0x18, 0x38, validHash, cbId: 16);
            WriteCmmmBlock(streamBytes, 0x50, 0x38, orphanHash, cbId: 16);
            WriteCmmmBlock(streamBytes, 0x88, 0x38, 0UL, cbId: 0);
            File.WriteAllBytes(stream256Path, streamBytes);

            // Build thumbcache_idx.db with 2 total slots:
            // Slot 0: hash = validHash, stream[4] = 0x18 (valid)
            // Slot 1: hash = tornSlotHash, stream[4] = 0x88 (points to free block -> torn pointer, must be cleared to 0xFFFFFFFF)
            string idxPath = Path.Combine(_tempDir, "thumbcache_idx.db");
            byte[] idxBytes = new byte[144 + 72 * 2];
            BitConverter.TryWriteBytes(idxBytes.AsSpan(0, 4), 0x2030000Cu);
            "IMMM"u8.CopyTo(idxBytes.AsSpan(4, 4));
            BitConverter.TryWriteBytes(idxBytes.AsSpan(8, 4), 32u);
            BitConverter.TryWriteBytes(idxBytes.AsSpan(20, 4), 99u); // stale UsedSlots
            BitConverter.TryWriteBytes(idxBytes.AsSpan(24, 4), 2u);  // TotalSlots = 2

            for (int i = 0; i < 2; i++)
            {
                int slotBase = 144 + i * 72;
                for (int s = 0; s < 14; s++)
                    BitConverter.TryWriteBytes(idxBytes.AsSpan(slotBase + 16 + s * 4, 4), uint.MaxValue);
            }

            // Slot 0 (valid pointer to 0x18 in stream 4)
            BitConverter.TryWriteBytes(idxBytes.AsSpan(144, 8), validHash);
            BitConverter.TryWriteBytes(idxBytes.AsSpan(144 + 16 + 4 * 4, 4), 0x18u);

            // Slot 1 (torn pointer to 0x88 in stream 4)
            BitConverter.TryWriteBytes(idxBytes.AsSpan(144 + 72, 8), tornSlotHash);
            BitConverter.TryWriteBytes(idxBytes.AsSpan(144 + 72 + 16 + 4 * 4, 4), 0x88u);

            File.WriteAllBytes(idxPath, idxBytes);

            // Act
            bool modified = ThumbCacheBinaryCodec.SanitizeThumbCacheDirectory(_tempDir);

            // Assert
            Assert.True(modified);

            byte[] repairedStream = File.ReadAllBytes(stream256Path);
            // 1. Header FirstFreeEntryOffset (offset 20) updated from stale 0x18 to trailing free block 0x88
            Assert.Equal(0x88u, BitConverter.ToUInt32(repairedStream, 20));

            // 2. Unreferenced Block 1 at 0x50 marked as free (hash = 0, cbId = 0) with valid HeaderCrc64
            Assert.Equal(0UL, BitConverter.ToUInt64(repairedStream, 0x50 + 8));
            Assert.Equal(0u, BitConverter.ToUInt32(repairedStream, 0x50 + 16));
            ulong expectedFreeCrc = ThumbCacheBinaryCodec.ComputeThumbCacheCrc64(repairedStream.AsSpan(0x50, 0x30));
            Assert.Equal(expectedFreeCrc, BitConverter.ToUInt64(repairedStream, 0x50 + 0x30));

            byte[] repairedIdx = File.ReadAllBytes(idxPath);
            // 3. UsedSlots = 2, StreamSize[4] = streamBytes.Length, StreamEntryCount[4] = 1
            Assert.Equal(2u, BitConverter.ToUInt32(repairedIdx, 20));
            Assert.Equal((uint)streamBytes.Length, BitConverter.ToUInt32(repairedIdx, 28 + 4 * 4));
            Assert.Equal(1u, BitConverter.ToUInt32(repairedIdx, 84 + 4 * 4));

            // 4. Slot 0 stream[4] preserved (0x18), Slot 1 torn stream[4] cleared to 0xFFFFFFFF
            Assert.Equal(0x18u, BitConverter.ToUInt32(repairedIdx, 144 + 16 + 4 * 4));
            Assert.Equal(uint.MaxValue, BitConverter.ToUInt32(repairedIdx, 144 + 72 + 16 + 4 * 4));
        }

        [Fact]
        public void SumDbFilesSize_IncludesOnlyThumbCacheDb_IgnoresIconCacheDb()
        {
            File.WriteAllBytes(Path.Combine(_tempDir, "thumbcache_256.db"), new byte[1024]);
            File.WriteAllBytes(Path.Combine(_tempDir, "thumbcache_idx.db"), new byte[512]);
            File.WriteAllBytes(Path.Combine(_tempDir, "iconcache_256.db"), new byte[4096]);
            File.WriteAllBytes(Path.Combine(_tempDir, "iconcache_idx.db"), new byte[2048]);

            long total = CacheInventory.SumDbFilesSize(_tempDir, out long maxSingle);

            Assert.Equal(1536L, total);
            Assert.Equal(1024L, maxSingle);
        }

        [Fact]
        public void RemoveLegacyIconCacheFilesFromBackup_DeletesIconCacheAndPreservesThumbCache()
        {
            string thumbFile = Path.Combine(_tempDir, "thumbcache_256.db");
            string iconFile = Path.Combine(_tempDir, "iconcache_256.db");
            File.WriteAllBytes(thumbFile, new byte[128]);
            File.WriteAllBytes(iconFile, new byte[128]);

            CacheInventory.RemoveLegacyIconCacheFilesFromBackup(_tempDir);

            Assert.True(File.Exists(thumbFile));
            Assert.False(File.Exists(iconFile));
        }

        [Fact]
        public void GetLastBackupDateTimeForFolder_IgnoresFolderWithOnlyIconCacheFiles()
        {
            File.WriteAllBytes(Path.Combine(_tempDir, "iconcache_256.db"), new byte[128]);

            Assert.Null(CacheBackupPathPolicy.GetLastBackupDateTimeForFolder(_tempDir));

            File.WriteAllBytes(Path.Combine(_tempDir, "thumbcache_256.db"), new byte[128]);

            Assert.NotNull(CacheBackupPathPolicy.GetLastBackupDateTimeForFolder(_tempDir));
        }

        [Theory]
        [InlineData("thumbcache_16.db", true)]
        [InlineData("THUMBCACHE_IDX.DB", true)]
        [InlineData("thumbcache_sr.db", true)]
        [InlineData("iconcache_16.db", false)]
        [InlineData("iconcache_idx.db", false)]
        [InlineData("thumbcache_256.db.tmp", false)]
        [InlineData("custom.db", false)]
        public void IsThumbCacheDbFileName_MatchesOnlyThumbCacheDbFiles(string fileName, bool expected)
        {
            Assert.Equal(expected, CacheInventory.IsThumbCacheDbFileName(fileName.AsSpan()));
        }

        [Fact]
        public void CacheBackupLock_IsHeldByThisProcess_ReflectsLockLifecycle()
        {
            Assert.False(CacheBackupLock.IsHeldByThisProcess);

            var result = CacheBackupLock.TryAcquire(_tempDir, out _);
            Assert.Equal(CacheBackupLock.AcquireResult.Acquired, result);
            Assert.True(CacheBackupLock.IsHeldByThisProcess);

            CacheBackupLock.Release();
            Assert.False(CacheBackupLock.IsHeldByThisProcess);
        }

        [Fact]
        public async System.Threading.Tasks.Task CheckForCacheReset_WhenResetRecognizedIsTrue_ReturnsEarlyAcrossRepeatedTicks()
        {
            bool originalResetRecognized = Properties.Settings.Default.ResetRecognized;
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            try
            {
                // Arrange: Create a backup folder larger than current Explorer cache so a reset would otherwise be detected
                string fakeThumb = Path.Combine(_tempDir, "thumbcache_256.db");
                using (var fs = new FileStream(fakeThumb, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.SetLength(CacheInventory.ExplorerCacheSize() + (10L * 1024 * 1024));
                }

                Properties.Settings.Default.BackupCacheFolderPath = _tempDir;
                Properties.Settings.Default.ResetRecognized = true;
                CacheResetDetector.ResetCacheResetFlags();

                // Act: Call DetectCacheResetCoreAsync multiple times (simulating 250ms timer ticks after recognizedLogged becomes true)
                var o1 = await CacheResetDetector.DetectCacheResetCoreAsync(checkResetRecognized: true, autoRestore: false, logOnly: false);
                var o2 = await CacheResetDetector.DetectCacheResetCoreAsync(checkResetRecognized: true, autoRestore: false, logOnly: false);
                var o3 = await CacheResetDetector.DetectCacheResetCoreAsync(checkResetRecognized: true, autoRestore: false, logOnly: false);

                // Assert: ResetRecognized remains true and no dialog blocked execution
                Assert.False(o1.Detected || o2.Detected || o3.Detected);
                Assert.True(Properties.Settings.Default.ResetRecognized);
                Assert.False(CacheResetDetector.IsCacheResetCheckInProgress);
            }
            finally
            {
                Properties.Settings.Default.ResetRecognized = originalResetRecognized;
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.Save();
                CacheResetDetector.ResetCacheResetFlags();
            }
        }

        [Fact]
        public void CompareThumbsCacheSize_WhileBackupLockHeld_DoesNotClearResetRecognized()
        {
            bool originalResetRecognized = Properties.Settings.Default.ResetRecognized;
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            try
            {
                // Arrange: Backup folder has 0 bytes (so ExplorerCacheSize >= BackupCacheSize is true),
                // but CacheBackupLock is held (simulating an in-progress restore/backup).
                Properties.Settings.Default.BackupCacheFolderPath = _tempDir;
                Properties.Settings.Default.ResetRecognized = true;

                var lockResult = CacheBackupLock.TryAcquire(_tempDir, out _);
                Assert.Equal(CacheBackupLock.AcquireResult.Acquired, lockResult);

                // Act: CompareThumbsCacheSize should see Explorer >= Backup, but must NOT clear ResetRecognized while lock is held
                bool isLargerOrEqual = CacheInventory.CompareThumbsCacheSize();
                Assert.True(isLargerOrEqual);
                Assert.True(Properties.Settings.Default.ResetRecognized);

                // Once lock is released, CompareThumbsCacheSize clears ResetRecognized normally
                CacheBackupLock.Release();
                isLargerOrEqual = CacheInventory.CompareThumbsCacheSize();
                Assert.True(isLargerOrEqual);
                Assert.False(Properties.Settings.Default.ResetRecognized);
            }
            finally
            {
                CacheBackupLock.Release();
                Properties.Settings.Default.ResetRecognized = originalResetRecognized;
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.Save();
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task ClearBackupCacheAsync_PreservesNonThumbCacheDbFiles()
        {
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            try
            {
                Properties.Settings.Default.BackupCacheFolderPath = _tempDir;
                string thumbFile = Path.Combine(_tempDir, "thumbcache_256.db");
                string userDbFile = Path.Combine(_tempDir, "user_vault.db");
                File.WriteAllBytes(thumbFile, [1, 2, 3, 4]);
                File.WriteAllBytes(userDbFile, [9, 8, 7, 6]);

                CacheOperationStatus res = await CacheBackupEngine.ClearBackupCacheAsync();

                Assert.Equal(CacheOperationStatus.Success, res);
                Assert.False(File.Exists(thumbFile));
                Assert.True(File.Exists(userDbFile), "Non-thumbcache .db files in backup directory must never be deleted.");
            }
            finally
            {
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.Save();
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task DetectCacheResetCoreAsync_WhenNoBackupConfigured_DoesNotTriggerFalseResetAlert()
        {
            bool originalResetAlert = Properties.Settings.Default.ThumbsResetAlert;
            bool originalResetRecognized = Properties.Settings.Default.ResetRecognized;
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            try
            {
                Properties.Settings.Default.ThumbsResetAlert = true;
                Properties.Settings.Default.ResetRecognized = false;
                Properties.Settings.Default.BackupCacheFolderPath = string.Empty;
                CacheResetDetector.ResetCacheResetFlags();

                var outcome = await CacheResetDetector.DetectCacheResetCoreAsync(checkResetRecognized: true, autoRestore: false, logOnly: false);

                Assert.False(outcome.Detected);
                Assert.False(outcome.TriggeredAlert);
                Assert.False(Properties.Settings.Default.ResetRecognized);
            }
            finally
            {
                Properties.Settings.Default.ThumbsResetAlert = originalResetAlert;
                Properties.Settings.Default.ResetRecognized = originalResetRecognized;
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.Save();
                CacheResetDetector.ResetCacheResetFlags();
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task BackupThumbsCacheDetailedAsync_PreservesNonThumbCacheDbFiles_AndRollsBackOnMidSwapFailure()
        {
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            string originalSafety = Properties.Settings.Default.BackupRestoreClearSafety;
            string? originalOverride = CacheInventory.ExplorerCacheDirectoryOverride;

            string explorerDir = Path.Combine(_tempDir, "fake_explorer");
            string backupDir = Path.Combine(_tempDir, "backup_dir");
            Directory.CreateDirectory(explorerDir);
            Directory.CreateDirectory(backupDir);

            try
            {
                CacheInventory.ExplorerCacheDirectoryOverride = explorerDir;
                Properties.Settings.Default.BackupCacheFolderPath = backupDir;
                Properties.Settings.Default.BackupRestoreClearSafety = "Require Full Copy";

                byte[] newThumb = [10, 20, 30, 40, 50];
                File.WriteAllBytes(Path.Combine(explorerDir, "thumbcache_256.db"), newThumb);

                byte[] old256 = [1, 2, 3, 4];
                byte[] old96 = [5, 6, 7, 8];
                byte[] userDb = [9, 9, 9, 9];
                string old96Path = Path.Combine(backupDir, "thumbcache_96.db");
                string userDbPath = Path.Combine(backupDir, "user_notes.db");
                File.WriteAllBytes(Path.Combine(backupDir, "thumbcache_256.db"), old256);
                File.WriteAllBytes(old96Path, old96);
                File.WriteAllBytes(userDbPath, userDb);

                // Hold exclusive lock on old thumbcache_96.db so move to _restore_ fails mid-loop
                CacheOperationResult failedRes;
                using (var blocker = new FileStream(old96Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    failedRes = await CacheBackupEngine.BackupThumbsCacheDetailedAsync((IProgress<int>?)null);
                }

                Assert.Equal(CacheOperationStatus.Failure, failedRes.Status);
                Assert.Equal(old256, File.ReadAllBytes(Path.Combine(backupDir, "thumbcache_256.db")));
                Assert.Equal(old96, File.ReadAllBytes(old96Path));
                Assert.Equal(userDb, File.ReadAllBytes(userDbPath));
                Assert.Empty(Directory.GetDirectories(backupDir, "_*"));

                // Now complete a full backup without lock and verify user_notes.db is untouched
                CacheOperationResult okRes = await CacheBackupEngine.BackupThumbsCacheDetailedAsync((IProgress<int>?)null);
                Assert.Equal(CacheOperationStatus.Success, okRes.Status);
                Assert.Equal(newThumb, File.ReadAllBytes(Path.Combine(backupDir, "thumbcache_256.db")));
                Assert.Equal(userDb, File.ReadAllBytes(userDbPath));
                Assert.Empty(Directory.GetDirectories(backupDir, "_*"));
            }
            finally
            {
                CacheInventory.ExplorerCacheDirectoryOverride = originalOverride;
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.BackupRestoreClearSafety = originalSafety;
                Properties.Settings.Default.Save();
            }
        }

        [Fact]
        public void CopyFileToDestinationSharedReadWrite_TruncatesToActualBytesCopied()
        {
            string srcPath = Path.Combine(_tempDir, "copy_src.db");
            string dstPath = Path.Combine(_tempDir, "copy_dst.db");
            byte[] srcData = [1, 2, 3, 4, 5];
            File.WriteAllBytes(srcPath, srcData);
            File.WriteAllBytes(dstPath, new byte[2048]); // Larger pre-existing destination file

            CacheBackupEngine.CopyFileToDestinationSharedReadWrite(srcPath, dstPath);

            Assert.Equal(srcData, File.ReadAllBytes(dstPath));
            Assert.Equal(srcData.Length, new FileInfo(dstPath).Length);
        }

        [Fact]
        public async System.Threading.Tasks.Task CacheMaintenanceLock_EnforcesMutualExclusionAcrossAllMutators_AndReleasesCleanly()
        {
            string originalBackupPath = Properties.Settings.Default.BackupCacheFolderPath;
            string? originalExplorerOverride = CacheInventory.ExplorerCacheDirectoryOverride;
            string? originalWorkOverride = OrphanMaintenanceLock.WorkDirectoryOverride;

            string workDir = Path.Combine(_tempDir, "work_lock_hierarchy");
            string explorerDir = Path.Combine(_tempDir, "explorer_lock_hierarchy");
            string backupDir = Path.Combine(_tempDir, "backup_lock_hierarchy");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(explorerDir);
            Directory.CreateDirectory(backupDir);

            try
            {
                OrphanMaintenanceLock.WorkDirectoryOverride = workDir;
                CacheInventory.ExplorerCacheDirectoryOverride = explorerDir;
                Properties.Settings.Default.BackupCacheFolderPath = backupDir;
                File.WriteAllBytes(Path.Combine(explorerDir, "thumbcache_256.db"), [1, 2, 3, 4]);
                File.WriteAllBytes(Path.Combine(backupDir, "thumbcache_256.db"), [1, 2, 3, 4]);

                // 1. Holding CacheMaintenanceLock excludes Backup, Restore, ClearBackup, ClearExplorer, and DiskCleanup
                var status = CacheMaintenanceLock.TryAcquire(backupDir, out CacheMaintenanceLock.Lease? lease, out _, out _, workDir);
                Assert.Equal(CacheMaintenanceLock.AcquireStatus.Acquired, status);
                Assert.NotNull(lease);
                Assert.True(CacheMaintenanceLock.IsHeldByThisProcess);
                Assert.True(OrphanMaintenanceLock.IsHeldByThisProcess);
                Assert.True(CacheBackupLock.IsHeldByThisProcess);

                try
                {
                    var backupBlocked = await CacheBackupEngine.BackupThumbsCacheDetailedAsync((IProgress<int>?)null);
                    Assert.Equal(CacheOperationStatus.Failure, backupBlocked.Status);
                    Assert.Equal(CacheOperationFailureReason.AlreadyInProgress, backupBlocked.FailureReason);

                    var restoreBlocked = await CacheBackupEngine.RestoreThumbsCacheDetailedAsync(null, forceRestore: false);
                    Assert.Equal(CacheOperationStatus.Failure, restoreBlocked.Status);
                    Assert.Equal(CacheOperationFailureReason.AlreadyInProgress, restoreBlocked.FailureReason);

                    var clearBackupBlocked = await CacheBackupEngine.ClearBackupCacheDetailedAsync();
                    Assert.Equal(CacheOperationStatus.Failure, clearBackupBlocked.Status);
                    Assert.Equal(CacheOperationFailureReason.AlreadyInProgress, clearBackupBlocked.FailureReason);

                    var clearExplorerBlocked = await CacheBackupEngine.ClearExplorerCacheDetailedAsync();
                    Assert.Equal(CacheOperationStatus.Failure, clearExplorerBlocked.Status);
                    Assert.Equal(CacheOperationFailureReason.AlreadyInProgress, clearExplorerBlocked.FailureReason);

                    var diskCleanupBlocked = await CacheBackupEngine.RunThumbnailDiskCleanupDetailedAsync();
                    Assert.Equal(CacheOperationStatus.Failure, diskCleanupBlocked.Status);
                    Assert.Equal(CacheOperationFailureReason.AlreadyInProgress, diskCleanupBlocked.FailureReason);
                }
                finally
                {
                    lease!.Dispose();
                }

                Assert.False(CacheMaintenanceLock.IsHeldByThisProcess);
                Assert.False(OrphanMaintenanceLock.IsHeldByThisProcess);
                Assert.False(CacheBackupLock.IsHeldByThisProcess);

                // 2. If step 2 (CacheBackupLock) fails, step 1 (OrphanMaintenanceLock) must immediately roll back
                Assert.Equal(CacheBackupLock.AcquireResult.Acquired, CacheBackupLock.TryAcquire(backupDir, out _));
                try
                {
                    var partialFail = CacheMaintenanceLock.TryAcquire(backupDir, out CacheMaintenanceLock.Lease? failedLease, out _, out _, workDir);
                    Assert.NotEqual(CacheMaintenanceLock.AcquireStatus.Acquired, partialFail);
                    Assert.Null(failedLease);
                    Assert.False(OrphanMaintenanceLock.IsHeldByThisProcess);
                }
                finally
                {
                    CacheBackupLock.Release();
                }

                // 3. Parallel contention across mutators completes without deadlock
                var tasks = Enumerable.Range(0, 8).Select(i => System.Threading.Tasks.Task.Run(() =>
                {
                    var s = CacheMaintenanceLock.TryAcquire(backupDir, out CacheMaintenanceLock.Lease? l, out _, out _, workDir);
                    if (s == CacheMaintenanceLock.AcquireStatus.Acquired)
                        l?.Dispose();
                })).ToArray();
                await System.Threading.Tasks.Task.WhenAll(tasks);

                Assert.False(CacheMaintenanceLock.IsHeldByThisProcess);
            }
            finally
            {
                OrphanMaintenanceLock.WorkDirectoryOverride = originalWorkOverride;
                CacheInventory.ExplorerCacheDirectoryOverride = originalExplorerOverride;
                Properties.Settings.Default.BackupCacheFolderPath = originalBackupPath;
                Properties.Settings.Default.Save();
            }
        }
    }
}
