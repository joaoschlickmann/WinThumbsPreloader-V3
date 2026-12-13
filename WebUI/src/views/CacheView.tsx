import {
  AlertTriangle,
  Archive,
  Database,
  FolderOpen,
  RefreshCw,
  RotateCcw,
} from 'lucide-react';
import {
  useCacheState,
  type CacheConfirmKind,
} from '../hooks/useCacheState';
import { bridge } from '../lib/bridge';
import {
  formatBucketSizeMb,
  formatShortIso,
  getFolderStatusTone,
  type NotifyFn,
} from '../lib/format';
import type {
  CacheProgressEvent,
  CacheSnapshot,
  ExplorerDeletionMethod,
  OrphanJobStatusDto,
} from '../lib/types';
import { OrphanCleanupPanel } from '../components/OrphanCleanupPanel';
import {
  CacheDangerZone,
  type CacheResetScope,
} from '../components/cache/CacheDangerZone';
import { CachePolicyPanel } from '../components/cache/CachePolicyPanel';
import { Button } from '../components/ui/Button';
import { GlassPanel } from '../components/ui/GlassPanel';
import { ConfirmDialog } from '../components/ui/ModalDialog';
import { StatusPill } from '../components/ui/StatusPill';

export interface CacheViewProps {
  snapshot?: CacheSnapshot | null;
  progress?: CacheProgressEvent | null;
  orphanStatus?: OrphanJobStatusDto | null;
  onOrphanStatusUpdated?: (next: OrphanJobStatusDto) => void;
  onSnapshotUpdated?: (next: CacheSnapshot) => void;
  onClearProgress?: () => void;
  onNotify: NotifyFn;
}

interface ConfirmDialogSpec {
  title: string;
  description: (ctx: {
    snapshot: CacheSnapshot | null;
    deletionMethod: ExplorerDeletionMethod;
    resetScope: CacheResetScope;
    adminMessage?: string;
  }) => string;
  confirmLabel: string;
  destructive?: boolean;
}

const CONFIRM_CONFIG: Record<CacheConfirmKind, ConfirmDialogSpec> = {
  backupOverwrite: {
    title: 'Overwrite larger backup?',
    description: ({ snapshot }) =>
      `Your saved backup (${snapshot?.backupSizeFormatted ?? 'N/A'}) is larger than your current Explorer thumbnail cache (${snapshot?.explorerSizeFormatted ?? 'N/A'}). Backing up now will replace that larger backup.`,
    confirmLabel: 'Backup Anyway',
    destructive: true,
  },
  restore: {
    title: 'Restore backup over Explorer cache?',
    description: () =>
      "This will copy your saved thumbcache_*.db backup files into Windows Explorer's cache directory.",
    confirmLabel: 'Restore Backup',
    destructive: false,
  },
  forceRestore: {
    title: 'Force restore and restart Windows Explorer?',
    description: () =>
      'Windows Explorer and COM thumbnail surrogate processes (dllhost.exe) will be restarted to release locked thumbcache files. Open Explorer windows will close.',
    confirmLabel: 'Force Restore',
    destructive: true,
  },
  clearBackup: {
    title: 'Clear saved backup files?',
    description: () =>
      'All thumbcache_*.db files inside your backup folder will be permanently deleted.',
    confirmLabel: 'Clear Backup',
    destructive: true,
  },
  clearCache: {
    title: 'Clear Windows Explorer thumbnail cache?',
    description: ({ deletionMethod }) =>
      `This deletes Explorer's local thumbcache_*.db files using "${deletionMethod}". Your backup snapshot will remain untouched.`,
    confirmLabel: 'Clear Explorer Cache',
    destructive: true,
  },
  resetDefaults: {
    title: 'Reset cache policy defaults?',
    description: ({ resetScope }) =>
      `Restore default settings for "${resetScope}"?`,
    confirmLabel: 'Reset Defaults',
    destructive: true,
  },
  adminFolder: {
    title: 'Administrator permissions may be required',
    description: ({ adminMessage }) =>
      adminMessage ??
      'The selected backup folder is in a restricted location. Use this folder anyway?',
    confirmLabel: 'Use Folder Anyway',
    destructive: true,
  },
};

