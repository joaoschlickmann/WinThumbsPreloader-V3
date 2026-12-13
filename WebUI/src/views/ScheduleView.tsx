import {
  CalendarClock,
  ExternalLink,
  Loader2,
  Play,
  Save,
  Square,
  Trash2,
} from 'lucide-react';
import { useScheduleState } from '../hooks/useScheduleState';
import { formatDuration, type NotifyFn } from '../lib/format';
import type { ScheduleExecutionStatus, ScheduleState } from '../lib/types';
import { ScheduleLiveRunCard } from '../components/schedule/ScheduleLiveRunCard';
import { ScheduleTargetsPanel } from '../components/schedule/ScheduleTargetsPanel';
import { ScheduleTimingPanel } from '../components/schedule/ScheduleTimingPanel';
import { Button } from '../components/ui/Button';
import { GlassPanel } from '../components/ui/GlassPanel';
import { ConfirmDialog } from '../components/ui/ModalDialog';
import { StatusPill } from '../components/ui/StatusPill';
import { Switch } from '../components/ui/Switch';

export interface ScheduleViewProps {
  executionStatus?: ScheduleExecutionStatus | null;
  onExecutionStatusUpdated?: (next: ScheduleExecutionStatus) => void;
  onScheduleUpdated?: (next: ScheduleState) => void;
  onNotify: NotifyFn;
}

