import { useEffect, useRef, useState } from 'react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type {
  OrphanCleanupMode,
  OrphanJobStartResult,
  OrphanJobStatusDto,
} from '../lib/types';

function buildTerminalNotification(
  next: OrphanJobStatusDto
): { key: string; tone: 'info' | 'warning' | 'error'; message: string } | null {
  if (next.state === 'canceled') {
    const msg = next.message || 'Orphan maintenance job canceled.';
    return { key: `canceled|${next.jobKind}|${msg}`, tone: 'warning', message: msg };
  }

  if (next.state === 'failed') {
    const errMsg =
      next.lastCleanResult?.failureReason ||
      next.lastCatalogResult?.failureReason ||
      next.lastAnalysis?.failureReason ||
      next.message ||
      'Orphan maintenance job failed.';
    return { key: `failed|${next.jobKind}|${errMsg}`, tone: 'error', message: errMsg };
  }

  if (next.state === 'completed') {
    if (next.jobKind === 'analyze' && next.lastAnalysis?.valid) {
      const msg = `Analysis finished: ${next.lastAnalysis.confirmedOrphanCount} confirmed orphans, ${next.lastAnalysis.protectedOfflineCount} protected offline entries.`;
      return {
        key: `completed|analyze|${next.lastAnalysis.analyzedAtIso ?? ''}|${msg}`,
        tone: 'info',
        message: msg,
      };
    }

    if (next.jobKind === 'clean' && next.lastCleanResult) {
      const clean = next.lastCleanResult;
      const msg = clean.ok
        ? clean.message
        : clean.failureReason || clean.message || 'Orphan cleanup failed.';
      return {
        key: `completed|clean|${clean.removedEntriesCount}|${msg}`,
        tone: clean.ok ? 'info' : 'error',
        message: msg,
      };
    }

    const msg = next.message || 'Orphan maintenance operation completed.';
    return { key: `completed|${next.jobKind}|${msg}`, tone: 'info', message: msg };
  }

  return null;
}

export interface UseOrphanCleanupStateOptions {
  status: OrphanJobStatusDto | null;
  onStatusUpdated?: (next: OrphanJobStatusDto) => void;
  onNotify: NotifyFn;
}