export function CacheView(props: CacheViewProps) {
  const c = useCacheState(props);
  const activeConfirmCfg = c.confirmState
    ? CONFIRM_CONFIG[c.confirmState.kind]
    : null;

  return (
    <div className="ds-stack-md">
      <div className="ds-page-header">
        <div>
          <h1 id="main-heading" tabIndex={-1} className="ds-title">
            Cache Manager
          </h1>
          <p className="ds-subtitle">
            Routine backup &amp; restore controls stay cleanly separated from
            Explorer-destructive maintenance actions.
          </p>
        </div>

        <div className="ds-primary-actions">
          <Button
            variant="primary"
            disabled={c.controlsLocked || !c.hasBackupPath}
            loading={c.mutatingAction === 'backup'}
            loadingLabel="Backing Up..."
            onClick={() => {
              if (c.snapshot?.backupLargerThanExplorer) {
                c.setConfirmState({ kind: 'backupOverwrite' });
              } else {
                void c.runCacheOp('backup', () => bridge.cache.backup());
              }
            }}
          >
            <Database size={14} strokeWidth={2} aria-hidden="true" />
            <span>Backup Now</span>
          </Button>
          <Button
            variant="secondary"
            disabled={c.controlsLocked || !c.hasBackupPath}
            loading={c.mutatingAction === 'restore'}
            onClick={() => c.setConfirmState({ kind: 'restore' })}
          >
            <RotateCcw size={14} strokeWidth={2} aria-hidden="true" />
            <span>Restore Backup</span>
          </Button>
          <Button
            variant="secondary"
            disabled={c.controlsLocked || !c.hasBackupPath}
            loading={c.mutatingAction === 'forceRestore'}
            onClick={() => c.setConfirmState({ kind: 'forceRestore' })}
          >
            <span>Force Restore (Restart Explorer)</span>
          </Button>
          <Button
            variant="ghost"
            size="sm"
            onClick={() => void c.refreshState()}
            disabled={c.mutatingAction !== null}
          >
            <RefreshCw size={14} strokeWidth={2} aria-hidden="true" />
            <span>Refresh</span>
          </Button>
        </div>
      </div>

      {c.snapshot?.resetRecognized && (
        <div role="alert" className="ds-alert ds-alert-warning">
          <div className="ds-alert-body">
            <AlertTriangle size={18} strokeWidth={2} aria-hidden="true" />
            <div>
              <strong>Explorer Thumbnail Cache Reset Detected.</strong> Your
              Windows Explorer cache is smaller than your saved backup (
              {c.snapshot.explorerSizeFormatted} vs{' '}
              {c.snapshot.backupSizeFormatted}).
            </div>
          </div>
          <div className="ds-row">
            <Button
              variant="primary"
              size="sm"
              onClick={() => c.setConfirmState({ kind: 'restore' })}
              disabled={c.controlsLocked || !c.hasBackupPath}
            >
              Restore Backup
            </Button>
            <Button
              variant="secondary"
              size="sm"
              onClick={() => c.setConfirmState({ kind: 'forceRestore' })}
              disabled={c.controlsLocked || !c.hasBackupPath}
            >
              Force Restore
            </Button>
          </div>
        </div>
      )}

      <div className="ds-grid-2">
        <section className="ds-glass ds-card ds-stack-sm">
          <div className="ds-row-between">
            <h2 className="ds-label">Explorer Cache</h2>
            <Button
              variant="secondary"
              size="sm"
              loading={c.openingFolder === 'cache'}
              disabled={c.openingFolder !== null}
              onClick={() =>
                void c.handleOpenFolder('cache', () =>
                  bridge.cache.openCacheFolder()
                )
              }
            >
              <FolderOpen size={14} strokeWidth={2} aria-hidden="true" />
              <span>Open Cache Folder</span>
            </Button>
          </div>
          <div className="ds-row-between">
            <span className="ds-metric-value">
              {c.snapshot?.explorerSizeFormatted ?? '—'}
            </span>
            {c.saturatedBuckets.length > 0 ? (
              <StatusPill tone="warning">
                1.6 GB Spillover Active ({c.saturatedBuckets.length} bucket
                {c.saturatedBuckets.length === 1 ? '' : 's'} saturated)
              </StatusPill>
            ) : (
              <StatusPill tone="ok">
                {c.activeBuckets.length} active buckets
              </StatusPill>
            )}
          </div>
          <span className="ds-hint" style={{ marginTop: 'auto' }}>
            2 GB offset-limit guard &amp; automatic spillover active.
          </span>
        </section>

        <section className="ds-glass ds-card ds-stack-sm">
          <div className="ds-row-between">
            <h2 className="ds-label">Backup Snapshot</h2>
            <Button
              variant="secondary"
              size="sm"
              loading={c.openingFolder === 'backup'}
              disabled={!c.hasBackupPath || c.openingFolder !== null}
              onClick={() =>
                void c.handleOpenFolder('backup', () =>
                  bridge.cache.openBackupFolder()
                )
              }
            >
              <FolderOpen size={14} strokeWidth={2} aria-hidden="true" />
              <span>Open Backup Folder</span>
            </Button>
          </div>
          <div className="ds-row-between">
            <span className="ds-metric-value">
              {c.snapshot?.backupSizeFormatted ?? 'N/A'}
            </span>
            {c.snapshot?.backupFolderStatus && (
              <StatusPill
                tone={getFolderStatusTone(c.snapshot.backupFolderStatus.status)}
              >
                {c.snapshot.backupFolderStatus.message}
              </StatusPill>
            )}
          </div>
          {c.progress !== null ? (
            <div className="ds-stack-sm">
              <label htmlFor="cache-op-progress" className="ds-label">
                {c.progress.operation === 'restore'
                  ? 'Restoring backup...'
                  : 'Backing up cache...'}{' '}
                ({c.progress.percent}%)
              </label>
              <progress
                id="cache-op-progress"
                className="ds-progress ds-progress-ok"
                value={c.progress.percent}
                max={100}
              />
            </div>
          ) : (
            <>
              <span className="ds-hint">
                Last backup:{' '}
                {formatShortIso(c.snapshot?.lastBackupDateTimeIso ?? null)}
                {c.lastFeedback ? ` · ${c.lastFeedback}` : ''}
              </span>
              <span className="ds-hint ds-mono ds-ellipsis">
                <Archive
                  size={12}
                  strokeWidth={2}
                  aria-hidden="true"
                  style={{ verticalAlign: '-1px', marginRight: 6 }}
                />
                {c.snapshot?.backupFolderPath || 'No backup folder configured'}
              </span>
            </>
          )}
        </section>
      </div>

      {c.activeBuckets.length > 0 && (
        <GlassPanel
          title="Thumbnail Cache Buckets"
          actions={
            <StatusPill
              tone={c.saturatedBuckets.length > 0 ? 'warning' : 'neutral'}
            >
              {c.activeBuckets.length} Active
            </StatusPill>
          }
        >
          <div className="ds-bucket-grid">
            {c.activeBuckets.map((bucket) => (
              <div
                key={bucket.size}
                className="ds-bucket-item"
                data-saturated={bucket.saturated}
              >
                <span className="ds-label">
                  {bucket.size}
                  {bucket.saturated ? ' · Spillover' : ''}
                </span>
                <span className="ds-resource-name">
                  {formatBucketSizeMb(bucket.sizeBytes)}
                </span>
              </div>
            ))}
          </div>
        </GlassPanel>
      )}

      <CachePolicyPanel
        snapshot={c.snapshot}
        controlsLocked={c.controlsLocked}
        hasBackupPath={c.hasBackupPath}
        mutatingAction={c.mutatingAction}
        backupFolderInput={c.backupFolderInput}
        onBackupFolderInputChange={c.setBackupFolderInput}
        safetyMode={c.safetyMode}
        onSafetyModeChange={c.setSafetyMode}
        deletionMethod={c.deletionMethod}
        onDeletionMethodChange={c.setDeletionMethod}
        closeFrequency={c.closeFrequency}
        onCloseFrequencyChange={c.setCloseFrequency}
        sizeFormat={c.sizeFormat}
        onSizeFormatChange={c.setSizeFormat}
        refreshIntervalMs={c.refreshIntervalMs}
        onRefreshIntervalMsChange={c.setRefreshIntervalMs}
        autoBackupIntervalSec={c.autoBackupIntervalSec}
        onAutoBackupIntervalSecChange={c.setAutoBackupIntervalSec}
        autoRestoreIntervalSec={c.autoRestoreIntervalSec}
        onAutoRestoreIntervalSecChange={c.setAutoRestoreIntervalSec}
        onRunCacheOp={(key, fn) => void c.runCacheOp(key, fn)}
        onPickBackupFolder={() => void c.handlePickBackupFolder()}
        onSetBackupFolder={(path) => void c.handleSetBackupFolder(path, false)}
        onSavePolicy={() => void c.handleSavePolicy()}
      />

      <OrphanCleanupPanel
        status={c.effectiveOrphanStatus}
        onStatusUpdated={c.handleOrphanStatusUpdated}
        onNotify={props.onNotify}
        disabled={c.mutatingAction !== null}
      />

      <CacheDangerZone
        resetScope={c.resetScope}
        onResetScopeChange={c.setResetScope}
        controlsLocked={c.controlsLocked}
        hasBackupPath={c.hasBackupPath}
        mutatingAction={c.mutatingAction}
        onConfirmAction={(kind) => c.setConfirmState({ kind })}
      />

      <ConfirmDialog
        open={Boolean(activeConfirmCfg)}
        title={activeConfirmCfg?.title ?? ''}
        description={
          activeConfirmCfg
            ? activeConfirmCfg.description({
                snapshot: c.snapshot,
                deletionMethod: c.deletionMethod,
                resetScope: c.resetScope,
                adminMessage: c.confirmState?.adminMessage,
              })
            : ''
        }
        confirmLabel={activeConfirmCfg?.confirmLabel ?? 'Confirm'}
        destructive={activeConfirmCfg?.destructive}
        onConfirm={c.handleConfirmDialog}
        onCancel={() => c.setConfirmState(null)}
      />
    </div>
  );
}
