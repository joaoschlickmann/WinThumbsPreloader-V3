import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react';
import { bridge, subscribe } from '../lib/bridge';
import type {
  CacheProgressEvent,
  CacheResetEvent,
  CacheSnapshot,
  OrphanJobStatusDto,
} from '../lib/types';

export function areCacheSnapshotsEqual(
  a: CacheSnapshot | null,
  b: CacheSnapshot | null
): boolean {
  if (a === b) return true;
  if (!a || !b) return false;

  if (
    a.explorerSizeBytes !== b.explorerSizeBytes ||
    a.explorerSizeFormatted !== b.explorerSizeFormatted ||
    a.backupSizeBytesNullable !== b.backupSizeBytesNullable ||
    a.backupSizeFormatted !== b.backupSizeFormatted ||
    a.backupFolderPath !== b.backupFolderPath ||
    a.recommendedDefaultBackupPath !== b.recommendedDefaultBackupPath ||
    a.lastBackupDateTimeIso !== b.lastBackupDateTimeIso ||
    a.resetRecognized !== b.resetRecognized ||
    a.backupLargerThanExplorer !== b.backupLargerThanExplorer ||
    a.lockHeld !== b.lockHeld ||
    a.startWithWindows !== b.startWithWindows ||
    a.autoBackup !== b.autoBackup ||
    a.autoRestore !== b.autoRestore ||
    a.alertOnReset !== b.alertOnReset ||
    a.autoBackupAfterPreload !== b.autoBackupAfterPreload ||
    a.backupRestoreClearSafety !== b.backupRestoreClearSafety ||
    a.explorerCacheDeletionMethod !== b.explorerCacheDeletionMethod ||
    a.explorerCloseFrequency !== b.explorerCloseFrequency ||
    a.cacheSizeFormat !== b.cacheSizeFormat ||
    a.cacheUpdateIntervalMs !== b.cacheUpdateIntervalMs ||
    a.autoBackupIntervalMs !== b.autoBackupIntervalMs ||
    a.autoRestoreIntervalMs !== b.autoRestoreIntervalMs
  ) {
    return false;
  }

  const fa = a.backupFolderStatus;
  const fb = b.backupFolderStatus;
  if (
    fa.status !== fb.status ||
    fa.message !== fb.message ||
    fa.normalizedPath !== fb.normalizedPath ||
    fa.isRunningAsAdmin !== fb.isRunningAsAdmin ||
    fa.canUseForBackup !== fb.canUseForBackup
  ) {
    return false;
  }

  if (a.buckets.length !== b.buckets.length) {
    return false;
  }
  for (let i = 0; i < a.buckets.length; i++) {
    const ba = a.buckets[i];
    const bb = b.buckets[i];
    if (
      ba.size !== bb.size ||
      ba.sizeBytes !== bb.sizeBytes ||
      ba.softLimitBytes !== bb.softLimitBytes ||
      ba.saturated !== bb.saturated
    ) {
      return false;
    }
  }

  return true;
}

export interface CacheTelemetryContextValue {
  cacheSnapshot: CacheSnapshot | null;
  setCacheSnapshot: (next: CacheSnapshot | null) => void;
  cacheProgress: CacheProgressEvent | null;
  clearCacheProgress: () => void;
  orphanStatus: OrphanJobStatusDto | null;
  setOrphanStatus: (next: OrphanJobStatusDto | null) => void;
}

const DEFAULT_CONTEXT: CacheTelemetryContextValue = {
  cacheSnapshot: null,
  setCacheSnapshot: () => {},
  cacheProgress: null,
  clearCacheProgress: () => {},
  orphanStatus: null,
  setOrphanStatus: () => {},
};

const CacheTelemetryContext =
  createContext<CacheTelemetryContextValue>(DEFAULT_CONTEXT);

export interface CacheTelemetryProviderProps {
  onNotify?: (tone: 'info' | 'warning' | 'error', message: string) => void;
  children: ReactNode;
}

