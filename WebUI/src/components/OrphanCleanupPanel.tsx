import { useEffect, useRef, useState } from 'react';
import {
  AlertTriangle,
  HardDrive,
  ScanSearch,
  Sparkles,
  Square,
} from 'lucide-react';
import { bridge } from '../lib/bridge';
import { formatShortIso, type NotifyFn } from '../lib/format';
import type {
  OrphanCleanupMode,
  OrphanJobStartResult,
  OrphanJobStatusDto,
} from '../lib/types';
import { OrphanAnalysisSection } from './orphan/OrphanAnalysisSection';
import { OrphanScheduleCard } from './orphan/OrphanScheduleCard';
import { Button } from './ui/Button';
import { GlassPanel } from './ui/GlassPanel';
import { ConfirmDialog } from './ui/ModalDialog';
import { SegmentedControl } from './ui/SegmentedControl';
import { StatusPill } from './ui/StatusPill';
import { Switch } from './ui/Switch';

export interface OrphanCleanupPanelProps {
  status: OrphanJobStatusDto | null;
  onStatusUpdated?: (next: OrphanJobStatusDto) => void;
  onNotify: NotifyFn;
  disabled?: boolean;
}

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

export function OrphanCleanupPanel({
  status,
  onStatusUpdated,
  onNotify,
  disabled = false,
}: OrphanCleanupPanelProps) {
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
      const note = buildTerminalNotification(effectiveStatus);
      if (note && lastToastKeyRef.current !== note.key) {
        lastToastKeyRef.current = note.key;
        onNotifyRef.current(note.tone, note.message);
      }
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

  const emitCompletionIfImmediate = (next: OrphanJobStatusDto) => {
    prevJobStateRef.current = next.state;
    const note = buildTerminalNotification(next);
    if (note && lastToastKeyRef.current !== note.key) {
      lastToastKeyRef.current = note.key;
      onNotify(note.tone, note.message);
    }
  };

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
        emitCompletionIfImmediate(res.status);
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
        emitCompletionIfImmediate(res.status);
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

  return (
    <>
      <GlassPanel
        title="Orphan Cleanup &amp; Disconnected Drive Protection"
        subtitle="Detect stale thumbnail entries on online drives while strictly preserving cached thumbnails belonging to disconnected USB drives and offline network shares."
        actions={
          <div className="ds-row">
            <Button
              variant="secondary"
              size="sm"
              disabled={disabled || isJobRunning}
              onClick={() =>
                void startJob(
                  () => bridge.cache.startCatalogIndex(),
                  'Drive cataloging failed.'
                )
              }
            >
              <HardDrive size={14} strokeWidth={2} aria-hidden="true" />
              <span>Catalog Connected Drives</span>
            </Button>
            <Button
              variant="secondary"
              size="sm"
              disabled={disabled || isJobRunning}
              onClick={() =>
                void startJob(
                  () => bridge.cache.startOrphanAnalysis(),
                  'Orphan analysis failed.'
                )
              }
            >
              <ScanSearch size={14} strokeWidth={2} aria-hidden="true" />
              <span>Analyze Orphans</span>
            </Button>
          </div>
        }
      >
        <div className="ds-stack-md">
          <div className="ds-row-between">
            <p className="ds-hint">
              {catalogStats
                ? `Catalog: ${catalogStats.totalEntries.toLocaleString('en-US')} indexed items across ${catalogStats.volumeCount} volume(s) (${catalogStats.pinnedVolumeCount} pinned) • DB ${catalogStats.databaseSizeFormatted} • Last indexed: ${formatShortIso(catalogStats.lastIndexedIso)}`
                : 'Catalog connected drives once so WinThumbsPreloader can verify which thumbnails belong to offline external or network volumes.'}
            </p>
            <StatusPill
              tone={
                analysis && analysis.protectedOfflineCount > 0 ? 'ok' : 'active'
              }
            >
              Fail-Closed Protection Active
            </StatusPill>
          </div>

          {isJobRunning && effectiveStatus && (
            <div className="ds-card ds-stack-sm" aria-live="polite">
              <div className="ds-row-between">
                <div className="ds-stack-sm" style={{ flex: 1, minWidth: 0, gap: 2 }}>
                  <span className="ds-label">{effectiveStatus.phase}</span>
                </div>
                <div className="ds-row">
                  <span className="ds-mono ds-hint">{effectiveStatus.percent}%</span>
                  <Button
                    variant="danger"
                    size="sm"
                    disabled={isCanceling}
                    onClick={() => void handleCancelJob()}
                  >
                    <Square size={13} strokeWidth={2} aria-hidden="true" />
                    <span>{isCanceling ? 'Canceling...' : 'Cancel'}</span>
                  </Button>
                </div>
              </div>
              <progress
                className="ds-progress"
                max={100}
                value={effectiveStatus.percent}
                aria-label={effectiveStatus.phase || 'Orphan cleanup progress'}
              />
            </div>
          )}

          <OrphanAnalysisSection
            analysis={analysis}
            disabled={disabled}
            isJobRunning={isJobRunning}
            pinningId={pinningId}
            onTogglePin={(volumeId, pinned) =>
              void handleTogglePin(volumeId, pinned)
            }
          />

          <hr className="ds-divider" />

          <div className="ds-stack-sm">
            <div className="ds-row-between">
              <span className="ds-label">Cleanup Mode</span>
              <SegmentedControl<OrphanCleanupMode>
                ariaLabel="Orphan cleanup mode"
                disabled={disabled || isJobRunning}
                value={cleanupMode}
                onChange={setCleanupMode}
                options={[
                  { value: 'compact', label: 'Compact (Shrink Files)' },
                  { value: 'logicalOnly', label: 'Logical Only (Keep Sizes)' },
                ]}
              />
            </div>

            <Switch
              label="Sync backup after cleanup"
              hint="Updates your backup snapshot right after compaction so Auto Restore never brings deleted orphans back."
              checked={syncBackup}
              disabled={disabled || isJobRunning}
              onChange={setSyncBackup}
            />

            <Switch
              label="Include unattributed legacy entries (untracked in catalog)"
              hint="Unchecked by default (fail-closed). Only enable if every external USB and network drive has already been connected and cataloged."
              checked={includeLegacy}
              disabled={disabled || isJobRunning}
              onChange={setIncludeLegacy}
            />

            {includeLegacy && (
              <div className="ds-alert ds-alert-warning" role="alert">
                <AlertTriangle size={16} strokeWidth={2} aria-hidden="true" />
                <div className="ds-alert-body">
                  <strong>Offline-drive warning:</strong> Unattributed legacy entries
                  have no recorded volume identity yet and could include thumbnails for
                  external USB drives or NAS shares that were disconnected before
                  cataloging.
                </div>
              </div>
            )}

            <div className="ds-row-between">
              <div className="ds-hint">
                {lastClean
                  ? lastClean.ok
                    ? lastClean.message
                    : lastClean.failureReason ||
                      lastClean.message ||
                      'Orphan cleanup failed.'
                  : hasValidAnalysis
                    ? `Ready to ${cleanupMode === 'compact' ? 'compact' : 'logically evict'} ${removableTargetCount.toLocaleString('en-US')} target entries (${reclaimableTargetFormatted} estimated savings).`
                    : `Ready to analyze and ${cleanupMode === 'compact' ? 'compact' : 'logically evict'} confirmed orphaned entries safely.`}
              </div>
              <Button
                variant={includeLegacy ? 'danger' : 'primary'}
                disabled={disabled || isJobRunning}
                onClick={() => setConfirmCleanOpen(true)}
              >
                <Sparkles size={14} strokeWidth={2} aria-hidden="true" />
                <span>Clean Orphaned Thumbnails</span>
              </Button>
            </div>
          </div>

          <hr className="ds-divider" />

          <OrphanScheduleCard onNotify={onNotify} />
        </div>
      </GlassPanel>

      <ConfirmDialog
        open={confirmCleanOpen}
        title={
          includeLegacy
            ? 'Clean orphans AND unattributed legacy thumbnails?'
            : 'Clean confirmed orphaned thumbnails?'
        }
        description={
          !hasValidAnalysis || !analysis
            ? cleanupMode === 'compact'
              ? `WinThumbsPreloader will run a live safety analysis, stop Windows Explorer briefly, and swap compacted thumbcache_*.db files while strictly preserving disconnected USB and offline network drives.${includeLegacy ? ' WARNING: Unattributed legacy entries will also be removed.' : ''}`
              : `WinThumbsPreloader will run a live safety analysis and logically evict confirmed orphans inside thumbcache_idx.db while strictly preserving disconnected USB and offline network drives.`
            : cleanupMode === 'compact'
              ? `WinThumbsPreloader will stop Windows Explorer briefly to swap compacted thumbcache_*.db files, removing ${removableTargetCount.toLocaleString('en-US')} orphan/target entries (~${reclaimableTargetFormatted} reclaimable). ${analysis.protectedOfflineCount} protected entries on offline/pinned drives will stay untouched.${includeLegacy ? ' WARNING: Unattributed legacy entries will also be removed.' : ''}`
              : `WinThumbsPreloader will logically evict ${removableTargetCount.toLocaleString('en-US')} entries inside thumbcache_idx.db while keeping existing file sizes intact. ${analysis.protectedOfflineCount} protected entries on offline/pinned drives will stay untouched.`
        }
        confirmLabel="Run Cleanup"
        destructive
        onConfirm={() => void handleCleanConfirmed()}
        onCancel={() => setConfirmCleanOpen(false)}
      />
    </>
  );
}
