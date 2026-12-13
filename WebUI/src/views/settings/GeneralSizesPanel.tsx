import { useId } from 'react';
import { GlassPanel } from '../../components/ui/GlassPanel';

export const THUMBNAIL_SIZES = [
  '16',
  '32',
  '48',
  '96',
  '256',
  '768',
  '1280',
  '1920',
  '2560',
] as const;

export interface GeneralSizesPanelProps {
  selectedSizes: string[];
  onToggleSize: (size: string) => void;
  onApplyPreset: (preset: string) => void;
}

export function GeneralSizesPanel({
  selectedSizes,
  onToggleSize,
  onApplyPreset,
}: GeneralSizesPanelProps) {
  const presetId = useId();
  const joined = selectedSizes.join(',');
  const currentPresetValue =
    joined === '96,256'
      ? '96,256'
      : joined === '256'
        ? '256'
        : joined === '768'
          ? '768'
          : 'custom';

  return (
    <GlassPanel title="Requested Thumbnail Sizes">
      <div className="ds-field">
        <label htmlFor={presetId} className="ds-label">
          Size Presets
        </label>
        <select
          id={presetId}
          className="ds-select"
          value={currentPresetValue}
          onChange={(e) => onApplyPreset(e.target.value)}
        >
          <option value="96,256">Most Common Sizes (96, 256)</option>
          <option value="256">Explorer Size / Photos Small (256)</option>
          <option value="768">Photos Large / Medium (768)</option>
          {currentPresetValue === 'custom' && (
            <option value="custom">Custom Selection</option>
          )}
        </select>
      </div>

      <div
        className="ds-size-grid"
        role="group"
        aria-label="Requested thumbnail sizes"
      >
        {THUMBNAIL_SIZES.map((size) => (
          <label key={size} className="ds-size-option">
            <input
              type="checkbox"
              className="ds-checkbox"
              checked={selectedSizes.includes(size)}
              onChange={() => onToggleSize(size)}
            />
            <span>{size} px</span>
          </label>
        ))}
      </div>
    </GlassPanel>
  );
}
