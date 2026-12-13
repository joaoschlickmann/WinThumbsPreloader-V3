import { useId } from 'react';
import type { ActiveFrequency } from '../../hooks/useScheduleState';
import { Button } from '../ui/Button';
import { DraftNumberInput } from '../ui/DraftNumberInput';
import { GlassPanel } from '../ui/GlassPanel';
import { SegmentedControl } from '../ui/SegmentedControl';
import { Switch } from '../ui/Switch';

export interface ScheduleTimingPanelProps {
  frequency: ActiveFrequency;
  onFrequencyChange: (freq: ActiveFrequency) => void;
  hour: number;
  onHourChange: (hour: number) => void;
  minute: number;
  onMinuteChange: (minute: number) => void;
  twentyFourHourMode: boolean;
  detailedTimeMode: boolean;
  onIdle: boolean;
  onIdleChange: (checked: boolean) => void;
  multithreaded: boolean;
  onMultithreadedChange: (checked: boolean) => void;
  threads: number;
  onThreadsChange: (threads: number) => void;
}

const HOURS_24 = Array.from({ length: 24 }, (_, i) => i);
const HOURS_12 = [12, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
const MINUTES_60 = Array.from({ length: 60 }, (_, i) => i);

function pad2(n: number): string {
  return String(n).padStart(2, '0');
}

function to12HourParts(hour24: number): { hour12: number; period: 'AM' | 'PM' } {
  const period: 'AM' | 'PM' = hour24 >= 12 ? 'PM' : 'AM';
  const mod = hour24 % 12;
  return { hour12: mod === 0 ? 12 : mod, period };
}

function to24Hour(hour12: number, period: 'AM' | 'PM'): number {
  const normalized = hour12 % 12;
  return period === 'PM' ? normalized + 12 : normalized;
}

export function ScheduleTimingPanel({
  frequency,
  onFrequencyChange,
  hour,
  onHourChange,
  minute,
  onMinuteChange,
  twentyFourHourMode,
  detailedTimeMode,
  onIdle,
  onIdleChange,
  multithreaded,
  onMultithreadedChange,
  threads,
  onThreadsChange,
}: ScheduleTimingPanelProps) {
  const hourSelectId = useId();
  const minuteSelectId = useId();
  const periodSelectId = useId();
  const threadsId = useId();

  const { hour12, period } = to12HourParts(hour);

  return (
    <GlassPanel title="Trigger &amp; Timing">
      <div className="ds-grid-2">
        <div className="ds-field">
          <span className="ds-label">Frequency</span>
          <SegmentedControl
            ariaLabel="Schedule frequency"
            value={frequency}
            onChange={onFrequencyChange}
            options={[
              { value: 'Hour', label: 'Hour' },
              { value: 'Day', label: 'Day' },
              { value: 'Week', label: 'Week' },
              { value: 'Month', label: 'Month' },
            ]}
          />
        </div>

        <div className="ds-field">
          <span className="ds-label">Start Time</span>
          <div className="ds-row">
            {twentyFourHourMode ? (
              <select
                id={hourSelectId}
                aria-label="Hour (24-hour)"
                className="ds-select"
                style={{ width: 'auto', minWidth: 110 }}
                value={hour}
                onChange={(e) => onHourChange(Number(e.target.value))}
              >
                {HOURS_24.map((h) => (
                  <option key={h} value={h}>
                    {detailedTimeMode ? pad2(h) : `${pad2(h)}:00`}
                  </option>
                ))}
              </select>
            ) : (
              <select
                id={hourSelectId}
                aria-label="Hour (12-hour)"
                className="ds-select"
                style={{ width: 'auto', minWidth: 110 }}
                value={hour12}
                onChange={(e) =>
                  onHourChange(to24Hour(Number(e.target.value), period))
                }
              >
                {HOURS_12.map((h) => (
                  <option key={h} value={h}>
                    {detailedTimeMode ? String(h) : `${h}:00`}
                  </option>
                ))}
              </select>
            )}

            {detailedTimeMode && (
              <select
                id={minuteSelectId}
                aria-label="Minute"
                className="ds-select"
                style={{ width: 'auto', minWidth: 96 }}
                value={minute}
                onChange={(e) => onMinuteChange(Number(e.target.value))}
              >
                {MINUTES_60.map((m) => (
                  <option key={m} value={m}>
                    :{pad2(m)}
                  </option>
                ))}
              </select>
            )}

            {!twentyFourHourMode && (
              <select
                id={periodSelectId}
                aria-label="AM or PM"
                className="ds-select"
                style={{ width: 'auto', minWidth: 88 }}
                value={period}
                onChange={(e) =>
                  onHourChange(
                    to24Hour(hour12, e.target.value === 'PM' ? 'PM' : 'AM')
                  )
                }
              >
                <option value="AM">AM</option>
                <option value="PM">PM</option>
              </select>
            )}
          </div>
        </div>
      </div>

      <hr className="ds-divider" />

      <Switch
        label="Run When Idle"
        hint="Add an idle trigger so preloading also starts when the computer is idle."
        checked={onIdle}
        onChange={onIdleChange}
      />

      <hr className="ds-divider" />

      <div className="ds-grid-2">
        <Switch
          label="Multi-Threaded"
          hint="Pass -m to preload directories using multiple worker threads."
          checked={multithreaded}
          onChange={onMultithreadedChange}
        />
        <div className="ds-field">
          <label htmlFor={threadsId} className="ds-label">
            Threads (0 = Auto, 0-256)
          </label>
          <div className="ds-row">
            <DraftNumberInput
              id={threadsId}
              min={0}
              max={256}
              fallback={0}
              className="ds-input"
              style={{ flex: 1 }}
              value={threads}
              disabled={!multithreaded}
              onCommit={onThreadsChange}
            />
            <Button
              variant="secondary"
              size="sm"
              onClick={() => {
                onMultithreadedChange(true);
                onThreadsChange(0);
              }}
            >
              Auto
            </Button>
          </div>
        </div>
      </div>
    </GlassPanel>
  );
}