export function ScheduleView(props: ScheduleViewProps) {
  const s = useScheduleState(props);
  const primaryRun = s.activeRuns[0] ?? null;
  const primaryPercent = primaryRun ? primaryRun.percent : -1;

  return (
    <div className="ds-stack-md">
      <div className="ds-page-header">
        <div>
          <h1 id="main-heading" tabIndex={-1} className="ds-title">
            Scheduled Preloading
          </h1>
          <p className="ds-subtitle">
            Automate background thumbnail preloading through Windows Task
            Scheduler (<span className="ds-mono">WinThumbsPreloaderTask</span>).
          </p>
        </div>
        <div className="ds-primary-actions">
          <Button
            variant="primary"
            loading={s.saving}
            loadingLabel="Saving..."
            onClick={() => void s.handleSaveTask()}
          >
            <Save size={14} strokeWidth={2} aria-hidden="true" />
            <span>Save Scheduled Task</span>
          </Button>
          {s.isRunning ? (
            <Button
              variant="danger"
              size="sm"
              loading={s.runningAction === 'stop'}
              loadingLabel="Stopping..."
              disabled={s.saving || s.runningAction !== null}
              onClick={() => s.setConfirmAction('stop')}
            >
              <Square size={14} strokeWidth={2} aria-hidden="true" />
              <span>Stop Preloading</span>
            </Button>
          ) : (
            <Button
              variant="secondary"
              size="sm"
              loading={s.runningAction === 'runNow'}
              loadingLabel="Starting..."
              disabled={
                !s.state?.taskExists ||
                !s.state?.enabled ||
                s.saving ||
                s.runningAction !== null
              }
              onClick={() => void s.handleRunNow()}
            >
              <Play size={14} strokeWidth={2} aria-hidden="true" />
              <span>Run Now</span>
            </Button>
          )}
          <Button
            variant="secondary"
            size="sm"
            onClick={() => void s.handleOpenTaskScheduler()}
          >
            <ExternalLink size={14} strokeWidth={2} aria-hidden="true" />
            <span>Open Windows Task Scheduler</span>
          </Button>
        </div>
      </div>

      <GlassPanel
        title="Task Status"
        actions={
          s.isRunning ? (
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
              {primaryPercent >= 0 ? `Running · ${primaryPercent}%` : 'Running'}
            </StatusPill>
          ) : s.state?.taskExists ? (
            <StatusPill tone={s.state.enabled ? 'ok' : 'warning'}>
              {s.state.enabled ? 'Enabled' : 'Disabled'}
            </StatusPill>
          ) : (
            <StatusPill tone="neutral">Not Scheduled</StatusPill>
          )
        }
      >
        <div className="ds-grid-2">
          <div className="ds-card ds-stack-sm">
            <div className="ds-row">
              <CalendarClock size={16} strokeWidth={2} aria-hidden="true" />
              <span className="ds-label">Last &amp; Next Execution</span>
            </div>
            <p className="ds-hint">
              {s.loading
                ? 'Querying Windows Task Scheduler...'
                : s.state?.lastRunTimeText || 'The task has not been scheduled yet.'}
            </p>
            {s.state?.nextRunTimeText && (
              <p className="ds-hint">{s.state.nextRunTimeText}</p>
            )}
            {!s.isRunning && s.lastCompletedRun && (
              <p className="ds-hint">
                Last run summary:{' '}
                {s.lastCompletedRun.processedItems.toLocaleString('en-US')} items (
                {s.lastCompletedRun.extractedCount.toLocaleString('en-US')} new,{' '}
                {s.lastCompletedRun.cachedHits.toLocaleString('en-US')} cached) in{' '}
                {formatDuration(s.lastCompletedRun.elapsedSeconds)} ·{' '}
                {s.lastCompletedRun.state}
              </p>
            )}
          </div>

          <div className="ds-card">
            <Switch
              label="Task Enabled"
              hint={
                s.state?.taskExists
                  ? 'Toggle immediately enables or disables the Windows scheduled task.'
                  : 'Save a scheduled task below before toggling its live active state.'
              }
              checked={s.enabled}
              disabled={s.loading}
              onChange={(checked) => void s.handleToggleEnabled(checked)}
            />
          </div>
        </div>

        {s.isRunning && <ScheduleLiveRunCard activeRuns={s.activeRuns} />}
      </GlassPanel>

      <ScheduleTimingPanel
        frequency={s.frequency}
        onFrequencyChange={s.setFrequency}
        hour={s.hour}
        onHourChange={s.setHour}
        minute={s.minute}
        onMinuteChange={s.setMinute}
        twentyFourHourMode={s.twentyFourHourMode}
        detailedTimeMode={s.detailedTimeMode}
        onIdle={s.onIdle}
        onIdleChange={s.setOnIdle}
        multithreaded={s.multithreaded}
        onMultithreadedChange={s.setMultithreaded}
        threads={s.threads}
        onThreadsChange={s.setThreads}
      />

      <ScheduleTargetsPanel
        sortedDrives={s.sortedDrives}
        selectedDrives={s.selectedDrives}
        onToggleDrive={s.handleToggleDrive}
        onClearDrives={() => s.setSelectedDrives([])}
        customPathsText={s.customPathsText}
        onCustomPathsTextChange={s.setCustomPathsText}
        onAddCustomFolder={() => void s.handleAddCustomFolder()}
        driveSelectionEnabled={s.driveSelectionEnabled}
        onToggleDriveSelection={s.handleToggleDriveSelection}
        driveSortChoice={s.driveSortChoice}
        twentyFourHourMode={s.twentyFourHourMode}
        detailedTimeMode={s.detailedTimeMode}
        onPreferenceChange={s.handlePreferenceChange}
        onResetDisplayDefaults={() => void s.handleResetDisplayDefaults()}
      />

      <section className="ds-danger-zone" aria-label="Remove automation">
        <div className="ds-danger-zone-meta">
          <h2 className="ds-danger-zone-title">Remove Automation</h2>
          <p className="ds-hint">
            Unregister WinThumbsPreloaderTask from Windows Task Scheduler. You
            can recreate it at any time.
          </p>
        </div>
        <Button
          variant="danger"
          size="sm"
          disabled={!s.state?.taskExists || s.saving}
          onClick={() => s.setConfirmAction('delete')}
        >
          <Trash2 size={14} strokeWidth={2} aria-hidden="true" />
          <span>Delete Scheduled Task</span>
        </Button>
      </section>

      <ConfirmDialog
        open={s.confirmAction !== null}
        title={
          s.confirmAction === 'stop'
            ? 'Stop running preload?'
            : 'Delete scheduled task?'
        }
        description={
          s.confirmAction === 'stop'
            ? 'This sends a graceful stop signal to the active preloading process so already-cached thumbnails and open cache files close cleanly.'
            : 'This removes WinThumbsPreloaderTask from Windows Task Scheduler. You can recreate it at any time.'
        }
        confirmLabel={
          s.confirmAction === 'stop' ? 'Stop Preloading' : 'Delete Scheduled Task'
        }
        destructive
        onConfirm={() => {
          if (s.confirmAction === 'stop') {
            void s.handleStopRunning();
          } else {
            void s.handleDeleteTask();
          }
        }}
        onCancel={() => s.setConfirmAction(null)}
      />
    </div>
  );
}
