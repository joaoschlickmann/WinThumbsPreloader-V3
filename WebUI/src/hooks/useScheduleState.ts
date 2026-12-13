import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type {
  DriveSortChoice,
  ScheduleExecutionStatus,
  ScheduleState,
} from '../lib/types';

export type ActiveFrequency = 'Hour' | 'Day' | 'Week' | 'Month';

export function migrateDriveSelectionState(
  nextEnabled: boolean,
  currentDrives: string[],
  currentCustomPaths: string[]
): { drives: string[]; customPaths: string[] } {
  if (!nextEnabled) {
    const merged = [...currentCustomPaths];
    for (const letter of currentDrives) {
      const root = `${letter.toUpperCase()}:\\`;
      if (!merged.some((p) => p.toLowerCase() === root.toLowerCase())) {
        merged.push(root);
      }
    }
    return { drives: [], customPaths: merged };
  }

  const extractedDrives = [...currentDrives];
  const remainingLines: string[] = [];
  for (const line of currentCustomPaths) {
    if (/^[a-zA-Z]:\\$/.test(line)) {
      const letter = line[0].toUpperCase();
      if (!extractedDrives.includes(letter)) {
        extractedDrives.push(letter);
      }
    } else {
      remainingLines.push(line);
    }
  }
  return { drives: extractedDrives, customPaths: remainingLines };
}

function parseCustomPaths(rawText: string): string[] {
  return rawText
    .split(/[\r\n]+/)
    .map((line) => line.trim())
    .filter(Boolean);
}

export interface UseScheduleStateOptions {
  executionStatus?: ScheduleExecutionStatus | null;
  onExecutionStatusUpdated?: (next: ScheduleExecutionStatus) => void;
  onScheduleUpdated?: (next: ScheduleState) => void;
  onNotify: NotifyFn;
}

