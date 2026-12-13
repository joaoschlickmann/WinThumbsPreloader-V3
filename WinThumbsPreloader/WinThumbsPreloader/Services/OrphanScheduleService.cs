#nullable enable
using Microsoft.Win32.TaskScheduler;
using System;
using System.Globalization;
using System.Linq;
using System.Runtime.Versioning;
using System.Windows.Forms;
using static WinThumbsPreloader.Logger;
using TaskSchedulerTask = Microsoft.Win32.TaskScheduler.Task;
using Trigger = Microsoft.Win32.TaskScheduler.Trigger;

namespace WinThumbsPreloader.Services
{
    public sealed class OrphanScheduleState
    {
        public bool TaskExists { get; init; }
        public bool Enabled { get; init; }
        public string Frequency { get; init; } = "Week"; // Day | Week | Month
        public int Hour { get; init; } = 3;
        public int Minute { get; init; } = 0;
        public int DayOfWeek { get; init; } = 0; // Sunday
        public int DayOfMonth { get; init; } = 1;
        public bool OnIdle { get; init; } = true;
        public bool OnlyOnAcPower { get; init; } = true;
        public string CleanupMode { get; init; } = "Compact"; // Compact | LogicalOnly
        public bool SyncBackupAfterClean { get; init; } = true;
        public string LastRunTimeText { get; init; } = "N/A";
        public string NextRunTimeText { get; init; } = "N/A";
        public int LastTaskResult { get; init; }
        public string StatusMessage { get; init; } = string.Empty;
    }

    public sealed class OrphanScheduleSaveRequest
    {
        public bool Enabled { get; init; } = true;
        public string Frequency { get; init; } = "Week";
        public int Hour { get; init; } = 3;
        public int Minute { get; init; } = 0;
        public int DayOfWeek { get; init; } = 0;
        public int DayOfMonth { get; init; } = 1;
        public bool OnIdle { get; init; } = true;
        public bool OnlyOnAcPower { get; init; } = true;
        public string CleanupMode { get; init; } = "Compact";
        public bool SyncBackupAfterClean { get; init; } = true;
    }

    public sealed class OrphanScheduleActionResult
    {
        public bool Ok { get; init; }
        public string Message { get; init; } = string.Empty;
        public OrphanScheduleState State { get; init; } = new();
    }

