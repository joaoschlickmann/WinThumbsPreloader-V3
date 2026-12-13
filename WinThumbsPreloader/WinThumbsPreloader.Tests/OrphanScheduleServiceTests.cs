using System;
using Microsoft.Win32.TaskScheduler;
using WinThumbsPreloader.Services;
using Xunit;

namespace WinThumbsPreloader.Tests
{
    [Collection("NonParallelIntegration")]
    public sealed class OrphanScheduleServiceTests
    {
        [Fact]
        public void BuildFailClosedArguments_MapsModesAndSyncFlagAndNeverEmitsLegacyOptIn()
        {
            Assert.Equal(
                "-clean-orphans -compact -s",
                OrphanScheduleService.BuildFailClosedArguments(new OrphanScheduleSaveRequest
                {
                    CleanupMode = "Compact",
                    SyncBackupAfterClean = true
                }));

            Assert.Equal(
                "-clean-orphans -logical-only -no-sync-backup -s",
                OrphanScheduleService.BuildFailClosedArguments(new OrphanScheduleSaveRequest
                {
                    CleanupMode = "LogicalOnly",
                    SyncBackupAfterClean = false
                }));
        }

        [Fact]
        public void OrphanScheduleService_CrudLifecycle_WithIsolatedTaskName_RoundTripsAndCleansUp()
        {
            string testTaskName = "WinThumbsPreloaderOrphanCleanup_Test_" + Guid.NewGuid().ToString("N");
            var svc = new OrphanScheduleService(testTaskName);

            Assert.Throws<ArgumentNullException>(() => svc.SaveSchedule(null!));

            try
            {
                // 1. Initial state: task does not exist
                OrphanScheduleState initial = svc.GetState();
                Assert.False(initial.TaskExists);
                Assert.False(initial.Enabled);

                // 2. Create weekly schedule (Compact + SyncBackup + OnIdle + AC only)
                OrphanScheduleActionResult createWeekly = svc.SaveSchedule(new OrphanScheduleSaveRequest
                {
                    Enabled = true,
                    Frequency = "Week",
                    DayOfWeek = 3, // Wednesday
                    Hour = 4,
                    Minute = 15,
                    OnIdle = true,
                    OnlyOnAcPower = true,
                    CleanupMode = "Compact",
                    SyncBackupAfterClean = true
                });

                Assert.True(createWeekly.Ok, createWeekly.Message);
                Assert.True(createWeekly.State.TaskExists);
                Assert.True(createWeekly.State.Enabled);
                Assert.Equal("Week", createWeekly.State.Frequency);
                Assert.Equal(3, createWeekly.State.DayOfWeek);
                Assert.Equal(4, createWeekly.State.Hour);
                Assert.Equal(15, createWeekly.State.Minute);
                Assert.True(createWeekly.State.OnIdle);
                Assert.True(createWeekly.State.OnlyOnAcPower);
                Assert.Equal("Compact", createWeekly.State.CleanupMode);
                Assert.True(createWeekly.State.SyncBackupAfterClean);

                // 3. Update to daily disabled schedule (LogicalOnly + no-sync-backup + clamping)
                OrphanScheduleActionResult updateDaily = svc.SaveSchedule(new OrphanScheduleSaveRequest
                {
                    Enabled = false,
                    Frequency = "Daily",
                    Hour = 25,   // clamps to 23
                    Minute = -5, // clamps to 0
                    OnIdle = false,
                    OnlyOnAcPower = false,
                    CleanupMode = "LogicalOnly",
                    SyncBackupAfterClean = false
                });

                Assert.True(updateDaily.Ok, updateDaily.Message);
                Assert.True(updateDaily.State.TaskExists);
                Assert.False(updateDaily.State.Enabled);
                Assert.Equal("Day", updateDaily.State.Frequency);
                Assert.Equal(23, updateDaily.State.Hour);
                Assert.Equal(0, updateDaily.State.Minute);
                Assert.False(updateDaily.State.OnIdle);
                Assert.False(updateDaily.State.OnlyOnAcPower);
                Assert.Equal("LogicalOnly", updateDaily.State.CleanupMode);
                Assert.False(updateDaily.State.SyncBackupAfterClean);

                // 4. Update to monthly schedule
                OrphanScheduleActionResult updateMonthly = svc.SaveSchedule(new OrphanScheduleSaveRequest
                {
                    Enabled = true,
                    Frequency = "Month",
                    DayOfMonth = 31, // clamps to 28
                    Hour = 2,
                    Minute = 30,
                    OnIdle = true,
                    OnlyOnAcPower = true,
                    CleanupMode = "Compact",
                    SyncBackupAfterClean = true
                });

                Assert.True(updateMonthly.Ok, updateMonthly.Message);
                Assert.True(updateMonthly.State.TaskExists);
                Assert.Equal("Month", updateMonthly.State.Frequency);
                Assert.Equal(28, updateMonthly.State.DayOfMonth);
                Assert.Equal(2, updateMonthly.State.Hour);
                Assert.Equal(30, updateMonthly.State.Minute);

                // 5. Delete schedule and verify removal (plus idempotent delete)
                OrphanScheduleActionResult deleted = svc.DeleteSchedule();
                Assert.True(deleted.Ok, deleted.Message);
                Assert.False(deleted.State.TaskExists);

                OrphanScheduleState afterDelete = svc.GetState();
                Assert.False(afterDelete.TaskExists);

                OrphanScheduleActionResult idempotentDelete = svc.DeleteSchedule();
                Assert.True(idempotentDelete.Ok, idempotentDelete.Message);
            }
            finally
            {
                try { svc.DeleteSchedule(); } catch { }
                try
                {
                    using var ts = new TaskService();
                    if (ts.GetTask(testTaskName) != null)
                        ts.RootFolder.DeleteTask(testTaskName, exceptionOnNotExists: false);
                }
                catch { }
            }
        }
    }
}
