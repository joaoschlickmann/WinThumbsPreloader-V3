import { AlertTriangle, Pin, PinOff, ShieldCheck } from 'lucide-react';
import type { OrphanAnalysisReportDto } from '../../lib/types';
import { Button } from '../ui/Button';
import { StatusPill } from '../ui/StatusPill';

export interface OrphanAnalysisSectionProps {
  analysis: OrphanAnalysisReportDto | null;
  disabled: boolean;
  isJobRunning: boolean;
  pinningId: string | null;
  onTogglePin: (volumeId: string, pinned: boolean) => void;
}

export function OrphanAnalysisSection({
  analysis,
  disabled,
  isJobRunning,
  pinningId,
  onTogglePin,
}: OrphanAnalysisSectionProps) {
  if (!analysis) {
    return null;
  }

  if (!analysis.valid) {
    return (
      <div className="ds-alert" role="alert">
        <div className="ds-alert-body">
          <AlertTriangle size={16} strokeWidth={2} aria-hidden="true" />
          <span>
            <strong>Orphan analysis failed:</strong>{' '}
            {analysis.failureReason || 'Unable to inspect thumbnail cache safely.'}
          </span>
        </div>
      </div>
    );
  }

  const nonEmptyBuckets = analysis.buckets.filter((b) => b.fileBytes > 0);

  return (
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
            {analysis.confirmedOrphanCount.toLocaleString('en-US')} deleted/stale (
            {analysis.confirmedOrphanFormatted}) + {analysis.internalSlackFormatted}{' '}
            internal slack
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
            {analysis.unattributedLegacyFormatted} not yet in catalog (unchecked by
            default)
          </p>
        </div>
      </div>

      {analysis.volumes.length > 0 && (
        <div className="ds-stack-sm">
          <h3 className="ds-label">Tracked Volumes &amp; Offline Guards</h3>
          <div className="ds-list">
            {analysis.volumes.map((vol) => {
              const isOfflineOrFailClosed =
                vol.status !== 'Online' || vol.promotedFailClosed;
              const badgeTone =
                vol.isPinned || isOfflineOrFailClosed ? 'warning' : 'ok';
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
                        {vol.kind} •{' '}
                        {vol.catalogedEntriesCount.toLocaleString('en-US')} indexed •{' '}
                        {vol.protectedSlotsCount.toLocaleString('en-US')} protected •{' '}
                        {vol.orphanSlotsCount.toLocaleString('en-US')} orphans
                        {vol.protectionReason ? ` • ${vol.protectionReason}` : ''}
                      </div>
                    </div>
                  </div>
                  <div className="ds-resource-actions">
                    <StatusPill tone={badgeTone}>{badgeLabel}</StatusPill>
                    <Button
                      variant="ghost"
                      size="sm"
                      disabled={
                        disabled || isJobRunning || pinningId === vol.volumeId
                      }
                      aria-label={
                        vol.isPinned
                          ? `Unpin ${vol.displayName}`
                          : `Pin ${vol.displayName} as protected`
                      }
                      onClick={() => onTogglePin(vol.volumeId, !vol.isPinned)}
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

      {nonEmptyBuckets.length > 0 && (
        <div className="ds-stack-sm">
          <h3 className="ds-label">Per-Bucket Reclaimable Space</h3>
          <div className="ds-bucket-grid">
            {nonEmptyBuckets.map((b) => (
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
  );
}
