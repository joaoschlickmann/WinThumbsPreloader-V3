import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type FormEvent,
} from 'react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type { BulkPreset, PreloadPathValidationItem } from '../lib/types';

function cleanRawPaths(rawPaths: string[]): string[] {
  return rawPaths
    .map((p) => p.trim().replace(/^"+|"+$/g, ''))
    .filter(Boolean);
}

function appendUniqueValidatedItems(
  existing: PreloadPathValidationItem[],
  incoming: PreloadPathValidationItem[]
): PreloadPathValidationItem[] {
  const next = [...existing];
  const seen = new Set(
    existing.map((item) => (item.normalizedPath ?? item.input).toLowerCase())
  );
  for (const item of incoming) {
    const key = (item.normalizedPath ?? item.input).toLowerCase();
    if (!key || seen.has(key)) continue;
    seen.add(key);
    next.push(item);
  }
  return next;
}

function clampInt(value: number, max: number): number {
  return Math.max(0, Math.min(max, Number(value) || 0));
}

export interface UsePreloadStateOptions {
  initialLaunchWarning: string | null;
  controlledQueue?: PreloadPathValidationItem[];
  onQueueChange?: (
    updater:
      | PreloadPathValidationItem[]
      | ((prev: PreloadPathValidationItem[]) => PreloadPathValidationItem[])
  ) => void;
  onNotify: NotifyFn;
}

export function usePreloadState({
  initialLaunchWarning,
  controlledQueue,
  onQueueChange,
  onNotify,
}: UsePreloadStateOptions) {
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
      setQueue((prev) => appendUniqueValidatedItems(prev, incoming));
    },
    [setQueue]
  );

  const addRawPaths = useCallback(
    async (rawPaths: string[]) => {
      const cleaned = cleanRawPaths(rawPaths);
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

  const getQueuePaths = () => queue.map((q) => q.normalizedPath ?? q.input);

  const handleExportPaths = async () => {
    try {
      const res = await bridge.preload.exportPaths(getQueuePaths());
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
        paths: getQueuePaths(),
        recursive,
        multithreaded,
        threads: clampInt(threads, 256),
        method,
        maximumInstances: clampInt(maximumInstances, 128),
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
        paths: getQueuePaths(),
        recursive,
        multiThreaded: multithreaded,
        threads: clampInt(threads, 256),
        maximumInstances: clampInt(maximumInstances, 128),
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
    const cleaned = cleanRawPaths(preset.paths);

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

    setPresetName(preset.name);
    setRecursive(preset.recursive);
    setMultithreaded(preset.multiThreaded);
    setThreads(preset.threads);
    setMethod(
      preset.method === 'Simultaneously' ? 'Simultaneously' : 'Sequentially'
    );
    setMaximumInstances(preset.maximumInstances);
    setQueue(appendUniqueValidatedItems([], validatedItems));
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

  return {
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
  };
}
