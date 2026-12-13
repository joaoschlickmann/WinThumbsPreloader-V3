import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type FormEvent,
} from 'react';
import { AlertCircle, FolderPlus, Play, Trash2 } from 'lucide-react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type { BulkPreset, PreloadPathValidationItem } from '../lib/types';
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
  const [launchWarning, setLaunchWarning] = useState<string | null>(
    initialLaunchWarning
  );
  const [localQueue, setLocalQueue] = useState<PreloadPathValidationItem[]>([]);
  const queue = controlledQueue ?? localQueue;
  const setQueue = onQueueChange ?? setLocalQueue;

  const [recursive, setRecursive] = useState(true);
  const [multithreaded, setMultithreaded] = useState(true);
  const [threads, setThreads] = useState(0);
  const [method, setMethod] = useState<'Sequentially' | 'Simultaneously'>(
    'Sequentially'
  );
  const [maximumInstances, setMaximumInstances] = useState(0);

  const [presets, setPresets] = useState<BulkPreset[]>([]);
  const [presetName, setPresetName] = useState('');
  const [presetPendingDelete, setPresetPendingDelete] = useState<string | null>(
    null
  );

  const [starting, setStarting] = useState(false);
  const [savingPreset, setSavingPreset] = useState(false);
  const [confirmPartialRun, setConfirmPartialRun] = useState<{
    message: string;
    invalidPaths: string[];
  } | null>(null);

  const presetLoadSeqRef = useRef(0);

  useEffect(() => {
    setLaunchWarning(initialLaunchWarning);
  }, [initialLaunchWarning]);

  useEffect(() => {
    let active = true;
    bridge.preload
      .getState()
      .then((state) => {
        if (!active) return;
        setMultithreaded(state.defaultMultithreaded);
        setThreads(state.defaultThreadCount);
        setPresets(state.savedPresets);
        if (state.invalidLaunchPathWarning) {
          setLaunchWarning(state.invalidLaunchPathWarning);
        }
      })
      .catch((err) => {
        if (!active) return;
        onNotify(
          'error',
          err instanceof Error ? err.message : 'Failed to load preload state.'
        );
      });
    return () => {
      active = false;
    };
  }, [onNotify]);

  const mergeValidatedItems = useCallback(
    (incoming: PreloadPathValidationItem[]) => {
      if (incoming.length === 0) return;
      setQueue((prev) => {
        const next = [...prev];
        const seen = new Set(
          prev.map((item) =>
            (item.normalizedPath ?? item.input).toLowerCase()
          )
        );
        for (const item of incoming) {
          const key = (item.normalizedPath ?? item.input).toLowerCase();
          if (!key || seen.has(key)) continue;
          seen.add(key);
          next.push(item);
        }
        return next;
      });
    },
    [setQueue]
  );

  const addRawPaths = useCallback(
    async (rawPaths: string[]) => {
      const cleaned = rawPaths
        .map((p) => p.trim().replace(/^"+|"+$/g, ''))
        .filter(Boolean);
      if (cleaned.length === 0) return;
      try {
        const res = await bridge.preload.validatePaths(cleaned);
        mergeValidatedItems(res.items);
      } catch (err) {
        onNotify(
          'error',
          err instanceof Error ? err.message : 'Failed to validate paths.'
        );
      }
    },
    [mergeValidatedItems, onNotify]
  );

  const handlePickFolders = async () => {
    try {
      const picked = await bridge.preload.pickFolder(true);
      if (!picked.cancelled && picked.paths.length > 0) {
        await addRawPaths(picked.paths);
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Folder selection failed.'
      );
    }
  };

  const handleRemovePath = (index: number) => {
    setQueue((prev) => prev.filter((_, idx) => idx !== index));
  };

  const handleClearQueue = () => {
    presetLoadSeqRef.current += 1;
    setQueue([]);
  };

  const handleExportPaths = async () => {
    const paths = queue.map((q) => q.normalizedPath ?? q.input);
    try {
      const res = await bridge.preload.exportPaths(paths);
      if (!res.cancelled) {
        onNotify(res.ok ? 'info' : 'error', res.message);
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to export paths.'
      );
    }
  };

  const executeStart = async (skipInvalid: boolean) => {
    setStarting(true);
    try {
      const res = await bridge.preload.start({
        paths: queue.map((q) => q.normalizedPath ?? q.input),
        recursive,
        multithreaded,
        threads: Math.max(0, Math.min(256, Number(threads) || 0)),
        method,
        maximumInstances: Math.max(
          0,
          Math.min(128, Number(maximumInstances) || 0)
        ),
        skipInvalid,
      });

      if (res.requiresConfirmation) {
        setConfirmPartialRun({
          message: res.message,
          invalidPaths: res.invalidPaths,
        });
        return;
      }

      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to start preloader.'
      );
    } finally {
      setStarting(false);
    }
  };

  const handleSavePreset = async (event: FormEvent) => {
    event.preventDefault();
    const trimmed = presetName.trim();
    if (!trimmed) {
      onNotify('warning', 'Please enter a name for the preset.');
      return;
    }
    if (queue.length === 0) {
      onNotify('warning', 'Add at least one path before saving a preset.');
      return;
    }
    setSavingPreset(true);
    try {
      const res = await bridge.preload.savePreset({
        name: trimmed,
        paths: queue.map((q) => q.normalizedPath ?? q.input),
        recursive,
        multiThreaded: multithreaded,
        threads: Math.max(0, Math.min(256, Number(threads) || 0)),
        maximumInstances: Math.max(
          0,
          Math.min(128, Number(maximumInstances) || 0)
        ),
        method,
      });
      setPresets(res.savedPresets);
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to save preset.'
      );
    } finally {
      setSavingPreset(false);
    }
  };

  const handleLoadPreset = async (preset: BulkPreset) => {
    const seq = ++presetLoadSeqRef.current;
    const cleaned = preset.paths
      .map((p) => p.trim().replace(/^"+|"+$/g, ''))
      .filter(Boolean);

    let validatedItems: PreloadPathValidationItem[] = [];
    if (cleaned.length > 0) {
      try {
        const res = await bridge.preload.validatePaths(cleaned);
        validatedItems = res.items;
      } catch (err) {
        if (presetLoadSeqRef.current === seq) {
          onNotify(
            'error',
            err instanceof Error ? err.message : 'Failed to validate preset paths.'
          );
        }
        return;
      }
    }

    if (presetLoadSeqRef.current !== seq) {
      return;
    }

    const seen = new Set<string>();
    const deduped: PreloadPathValidationItem[] = [];
    for (const item of validatedItems) {
      const key = (item.normalizedPath ?? item.input).toLowerCase();
      if (!key || seen.has(key)) continue;
      seen.add(key);
      deduped.push(item);
    }

    setPresetName(preset.name);
    setRecursive(preset.recursive);
    setMultithreaded(preset.multiThreaded);
    setThreads(preset.threads);
    setMethod(
      preset.method === 'Simultaneously' ? 'Simultaneously' : 'Sequentially'
    );
    setMaximumInstances(preset.maximumInstances);
    setQueue(deduped);
    onNotify('info', `Loaded preset '${preset.name}'.`);
  };

  const handleDeletePresetConfirmed = async () => {
    if (!presetPendingDelete) return;
    const target = presetPendingDelete;
    setPresetPendingDelete(null);
    try {
      const res = await bridge.preload.deletePreset(target);
      setPresets(res.savedPresets);
      if (presetName.trim().toLowerCase() === target.toLowerCase()) {
        setPresetName('');
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to delete preset.'
      );
    }
  };

  const handleExportPresets = async () => {
    try {
      const res = await bridge.preload.exportPresets();
      if (!res.cancelled) {
        onNotify(res.ok ? 'info' : 'error', res.message);
      }
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to export presets.'
      );
    }
  };

  const validCount = useMemo(
    () => queue.filter((item) => item.valid).length,
    [queue]
  );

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