export function useOrphanCleanupState({
  status,
  onStatusUpdated,
  onNotify,
}: UseOrphanCleanupStateOptions) {
  const [localStatus, setLocalStatus] = useState<OrphanJobStatusDto | null>(status);
  const [cleanupMode, setCleanupMode] = useState<OrphanCleanupMode>('compact');
  const [includeLegacy, setIncludeLegacy] = useState(false);
  const [syncBackup, setSyncBackup] = useState(true);
  const [confirmCleanOpen, setConfirmCleanOpen] = useState(false);
  const [pinningId, setPinningId] = useState<string | null>(null);
  const [cancelRequested, setCancelRequested] = useState(false);

  const prevJobStateRef = useRef<string>(status?.state ?? 'idle');
  const lastToastKeyRef = useRef<string | null>(null);
  const onStatusUpdatedRef = useRef(onStatusUpdated);
  onStatusUpdatedRef.current = onStatusUpdated;
  const onNotifyRef = useRef(onNotify);
  onNotifyRef.current = onNotify;

  const notifyTerminalOnce = (next: OrphanJobStatusDto) => {
    const note = buildTerminalNotification(next);
    if (note && lastToastKeyRef.current !== note.key) {
      lastToastKeyRef.current = note.key;
      onNotifyRef.current(note.tone, note.message);
    }
  };

  useEffect(() => {
    if (status) {
      setLocalStatus(status);
    }
  }, [status]);

  useEffect(() => {
    if (status) return;
    let active = true;
    void bridge.cache
      .getOrphanStatus()
      .then((next) => {
        if (!active) return;
        setLocalStatus(next);
        prevJobStateRef.current = next.state;
        onStatusUpdatedRef.current?.(next);
      })
      .catch(() => {});
    return () => {
      active = false;
    };
    // Run once on mount when parent does not provide status
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  const effectiveStatus = status ?? localStatus;

  useEffect(() => {
    if (!effectiveStatus) return;
    const prev = prevJobStateRef.current;
    const curr = effectiveStatus.state;
    prevJobStateRef.current = curr;

    const wasActive =
      prev === 'analyzing' || prev === 'cleaning' || prev === 'indexing';
    const isTerminal =
      curr === 'completed' || curr === 'failed' || curr === 'canceled';

    if (wasActive && isTerminal) {
      notifyTerminalOnce(effectiveStatus);
    }
  }, [effectiveStatus]);

  const isJobRunning =
    effectiveStatus?.state === 'analyzing' ||
    effectiveStatus?.state === 'cleaning' ||
    effectiveStatus?.state === 'indexing';
  const isCanceling = Boolean(effectiveStatus?.canceling) || cancelRequested;

  useEffect(() => {
    if (!isJobRunning) {
      setCancelRequested(false);
    }
  }, [isJobRunning]);

  const analysis = effectiveStatus?.lastAnalysis ?? null;
  const catalogStats = effectiveStatus?.catalogStats ?? null;
  const lastClean = effectiveStatus?.lastCleanResult ?? null;

  const updateStatus = (next: OrphanJobStatusDto) => {
    setLocalStatus(next);
    onStatusUpdated?.(next);
  };

  const startJob = async (
    invokeJob: () => Promise<OrphanJobStartResult>,
    fallbackError: string
  ) => {
    try {
      const res = await invokeJob();
      updateStatus(res.status);
      if (!res.started) {
        onNotify(
          'warning',
          res.status.message ||
            'Another cache or orphan maintenance job is already running.'
        );
        return;
      }
      if (
        res.status.state === 'completed' ||
        res.status.state === 'failed' ||
        res.status.state === 'canceled'
      ) {
        prevJobStateRef.current = res.status.state;
        notifyTerminalOnce(res.status);
      }
    } catch (err) {
      onNotify('error', err instanceof Error ? err.message : fallbackError);
    }
  };

  const handleCancelJob = async () => {
    setCancelRequested(true);
    try {
      const res = await bridge.cache.cancelOrphanJob();
      updateStatus(res.status);
      if (res.status.state === 'canceled') {
        setCancelRequested(false);
        prevJobStateRef.current = res.status.state;
        notifyTerminalOnce(res.status);
      }
    } catch (err) {
      setCancelRequested(false);
      onNotify('error', err instanceof Error ? err.message : 'Failed to cancel job.');
    }
  };

  const handleCleanConfirmed = async () => {
    setConfirmCleanOpen(false);
    await startJob(
      () =>
        bridge.cache.startOrphanCleanup({
          mode: cleanupMode,
          includeUnattributedLegacy: includeLegacy,
          syncBackupAfterClean: syncBackup,
        }),
      'Orphan cleanup failed.'
    );
  };

  const handleTogglePin = async (volumeId: string, pinned: boolean) => {
    setPinningId(volumeId);
    try {
      const res = await bridge.cache.setVolumePinned(volumeId, pinned);
      if (res.status) {
        updateStatus(res.status);
      }
      if (!res.ok) {
        onNotify(
          'error',
          pinned
            ? 'Failed to pin volume as always protected.'
            : 'Failed to unpin volume.'
        );
        return;
      }
      onNotify(
        'info',
        pinned ? 'Volume pinned as always protected.' : 'Volume unpinned.'
      );
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to update pin state.'
      );
    } finally {
      setPinningId(null);
    }
  };

  const hasValidAnalysis = Boolean(analysis && analysis.valid);
  const reclaimableTargetFormatted =
    hasValidAnalysis && analysis
      ? includeLegacy
        ? analysis.withLegacyReclaimableFormatted
        : analysis.defaultReclaimableFormatted
      : '0.00 MB';

  const removableTargetCount =
    hasValidAnalysis && analysis
      ? analysis.confirmedOrphanCount +
        (includeLegacy ? analysis.unattributedLegacyCount : 0)
      : 0;

  return {
    effectiveStatus,
    cleanupMode,
    setCleanupMode,
    includeLegacy,
    setIncludeLegacy,
    syncBackup,
    setSyncBackup,
    confirmCleanOpen,
    setConfirmCleanOpen,
    pinningId,
    isJobRunning,
    isCanceling,
    analysis,
    catalogStats,
    lastClean,
    hasValidAnalysis,
    reclaimableTargetFormatted,
    removableTargetCount,
    handleCatalogIndex: () =>
      startJob(() => bridge.cache.startCatalogIndex(), 'Drive cataloging failed.'),
    handleAnalyzeOrphans: () =>
      startJob(() => bridge.cache.startOrphanAnalysis(), 'Orphan analysis failed.'),
    handleCancelJob,
    handleCleanConfirmed,
    handleTogglePin,
  };
}
