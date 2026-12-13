import { AlertCircle, FolderPlus, Play, Trash2 } from 'lucide-react';
import { usePreloadState } from '../hooks/usePreloadState';
import type { NotifyFn } from '../lib/format';
import type { PreloadPathValidationItem } from '../lib/types';
import { PreloadPresetsPanel } from '../components/preload/PreloadPresetsPanel';
import { PreloadQueuePanel } from '../components/preload/PreloadQueuePanel';
import { Button } from '../components/ui/Button';
import { ConfirmDialog } from '../components/ui/ModalDialog';
import { StatusPill } from '../components/ui/StatusPill';

export interface PreloadViewProps {
  initialLaunchWarning: string | null;
  onDismissLaunchWarning?: () => void;
  queue?: PreloadPathValidationItem[];
  onQueueChange?: (
    updater:
      | PreloadPathValidationItem[]
      | ((prev: PreloadPathValidationItem[]) => PreloadPathValidationItem[])
  ) => void;
  onNotify: NotifyFn;
}

export function PreloadView({
  initialLaunchWarning,
  onDismissLaunchWarning,
  queue: controlledQueue,
  onQueueChange,
  onNotify,
}: PreloadViewProps) {
  const {
    launchWarning,
    setLaunchWarning,
    queue,
    recursive,
    setRecursive,
    multithreaded,
    setMultithreaded,
    threads,
    setThreads,
    method,
    setMethod,
    maximumInstances,
    setMaximumInstances,
    presets,
    presetName,
    setPresetName,
    presetPendingDelete,
    setPresetPendingDelete,
    starting,
    savingPreset,
    confirmPartialRun,
    setConfirmPartialRun,
    validCount,
    mergeValidatedItems,
    addRawPaths,
    handlePickFolders,
    handleRemovePath,
    handleClearQueue,
    handleExportPaths,
    executeStart,
    handleSavePreset,
    handleLoadPreset,
    handleDeletePresetConfirmed,
    handleExportPresets,
  } = usePreloadState({
    initialLaunchWarning,
    controlledQueue,
    onQueueChange,
    onNotify,
  });

  return (
    <div className="ds-stack-md">
      <div className="ds-page-header">
        <div>
          <h1 id="main-heading" tabIndex={-1} className="ds-title">
            Preload &amp; Batch Queue
          </h1>
          <p className="ds-subtitle">
            Stage folders, drives, or network shares to generate Windows Explorer
            thumbnails ahead of browsing.
          </p>
        </div>
        <div className="ds-primary-actions">
          <StatusPill tone={validCount > 0 ? 'ok' : 'neutral'}>
            {queue.length} Staged ({validCount} Valid)
          </StatusPill>
          <Button variant="secondary" onClick={() => void handlePickFolders()}>
            <FolderPlus size={14} strokeWidth={2} aria-hidden="true" />
            <span>Add Folder</span>
          </Button>
          <Button
            variant="primary"
            disabled={queue.length === 0}
            loading={starting}
            loadingLabel="Launching..."
            onClick={() => void executeStart(false)}
          >
            <Play size={15} strokeWidth={2} aria-hidden="true" />
            <span>Start Preloading</span>
          </Button>
        </div>
      </div>

      {launchWarning && (
        <div role="alert" className="ds-alert">
          <div className="ds-alert-body">
            <AlertCircle size={18} strokeWidth={2} aria-hidden="true" />
            <div>
              <strong>Invalid command-line path ignored:</strong>{' '}
              <span className="ds-mono">{launchWarning}</span>
            </div>
          </div>
          <Button
            variant="ghost"
            size="sm"
            onClick={() => {
              setLaunchWarning(null);
              onDismissLaunchWarning?.();
            }}
          >
            Dismiss
          </Button>
        </div>
      )}

      <div className="ds-preload-layout">
        <PreloadQueuePanel
          queue={queue}
          recursive={recursive}
          onRecursiveChange={setRecursive}
          multithreaded={multithreaded}
          onMultithreadedChange={setMultithreaded}
          threads={threads}
          onThreadsChange={setThreads}
          method={method}
          onMethodChange={setMethod}
          maximumInstances={maximumInstances}
          onMaximumInstancesChange={setMaximumInstances}
          onPickFolders={() => void handlePickFolders()}
          onMergeValidatedItems={mergeValidatedItems}
          onAddRawPaths={addRawPaths}
          onRemovePath={handleRemovePath}
          onExportPaths={() => void handleExportPaths()}
          onNotify={onNotify}
        />

        <PreloadPresetsPanel
          presets={presets}
          presetName={presetName}
          onPresetNameChange={setPresetName}
          savingPreset={savingPreset}
          onSavePreset={(e) => void handleSavePreset(e)}
          onLoadPreset={(preset) => void handleLoadPreset(preset)}
          onRequestDeletePreset={setPresetPendingDelete}
          onExportPresets={() => void handleExportPresets()}
        />
      </div>

      <section className="ds-danger-zone" aria-label="Queue cleanup">
        <div className="ds-danger-zone-meta">
          <h2 className="ds-danger-zone-title">Queue Cleanup</h2>
          <p className="ds-hint">
            Clear all staged folders from the current batch queue without removing
            saved presets.
          </p>
        </div>
        <Button
          variant="danger"
          size="sm"
          onClick={handleClearQueue}
          disabled={queue.length === 0}
        >
          <Trash2 size={14} strokeWidth={2} aria-hidden="true" />
          <span>Clear All</span>
        </Button>
      </section>

      <ConfirmDialog
        open={Boolean(confirmPartialRun)}
        title="Some paths could not be accessed"
        description={
          confirmPartialRun?.message ??
          'Some staged paths were invalid. Continue with the remaining valid paths?'
        }
        confirmLabel="Continue with valid paths"
        onConfirm={() => {
          setConfirmPartialRun(null);
          void executeStart(true);
        }}
        onCancel={() => setConfirmPartialRun(null)}
      >
        {confirmPartialRun && confirmPartialRun.invalidPaths.length > 0 && (
          <ul className="ds-code-list">
            {confirmPartialRun.invalidPaths.map((p) => (
              <li key={p}>{p}</li>
            ))}
          </ul>
        )}
      </ConfirmDialog>

      <ConfirmDialog
        open={Boolean(presetPendingDelete)}
        title="Delete saved preset?"
        description={`Remove '${presetPendingDelete ?? ''}' from your saved preload presets?`}
        confirmLabel="Delete Preset"
        destructive
        onConfirm={() => void handleDeletePresetConfirmed()}
        onCancel={() => setPresetPendingDelete(null)}
      />
    </div>
  );
}