    /// <summary>
    /// Manages the dedicated fail-closed Windows Task Scheduler job (<c>WinThumbsPreloaderOrphanCleanup</c>)
    /// for periodic orphan thumbnail cleanup. Scheduled runs strictly never touch unattributed legacy
    /// entries or disconnected drives.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class OrphanScheduleService
    {
        public const string TaskName = "WinThumbsPreloaderOrphanCleanup";
        private const string TaskDescription = "WinThumbsPreloader fail-closed scheduled orphan thumbnail cleanup (preserves disconnected drives)";
        private readonly string _taskName;

        public OrphanScheduleService() : this(null)
        {
        }

        internal OrphanScheduleService(string? taskNameOverride)
        {
            _taskName = string.IsNullOrWhiteSpace(taskNameOverride)
                ? TaskName
                : taskNameOverride.Trim();
        }

        public static string BuildFailClosedArguments(OrphanScheduleSaveRequest request)
        {
            bool logicalOnly = string.Equals(request.CleanupMode, "LogicalOnly", StringComparison.OrdinalIgnoreCase);
            string modeFlag = logicalOnly ? "-logical-only" : "-compact";
            string syncFlag = request.SyncBackupAfterClean ? string.Empty : " -no-sync-backup";
            return $"-clean-orphans {modeFlag}{syncFlag} -s";
        }

        public OrphanScheduleState GetState(string? statusOverride = null)
        {
            try
            {
                using var ts = new TaskService();
                TaskSchedulerTask? task = ts.GetTask(_taskName);
                if (task == null)
                {
                    return new OrphanScheduleState
                    {
                        TaskExists = false,
                        Enabled = false,
                        StatusMessage = statusOverride ?? "Orphan cleanup schedule not configured."
                    };
                }

                string frequency = "Week";
                int hour = 3;
                int minute = 0;
                int dayOfWeek = 0;
                int dayOfMonth = 1;

                var triggers = task.Definition.Triggers;
                Trigger? primary = triggers.FirstOrDefault(t => t is DailyTrigger or WeeklyTrigger or MonthlyTrigger);
                if (primary is DailyTrigger)
                {
                    frequency = "Day";
                }
                else if (primary is WeeklyTrigger wt)
                {
                    frequency = "Week";
                    dayOfWeek = DaysOfTheWeekToIndex(wt.DaysOfWeek);
                }
                else if (primary is MonthlyTrigger mt)
                {
                    frequency = "Month";
                    if (mt.DaysOfMonth != null && mt.DaysOfMonth.Length > 0)
                        dayOfMonth = Math.Clamp(mt.DaysOfMonth[0], 1, 28);
                }

                if (primary != null)
                {
                    hour = primary.StartBoundary.Hour;
                    minute = primary.StartBoundary.Minute;
                }

                string args = task.Definition.Actions.OfType<ExecAction>().FirstOrDefault()?.Arguments ?? string.Empty;
                string mode = args.IndexOf("-logical-only", StringComparison.OrdinalIgnoreCase) >= 0 ? "LogicalOnly" : "Compact";
                bool syncBackup = args.IndexOf("-no-sync-backup", StringComparison.OrdinalIgnoreCase) < 0;

                const int SchedTaskHasNotRun = 0x41303;
                string lastRun = task.LastTaskResult != SchedTaskHasNotRun && task.LastRunTime.Year >= 2000
                    ? task.LastRunTime.ToString("g", CultureInfo.InvariantCulture)
                    : "Never";
                string nextRun = task.NextRunTime.Year >= 2000
                    ? task.NextRunTime.ToString("g", CultureInfo.InvariantCulture)
                    : "N/A";

                return new OrphanScheduleState
                {
                    TaskExists = true,
                    Enabled = task.Enabled,
                    Frequency = frequency,
                    Hour = hour,
                    Minute = minute,
                    DayOfWeek = dayOfWeek,
                    DayOfMonth = dayOfMonth,
                    OnIdle = task.Definition.Settings.RunOnlyIfIdle,
                    OnlyOnAcPower = task.Definition.Settings.DisallowStartIfOnBatteries,
                    CleanupMode = mode,
                    SyncBackupAfterClean = syncBackup,
                    LastRunTimeText = lastRun,
                    NextRunTimeText = nextRun,
                    LastTaskResult = task.LastTaskResult,
                    StatusMessage = statusOverride ?? (task.Enabled ? "Orphan cleanup schedule enabled." : "Orphan cleanup schedule disabled.")
                };
            }
            catch (Exception ex)
            {
                WriteLine("OrphanScheduleService.GetState error: " + ex.Message, LoggingFrequency.GUILogging);
                return new OrphanScheduleState
                {
                    TaskExists = false,
                    StatusMessage = statusOverride ?? "Unable to query scheduled orphan cleanup task."
                };
            }
        }

        public OrphanScheduleActionResult SaveSchedule(OrphanScheduleSaveRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);

            string freq = NormalizeFrequency(request.Frequency);
            int hour = Math.Clamp(request.Hour, 0, 23);
            int minute = Math.Clamp(request.Minute, 0, 59);
            int dow = Math.Clamp(request.DayOfWeek, 0, 6);
            int dom = Math.Clamp(request.DayOfMonth, 1, 28);
            string cleanupMode = string.Equals(request.CleanupMode, "LogicalOnly", StringComparison.OrdinalIgnoreCase)
                ? "LogicalOnly"
                : "Compact";

            try
            {
                DateTime now = DateTime.Now;
                DateTime triggerStart = new DateTime(now.Year, now.Month, now.Day, hour, minute, 0);
                if (triggerStart < now)
                    triggerStart = triggerStart.AddDays(1);

                string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                if (!PathSecurity.ValidateScheduledTaskExecutablePath(exePath))
                {
                    return new OrphanScheduleActionResult
                    {
                        Ok = false,
                        Message = "Refusing to register scheduled task: executable path failed safety checks.",
                        State = GetState("Invalid executable path.")
                    };
                }

                string args = BuildFailClosedArguments(new OrphanScheduleSaveRequest
                {
                    CleanupMode = cleanupMode,
                    SyncBackupAfterClean = request.SyncBackupAfterClean
                });

                using var ts = new TaskService();
                TaskDefinition td = ts.NewTask();
                td.RegistrationInfo.Description = TaskDescription;
                td.Settings.Enabled = request.Enabled;
                td.Settings.RunOnlyIfIdle = request.OnIdle;
                td.Settings.IdleSettings.IdleDuration = TimeSpan.FromMinutes(10);
                td.Settings.IdleSettings.WaitTimeout = TimeSpan.FromHours(1);
                td.Settings.DisallowStartIfOnBatteries = request.OnlyOnAcPower;
                td.Settings.StopIfGoingOnBatteries = false;
                td.Settings.StartWhenAvailable = true;

                Trigger trigger = freq switch
                {
                    "Day" => new DailyTrigger { StartBoundary = triggerStart },
                    "Week" => new WeeklyTrigger { StartBoundary = triggerStart, DaysOfWeek = IndexToDaysOfTheWeek(dow) },
                    _ => new MonthlyTrigger { StartBoundary = triggerStart, DaysOfMonth = new[] { dom } }
                };
                td.Triggers.Add(trigger);
                td.Actions.Add(new ExecAction(exePath, args, null));

                ts.RootFolder.RegisterTaskDefinition(_taskName, td);

                return new OrphanScheduleActionResult
                {
                    Ok = true,
                    Message = "Scheduled orphan cleanup task saved.",
                    State = GetState("Scheduled orphan cleanup task saved.")
                };
            }
            catch (Exception ex)
            {
                WriteLine("OrphanScheduleService.SaveSchedule error: " + ex.Message, LoggingFrequency.GUILogging);
                return new OrphanScheduleActionResult
                {
                    Ok = false,
                    Message = "Failed to save orphan cleanup schedule. Try running as administrator if needed.",
                    State = GetState("Failed to save orphan cleanup schedule.")
                };
            }
        }

