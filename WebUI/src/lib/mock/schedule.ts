import type {
  PreloadRunSnapshot,
  ScheduleExecutionStatus,
  ScheduleSaveRequest,
} from '../types';
import { getMockState, type MockCommandHandler } from './state';

export const scheduleHandlers: Record<string, MockCommandHandler> = {
  'schedule.getState': () => ({ ...getMockState().schedule }),

  'schedule.setEnabled': (p) => {
    const sched = getMockState().schedule;
    if (!sched.taskExists) {
      return {
        ok: false,
        message: 'Scheduled task does not exist yet. Save a task first.',
        state: { ...sched },
      };
    }
    sched.enabled = Boolean(p.enabled);
    if (
      sched.executionStatus &&
      !sched.executionStatus.isTaskRunningInScheduler
    ) {
      sched.executionStatus = {
        ...sched.executionStatus,
        taskStateText: sched.enabled ? 'Ready' : 'Disabled',
      };
    }
    return {
      ok: true,
      message: sched.enabled
        ? 'Scheduled task enabled.'
        : 'Scheduled task disabled.',
      state: { ...sched },
    };
  },

  'schedule.saveTask': (p) => {
    const state = getMockState();
    const req = p as unknown as ScheduleSaveRequest;
    const hasTargets =
      (req.drives?.length ?? 0) > 0 || (req.customPaths?.length ?? 0) > 0;
    if (!hasTargets) {
      return {
        ok: false,
        message:
          'Please select at least one drive letter or provide a valid path before saving the task.',
        state: { ...state.schedule },
      };
    }
    state.schedule = {
      ...state.schedule,
      taskExists: true,
      enabled: req.enabled,
      frequency: req.frequency,
      hour: req.hour,
      minute: req.minute,
      onIdle: req.onIdle,
      multithreaded: req.multithreaded,
      threads: req.threads,
      drives: [...req.drives],
      customPaths: [...req.customPaths],
      lastRunTimeText: 'The task has not run yet.',
      nextRunTimeText: 'Next run time: Scheduled',
      statusMessage: 'Task saved successfully.',
      executionStatus: {
        ...(state.schedule.executionStatus ?? {
          isTaskRunningInScheduler: false,
          isPreloadingActive: false,
          activeRuns: [],
          lastCompletedRun: null,
        }),
        taskStateText: state.schedule.executionStatus?.isTaskRunningInScheduler
          ? 'Running'
          : req.enabled
            ? 'Ready'
            : 'Disabled',
      },
    };
    return {
      ok: true,
      message: 'Task saved successfully.',
      state: { ...state.schedule },
    };
  },

  'schedule.deleteTask': () => {
    const state = getMockState();
    state.schedule = {
      ...state.schedule,
      taskExists: false,
      enabled: false,
      lastRunTimeText: 'Task not found.',
      nextRunTimeText: '',
      statusMessage: 'Task deleted successfully.',
      executionStatus: {
        isTaskRunningInScheduler: false,
        isPreloadingActive: false,
        taskStateText: 'Not Scheduled',
        activeRuns: [],
        lastCompletedRun:
          state.schedule.executionStatus?.lastCompletedRun ?? null,
      },
    };
    return {
      ok: true,
      message: 'Task deleted successfully.',
      state: { ...state.schedule },
    };
  },

  'schedule.savePreferences': (p) => {
    const state = getMockState();
    state.schedule = {
      ...state.schedule,
      driveSelectionEnabled: Boolean(p.driveSelectionEnabled),
      driveSortChoice:
        p.driveSortChoice === 'Horizontal' ? 'Horizontal' : 'Vertical',
      twentyFourHourMode: Boolean(p.twentyFourHourMode),
      detailedTimeMode: Boolean(p.detailedTimeMode),
      statusMessage: 'Schedule display preferences saved.',
    };
    return {
      ok: true,
      message: 'Schedule display preferences saved.',
      state: { ...state.schedule },
    };
  },

  'schedule.resetPreferences': () => {
    const state = getMockState();
    state.schedule = {
      ...state.schedule,
      driveSelectionEnabled: true,
      driveSortChoice: 'Vertical',
      twentyFourHourMode: false,
      detailedTimeMode: false,
      statusMessage: 'Schedule display preferences saved.',
    };
    return {
      ok: true,
      message: 'Schedule display preferences saved.',
      state: { ...state.schedule },
    };
  },

  'schedule.openTaskScheduler': () => ({
    ok: true,
    message: 'Task Scheduler opened.',
    state: null,
  }),

  'schedule.getProgress': () => {
    const sched = getMockState().schedule;
    return {
      ...(sched.executionStatus ?? {
        isTaskRunningInScheduler: false,
        isPreloadingActive: false,
        taskStateText: sched.taskExists
          ? sched.enabled
            ? 'Ready'
            : 'Disabled'
          : 'Not Scheduled',
        activeRuns: [],
        lastCompletedRun: null,
      }),
    };
  },

  'schedule.runNow': (_p, emitEvent) => {
    const state = getMockState();
    if (!state.schedule.taskExists) {
      return {
        ok: false,
        message: 'Scheduled task does not exist yet. Save a task first.',
        state: { ...state.schedule },
      };
    }
    if (!state.schedule.enabled) {
      return {
        ok: false,
        message: 'Enable the scheduled task before running it.',
        state: { ...state.schedule },
      };
    }
    const targetPaths = [
      ...state.schedule.drives.map((d) => `${d}:\\`),
      ...state.schedule.customPaths,
    ];
    const activeRun: PreloadRunSnapshot = {
      processId: 4242,
      processStartTimeUtcTicks: 0,
      runId: 'mock-run-1',
      isSilent: true,
      isScheduled: true,
      state: 'Processing',
      paths: targetPaths.length > 0 ? targetPaths : ['D:\\Media\\Incoming'],
      activePath: targetPaths[0] ?? 'D:\\Media\\Incoming',
      activePathIndex: 1,
      totalPaths: Math.max(1, targetPaths.length),
      currentFile: 'studio_shoot_0412.jpg',
      discoveredItems: 1000,
      processedItems: 420,
      scanCompleted: true,
      percent: 42,
      cachedHits: 120,
      extractedCount: 300,
      itemsPerSecond: 38.5,
      elapsedSeconds: 10.9,
      estimatedRemainingSeconds: 15.1,
      startedAtUtc: new Date(Date.now() - 10_900).toISOString(),
      updatedAtUtc: new Date().toISOString(),
      finishedAtUtc: null,
      errorMessage: null,
    };
    const nextExec: ScheduleExecutionStatus = {
      isTaskRunningInScheduler: true,
      isPreloadingActive: true,
      taskStateText: 'Running',
      activeRuns: [activeRun],
      lastCompletedRun:
        state.schedule.executionStatus?.lastCompletedRun ?? null,
    };
    state.schedule = {
      ...state.schedule,
      lastRunTimeText: 'Task is currently running...',
      statusMessage: 'Scheduled task started.',
      executionStatus: nextExec,
    };
    emitEvent?.('schedule:progress', nextExec);
    return {
      ok: true,
      message: 'Scheduled task started.',
      state: { ...state.schedule },
    };
  },

  'schedule.stopRunning': (_p, emitEvent) => {
    const state = getMockState();
    const prevRun = state.schedule.executionStatus?.activeRuns[0] ?? null;
    const finishedRun: PreloadRunSnapshot | null = prevRun
      ? {
          ...prevRun,
          state: 'Canceled',
          finishedAtUtc: new Date().toISOString(),
          updatedAtUtc: new Date().toISOString(),
        }
      : (state.schedule.executionStatus?.lastCompletedRun ?? null);
    const nextExec: ScheduleExecutionStatus = {
      isTaskRunningInScheduler: false,
      isPreloadingActive: false,
      taskStateText: state.schedule.taskExists
        ? state.schedule.enabled
          ? 'Ready'
          : 'Disabled'
        : 'Not Scheduled',
      activeRuns: [],
      lastCompletedRun: finishedRun,
    };
    state.schedule = {
      ...state.schedule,
      lastRunTimeText: 'Last run time: Just now',
      statusMessage: 'Stop signal sent to active preload.',
      executionStatus: nextExec,
    };
    emitEvent?.('schedule:progress', nextExec);
    return {
      ok: true,
      message: 'Stop signal sent to active preload.',
      state: { ...state.schedule },
    };
  },
};