export function CacheTelemetryProvider({
  onNotify,
  children,
}: CacheTelemetryProviderProps) {
  const [cacheSnapshot, setCacheSnapshotState] =
    useState<CacheSnapshot | null>(null);
  const [cacheProgress, setCacheProgress] =
    useState<CacheProgressEvent | null>(null);
  const [orphanStatus, setOrphanStatus] =
    useState<OrphanJobStatusDto | null>(null);

  const progressClearTimerRef = useRef<ReturnType<typeof setTimeout> | null>(
    null
  );
  const onNotifyRef = useRef(onNotify);
  onNotifyRef.current = onNotify;

  const setCacheSnapshot = useCallback((next: CacheSnapshot | null) => {
    setCacheSnapshotState((prev) =>
      areCacheSnapshotsEqual(prev, next) ? prev : next
    );
  }, []);

  const clearCacheProgress = useCallback(() => {
    if (progressClearTimerRef.current) {
      clearTimeout(progressClearTimerRef.current);
      progressClearTimerRef.current = null;
    }
    setCacheProgress(null);
  }, []);

  useEffect(() => {
    let active = true;

    Promise.allSettled([
      bridge.cache.getState(),
      bridge.cache.getOrphanStatus(),
    ]).then(([cacheRes, orphanRes]) => {
      if (!active) return;
      if (cacheRes.status === 'fulfilled') {
        setCacheSnapshot(cacheRes.value);
      }
      if (orphanRes.status === 'fulfilled') {
        setOrphanStatus(orphanRes.value);
      }
    });

    const unsubs = [
      subscribe<CacheSnapshot>('cache:telemetry', (snap) => {
        if (snap) {
          setCacheSnapshot(snap);
        }
      }),
      subscribe<OrphanJobStatusDto>('cache:orphanProgress', (ev) => {
        if (ev) {
          setOrphanStatus(ev);
        }
      }),
      subscribe<CacheProgressEvent>('cache:progress', (ev) => {
        if (!ev) return;
        if (progressClearTimerRef.current) {
          clearTimeout(progressClearTimerRef.current);
          progressClearTimerRef.current = null;
        }
        if (ev.done || ev.percent >= 100) {
          setCacheProgress(ev.done && ev.percent >= 100 ? null : ev);
          if (!ev.done) {
            progressClearTimerRef.current = setTimeout(() => {
              setCacheProgress(null);
            }, 600);
          }
          return;
        }
        setCacheProgress(ev);
      }),
      subscribe<CacheResetEvent>('cache:resetDetected', (ev) => {
        if (!ev) return;
        onNotifyRef.current?.(
          ev.autoRestored && ev.restoreSucceeded ? 'info' : 'warning',
          ev.message
        );
        void bridge.cache
          .getState()
          .then((snap) => {
            if (active) {
              setCacheSnapshot(snap);
            }
          })
          .catch(() => {});
      }),
    ];

    return () => {
      active = false;
      for (const unsub of unsubs) {
        unsub();
      }
      if (progressClearTimerRef.current) {
        clearTimeout(progressClearTimerRef.current);
        progressClearTimerRef.current = null;
      }
    };
  }, [setCacheSnapshot]);

  const value = useMemo<CacheTelemetryContextValue>(
    () => ({
      cacheSnapshot,
      setCacheSnapshot,
      cacheProgress,
      clearCacheProgress,
      orphanStatus,
      setOrphanStatus,
    }),
    [cacheSnapshot, setCacheSnapshot, cacheProgress, clearCacheProgress, orphanStatus]
  );

  return (
    <CacheTelemetryContext.Provider value={value}>
      {children}
    </CacheTelemetryContext.Provider>
  );
}

export function useCacheTelemetry(): CacheTelemetryContextValue {
  return useContext(CacheTelemetryContext);
}
