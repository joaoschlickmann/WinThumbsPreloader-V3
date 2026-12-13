import { useId } from 'react';
import { Save } from 'lucide-react';
import { bridge } from '../../lib/bridge';
import type {
  BackupRestoreSafetyMode,
  CacheOperationSummary,
  CacheSizeFormat,
  CacheSnapshot,
  ExplorerCloseFrequency,
  ExplorerDeletionMethod,
} from '../../lib/types';
import { Button } from '../ui/Button';
import { DraftNumberInput } from '../ui/DraftNumberInput';
import { GlassPanel } from '../ui/GlassPanel';
import { Switch } from '../ui/Switch';

export interface CachePolicyPanelProps {
  snapshot: CacheSnapshot | null;
  controlsLocked: boolean;
  hasBackupPath: boolean;
  mutatingAction: string | null;
  backupFolderInput: string;
  onBackupFolderInputChange: (val: string) => void;
  safetyMode: BackupRestoreSafetyMode;
  onSafetyModeChange: (val: BackupRestoreSafetyMode) => void;
  deletionMethod: ExplorerDeletionMethod;
  onDeletionMethodChange: (val: ExplorerDeletionMethod) => void;
  closeFrequency: ExplorerCloseFrequency;
  onCloseFrequencyChange: (val: ExplorerCloseFrequency) => void;
  sizeFormat: CacheSizeFormat;
  onSizeFormatChange: (val: CacheSizeFormat) => void;
  refreshIntervalMs: number;
  onRefreshIntervalMsChange: (val: number) => void;
  autoBackupIntervalSec: number;
  onAutoBackupIntervalSecChange: (val: number) => void;
  autoRestoreIntervalSec: number;
  onAutoRestoreIntervalSecChange: (val: number) => void;
  onRunCacheOp: (
    actionKey: string,
    fn: () => Promise<CacheOperationSummary>
  ) => void;
  onPickBackupFolder: () => void;
  onSetBackupFolder: (targetPath: string | null) => void;
  onSavePolicy: () => void;
}

