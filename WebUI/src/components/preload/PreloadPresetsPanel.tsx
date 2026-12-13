import { useId, type FormEvent } from 'react';
import { FileDown, Save, Trash2 } from 'lucide-react';
import type { BulkPreset } from '../../lib/types';
import { Button } from '../ui/Button';
import { GlassPanel } from '../ui/GlassPanel';
import { StatusPill } from '../ui/StatusPill';

export interface PreloadPresetsPanelProps {
  presets: BulkPreset[];
  presetName: string;
  onPresetNameChange: (name: string) => void;
  savingPreset: boolean;
  onSavePreset: (event: FormEvent) => void;
  onLoadPreset: (preset: BulkPreset) => void;
  onRequestDeletePreset: (name: string) => void;
  onExportPresets: () => void;
}

export function PreloadPresetsPanel({
  presets,
  presetName,
  onPresetNameChange,
  savingPreset,
  onSavePreset,
  onLoadPreset,
  onRequestDeletePreset,
  onExportPresets,
}: PreloadPresetsPanelProps) {
  const presetInputId = useId();

  return (
    <GlassPanel
      title="Saved Presets"
      subtitle="Reusable folder queues and concurrency profiles."
      actions={
        <Button
          variant="secondary"
          size="sm"
          onClick={onExportPresets}
          disabled={presets.length === 0}
        >
          <FileDown size={14} strokeWidth={2} aria-hidden="true" />
          <span>Export All (.json)</span>
        </Button>
      }
    >
      <form onSubmit={onSavePreset} className="ds-stack-sm">
        <label htmlFor={presetInputId} className="ds-label">
          Save Current As...
        </label>
        <div className="ds-row">
          <input
            id={presetInputId}
            type="text"
            className="ds-input"
            style={{ flex: 1 }}
            value={presetName}
            onChange={(e) => onPresetNameChange(e.target.value)}
            placeholder="Preset name"
          />
          <Button
            type="submit"
            variant="primary"
            size="sm"
            loading={savingPreset}
          >
            <Save size={14} strokeWidth={2} aria-hidden="true" />
            <span>Save</span>
          </Button>
        </div>
      </form>

      <hr className="ds-divider" />

      {presets.length === 0 ? (
        <div className="ds-card ds-stack-sm" role="status">
          <p className="ds-resource-name">No saved presets</p>
          <p className="ds-hint">
            Stage folders on the left and enter a preset name above to save them
            for one-click reuse.
          </p>
        </div>
      ) : (
        <ul className="ds-list">
          {presets.map((preset) => (
            <li key={preset.name} className="ds-resource-item">
              <div className="ds-stack-sm" style={{ minWidth: 0, flex: 1 }}>
                <div className="ds-row">
                  <span className="ds-resource-name ds-ellipsis">
                    {preset.name}
                  </span>
                  <StatusPill tone="neutral" showDefaultIcon={false}>
                    {preset.paths.length}{' '}
                    {preset.paths.length === 1 ? 'path' : 'paths'}
                  </StatusPill>
                </div>
                <span className="ds-resource-sub">
                  {preset.method} ·{' '}
                  {preset.recursive ? 'Recursive' : 'Top-level'} ·{' '}
                  {preset.multiThreaded
                    ? preset.threads > 0
                      ? `${preset.threads} threads`
                      : 'Auto threads'
                    : 'Single-thread'}
                </span>
              </div>

              <div className="ds-resource-actions">
                <Button
                  variant="secondary"
                  size="sm"
                  onClick={() => onLoadPreset(preset)}
                >
                  Load
                </Button>
                <Button
                  variant="ghost"
                  size="icon"
                  aria-label={`Delete preset ${preset.name}`}
                  onClick={() => onRequestDeletePreset(preset.name)}
                >
                  <Trash2 size={15} strokeWidth={2} aria-hidden="true" />
                </Button>
              </div>
            </li>
          ))}
        </ul>
      )}
    </GlassPanel>
  );
}
