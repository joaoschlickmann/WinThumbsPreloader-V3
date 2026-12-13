import { useId } from 'react';
import { Save } from 'lucide-react';
import { Button } from '../../components/ui/Button';
import { DraftNumberInput } from '../../components/ui/DraftNumberInput';
import { GlassPanel } from '../../components/ui/GlassPanel';
import { Switch } from '../../components/ui/Switch';

const TIME_UNITS = ['Seconds', 'Minutes', 'Hours'] as const;

interface DelayRowProps {
  label: string;
  hint: string;
  enabled: boolean;
  onEnabledChange: (checked: boolean) => void;
  delayValue: number;
  onDelayChange: (val: number) => void;
  unitValue: string;
  onUnitChange: (unit: string) => void;
}

function DelayRow({
  label,
  hint,
  enabled,
  onEnabledChange,
  delayValue,
  onDelayChange,
  unitValue,
  onUnitChange,
}: DelayRowProps) {
  const valId = useId();
  const unitId = useId();

  return (
    <>
      <Switch label={label} hint={hint} checked={enabled} onChange={onEnabledChange} />
      <div className="ds-row">
        <div className="ds-field" style={{ flex: '1 1 140px' }}>
          <label htmlFor={valId} className="ds-label">
            Delay (0 = wait indefinitely)
          </label>
          <DraftNumberInput
            id={valId}
            min={0}
            max={unitValue === 'Hours' ? 24 : 60}
            fallback={0}
            className="ds-input"
            disabled={!enabled}
            value={delayValue}
            onCommit={onDelayChange}
          />
        </div>
        <div className="ds-field" style={{ flex: '1 1 160px' }}>
          <label htmlFor={unitId} className="ds-label">
            Unit
          </label>
          <select
            id={unitId}
            className="ds-select"
            disabled={!enabled}
            value={unitValue}
            onChange={(e) => onUnitChange(e.target.value)}
          >
            {TIME_UNITS.map((u) => (
              <option key={u} value={u}>
                {u}
              </option>
            ))}
          </select>
        </div>
      </div>
    </>
  );
}

export interface GeneralDelaysPanelProps {
  waitPreload: boolean;
  onWaitPreloadChange: (val: boolean) => void;
  waitPreloadTime: number;
  onWaitPreloadTimeChange: (val: number) => void;
  waitPreloadUnit: string;
  onWaitPreloadUnitChange: (val: string) => void;
  waitCache: boolean;
  onWaitCacheChange: (val: boolean) => void;
  waitCacheTime: number;
  onWaitCacheTimeChange: (val: number) => void;
  waitCacheUnit: string;
  onWaitCacheUnitChange: (val: string) => void;
  busyAction: string | null;
  onSave: () => void;
}

export function GeneralDelaysPanel({
  waitPreload,
  onWaitPreloadChange,
  waitPreloadTime,
  onWaitPreloadTimeChange,
  waitPreloadUnit,
  onWaitPreloadUnitChange,
  waitCache,
  onWaitCacheChange,
  waitCacheTime,
  onWaitCacheTimeChange,
  waitCacheUnit,
  onWaitCacheUnitChange,
  busyAction,
  onSave,
}: GeneralDelaysPanelProps) {
  return (
    <GlassPanel title="Completion &amp; Backup Delays">
      <div className="ds-stack-md">
        <DelayRow
          label="Wait After Preload Completion"
          hint="Pause briefly before closing the progress dialog (0 = wait indefinitely)."
          enabled={waitPreload}
          onEnabledChange={onWaitPreloadChange}
          delayValue={waitPreloadTime}
          onDelayChange={onWaitPreloadTimeChange}
          unitValue={waitPreloadUnit}
          onUnitChange={onWaitPreloadUnitChange}
        />

        <hr className="ds-divider" />

        <DelayRow
          label="Wait After Cache Backup"
          hint="Delay between finishing preload and triggering post-preload cache backup (0 = wait indefinitely)."
          enabled={waitCache}
          onEnabledChange={onWaitCacheChange}
          delayValue={waitCacheTime}
          onDelayChange={onWaitCacheTimeChange}
          unitValue={waitCacheUnit}
          onUnitChange={onWaitCacheUnitChange}
        />
      </div>

      <hr className="ds-divider" />

      <div className="ds-row-between">
        <span className="ds-hint">
          Saves concurrency, thumbnail size, priority, and wait timer defaults.
        </span>
        <Button
          variant="primary"
          loading={busyAction === 'save'}
          loadingLabel="Saving..."
          disabled={busyAction !== null}
          onClick={onSave}
        >
          <Save size={14} strokeWidth={2} aria-hidden="true" />
          <span>Save General Settings</span>
        </Button>
      </div>
    </GlassPanel>
  );
}
