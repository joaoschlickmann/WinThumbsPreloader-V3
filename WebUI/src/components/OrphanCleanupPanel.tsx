import {
  AlertTriangle,
  HardDrive,
  ScanSearch,
  Sparkles,
  Square,
} from 'lucide-react';
import { useOrphanCleanupState } from '../hooks/useOrphanCleanupState';
import { formatShortIso, type NotifyFn } from '../lib/format';
import type { OrphanCleanupMode, OrphanJobStatusDto } from '../lib/types';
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

export function OrphanCleanupPanel({
  status,
  onStatusUpdated,
  onNotify,
  disabled = false,
}: OrphanCleanupPanelProps) {
  const {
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
    handleCatalogIndex,
    handleAnalyzeOrphans,
    handleCancelJob,
    handleCleanConfirmed,
    handleTogglePin,
  } = useOrphanCleanupState({ status, onStatusUpdated, onNotify });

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
              onClick={() => void handleCatalogIndex()}
            >
              <HardDrive size={14} strokeWidth={2} aria-hidden="true" />
              <span>Catalog Connected Drives</span>
            </Button>
            <Button
              variant="secondary"
              size="sm"
              disabled={disabled || isJobRunning}
              onClick={() => void handleAnalyzeOrphans()}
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
