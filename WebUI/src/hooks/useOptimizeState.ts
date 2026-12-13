import { useCallback, useEffect, useMemo, useState } from 'react';
import { bridge } from '../lib/bridge';
import type { NotifyFn } from '../lib/format';
import type {
  OptimizerActionResult,
  OptimizerProfileDto,
  OptimizerStateDto,
} from '../lib/types';

export type OptimizerTab = 'cacheNetwork' | 'explorer' | 'shell';

export const OPTIMIZER_PROFILE_KEYS: Record<string, keyof OptimizerProfileDto> =
  {
    enforceOnStartup: 'enforceOnStartup',
    preventThumbCacheCleanup: 'preventThumbCacheCleanup',
    clearDiskCleanupFlags: 'clearDiskCleanupFlags',
    disableSilentCleanupTask: 'disableSilentCleanupTask',
    disableNetworkThumbsDb: 'disableNetworkThumbsDb',
    forceThumbnailPreviews: 'forceThumbnailPreviews',
    disableFolderTypeDiscovery: 'disableFolderTypeDiscovery',
    expandBagMruSize: 'expandBagMruSize',
    expandIconCache: 'expandIconCache',
  };

export interface UseOptimizeStateOptions {
  onOptimizerUpdated?: (next: OptimizerStateDto) => void;
  onNotify: NotifyFn;
}

export function useOptimizeState({
  onOptimizerUpdated,
  onNotify,
}: UseOptimizeStateOptions) {
  const [state, setState] = useState<OptimizerStateDto | null>(null);
  const [draftProfile, setDraftProfile] = useState<OptimizerProfileDto | null>(
    null
  );
  const [activeTab, setActiveTab] = useState<OptimizerTab>('cacheNetwork');
  const [expandedIds, setExpandedIds] = useState<Record<string, boolean>>({});
  const [busyAction, setBusyAction] = useState<string | null>(null);
  const [confirmAction, setConfirmAction] = useState<
    null | 'restartExplorer' | 'restoreDefaults'
  >(null);

  const syncOptimizerState = useCallback(
    (next: OptimizerStateDto) => {
      setState(next);
      setDraftProfile(next.profile);
      onOptimizerUpdated?.(next);
    },
    [onOptimizerUpdated]
  );

  const loadState = useCallback(async () => {
    try {
      const next = await bridge.optimizer.getState();
      syncOptimizerState(next);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error
          ? err.message
          : 'Failed to inspect Windows optimization state.'
      );
    }
  }, [onNotify, syncOptimizerState]);

  useEffect(() => {
    void loadState();
  }, [loadState]);

  const toggleDisclosure = (id: string) => {
    setExpandedIds((prev) => ({ ...prev, [id]: !prev[id] }));
  };

  const setProfileField = <K extends keyof OptimizerProfileDto>(
    key: K,
    value: OptimizerProfileDto[K]
  ) => {
    setDraftProfile((prev) => (prev ? { ...prev, [key]: value } : prev));
  };

  const handleLoadRecommended = async () => {
    setBusyAction('recommended');
    try {
      const rec = await bridge.optimizer.getRecommended();
      setDraftProfile(rec);
      onNotify(
        'info',
        'Recommended optimization profile loaded. Click Apply Optimizations to save.'
      );
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error
          ? err.message
          : 'Failed to load recommended profile.'
      );
    } finally {
      setBusyAction(null);
    }
  };

  const handleApply = async (elevateViaUac: boolean) => {
    if (!draftProfile) return;
    setBusyAction(elevateViaUac ? 'elevateApply' : 'apply');
    try {
      const res = await bridge.optimizer.apply(draftProfile, elevateViaUac);
      if (res.state) {
        syncOptimizerState(res.state);
      }
      onNotify(
        res.ok
          ? res.requiresElevationForFullCoverage
            ? 'warning'
            : 'info'
          : res.uacCancelled
            ? 'warning'
            : 'error',
        res.message
      );
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Failed to apply optimizations.'
      );
    } finally {
      setBusyAction(null);
    }
  };

  const runShellTool = async (
    actionKey: string,
    fn: () => Promise<OptimizerActionResult>
  ) => {
    setBusyAction(actionKey);
    try {
      const res = await fn();
      if (res.state) {
        syncOptimizerState(res.state);
      }
      onNotify(res.ok ? 'info' : 'error', res.message);
    } catch (err) {
      onNotify(
        'error',
        err instanceof Error ? err.message : 'Shell action failed.'
      );
    } finally {
      setBusyAction(null);
    }
  };

  const needsElevationForDraft = useMemo(() => {
    if (!draftProfile || state?.isElevated) return false;
    return (
      draftProfile.preventThumbCacheCleanup ||
      draftProfile.clearDiskCleanupFlags ||
      draftProfile.disableSilentCleanupTask ||
      draftProfile.expandIconCache
    );
  }, [draftProfile, state?.isElevated]);

  const tabTweaks = useMemo(() => {
    return (state?.tweaks ?? []).filter((t) => t.tab === activeTab);
  }, [activeTab, state?.tweaks]);

  const startupTweak = useMemo(
    () => (state?.tweaks ?? []).find((t) => t.id === 'enforceOnStartup'),
    [state?.tweaks]
  );

  const shellToolMap = useMemo(() => {
    const map: Record<
      string,
      NonNullable<typeof state>['shellTools'][number]
    > = {};
    for (const tool of state?.shellTools ?? []) {
      map[tool.id] = tool;
    }
    return map;
  }, [state]);

  return {
    state,
    draftProfile,
    activeTab,
    setActiveTab,
    expandedIds,
    busyAction,
    confirmAction,
    setConfirmAction,
    toggleDisclosure,
    setProfileField,
    handleLoadRecommended,
    handleApply,
    runShellTool,
    needsElevationForDraft,
    tabTweaks,
    startupTweak,
    shellToolMap,
  };
}
