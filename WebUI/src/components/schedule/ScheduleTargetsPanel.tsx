import { useId } from 'react';
import { FolderPlus, HardDrive, RotateCcw } from 'lucide-react';
import type { DriveSortChoice, ScheduleDriveInfo } from '../../lib/types';
import { Button } from '../ui/Button';
import { GlassPanel } from '../ui/GlassPanel';
import { SegmentedControl } from '../ui/SegmentedControl';
import { Switch } from '../ui/Switch';

export interface ScheduleTargetsPanelProps {
  sortedDrives: ScheduleDriveInfo[];
  selectedDrives: string[];
  onToggleDrive: (letter: string) => void;
  onClearDrives: () => void;
  customPathsText: string;
  onCustomPathsTextChange: (text: string) => void;
  onAddCustomFolder: () => void;
  driveSelectionEnabled: boolean;
  onToggleDriveSelection: (nextEnabled: boolean) => void;
  driveSortChoice: DriveSortChoice;
  twentyFourHourMode: boolean;
  detailedTimeMode: boolean;
  onPreferenceChange: (patch: {
    driveSortChoice?: DriveSortChoice;
    twentyFourHourMode?: boolean;
    detailedTimeMode?: boolean;
  }) => void;
  onResetDisplayDefaults: () => void;
}

export function ScheduleTargetsPanel({
  sortedDrives,
  selectedDrives,
  onToggleDrive,
  onClearDrives,
  customPathsText,
  onCustomPathsTextChange,
  onAddCustomFolder,
  driveSelectionEnabled,
  onToggleDriveSelection,
  driveSortChoice,
  twentyFourHourMode,
  detailedTimeMode,
  onPreferenceChange,
  onResetDisplayDefaults,
}: ScheduleTargetsPanelProps) {
  const customPathsId = useId();

  return (
    <GlassPanel
      title="Target Drives &amp; Custom Paths"
      actions={
        <Button variant="ghost" size="sm" onClick={onResetDisplayDefaults}>
          <RotateCcw size={14} strokeWidth={2} aria-hidden="true" />
          <span>Reset Display Defaults</span>
        </Button>
      }
    >
      <div className="ds-card ds-stack-sm">
        <span className="ds-label">Display Preferences</span>
        <div className="ds-grid-2">
          <Switch
            label="Enable Drive Selection"
            hint="Show the A-Z drive grid. Disabling moves selected drives into Custom Paths."
            checked={driveSelectionEnabled}
            onChange={onToggleDriveSelection}
          />
          <Switch
            label="24-Hour Time"
            hint="Display start hours from 00:00 to 23:00 instead of 12-hour AM/PM."
            checked={twentyFourHourMode}
            onChange={(checked) =>
              onPreferenceChange({ twentyFourHourMode: checked })
            }
          />
          <Switch
            label="Detailed Time (Minutes)"
            hint="Show minute-level selection in addition to hourly steps."
            checked={detailedTimeMode}
            onChange={(checked) =>
              onPreferenceChange({ detailedTimeMode: checked })
            }
          />
          <div className="ds-field" style={{ justifyContent: 'center' }}>
            <span className="ds-label">Drive Sort Order</span>
            <SegmentedControl
              ariaLabel="Drive sort order"
              value={driveSortChoice}
              onChange={(nextSort) =>
                onPreferenceChange({ driveSortChoice: nextSort })
              }
              options={[
                { value: 'Vertical', label: 'Vertical' },
                { value: 'Horizontal', label: 'Horizontal' },
              ]}
            />
          </div>
        </div>
      </div>

      {driveSelectionEnabled && (
        <div className="ds-stack-sm">
          <div className="ds-row-between">
            <span className="ds-label">
              Drives A-Z ({selectedDrives.length} selected)
            </span>
            {selectedDrives.length > 0 && (
              <Button variant="ghost" size="sm" onClick={onClearDrives}>
                Clear Drives
              </Button>
            )}
          </div>
          <div
            className={`ds-drive-grid ${
              driveSortChoice === 'Horizontal'
                ? 'ds-drive-grid-horizontal'
                : 'ds-drive-grid-vertical'
            }`}
          >
            {sortedDrives.map((drive) => {
              const pressed = selectedDrives.includes(drive.letter);
              const meta = drive.isMounted
                ? drive.label
                  ? `${drive.driveType} · ${drive.label}`
                  : drive.driveType
                : 'Unmounted';
              return (
                <button
                  key={drive.letter}
                  type="button"
                  aria-pressed={pressed}
                  className="ds-drive-btn"
                  onClick={() => onToggleDrive(drive.letter)}
                >
                  <span className="ds-row" style={{ gap: 6 }}>
                    <HardDrive size={14} strokeWidth={2} aria-hidden="true" />
                    <span className="ds-drive-letter">{drive.root}</span>
                  </span>
                  <span className="ds-drive-meta ds-ellipsis">{meta}</span>
                </button>
              );
            })}
          </div>
        </div>
      )}

      <div className="ds-field">
        <div className="ds-row-between">
          <label htmlFor={customPathsId} className="ds-label">
            Custom Paths (One per line)
          </label>
          <Button variant="secondary" size="sm" onClick={onAddCustomFolder}>
            <FolderPlus size={14} strokeWidth={2} aria-hidden="true" />
            <span>Add Folder</span>
          </Button>
        </div>
        <textarea
          id={customPathsId}
          className="ds-textarea ds-mono"
          rows={4}
          value={customPathsText}
          onChange={(e) => onCustomPathsTextChange(e.target.value)}
          placeholder="D:\Media\Incoming&#10;\\NAS\Photos"
        />
      </div>
    </GlassPanel>
  );
}
