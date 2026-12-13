import { useEffect, useId, useRef, useState } from 'react';
import { CalendarClock } from 'lucide-react';
import { bridge } from '../../lib/bridge';
import type { NotifyFn } from '../../lib/format';
import type { OrphanScheduleState } from '../../lib/types';
import { Button } from '../ui/Button';
import { DraftNumberInput } from '../ui/DraftNumberInput';
import { StatusPill } from '../ui/StatusPill';
import { Switch } from '../ui/Switch';

export interface OrphanScheduleCardProps {
  onNotify: NotifyFn;
}

export function OrphanScheduleCard({ onNotify }: OrphanScheduleCardProps) {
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

  const schedFreqId = useId();
  const schedModeId = useId();
  const schedHourId = useId();
  const schedMinId = useId();
  const schedDowId = useId();
  const schedDomId = useId();

  useEffect(() => {
    let active = true;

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
          setSchedMode(
            s.cleanupMode === 'LogicalOnly' ? 'LogicalOnly' : 'Compact'
          );
          setSchedSyncBackup(s.syncBackupAfterClean);
        }
      })
      .catch(() => {});

    return () => {
      active = false;
    };
  }, []);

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
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to save orphan schedule.'
      );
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
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to remove orphan schedule.'
      );
    } finally {
      setSchedBusy(false);
    }
  };

  return (
    <div className="ds-card ds-stack-sm">
      <div className="ds-row-between">
        <div className="ds-row">
          <CalendarClock size={16} strokeWidth={2} aria-hidden="true" />
          <h3 className="ds-section-title">Scheduled Orphan Cleanup</h3>
        </div>
        <StatusPill
          tone={schedule?.taskExists && schedule.enabled ? 'ok' : 'neutral'}
        >
          {schedule?.taskExists
            ? schedule.enabled
              ? `Enabled (${schedule.nextRunTimeText})`
              : 'Disabled'
            : 'Not Scheduled'}
        </StatusPill>
      </div>
      <p className="ds-hint">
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
  );
}