        public OrphanScheduleActionResult DeleteSchedule()
        {
            try
            {
                using var ts = new TaskService();
                TaskSchedulerTask? existing = ts.GetTask(_taskName);
                if (existing != null)
                {
                    ts.RootFolder.DeleteTask(_taskName);
                }

                return new OrphanScheduleActionResult
                {
                    Ok = true,
                    Message = "Orphan cleanup schedule deleted.",
                    State = GetState("Orphan cleanup schedule deleted.")
                };
            }
            catch (Exception ex)
            {
                WriteLine("OrphanScheduleService.DeleteSchedule error: " + ex.Message, LoggingFrequency.GUILogging);
                return new OrphanScheduleActionResult
                {
                    Ok = false,
                    Message = "Failed to delete orphan cleanup schedule.",
                    State = GetState("Failed to delete orphan cleanup schedule.")
                };
            }
        }

        private static string NormalizeFrequency(string? raw)
        {
            if (string.Equals(raw, "Day", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "Daily", StringComparison.OrdinalIgnoreCase))
                return "Day";

            if (string.Equals(raw, "Month", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(raw, "Monthly", StringComparison.OrdinalIgnoreCase))
                return "Month";

            return "Week";
        }

        private static DaysOfTheWeek IndexToDaysOfTheWeek(int index) => index switch
        {
            1 => DaysOfTheWeek.Monday,
            2 => DaysOfTheWeek.Tuesday,
            3 => DaysOfTheWeek.Wednesday,
            4 => DaysOfTheWeek.Thursday,
            5 => DaysOfTheWeek.Friday,
            6 => DaysOfTheWeek.Saturday,
            _ => DaysOfTheWeek.Sunday
        };

        private static int DaysOfTheWeekToIndex(DaysOfTheWeek day) => day switch
        {
            DaysOfTheWeek.Monday => 1,
            DaysOfTheWeek.Tuesday => 2,
            DaysOfTheWeek.Wednesday => 3,
            DaysOfTheWeek.Thursday => 4,
            DaysOfTheWeek.Friday => 5,
            DaysOfTheWeek.Saturday => 6,
            _ => 0
        };
    }
}
