import { useId, useState, type FormEvent } from 'react';
import {
  AlertCircle,
  Copy,
  FileDown,
  Folder,
  RotateCcw,
  Server,
  Trash2,
  UploadCloud,
} from 'lucide-react';
import { useDropzone } from '../../hooks/useDropzone';
import { copyWithToast, type NotifyFn } from '../../lib/format';
import type { PreloadPathValidationItem } from '../../lib/types';
import { Button } from '../ui/Button';
import { DraftNumberInput } from '../ui/DraftNumberInput';
import { GlassPanel } from '../ui/GlassPanel';
import { SegmentedControl } from '../ui/SegmentedControl';
import { StatusPill } from '../ui/StatusPill';
import { Switch } from '../ui/Switch';

export interface PreloadQueuePanelProps {
  queue: PreloadPathValidationItem[];
  recursive: boolean;
  onRecursiveChange: (val: boolean) => void;
  multithreaded: boolean;
  onMultithreadedChange: (val: boolean) => void;
  threads: number;
  onThreadsChange: (val: number) => void;
  method: 'Sequentially' | 'Simultaneously';
  onMethodChange: (val: 'Sequentially' | 'Simultaneously') => void;
  maximumInstances: number;
  onMaximumInstancesChange: (val: number) => void;
  onPickFolders: () => void;
  onMergeValidatedItems: (items: PreloadPathValidationItem[]) => void;
  onAddRawPaths: (rawPaths: string[]) => Promise<void>;
  onRemovePath: (index: number) => void;
  onExportPaths: () => void;
  onNotify: NotifyFn;
}

