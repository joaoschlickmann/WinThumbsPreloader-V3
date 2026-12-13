import { Loader2 } from 'lucide-react';
import { formatDuration } from '../../lib/format';
import type { PreloadRunSnapshot } from '../../lib/types';
import { StatusPill } from '../ui/StatusPill';

export interface ScheduleLiveRunCardProps {
  activeRuns: PreloadRunSnapshot[];
}

function getRunPhaseLabel(run: PreloadRunSnapshot): string {
  switch (run.state) {
    case 'Scanning':
      return 'Scanning directories...';
    case 'BackingUp':
      return 'Backing up thumbnail cache...';
    case 'Done':
      return 'Completed';
    case 'Canceled':
      return 'Canceled';
    case 'Failed':
      return 'Failed';
    default:
      return 'Preloading thumbnails...';
  }
}

export function ScheduleLiveRunCard({ activeRuns }: ScheduleLiveRunCardProps) {
  return (
    <div
      className="ds-stack-sm"
      role="region"
      aria-label="Live Preloading Feedback"
    >
      {activeRuns.length > 0 ? (
        activeRuns.map((run) => {
          const progressId = `schedule-run-progress-${run.processId}`;
          const isDeterminate = run.percent >= 0;
          return (
            <div
              key={run.runId || run.processId}
              className="ds-live-run-card"
            >
              <div className="ds-row-between">
                <div className="ds-row" style={{ gap: 8 }}>
                  <StatusPill
                    tone="active"
                    icon={
                      <Loader2
                        size={13}
                        strokeWidth={2}
                        className="ds-spinner"
                        aria-hidden="true"
                      />
                    }
                  >
                    {run.isScheduled
                      ? 'Scheduled Preloading'
                      : 'Active Preloading'}
                  </StatusPill>
                  <span className="ds-hint">{getRunPhaseLabel(run)}</span>
                </div>
                <span
                  className="ds-label ds-mono"
                  style={{ letterSpacing: '0.06em' }}
                >
                  {isDeterminate ? `${run.percent}%` : 'Scanning...'}
                </span>
              </div>

              <div className="ds-stack-sm">
                <label htmlFor={progressId} className="ds-label">
                  {isDeterminate
                    ? `Preloading progress (${run.percent}%)`
                    : 'Scanning folders for media files...'}
                </label>
                <progress
                  id={progressId}
                  className="ds-progress ds-progress-ok"
                  value={isDeterminate ? run.percent : undefined}
                  max={100}
                />
              </div>

              <div className="ds-live-run-stats">
                <div className="ds-live-run-stat">
                  <span className="ds-label">Items</span>
                  <span className="ds-resource-name ds-mono">
                    {run.processedItems.toLocaleString('en-US')} /{' '}
                    {run.discoveredItems.toLocaleString('en-US')}
                    {run.scanCompleted ? '' : '+'}
                  </span>
                  {!run.scanCompleted && (
                    <span className="ds-hint">Discovering files...</span>
                  )}
                </div>

                <div className="ds-live-run-stat">
                  <span className="ds-label">Thumbnails</span>
                  <span className="ds-resource-name ds-mono">
                    {run.extractedCount.toLocaleString('en-US')} new ·{' '}
                    {run.cachedHits.toLocaleString('en-US')} cached
                  </span>
                </div>

                <div className="ds-live-run-stat">
                  <span className="ds-label">Speed</span>
                  <span className="ds-resource-name ds-mono">
                    {run.itemsPerSecond > 0
                      ? `${run.itemsPerSecond.toFixed(1)} items/s`
                      : 'Calculating...'}
                  </span>
                </div>

                <div className="ds-live-run-stat">
                  <span className="ds-label">Elapsed / ETA</span>
                  <span className="ds-resource-name ds-mono">
                    {formatDuration(run.elapsedSeconds)}
                    {run.estimatedRemainingSeconds !== null &&
                    run.estimatedRemainingSeconds > 0
                      ? ` · ~${formatDuration(run.estimatedRemainingSeconds)} left`
                      : ''}
                  </span>
                </div>
              </div>

              <div className="ds-live-run-meta">
                {run.activePath && (
                  <span
                    className="ds-hint ds-mono ds-ellipsis"
                    title={run.activePath}
                  >
                    {run.totalPaths > 1
                      ? `Folder ${run.activePathIndex}/${run.totalPaths}: `
                      : 'Target: '}
                    {run.activePath}
                  </span>
                )}
                <span
                  className="ds-hint ds-mono ds-ellipsis"
                  title={run.currentFile}
                >
                  Current file: {run.currentFile || 'Preparing...'}
                </span>
              </div>
            </div>
          );
        })
      ) : (
        <div className="ds-live-run-card">
          <div className="ds-row-between">
            <StatusPill
              tone="active"
              icon={
                <Loader2
                  size={13}
                  strokeWidth={2}
                  className="ds-spinner"
                  aria-hidden="true"
                />
              }
            >
              Scheduled Task Running
            </StatusPill>
            <span className="ds-hint">Windows Task Scheduler</span>
          </div>
          <div className="ds-stack-sm">
            <label htmlFor="schedule-fallback-progress" className="ds-label">
              Waiting for preloader telemetry...
            </label>
            <progress
              id="schedule-fallback-progress"
              className="ds-progress ds-progress-ok"
              max={100}
            />
          </div>
          <p className="ds-hint">
            WinThumbsPreloaderTask is running in Windows Task Scheduler. Live
            file-level telemetry appears automatically for tasks started by this
            version.
          </p>
        </div>
      )}
    </div>
  );
}