export function CachePolicyPanel({
  snapshot,
  controlsLocked,
  hasBackupPath,
  mutatingAction,
  backupFolderInput,
  onBackupFolderInputChange,
  safetyMode,
  onSafetyModeChange,
  deletionMethod,
  onDeletionMethodChange,
  closeFrequency,
  onCloseFrequencyChange,
  sizeFormat,
  onSizeFormatChange,
  refreshIntervalMs,
  onRefreshIntervalMsChange,
  autoBackupIntervalSec,
  onAutoBackupIntervalSecChange,
  autoRestoreIntervalSec,
  onAutoRestoreIntervalSecChange,
  onRunCacheOp,
  onPickBackupFolder,
  onSetBackupFolder,
  onSavePolicy,
}: CachePolicyPanelProps) {
  const backupFolderId = useId();
  const safetyId = useId();
  const deletionId = useId();
  const closeFreqId = useId();
  const formatId = useId();
  const refreshId = useId();
  const autoBackupIntId = useId();
  const autoRestoreIntId = useId();

  return (
    <>
      <GlassPanel title="Automation &amp; Protection">
        <Switch
          label="Start with Windows"
          hint="Launch WinThumbsPreloader minimized to the tray at user sign-in."
          checked={snapshot?.startWithWindows ?? false}
          disabled={controlsLocked}
          onChange={(checked) =>
            onRunCacheOp('startup', () =>
              bridge.cache.setStartWithWindows(checked)
            )
          }
        />
        <hr className="ds-divider" />
        <Switch
          label="Auto Backup"
          hint={
            hasBackupPath
              ? 'Periodically back up Explorer thumbcache files whenever the cache grows.'
              : 'Select and save a backup folder below to enable Auto Backup.'
          }
          checked={snapshot?.autoBackup ?? false}
          disabled={!hasBackupPath || controlsLocked}
          onChange={(checked) =>
            onRunCacheOp('autoBackup', () =>
              bridge.cache.setAutoFlags({ autoBackup: checked })
            )
          }
        />
        <hr className="ds-divider" />
        <Switch
          label="Auto Restore"
          hint={
            hasBackupPath
              ? 'Automatically restore thumbnail cache databases when Explorer shrinks below backup.'
              : 'Select and save a backup folder below to enable Auto Restore.'
          }
          checked={snapshot?.autoRestore ?? false}
          disabled={!hasBackupPath || controlsLocked}
          onChange={(checked) =>
            onRunCacheOp('autoRestore', () =>
              bridge.cache.setAutoFlags({ autoRestore: checked })
            )
          }
        />
        <hr className="ds-divider" />
        <Switch
          label="Alert on Cache Reset"
          hint="Show an alert when Windows wipes or shrinks the Explorer thumbnail cache."
          checked={snapshot?.alertOnReset ?? false}
          disabled={controlsLocked}
          onChange={(checked) =>
            onRunCacheOp('alertOnReset', () =>
              bridge.cache.setAutoFlags({ alertOnReset: checked })
            )
          }
        />
        <hr className="ds-divider" />
        <Switch
          label="Auto Backup After Preload"
          hint="Trigger a cache backup right after a preload run finishes."
          checked={snapshot?.autoBackupAfterPreload ?? true}
          disabled={controlsLocked}
          onChange={(checked) =>
            onRunCacheOp('autoBackupPreload', () =>
              bridge.cache.saveAdvanced({ autoBackupAfterPreload: checked })
            )
          }
        />
      </GlassPanel>

      <GlassPanel title="Backup Location &amp; Advanced Policy">
        <div className="ds-field">
          <label htmlFor={backupFolderId} className="ds-label">
            Backup Folder Path
          </label>
          <div className="ds-row">
            <input
              id={backupFolderId}
              type="text"
              className="ds-input ds-mono"
              style={{ flex: '1 1 300px' }}
              disabled={controlsLocked}
              value={backupFolderInput}
              onChange={(e) => onBackupFolderInputChange(e.target.value)}
              placeholder="Choose a writable backup folder..."
            />
            <Button
              variant="secondary"
              disabled={controlsLocked}
              onClick={onPickBackupFolder}
            >
              Browse
            </Button>
            <Button
              variant="secondary"
              disabled={controlsLocked}
              onClick={() =>
                onSetBackupFolder(snapshot?.recommendedDefaultBackupPath ?? '')
              }
            >
              Use Recommended Default
            </Button>
            <Button
              variant="primary"
              disabled={controlsLocked}
              onClick={() => onSetBackupFolder(backupFolderInput)}
            >
              Save Folder
            </Button>
            <Button
              variant="ghost"
              disabled={controlsLocked}
              onClick={() => onSetBackupFolder('')}
            >
              Clear Path
            </Button>
          </div>
        </div>

        <hr className="ds-divider" />

        <div className="ds-grid-2">
          <div className="ds-field">
            <label htmlFor={safetyId} className="ds-label">
              Backup / Restore Safety
            </label>
            <select
              id={safetyId}
              className="ds-select"
              disabled={controlsLocked}
              value={safetyMode}
              onChange={(e) =>
                onSafetyModeChange(e.target.value as BackupRestoreSafetyMode)
              }
            >
              <option value="Allow Partial Copy">Allow Partial Copy</option>
              <option value="Require Full Copy">Require Full Copy</option>
            </select>
          </div>

          <div className="ds-field">
            <label htmlFor={deletionId} className="ds-label">
              Deletion Method
            </label>
            <select
              id={deletionId}
              className="ds-select"
              disabled={controlsLocked}
              value={deletionMethod}
              onChange={(e) =>
                onDeletionMethodChange(e.target.value as ExplorerDeletionMethod)
              }
            >
              <option value="Manual Deletion">Manual Deletion</option>
              <option value="Disk Cleanup">Disk Cleanup</option>
            </select>
          </div>

          <div className="ds-field">
            <label htmlFor={closeFreqId} className="ds-label">
              Explorer Close Frequency
            </label>
            <select
              id={closeFreqId}
              className="ds-select"
              disabled={controlsLocked}
              value={closeFrequency}
              onChange={(e) =>
                onCloseFrequencyChange(e.target.value as ExplorerCloseFrequency)
              }
            >
              <option value="On Every File">On Every File</option>
              <option value="On Deletion Start">On Deletion Start</option>
            </select>
          </div>

          <div className="ds-field">
            <label htmlFor={formatId} className="ds-label">
              Size Display Format
            </label>
            <select
              id={formatId}
              className="ds-select"
              disabled={controlsLocked}
              value={sizeFormat}
              onChange={(e) =>
                onSizeFormatChange(e.target.value as CacheSizeFormat)
              }
            >
              <option value="Auto">Auto</option>
              <option value="KB">KB</option>
              <option value="MB">MB</option>
              <option value="GB">GB</option>
            </select>
          </div>

          <div className="ds-field">
            <label htmlFor={refreshId} className="ds-label">
              Refresh Interval (50-60000 ms)
            </label>
            <DraftNumberInput
              id={refreshId}
              min={50}
              max={60000}
              fallback={250}
              disabled={controlsLocked}
              className="ds-input"
              value={refreshIntervalMs}
              onCommit={onRefreshIntervalMsChange}
            />
          </div>

          <div className="ds-field">
            <label htmlFor={autoBackupIntId} className="ds-label">
              Auto Backup Interval (1-3600 s)
            </label>
            <DraftNumberInput
              id={autoBackupIntId}
              min={1}
              max={3600}
              fallback={5}
              disabled={controlsLocked}
              className="ds-input"
              value={autoBackupIntervalSec}
              onCommit={onAutoBackupIntervalSecChange}
            />
          </div>

          <div className="ds-field">
            <label htmlFor={autoRestoreIntId} className="ds-label">
              Auto Restore Interval (1-3600 s)
            </label>
            <DraftNumberInput
              id={autoRestoreIntId}
              min={1}
              max={3600}
              fallback={5}
              disabled={controlsLocked}
              className="ds-input"
              value={autoRestoreIntervalSec}
              onCommit={onAutoRestoreIntervalSecChange}
            />
          </div>
        </div>

        <div className="ds-row-between">
          <span className="ds-hint">
            Policy settings apply immediately to background telemetry, auto
            backup, and Explorer cache clearing.
          </span>
          <Button
            variant="primary"
            disabled={controlsLocked}
            loading={mutatingAction === 'savePolicy'}
            onClick={onSavePolicy}
          >
            <Save size={14} strokeWidth={2} aria-hidden="true" />
            <span>Save Policy</span>
          </Button>
        </div>
      </GlassPanel>
    </>
  );
}