export function PreloadQueuePanel({
  queue,
  recursive,
  onRecursiveChange,
  multithreaded,
  onMultithreadedChange,
  threads,
  onThreadsChange,
  method,
  onMethodChange,
  maximumInstances,
  onMaximumInstancesChange,
  onPickFolders,
  onMergeValidatedItems,
  onAddRawPaths,
  onRemovePath,
  onExportPaths,
  onNotify,
}: PreloadQueuePanelProps) {
  const [pathInput, setPathInput] = useState('');
  const addPathId = useId();
  const threadsId = useId();
  const maxInstancesId = useId();

  const { dropzoneProps } = useDropzone<HTMLButtonElement>({
    onItems: onMergeValidatedItems,
    onError: (msg) => onNotify('error', msg),
    errorMessage: 'Failed to resolve dropped items.',
  });

  const handleManualAdd = async (event: FormEvent) => {
    event.preventDefault();
    const lines = pathInput
      .split(/[\r\n]+/)
      .map((s) => s.trim())
      .filter(Boolean);
    if (lines.length === 0) return;
    await onAddRawPaths(lines);
    setPathInput('');
  };

  return (
    <div className="ds-stack-md">
      <button
        type="button"
        className="ds-dropzone"
        onClick={onPickFolders}
        {...dropzoneProps}
      >
        <span className="ds-dropzone-icon-wrap" aria-hidden="true">
          <UploadCloud size={28} strokeWidth={2} />
        </span>
        <span className="ds-dropzone-title">
          Drop folders here or click to browse
        </span>
        <span className="ds-dropzone-sub">
          Supports local drives, mapped letters, and UNC network shares
        </span>
      </button>

      <GlassPanel
        title="Staged Paths"
        actions={
          <Button
            variant="secondary"
            size="sm"
            onClick={onExportPaths}
            disabled={queue.length === 0}
          >
            <FileDown size={14} strokeWidth={2} aria-hidden="true" />
            <span>Export Paths (.txt)</span>
          </Button>
        }
      >
        <form onSubmit={(e) => void handleManualAdd(e)} className="ds-row">
          <div className="ds-field" style={{ flex: '1 1 260px' }}>
            <label htmlFor={addPathId} className="ds-label">
              Add Path Manually
            </label>
            <input
              id={addPathId}
              type="text"
              className="ds-input ds-mono"
              value={pathInput}
              onChange={(e) => setPathInput(e.target.value)}
              placeholder="D:\Photos or \\NAS\Media"
            />
          </div>
          <Button
            type="submit"
            variant="secondary"
            disabled={!pathInput.trim()}
            style={{ alignSelf: 'flex-end' }}
          >
            Add Path
          </Button>
        </form>

        {queue.length === 0 ? (
          <div className="ds-card ds-stack-sm" role="status">
            <p className="ds-resource-name">No folders staged yet</p>
            <p className="ds-hint">
              Drop folders onto the dropzone above, click Add Folder, or enter a
              path to build a preload batch.
            </p>
          </div>
        ) : (
          <ul className="ds-list">
            {queue.map((item, idx) => {
              const displayPath = item.normalizedPath || item.input;
              return (
                <li key={`${displayPath}-${idx}`} className="ds-resource-item">
                  <div className="ds-resource-lead">
                    <span className="ds-resource-avatar" aria-hidden="true">
                      {!item.valid ? (
                        <AlertCircle size={18} strokeWidth={2} />
                      ) : item.isNetwork ? (
                        <Server size={18} strokeWidth={2} />
                      ) : (
                        <Folder size={18} strokeWidth={2} />
                      )}
                    </span>
                    <div className="ds-stack-sm" style={{ minWidth: 0, flex: 1 }}>
                      <span className="ds-resource-name ds-mono ds-ellipsis">
                        {displayPath}
                      </span>
                      <div className="ds-row">
                        <StatusPill tone={item.valid ? 'active' : 'error'}>
                          {item.valid ? 'Valid' : 'Invalid'}
                        </StatusPill>
                        {item.isNetwork && (
                          <StatusPill tone="warning">Network/UNC</StatusPill>
                        )}
                      </div>
                    </div>
                  </div>

                  <div className="ds-resource-actions">
                    <Button
                      variant="ghost"
                      size="icon"
                      aria-label={`Copy ${displayPath}`}
                      onClick={() =>
                        void copyWithToast(
                          displayPath,
                          'Path copied to clipboard.',
                          onNotify
                        )
                      }
                    >
                      <Copy size={15} strokeWidth={2} aria-hidden="true" />
                    </Button>
                    <Button
                      variant="ghost"
                      size="icon"
                      aria-label={`Remove ${displayPath}`}
                      onClick={() => onRemovePath(idx)}
                    >
                      <Trash2 size={15} strokeWidth={2} aria-hidden="true" />
                    </Button>
                  </div>
                </li>
              );
            })}
          </ul>
        )}

        <hr className="ds-divider" />

        <div className="ds-stack-sm">
          <h3 className="ds-section-title">Execution Options</h3>
          <Switch
            label="Include Nested Directories (Recursive)"
            hint="Preload thumbnails inside all subdirectories of each staged folder."
            checked={recursive}
            onChange={onRecursiveChange}
          />

          <Switch
            label="Multi-Threaded"
            hint="Process thumbnails in parallel across multiple worker threads."
            checked={multithreaded}
            onChange={onMultithreadedChange}
          />

          <div className="ds-grid-2">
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
                  <RotateCcw size={13} strokeWidth={2} aria-hidden="true" />
                  <span>Auto</span>
                </Button>
              </div>
            </div>

            <div className="ds-field">
              <span className="ds-label">Execution Mode</span>
              <SegmentedControl
                ariaLabel="Execution Mode"
                value={method}
                onChange={onMethodChange}
                options={[
                  { value: 'Sequentially', label: 'Sequential' },
                  { value: 'Simultaneously', label: 'Simultaneous' },
                ]}
              />
            </div>
          </div>

          {method === 'Simultaneously' && (
            <div className="ds-field">
              <label htmlFor={maxInstancesId} className="ds-label">
                Max Parallel Instances (0 = Auto, 0-128)
              </label>
              <div className="ds-row">
                <DraftNumberInput
                  id={maxInstancesId}
                  min={0}
                  max={128}
                  fallback={0}
                  className="ds-input"
                  style={{ maxWidth: 220 }}
                  value={maximumInstances}
                  onCommit={onMaximumInstancesChange}
                />
                <Button
                  variant="secondary"
                  size="sm"
                  onClick={() => onMaximumInstancesChange(0)}
                >
                  Unlimited
                </Button>
              </div>
            </div>
          )}
        </div>
      </GlassPanel>
    </div>
  );
}