export function useScheduleState({
  executionStatus,
  onExecutionStatusUpdated,
  onScheduleUpdated,
  onNotify,
}: UseScheduleStateOptions) {
  const [state, setState] = useState<ScheduleState | null>(null);
  const [localExecution, setLocalExecution] =
    useState<ScheduleExecutionStatus | null>(executionStatus ?? null);
  const [loading, setLoading] = useState(true);
  const [saving, setSaving] = useState(false);
  const [runningAction, setRunningAction] = useState<'runNow' | 'stop' | null>(
    null
  );
  const [confirmAction, setConfirmAction] = useState<null | 'delete' | 'stop'>(
    null
  );

  const wasRunningRef = useRef(false);
  const lastCompletedRunRef = useRef(executionStatus?.lastCompletedRun ?? null);
  const callbacksRef = useRef({
    onExecutionStatusUpdated,
    onScheduleUpdated,
    onNotify,
  });
  callbacksRef.current = {
    onExecutionStatusUpdated,
    onScheduleUpdated,
    onNotify,
  };

  const [enabled, setEnabled] = useState(true);
  const [frequency, setFrequency] = useState<ActiveFrequency>('Day');
  const [hour, setHour] = useState(3);
  const [minute, setMinute] = useState(0);
  const [onIdle, setOnIdle] = useState(false);
  const [multithreaded, setMultithreaded] = useState(true);
  const [threads, setThreads] = useState(0);
  const [selectedDrives, setSelectedDrives] = useState<string[]>([]);
  const [customPathsText, setCustomPathsText] = useState('');

  const [driveSelectionEnabled, setDriveSelectionEnabled] = useState(true);
  const [driveSortChoice, setDriveSortChoice] =
    useState<DriveSortChoice>('Vertical');
  const [twentyFourHourMode, setTwentyFourHourMode] = useState(false);
  const [detailedTimeMode, setDetailedTimeMode] = useState(false);

  const applyServerState = useCallback((next: ScheduleState) => {
    setState(next);
    callbacksRef.current.onScheduleUpdated?.(next);
    if (next.executionStatus) {
      setLocalExecution(next.executionStatus);
      callbacksRef.current.onExecutionStatusUpdated?.(next.executionStatus);
    }
    setEnabled(next.taskExists ? next.enabled : true);
    setFrequency(
      next.frequency === 'Hour' ||
        next.frequency === 'Day' ||
        next.frequency === 'Week' ||
        next.frequency === 'Month'
        ? next.frequency
        : 'Day'
    );
    setHour(next.hour);
    setMinute(next.minute);
    setOnIdle(next.onIdle);
    setMultithreaded(next.multithreaded);
    setThreads(next.threads);
    setSelectedDrives(next.drives);
    setCustomPathsText(next.customPaths.join('\n'));
    setDriveSelectionEnabled(next.driveSelectionEnabled);
    setDriveSortChoice(next.driveSortChoice);
    setTwentyFourHourMode(next.twentyFourHourMode);
    setDetailedTimeMode(next.detailedTimeMode);
  }, []);

  const mergeExecutionMetadata = useCallback(
    (next: ScheduleState, includeEnabled = false) => {
      setState((prev) =>
        prev
          ? {
              ...prev,
              ...(includeEnabled
                ? { taskExists: next.taskExists, enabled: next.enabled }
                : {}),
              lastRunTimeText: next.lastRunTimeText,
              nextRunTimeText: next.nextRunTimeText,
              statusMessage: next.statusMessage,
              executionStatus: next.executionStatus,
            }
          : next
      );
      if (next.executionStatus) {
        setLocalExecution(next.executionStatus);
        callbacksRef.current.onExecutionStatusUpdated?.(next.executionStatus);
      }
    },
    []
  );

  useEffect(() => {
    if (executionStatus) {
      setLocalExecution(executionStatus);
    }
  }, [executionStatus]);

  useEffect(() => {
    let active = true;
    bridge.schedule
      .getState()
      .then((nextState) => {
        if (!active) return;
        applyServerState(nextState);
      })
      .catch((err) => {
        if (!active) return;
        callbacksRef.current.onNotify(
          'error',
          err instanceof Error ? err.message : 'Failed to load scheduled task.'
        );
      })
      .finally(() => {
        if (active) setLoading(false);
      });
    return () => {
      active = false;
    };
  }, [applyServerState]);

  const effectiveExecution = executionStatus ?? localExecution;
  const isRunning = Boolean(effectiveExecution?.isPreloadingActive);
  const activeRuns = effectiveExecution?.activeRuns ?? [];
  const lastCompletedRun = effectiveExecution?.lastCompletedRun ?? null;
  lastCompletedRunRef.current = lastCompletedRun;

  useEffect(() => {
    const prevRunning = wasRunningRef.current;
    wasRunningRef.current = isRunning;

    if (prevRunning && !isRunning) {
      let active = true;
      bridge.schedule
        .getState()
        .then((next) => {
          if (!active) return;
          // Refresh read-only task status metadata without resetting any unsaved form edits
          mergeExecutionMetadata(next, true);
          callbacksRef.current.onScheduleUpdated?.(next);
          const completedSummary =
            next.executionStatus?.lastCompletedRun ?? lastCompletedRunRef.current;
          if (completedSummary) {
            callbacksRef.current.onNotify(
              'info',
              completedSummary.state === 'Canceled'
                ? 'Preloading stopped.'
                : `Preloading finished: ${completedSummary.processedItems.toLocaleString('en-US')} items (${completedSummary.extractedCount.toLocaleString('en-US')} new, ${completedSummary.cachedHits.toLocaleString('en-US')} cached).`
            );
          }
        })
        .catch(() => {});

      return () => {
        active = false;
      };
    }
  }, [isRunning, mergeExecutionMetadata]);

  const sortedDrives = useMemo(() => {
    const drives = state?.availableDrives ?? [];
    return [...drives].sort((a, b) => a.letter.localeCompare(b.letter));
  }, [state?.availableDrives]);

  const persistPreferences = async (next: {
    driveSelectionEnabled: boolean;
    driveSortChoice: DriveSortChoice;
    twentyFourHourMode: boolean;
    detailedTimeMode: boolean;
  }) => {
    try {
      const res = await bridge.schedule.savePreferences(next);
      if (res.state) {
        const saved = res.state;
        setState((prev) =>
          prev
            ? {
                ...prev,
                driveSelectionEnabled: saved.driveSelectionEnabled,
                driveSortChoice: saved.driveSortChoice,
                twentyFourHourMode: saved.twentyFourHourMode,
                detailedTimeMode: saved.detailedTimeMode,
                availableDrives: saved.availableDrives,
              }
            : saved
        );
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error
          ? err.message
          : 'Failed to save schedule display preferences.'
      );
    }
  };

  const handleToggleDriveSelection = (nextEnabled: boolean) => {
    setDriveSelectionEnabled(nextEnabled);
    const migrated = migrateDriveSelectionState(
      nextEnabled,
      selectedDrives,
      parseCustomPaths(customPathsText)
    );
    setSelectedDrives(migrated.drives);
    setCustomPathsText(migrated.customPaths.join('\n'));

    void persistPreferences({
      driveSelectionEnabled: nextEnabled,
      driveSortChoice,
      twentyFourHourMode,
      detailedTimeMode,
    });
  };

  const handlePreferenceChange = (patch: {
    driveSortChoice?: DriveSortChoice;
    twentyFourHourMode?: boolean;
    detailedTimeMode?: boolean;
  }) => {
    const nextSort = patch.driveSortChoice ?? driveSortChoice;
    const next24h = patch.twentyFourHourMode ?? twentyFourHourMode;
    const nextDetailed = patch.detailedTimeMode ?? detailedTimeMode;
    if (patch.driveSortChoice !== undefined) setDriveSortChoice(nextSort);
    if (patch.twentyFourHourMode !== undefined) setTwentyFourHourMode(next24h);
    if (patch.detailedTimeMode !== undefined) setDetailedTimeMode(nextDetailed);

    void persistPreferences({
      driveSelectionEnabled,
      driveSortChoice: nextSort,
      twentyFourHourMode: next24h,
      detailedTimeMode: nextDetailed,
    });
  };

  const handleToggleEnabled = async (nextEnabled: boolean) => {
    const previousEnabled = enabled;
    setEnabled(nextEnabled);
    if (!state?.taskExists) return;
    try {
      const res = await bridge.schedule.setEnabled(nextEnabled);
      if (res.ok && res.state) {
        mergeExecutionMetadata(res.state, true);
        callbacksRef.current.onScheduleUpdated?.(res.state);
        setEnabled(res.state.enabled);
      } else {
        setEnabled(previousEnabled);
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      setEnabled(previousEnabled);
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to update task state.'
      );
    }
  };

  const handleToggleDrive = (letter: string) => {
    setSelectedDrives((prev) =>
      prev.includes(letter)
        ? prev.filter((d) => d !== letter)
        : [...prev, letter].sort()
    );
  };

  const handleAddCustomFolder = async () => {
    try {
      const res = await bridge.preload.pickFolder(true);
      if (!res.cancelled && res.paths.length > 0) {
        const merged = [...parseCustomPaths(customPathsText)];
        for (const p of res.paths) {
          if (!merged.some((x) => x.toLowerCase() === p.toLowerCase())) {
            merged.push(p);
          }
        }
        setCustomPathsText(merged.join('\n'));
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to browse folder.'
      );
    }
  };

  const handleSaveTask = async () => {
    setSaving(true);
    try {
      const res = await bridge.schedule.saveTask({
        frequency,
        hour,
        minute: detailedTimeMode ? minute : 0,
        onIdle,
        enabled,
        multithreaded,
        threads: Math.max(0, Math.min(256, Number(threads) || 0)),
        drives: driveSelectionEnabled ? selectedDrives : [],
        customPaths: parseCustomPaths(customPathsText),
      });
      if (res.state) applyServerState(res.state);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to save scheduled task.'
      );
    } finally {
      setSaving(false);
    }
  };

  const handleDeleteTask = async () => {
    setConfirmAction(null);
    setSaving(true);
    try {
      const res = await bridge.schedule.deleteTask();
      if (res.state) applyServerState(res.state);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to delete scheduled task.'
      );
    } finally {
      setSaving(false);
    }
  };

  const handleResetDisplayDefaults = async () => {
    const previousEnabled = driveSelectionEnabled;
    try {
      const res = await bridge.schedule.resetPreferences();
      if (res.ok && res.state) {
        if (res.state.driveSelectionEnabled !== previousEnabled) {
          const migrated = migrateDriveSelectionState(
            res.state.driveSelectionEnabled,
            selectedDrives,
            parseCustomPaths(customPathsText)
          );
          setSelectedDrives(migrated.drives);
          setCustomPathsText(migrated.customPaths.join('\n'));
        }
        setDriveSelectionEnabled(res.state.driveSelectionEnabled);
        setDriveSortChoice(res.state.driveSortChoice);
        setTwentyFourHourMode(res.state.twentyFourHourMode);
        setDetailedTimeMode(res.state.detailedTimeMode);
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to reset display defaults.'
      );
    }
  };

  const handleOpenTaskScheduler = async () => {
    try {
      const res = await bridge.schedule.openTaskScheduler();
      if (!res.ok) onNotify('error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error
          ? err.message
          : 'Failed to open Windows Task Scheduler.'
      );
    }
  };

  const handleRunNow = async () => {
    setRunningAction('runNow');
    try {
      const res = await bridge.schedule.runNow();
      if (res.state) mergeExecutionMetadata(res.state);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to start scheduled task.'
      );
    } finally {
      setRunningAction(null);
    }
  };

  const handleStopRunning = async () => {
    setConfirmAction(null);
    setRunningAction('stop');
    try {
      const res = await bridge.schedule.stopRunning();
      if (res.state) mergeExecutionMetadata(res.state);
      onNotify(res.ok ? 'info' : 'warning', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to stop running preload.'
      );
    } finally {
      setRunningAction(null);
    }
  };

  return {
    state,
    loading,
    saving,
    runningAction,
    confirmAction,
    setConfirmAction,
    enabled,
    frequency,
    setFrequency,
    hour,
    setHour,
    minute,
    setMinute,
    onIdle,
    setOnIdle,
    multithreaded,
    setMultithreaded,
    threads,
    setThreads,
    selectedDrives,
    setSelectedDrives,
    customPathsText,
    setCustomPathsText,
    driveSelectionEnabled,
    driveSortChoice,
    twentyFourHourMode,
    detailedTimeMode,
    isRunning,
    activeRuns,
    lastCompletedRun,
    sortedDrives,
    handleToggleDriveSelection,
    handlePreferenceChange,
    handleToggleEnabled,
    handleToggleDrive,
    handleAddCustomFolder,
    handleSaveTask,
    handleDeleteTask,
    handleResetDisplayDefaults,
    handleOpenTaskScheduler,
    handleRunNow,
    handleStopRunning,
  };
}
