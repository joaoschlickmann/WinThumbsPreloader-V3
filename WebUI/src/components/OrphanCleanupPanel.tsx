import { useEffect, useId, useRef, useState } from 'react';
import {
  AlertTriangle,
  CalendarClock,
  HardDrive,
  Pin,
  PinOff,
  ScanSearch,
  ShieldCheck,
  Sparkles,
  Square,
} from 'lucide-react';
import { bridge } from '../lib/bridge';
import type {
  OrphanCleanupMode,
  OrphanJobStatusDto,
  OrphanScheduleState,
} from '../lib/types';
import { Button } from './ui/Button';
import { DraftNumberInput } from './ui/DraftNumberInput';
import { GlassPanel } from './ui/GlassPanel';
import { ConfirmDialog } from './ui/ModalDialog';
import { SegmentedControl } from './ui/SegmentedControl';
import { StatusPill } from './ui/StatusPill';
import { Switch } from './ui/Switch';

export interface OrphanCleanupPanelProps {
  status: OrphanJobStatusDto | null;
  onStatusUpdated?: (next: OrphanJobStatusDto) => void;
  onNotify: (tone: 'info' | 'warning' | 'error', message: string) => void;
  disabled?: boolean;
}

function formatShortIso(iso: string | null | undefined): string {
  if (!iso) return 'Never';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return 'Never';
  return d.toLocaleString('en-US', { dateStyle: 'medium', timeStyle: 'short' });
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

  const [schedule, setSchedule] = useState<OrphanScheduleState | null>(null);
  const [schedEnabled, setSchedEnabled] = useState(false);
  const [schedFreq, setSchedFreq] = useState<'Day' | 'Week' | 'Month'>('Week');
  const [schedHour, setSchedHour] = useState(3);
  const [schedMinute, setSchedMinute] = useState(0);
  const [schedDayOfWeek, setSchedDayOfWeek] = useState(0);
  const [schedDayOfMonth, setSchedDayOfMonth] = useState(1);
  const [schedOnIdle, setSchedOnIdle] = useState(true);
  const [schedOnAcPower, setSchedOnAcPower] = useState(true);
  const [schedMode, setSchedMode] = useState<'Compact' | 'LogicalOnly'>('Compact');
  const [schedSyncBackup, setSchedSyncBackup] = useState(true);
  const [schedBusy, setSchedBusy] = useState(false);

  const scheduleDirtyRef = useRef(false);
  const prevJobStateRef = useRef<string>(status?.state ?? 'idle');
  const lastToastKeyRef = useRef<string | null>(null);
  const onStatusUpdatedRef = useRef(onStatusUpdated);
  onStatusUpdatedRef.current = onStatusUpdated;
  const onNotifyRef = useRef(onNotify);
  onNotifyRef.current = onNotify;

  const schedFreqId = useId();
  const schedModeId = useId();
  const schedHourId = useId();
  const schedMinId = useId();
  const schedDowId = useId();
  const schedDomId = useId();

  useEffect(() => {
    if (!status) return;
    setLocalStatus(status);
  }, [status]);

  useEffect(() => {
    let active = true;

    if (!status) {
      void bridge.cache
        .getOrphanStatus()
        .then((next) => {
          if (!active) return;
          setLocalStatus(next);
          prevJobStateRef.current = next.state;
          onStatusUpdatedRef.current?.(next);
        })
        .catch(() => {});
    }

    void bridge.cache
      .getOrphanSchedule()
      .then((s) => {
        if (!active || !s) return;
        setSchedule(s);
        if (!scheduleDirtyRef.current) {
          setSchedEnabled(s.enabled);
          setSchedFreq(
            s.frequency === 'Day' || s.frequency === 'Month' ? s.frequency : 'Week'
          );
          setSchedHour(s.hour);
          setSchedMinute(s.minute);
          setSchedDayOfWeek(s.dayOfWeek);
          setSchedDayOfMonth(s.dayOfMonth);
          setSchedOnIdle(s.onIdle);
          setSchedOnAcPower(s.onlyOnAcPower);
          setSchedMode(s.cleanupMode === 'LogicalOnly' ? 'LogicalOnly' : 'Compact');
          setSchedSyncBackup(s.syncBackupAfterClean);
        }
      })
      .catch(() => {});

    return () => {
      active = false;
    };
    // Run once on mount so periodic 250ms cache:telemetry renders never wipe unsaved schedule edits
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

  const handleAnalyze = async () => {
    try {
      const res = await bridge.cache.startOrphanAnalysis();
      updateStatus(res.status);
      if (!res.started) {
        onNotify(
          'warning',
          res.status.message || 'Another cache or orphan maintenance job is already running.'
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
      onNotify('error', err instanceof Error ? err.message : 'Orphan analysis failed.');
    }
  };

  const handleCatalogDrives = async () => {
    try {
      const res = await bridge.cache.startCatalogIndex();
      updateStatus(res.status);
      if (!res.started) {
        onNotify(
          'warning',
          res.status.message || 'Another cache or orphan maintenance job is already running.'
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
      onNotify('error', err instanceof Error ? err.message : 'Drive cataloging failed.');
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
    try {
      const res = await bridge.cache.startOrphanCleanup({
        mode: cleanupMode,
        includeUnattributedLegacy: includeLegacy,
        syncBackupAfterClean: syncBackup,
      });
      updateStatus(res.status);
      if (!res.started) {
        onNotify(
          'warning',
          res.status.message || 'Another cache or orphan maintenance job is already running.'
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
      onNotify('error', err instanceof Error ? err.message : 'Orphan cleanup failed.');
    }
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
      onNotify('error', err instanceof Error ? err.message : 'Failed to update pin state.');
    } finally {
      setPinningId(null);
    }
  };

  const handleSaveSchedule = async () => {
    setSchedBusy(true);
    try {
      const res = await bridge.cache.setOrphanSchedule({
        enabled: schedEnabled,
        frequency: schedFreq,
        hour: schedHour,
        minute: schedMinute,
        dayOfWeek: schedDayOfWeek,
        dayOfMonth: schedDayOfMonth,
        onIdle: schedOnIdle,
        onlyOnAcPower: schedOnAcPower,
        cleanupMode: schedMode,
        syncBackupAfterClean: schedSyncBackup,
      });
      setSchedule(res.state);
      if (res.ok) {
        scheduleDirtyRef.current = false;
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify('error', err instanceof Error ? err.message : 'Failed to save orphan schedule.');
    } finally {
      setSchedBusy(false);
    }
  };

  const handleDeleteSchedule = async () => {
    setSchedBusy(true);
    try {
      const res = await bridge.cache.deleteOrphanSchedule();
      setSchedule(res.state);
      if (res.ok) {
        setSchedEnabled(false);
        scheduleDirtyRef.current = false;
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify('error', err instanceof Error ? err.message : 'Failed to remove orphan schedule.');
    } finally {
      setSchedBusy(false);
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
              onClick={() => void handleCatalogDrives()}
            >
              <HardDrive size={14} strokeWidth={2} aria-hidden="true" />
              <span>Catalog Connected Drives</span>
            </Button>
            <Button
              variant="secondary"
              size="sm"
              disabled={disabled || isJobRunning}
              onClick={() => void handleAnalyze()}
            >
              <ScanSearch size={14} strokeWidth={2} aria-hidden="true" />
              <span>Analyze Orphans</span>
            </Button>
          </div>
        }
      >
        <div className="ds-stack-md">
          <div className="ds-row-between">
            <p className="ds-hint" style={{ margin: 0 }}>
              {catalogStats
                ? `Catalog: ${catalogStats.totalEntries.toLocaleString('en-US')} indexed items across ${catalogStats.volumeCount} volume(s) (${catalogStats.pinnedVolumeCount} pinned) • DB ${catalogStats.databaseSizeFormatted} • Last indexed: ${formatShortIso(catalogStats.lastIndexedIso)}`
                : 'Catalog connected drives once so WinThumbsPreloader can verify which thumbnails belong to offline external or network volumes.'}
            </p>
            <StatusPill
              tone={
                analysis && analysis.protectedOfflineCount > 0
                  ? 'ok'
                  : 'active'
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

          {analysis && !analysis.valid && (
            <div className="ds-alert" role="alert">
              <div className="ds-alert-body">
                <AlertTriangle size={16} strokeWidth={2} aria-hidden="true" />
                <span>
                  <strong>Orphan analysis failed:</strong>{' '}
                  {analysis.failureReason ||
                    'Unable to inspect thumbnail cache safely.'}
                </span>
              </div>
            </div>
          )}

          {analysis && analysis.valid && (
            <>
              <div className="ds-grid-2">
                <div className="ds-card">
                  <div className="ds-row-between">
                    <span className="ds-label">Alive (Verified Online)</span>
                    <StatusPill tone="ok">Keep</StatusPill>
                  </div>
                  <div className="ds-metric-value">
                    {analysis.aliveCount.toLocaleString('en-US')}
                  </div>
                  <p className="ds-hint">{analysis.aliveFormatted} still present</p>
                </div>

                <div className="ds-card">
                  <div className="ds-row-between">
                    <span className="ds-label">Protected (Offline / Pinned)</span>
                    <StatusPill tone="warning">Protected</StatusPill>
                  </div>
                  <div className="ds-metric-value">
                    {analysis.protectedOfflineCount.toLocaleString('en-US')}
                  </div>
                  <p className="ds-hint">
                    {analysis.protectedOfflineFormatted} preserved from disconnected drives
                  </p>
                </div>

                <div className="ds-card">
                  <div className="ds-row-between">
                    <span className="ds-label">Confirmed Orphans + Slack</span>
                    <StatusPill tone="active">Safe Reclaim</StatusPill>
                  </div>
                  <div className="ds-metric-value">
                    {analysis.defaultReclaimableFormatted}
                  </div>
                  <p className="ds-hint">
                    {analysis.confirmedOrphanCount.toLocaleString('en-US')} deleted/stale ({analysis.confirmedOrphanFormatted}) + {analysis.internalSlackFormatted} internal slack
                  </p>
                </div>

                <div className="ds-card">
                  <div className="ds-row-between">
                    <span className="ds-label">Unattributed / Legacy</span>
                    <StatusPill tone="neutral">Opt-In Only</StatusPill>
                  </div>
                  <div className="ds-metric-value">
                    {analysis.unattributedLegacyCount.toLocaleString('en-US')}
                  </div>
                  <p className="ds-hint">
                    {analysis.unattributedLegacyFormatted} not yet in catalog (unchecked by default)
                  </p>
                </div>
              </div>

              {analysis.volumes.length > 0 && (
                <div className="ds-stack-sm">
                  <h3 className="ds-label" style={{ margin: 0 }}>
                    Tracked Volumes &amp; Offline Guards
                  </h3>
                  <div className="ds-list">
                    {analysis.volumes.map((vol) => {
                      const isOfflineOrFailClosed =
                        vol.status !== 'Online' || vol.promotedFailClosed;
                      const badgeTone = vol.isPinned || isOfflineOrFailClosed ? 'warning' : 'ok';
                      const badgeLabel = vol.isPinned
                        ? 'Pinned Protected'
                        : isOfflineOrFailClosed
                          ? 'Offline Protected'
                          : 'Online Verified';

                      return (
                        <div key={vol.volumeId} className="ds-resource-item">
                          <div className="ds-resource-lead">
                            <span className="ds-resource-avatar" aria-hidden="true">
                              <ShieldCheck size={16} strokeWidth={2} />
                            </span>
                            <div style={{ minWidth: 0 }}>
                              <div className="ds-resource-name">{vol.displayName}</div>
                              <div className="ds-resource-sub">
                                {vol.kind} • {vol.catalogedEntriesCount.toLocaleString('en-US')} indexed • {vol.protectedSlotsCount.toLocaleString('en-US')} protected • {vol.orphanSlotsCount.toLocaleString('en-US')} orphans
                                {vol.protectionReason ? ` • ${vol.protectionReason}` : ''}
                              </div>
                            </div>
                          </div>
                          <div className="ds-resource-actions">
                            <StatusPill tone={badgeTone}>{badgeLabel}</StatusPill>
                            <Button
                              variant="ghost"
                              size="sm"
                              disabled={disabled || isJobRunning || pinningId === vol.volumeId}
                              aria-label={
                                vol.isPinned
                                  ? `Unpin ${vol.displayName}`
                                  : `Pin ${vol.displayName} as protected`
                              }
                              onClick={() =>
                                void handleTogglePin(vol.volumeId, !vol.isPinned)
                              }
                            >
                              {vol.isPinned ? (
                                <>
                                  <PinOff size={13} strokeWidth={2} aria-hidden="true" />
                                  <span>Unpin</span>
                                </>
                              ) : (
                                <>
                                  <Pin size={13} strokeWidth={2} aria-hidden="true" />
                                  <span>Pin</span>
                                </>
                              )}
                            </Button>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </div>
              )}

              {analysis.offlineHints.length > 0 && (
                <div className="ds-alert ds-alert-warning" role="status">
                  <AlertTriangle size={16} strokeWidth={2} aria-hidden="true" />
                  <div className="ds-alert-body">
                    <strong>Offline targets detected:</strong>{' '}
                    {analysis.offlineHints.map((h) => h.displayName).join(', ')}. Leave
                    unattributed legacy cleanup unchecked while offline targets exist.
                  </div>
                </div>
              )}

              {analysis.buckets.filter((b) => b.fileBytes > 0).length > 0 && (
                <div className="ds-stack-sm">
                  <h3 className="ds-label" style={{ margin: 0 }}>
                    Per-Bucket Reclaimable Space
                  </h3>
                  <div className="ds-bucket-grid">
                    {analysis.buckets
                      .filter((b) => b.fileBytes > 0)
                      .map((b) => (
                        <div key={b.bucket} className="ds-bucket-item">
                          <span className="ds-label">thumbcache_{b.bucket}.db</span>
                          <span className="ds-mono">
                            {b.defaultReclaimableFormatted} / {b.fileFormatted}
                          </span>
                        </div>
                      ))}
                  </div>
                </div>
              )}
            </>
          )}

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

          <div className="ds-card ds-stack-sm">
            <div className="ds-row-between">
              <div className="ds-row">
                <CalendarClock size={16} strokeWidth={2} aria-hidden="true" />
                <h3 className="ds-section-title" style={{ margin: 0 }}>
                  Scheduled Orphan Cleanup
                </h3>
              </div>
              <StatusPill tone={schedule?.taskExists && schedule.enabled ? 'ok' : 'neutral'}>
                {schedule?.taskExists
                  ? schedule.enabled
                    ? `Enabled (${schedule.nextRunTimeText})`
                    : 'Disabled'
                  : 'Not Scheduled'}
              </StatusPill>
            </div>
            <p className="ds-hint" style={{ margin: 0 }}>
              Scheduled runs are strictly fail-closed (-clean-orphans -s): disconnected
              removable drives, offline network shares, and unattributed legacy entries
              are never deleted automatically.
            </p>

            <Switch
              label="Enable scheduled orphan cleanup"
              hint="Creates Windows Task Scheduler task WinThumbsPreloaderOrphanCleanup."
              checked={schedEnabled}
              disabled={schedBusy}
              onChange={(next) => {
                scheduleDirtyRef.current = true;
                setSchedEnabled(next);
              }}
            />

            <div className="ds-grid-2">
              <div className="ds-field">
                <label htmlFor={schedFreqId} className="ds-label">
                  Frequency
                </label>
                <select
                  id={schedFreqId}
                  className="ds-select"
                  value={schedFreq}
                  disabled={schedBusy}
                  onChange={(e) => {
                    scheduleDirtyRef.current = true;
                    setSchedFreq(e.target.value as 'Day' | 'Week' | 'Month');
                  }}
                >
                  <option value="Day">Daily</option>
                  <option value="Week">Weekly</option>
                  <option value="Month">Monthly</option>
                </select>
              </div>

              <div className="ds-field">
                <label htmlFor={schedModeId} className="ds-label">
                  Scheduled Mode
                </label>
                <select
                  id={schedModeId}
                  className="ds-select"
                  value={schedMode}
                  disabled={schedBusy}
                  onChange={(e) => {
                    scheduleDirtyRef.current = true;
                    setSchedMode(e.target.value as 'Compact' | 'LogicalOnly');
                  }}
                >
                  <option value="Compact">Compact (Shrink Files)</option>
                  <option value="LogicalOnly">Logical Only (No File Shrink)</option>
                </select>
              </div>

              <div className="ds-field">
                <span className="ds-label">Run Time (24h)</span>
                <div className="ds-row">
                  <div className="ds-field" style={{ flex: 1 }}>
                    <label htmlFor={schedHourId} className="ds-hint">
                      Hour
                    </label>
                    <DraftNumberInput
                      id={schedHourId}
                      className="ds-input"
                      disabled={schedBusy}
                      value={schedHour}
                      min={0}
                      max={23}
                      onCommit={(next) => {
                        scheduleDirtyRef.current = true;
                        setSchedHour(next);
                      }}
                    />
                  </div>
                  <div className="ds-field" style={{ flex: 1 }}>
                    <label htmlFor={schedMinId} className="ds-hint">
                      Minute
                    </label>
                    <DraftNumberInput
                      id={schedMinId}
                      className="ds-input"
                      disabled={schedBusy}
                      value={schedMinute}
                      min={0}
                      max={59}
                      onCommit={(next) => {
                        scheduleDirtyRef.current = true;
                        setSchedMinute(next);
                      }}
                    />
                  </div>
                </div>
              </div>

              {schedFreq === 'Week' && (
                <div className="ds-field">
                  <label htmlFor={schedDowId} className="ds-label">
                    Day of Week
                  </label>
                  <select
                    id={schedDowId}
                    className="ds-select"
                    value={schedDayOfWeek}
                    disabled={schedBusy}
                    onChange={(e) => {
                      scheduleDirtyRef.current = true;
                      setSchedDayOfWeek(Number(e.target.value));
                    }}
                  >
                    <option value={0}>Sunday</option>
                    <option value={1}>Monday</option>
                    <option value={2}>Tuesday</option>
                    <option value={3}>Wednesday</option>
                    <option value={4}>Thursday</option>
                    <option value={5}>Friday</option>
                    <option value={6}>Saturday</option>
                  </select>
                </div>
              )}

              {schedFreq === 'Month' && (
                <div className="ds-field">
                  <label htmlFor={schedDomId} className="ds-label">
                    Day of Month
                  </label>
                  <DraftNumberInput
                    id={schedDomId}
                    className="ds-input"
                    disabled={schedBusy}
                    value={schedDayOfMonth}
                    min={1}
                    max={28}
                    onCommit={(next) => {
                      scheduleDirtyRef.current = true;
                      setSchedDayOfMonth(next);
                    }}
                  />
                </div>
              )}
            </div>

            <Switch
              label="Run only when computer is idle"
              checked={schedOnIdle}
              disabled={schedBusy}
              onChange={(next) => {
                scheduleDirtyRef.current = true;
                setSchedOnIdle(next);
              }}
            />
            <Switch
              label="Only start scheduled cleanup on AC power"
              checked={schedOnAcPower}
              disabled={schedBusy}
              onChange={(next) => {
                scheduleDirtyRef.current = true;
                setSchedOnAcPower(next);
              }}
            />
            <Switch
              label="Sync backup snapshot during scheduled cleanup"
              checked={schedSyncBackup}
              disabled={schedBusy}
              onChange={(next) => {
                scheduleDirtyRef.current = true;
                setSchedSyncBackup(next);
              }}
            />

            <div className="ds-row">
              <Button
                variant="secondary"
                size="sm"
                loading={schedBusy}
                onClick={() => void handleSaveSchedule()}
              >
                <span>Save Orphan Schedule</span>
              </Button>
              {schedule?.taskExists && (
                <Button
                  variant="ghost"
                  size="sm"
                  disabled={schedBusy}
                  onClick={() => void handleDeleteSchedule()}
                >
                  <span>Delete Orphan Schedule</span>
                </Button>
              )}
            </div>
          </div>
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
