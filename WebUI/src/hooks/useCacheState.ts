import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import { useCacheTelemetry } from '../contexts/CacheTelemetryContext';
import type {
  BackupRestoreSafetyMode,
  CacheOperationSummary,
  CacheProgressEvent,
  CacheSizeFormat,
  CacheSnapshot,
  ExplorerCloseFrequency,
  ExplorerDeletionMethod,
  OrphanJobStatusDto,
} from '../lib/types';
import type { CacheResetScope } from '../components/cache/CacheDangerZone';

export type CacheConfirmKind =
  | 'backupOverwrite'
  | 'restore'
  | 'forceRestore'
  | 'clearBackup'
  | 'clearCache'
  | 'resetDefaults'
  | 'adminFolder';

export interface UseCacheStateOptions {
  snapshot?: CacheSnapshot | null;
  progress?: CacheProgressEvent | null;
  orphanStatus?: OrphanJobStatusDto | null;
  onOrphanStatusUpdated?: (next: OrphanJobStatusDto) => void;
  onSnapshotUpdated?: (next: CacheSnapshot) => void;
  onClearProgress?: () => void;
  onNotify: NotifyFn;
}

export function useCacheState({
  snapshot: snapshotProp,
  progress: progressProp,
  orphanStatus: orphanStatusProp,
  onOrphanStatusUpdated,
  onSnapshotUpdated,
  onClearProgress,
  onNotify,
}: UseCacheStateOptions) {
  const telemetry = useCacheTelemetry();
  const snapshot =
    snapshotProp !== undefined ? snapshotProp : telemetry.cacheSnapshot;
  const progress =
    progressProp !== undefined ? progressProp : telemetry.cacheProgress;
  const handleSnapshotUpdated = onSnapshotUpdated ?? telemetry.setCacheSnapshot;
  const handleClearProgress = onClearProgress ?? telemetry.clearCacheProgress;

  const [mutatingAction, setMutatingAction] = useState<string | null>(null);
  const [openingFolder, setOpeningFolder] = useState<'cache' | 'backup' | null>(
    null
  );
  const [lastFeedback, setLastFeedback] = useState<string | null>(null);
  const [localOrphanStatus, setLocalOrphanStatus] =
    useState<OrphanJobStatusDto | null>(orphanStatusProp ?? null);

  const handleOrphanStatusUpdated = useCallback(
    (next: OrphanJobStatusDto) => {
      setLocalOrphanStatus(next);
      telemetry.setOrphanStatus(next);
      onOrphanStatusUpdated?.(next);
    },
    [onOrphanStatusUpdated, telemetry]
  );

  const [backupFolderInput, setBackupFolderInput] = useState('');
  const [safetyMode, setSafetyMode] =
    useState<BackupRestoreSafetyMode>('Allow Partial Copy');
  const [deletionMethod, setDeletionMethod] =
    useState<ExplorerDeletionMethod>('Manual Deletion');
  const [closeFrequency, setCloseFrequency] =
    useState<ExplorerCloseFrequency>('On Every File');
  const [sizeFormat, setSizeFormat] = useState<CacheSizeFormat>('MB');
  const [refreshIntervalMs, setRefreshIntervalMs] = useState(250);
  const [autoBackupIntervalSec, setAutoBackupIntervalSec] = useState(5);
  const [autoRestoreIntervalSec, setAutoRestoreIntervalSec] = useState(5);
  const [resetScope, setResetScope] = useState<CacheResetScope>('all');
  const [confirmState, setConfirmState] = useState<null | {
    kind: CacheConfirmKind;
    adminPath?: string;
    adminMessage?: string;
  }>(null);

  const initializedSnapshotRef = useRef(false);
  const backupPathDirtyRef = useRef(false);
  const policyDirtyRef = useRef(false);

  useEffect(() => {
    if (!snapshot) return;
    if (!initializedSnapshotRef.current || !backupPathDirtyRef.current) {
      setBackupFolderInput(snapshot.backupFolderPath);
    }
    if (!initializedSnapshotRef.current || !policyDirtyRef.current) {
      setSafetyMode(snapshot.backupRestoreClearSafety);
      setDeletionMethod(snapshot.explorerCacheDeletionMethod);
      setCloseFrequency(snapshot.explorerCloseFrequency);
      setSizeFormat(snapshot.cacheSizeFormat);
      setRefreshIntervalMs(snapshot.cacheUpdateIntervalMs);
      setAutoBackupIntervalSec(
        Math.max(1, Math.round(snapshot.autoBackupIntervalMs / 1000))
      );
      setAutoRestoreIntervalSec(
        Math.max(1, Math.round(snapshot.autoRestoreIntervalMs / 1000))
      );
    }
    initializedSnapshotRef.current = true;
  }, [snapshot]);

  const refreshState = useCallback(async () => {
    try {
      const next = await bridge.cache.getState();
      handleSnapshotUpdated(next);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to refresh cache telemetry.'
      );
    }
  }, [handleSnapshotUpdated, onNotify]);

  useEffect(() => {
    void refreshState();
  }, [refreshState]);

  const runCacheOp = async (
    actionKey: string,
    fn: () => Promise<CacheOperationSummary>,
    onSuccessOk?: () => void
  ) => {
    setMutatingAction(actionKey);
    try {
      const res = await fn();
      if (res.snapshot) handleSnapshotUpdated(res.snapshot);
      if (res.ok) onSuccessOk?.();
      setLastFeedback(res.message);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Cache operation failed.';
      setLastFeedback(msg);
      onNotify('error', msg);
    } finally {
      setMutatingAction(null);
      if (
        actionKey === 'backup' ||
        actionKey === 'restore' ||
        actionKey === 'forceRestore'
      ) {
        handleClearProgress();
      }
    }
  };

  const handleOpenFolder = async (
    target: 'cache' | 'backup',
    fn: () => Promise<CacheOperationSummary>
  ) => {
    setOpeningFolder(target);
    try {
      const res = await fn();
      setLastFeedback(res.message);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Failed to open folder.';
      setLastFeedback(msg);
      onNotify('error', msg);
    } finally {
      setOpeningFolder(null);
    }
  };

  const handleSetBackupFolder = async (
    targetPath: string | null,
    confirmAdminWarning = false
  ) => {
    setMutatingAction('backupPath');
    try {
      const res = await bridge.cache.setBackupFolder(
        targetPath,
        confirmAdminWarning
      );
      if (res.requiresConfirmation) {
        setConfirmState({
          kind: 'adminFolder',
          adminPath: targetPath ?? '',
          adminMessage: res.message,
        });
        return;
      }
      if (res.ok) backupPathDirtyRef.current = false;
      setLastFeedback(res.message);
      onNotify(res.ok ? 'info' : 'error', res.message);
      await refreshState();
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to update backup folder.'
      );
    } finally {
      setMutatingAction(null);
    }
  };

  const handlePickBackupFolder = async () => {
    try {
      const res = await bridge.cache.pickBackupFolder();
      if (!res.cancelled && res.path) {
        backupPathDirtyRef.current = true;
        setBackupFolderInput(res.path);
        await handleSetBackupFolder(res.path, false);
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to pick backup folder.'
      );
    }
  };

  const handleSavePolicy = async () => {
    await runCacheOp(
      'savePolicy',
      () =>
        bridge.cache.saveAdvanced({
          autoBackupAfterPreload: snapshot?.autoBackupAfterPreload ?? true,
          backupRestoreClearSafety: safetyMode,
          explorerCacheDeletionMethod: deletionMethod,
          explorerCloseFrequency: closeFrequency,
          cacheSizeFormat: sizeFormat,
          cacheUpdateIntervalMs: Math.max(50, Math.min(60000, refreshIntervalMs)),
          autoBackupIntervalMs:
            Math.max(1, Math.min(3600, autoBackupIntervalSec)) * 1000,
          autoRestoreIntervalMs:
            Math.max(1, Math.min(3600, autoRestoreIntervalSec)) * 1000,
        }),
      () => {
        policyDirtyRef.current = false;
      }
    );
  };

  const handleConfirmDialog = () => {
    if (!confirmState) return;
    const current = confirmState;
    setConfirmState(null);
    switch (current.kind) {
      case 'backupOverwrite':
        void runCacheOp('backup', () => bridge.cache.backup());
        break;
      case 'restore':
        void runCacheOp('restore', () => bridge.cache.restore(false));
        break;
      case 'forceRestore':
        void runCacheOp('forceRestore', () => bridge.cache.restore(true));
        break;
      case 'clearBackup':
        void runCacheOp('clearBackup', () => bridge.cache.clearBackup());
        break;
      case 'clearCache':
        void runCacheOp('clearCache', () => bridge.cache.clearCache());
        break;
      case 'resetDefaults':
        void runCacheOp(
          'resetDefaults',
          () => bridge.cache.resetAdvanced(resetScope),
          () => {
            backupPathDirtyRef.current = false;
            policyDirtyRef.current = false;
          }
        );
        break;
      case 'adminFolder':
        void handleSetBackupFolder(current.adminPath ?? '', true);
        break;
    }
  };

  const effectiveOrphanStatus =
    orphanStatusProp !== undefined
      ? orphanStatusProp
      : (telemetry.orphanStatus ?? localOrphanStatus);
  const isOrphanJobRunning =
    effectiveOrphanStatus?.state === 'analyzing' ||
    effectiveOrphanStatus?.state === 'cleaning' ||
    effectiveOrphanStatus?.state === 'indexing';
  const controlsLocked = mutatingAction !== null || isOrphanJobRunning;
  const hasBackupPath = Boolean(snapshot?.backupFolderPath?.trim());

  const saturatedBuckets = useMemo(
    () => (snapshot?.buckets ?? []).filter((b) => b.saturated),
    [snapshot]
  );
  const activeBuckets = useMemo(
    () => (snapshot?.buckets ?? []).filter((b) => b.sizeBytes > 0),
    [snapshot]
  );

  return {
    snapshot,
    progress,
    mutatingAction,
    openingFolder,
    lastFeedback,
    effectiveOrphanStatus,
    handleOrphanStatusUpdated,
    controlsLocked,
    hasBackupPath,
    saturatedBuckets,
    activeBuckets,
    backupFolderInput,
    setBackupFolderInput: (val: string) => {
      backupPathDirtyRef.current = true;
      setBackupFolderInput(val);
    },
    safetyMode,
    setSafetyMode: (val: BackupRestoreSafetyMode) => {
      policyDirtyRef.current = true;
      setSafetyMode(val);
    },
    deletionMethod,
    setDeletionMethod: (val: ExplorerDeletionMethod) => {
      policyDirtyRef.current = true;
      setDeletionMethod(val);
    },
    closeFrequency,
    setCloseFrequency: (val: ExplorerCloseFrequency) => {
      policyDirtyRef.current = true;
      setCloseFrequency(val);
    },
    sizeFormat,
    setSizeFormat: (val: CacheSizeFormat) => {
      policyDirtyRef.current = true;
      setSizeFormat(val);
    },
    refreshIntervalMs,
    setRefreshIntervalMs: (val: number) => {
      policyDirtyRef.current = true;
      setRefreshIntervalMs(val);
    },
    autoBackupIntervalSec,
    setAutoBackupIntervalSec: (val: number) => {
      policyDirtyRef.current = true;
      setAutoBackupIntervalSec(val);
    },
    autoRestoreIntervalSec,
    setAutoRestoreIntervalSec: (val: number) => {
      policyDirtyRef.current = true;
      setAutoRestoreIntervalSec(val);
    },
    resetScope,
    setResetScope,
    confirmState,
    setConfirmState,
    refreshState,
    runCacheOp,
    handleOpenFolder,
    handleSetBackupFolder,
    handlePickBackupFolder,
    handleSavePolicy,
    handleConfirmDialog,
  };
}
