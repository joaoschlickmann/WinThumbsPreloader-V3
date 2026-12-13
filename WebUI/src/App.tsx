import { useCallback, useEffect, useRef, useState } from 'react';
import { bridge, subscribe } from './lib/bridge';
import type {
  BootstrapData,
  CodecsStateDto,
  OptimizerStateDto,
  PreloadPathValidationItem,
  ScheduleExecutionStatus,
  ScheduleState,
  UpdateProgressEvent,
  UpdateStatusDto,
  ViewId,
} from './lib/types';
import { CacheTelemetryProvider } from './contexts/CacheTelemetryContext';
import { useTheme } from './hooks/useTheme';
import { Shell } from './components/Shell';
import { UpdateModal } from './components/UpdateModal';
import {
  LiveAnnouncer,
  type LiveAnnouncement,
} from './components/ui/LiveAnnouncer';
import { ToastRegion, type ToastItem } from './components/ui/ToastRegion';
import { OverviewView } from './views/OverviewView';
import { PreloadView } from './views/PreloadView';
import { CacheView } from './views/CacheView';
import { ScheduleView } from './views/ScheduleView';
import { CodecsView } from './views/CodecsView';
import { OptimizeView } from './views/OptimizeView';
import { SettingsView } from './views/SettingsView';

const VIEW_TITLES: Record<ViewId, string> = {
  overview: 'Overview | WinThumbsPreloader',
  preload: 'Preload | WinThumbsPreloader',
  cache: 'Cache Manager | WinThumbsPreloader',
  schedule: 'Schedule | WinThumbsPreloader',
  codecs: 'Thumbnail Codecs | WinThumbsPreloader',
  optimizer: 'Windows Optimizer | WinThumbsPreloader',
  settings: 'Settings | WinThumbsPreloader',
};

export function App() {
  const [bootstrap, setBootstrap] = useState<BootstrapData | null>(null);
  const [activeView, setActiveView] = useState<ViewId>('overview');
  const [codecsState, setCodecsState] = useState<CodecsStateDto | null>(null);
  const [optimizerState, setOptimizerState] =
    useState<OptimizerStateDto | null>(null);
  const [scheduleState, setScheduleState] = useState<ScheduleState | null>(null);
  const [scheduleExecution, setScheduleExecution] =
    useState<ScheduleExecutionStatus | null>(null);
  const [updateStatus, setUpdateStatus] = useState<UpdateStatusDto | null>(null);
  const [updateProgress, setUpdateProgress] =
    useState<UpdateProgressEvent | null>(null);
  const [updateModalOpen, setUpdateModalOpen] = useState(false);

  const [preloadQueue, setPreloadQueue] = useState<PreloadPathValidationItem[]>([]);
  const [launchWarningDismissed, setLaunchWarningDismissed] = useState(false);
  const hasNavigatedRef = useRef(false);

  const navigateTo = useCallback((view: ViewId) => {
    hasNavigatedRef.current = true;
    setActiveView(view);
  }, []);

  const [toasts, setToasts] = useState<ToastItem[]>([]);
  const [politeAnnouncement, setPoliteAnnouncement] =
    useState<LiveAnnouncement | null>(null);
  const [assertiveAnnouncement, setAssertiveAnnouncement] =
    useState<LiveAnnouncement | null>(null);
  const announceSeqRef = useRef(0);
  const toastTimersRef = useRef<Map<string, ReturnType<typeof setTimeout>>>(
    new Map()
  );

  const { themeMode, effectiveTheme, systemTheme, setTheme, syncBootstrapTheme } =
    useTheme();

  const notify = useCallback(
    (tone: 'info' | 'warning' | 'error', message: string) => {
      const id = `${Date.now()}-${Math.random().toString(16).slice(2)}`;
      setToasts((prev) => [...prev.slice(-3), { id, tone, message }]);
      const seq = ++announceSeqRef.current;
      const announcement: LiveAnnouncement = { id: seq, text: message };
      if (tone === 'error') {
        setAssertiveAnnouncement(announcement);
      } else {
        setPoliteAnnouncement(announcement);
      }
      const timerId = setTimeout(() => {
        toastTimersRef.current.delete(id);
        setToasts((prev) => prev.filter((item) => item.id !== id));
      }, 6000);
      toastTimersRef.current.set(id, timerId);
    },
    []
  );

  const dismissToast = useCallback((id: string) => {
    const timerId = toastTimersRef.current.get(id);
    if (timerId) {
      clearTimeout(timerId);
      toastTimersRef.current.delete(id);
    }
    setToasts((prev) => prev.filter((item) => item.id !== id));
  }, []);

  useEffect(() => {
    const timers = toastTimersRef.current;
    return () => {
      for (const t of timers.values()) {
        clearTimeout(t);
      }
      timers.clear();
    };
  }, []);

  useEffect(() => {
    document.title = VIEW_TITLES[activeView] ?? 'WinThumbsPreloader';
  }, [activeView]);

  useEffect(() => {
    let active = true;

    bridge
      .getBootstrap()
      .then((b) => {
        if (!active) return;
        setBootstrap(b);
        if (!hasNavigatedRef.current) {
          setActiveView(b.initialView || 'overview');
        }
        syncBootstrapTheme(b.theme);
      })
      .catch(() => {
        // Ignore bootstrap fetch failure in offline/test fallback
      });

    Promise.allSettled([
      bridge.codecs.getState(),
      bridge.optimizer.getState(),
      bridge.schedule.getState(),
    ]).then(([codecsRes, optimizerRes, scheduleRes]) => {
      if (!active) return;
      if (codecsRes.status === 'fulfilled') {
        setCodecsState(codecsRes.value);
      }
      if (optimizerRes.status === 'fulfilled') {
        setOptimizerState(optimizerRes.value);
      }
      if (scheduleRes.status === 'fulfilled') {
        setScheduleState(scheduleRes.value);
        if (scheduleRes.value.executionStatus) {
          setScheduleExecution(scheduleRes.value.executionStatus);
        }
      }
    });

    bridge
      .checkForUpdates()
      .then((status) => {
        if (!active) return;
        setUpdateStatus(status);
      })
      .catch(() => {
        // Silent background update check failure
      });

    return () => {
      active = false;
    };
  }, [syncBootstrapTheme]);

  useEffect(() => {
    const unsubs = [
      subscribe('shell:navigate', (payload) => {
        if (payload?.view) {
          navigateTo(payload.view);
        }
      }),
      subscribe('schedule:progress', (status) => {
        if (status) {
          setScheduleExecution(status);
        }
      }),
      subscribe('update:progress', (ev) => {
        if (ev) setUpdateProgress(ev);
      }),
      subscribe('update:available', (status) => {
        if (status) setUpdateStatus(status);
      }),
    ];

    return () => {
      for (const unsub of unsubs) {
        unsub();
      }
    };
  }, [navigateTo]);

  const activeCodecsCount = (codecsState?.families ?? []).filter(
    (f) => f.isEnabled || f.isPartiallyEnabled
  ).length;
  const totalCodecsCount = codecsState?.families?.length ?? 0;

  const optimizerTweaks = optimizerState?.tweaks ?? [];
  const appliedOptimizationsCount =
    optimizerState !== null
      ? optimizerTweaks.filter((t) => t.enabled).length
      : null;
  const totalOptimizationsCount =
    optimizerState !== null ? optimizerTweaks.length : null;
  const scheduleEnabled =
    scheduleState !== null
      ? Boolean(scheduleState.taskExists && scheduleState.enabled)
      : null;

  const mergePreloadItems = useCallback(
    (items: PreloadPathValidationItem[]) => {
      setPreloadQueue((prev) => {
        const map = new Map<string, PreloadPathValidationItem>();
        for (const existing of prev) {
          const key = (existing.normalizedPath || existing.input).toLowerCase();
          map.set(key, existing);
        }
        for (const next of items) {
          const key = (next.normalizedPath || next.input).toLowerCase();
          map.set(key, next);
        }
        return Array.from(map.values());
      });
    },
    []
  );

  const handleScheduleUpdated = useCallback((next: ScheduleState) => {
    setScheduleState(next);
    if (next.executionStatus) {
      setScheduleExecution(next.executionStatus);
    }
  }, []);

  return (
    <CacheTelemetryProvider onNotify={notify}>
      <LiveAnnouncer
        politeAnnouncement={politeAnnouncement}
        assertiveAnnouncement={assertiveAnnouncement}
      />

      <Shell
        activeView={activeView}
        onNavigate={navigateTo}
        appName={bootstrap?.appName ?? 'WinThumbsPreloader'}
        version={bootstrap?.version ?? ''}
        isAdmin={bootstrap?.isRunningAsAdmin ?? false}
        effectiveTheme={effectiveTheme}
        onToggleTheme={() =>
          void setTheme(effectiveTheme === 'dark' ? 'light' : 'dark')
        }
        stagedQueueCount={preloadQueue.length}
        activeCodecsCount={activeCodecsCount}
        totalCodecsCount={totalCodecsCount}
        scheduleEnabled={scheduleEnabled}
        scheduleExecution={scheduleExecution}
        appliedOptimizationsCount={appliedOptimizationsCount}
        totalOptimizationsCount={totalOptimizationsCount}
        updateStatus={updateStatus}
        onOpenUpdateModal={() => setUpdateModalOpen(true)}
        onMinimizeToTray={() => void bridge.minimizeToTray()}
        onQuit={() => void bridge.quit()}
      >
        {activeView === 'overview' && (
          <OverviewView
            codecsState={codecsState}
            optimizerState={optimizerState}
            scheduleState={scheduleState}
            scheduleExecution={scheduleExecution}
            preloadQueueCount={preloadQueue.length}
            onStagePreloadItems={mergePreloadItems}
            onNavigate={navigateTo}
            onNotify={notify}
          />
        )}
        {activeView === 'preload' && (
          <PreloadView
            initialLaunchWarning={
              launchWarningDismissed
                ? null
                : (bootstrap?.invalidLaunchPathWarning ?? null)
            }
            onDismissLaunchWarning={() => setLaunchWarningDismissed(true)}
            queue={preloadQueue}
            onQueueChange={setPreloadQueue}
            onNotify={notify}
          />
        )}
        {activeView === 'cache' && <CacheView onNotify={notify} />}
        {activeView === 'schedule' && (
          <ScheduleView
            executionStatus={scheduleExecution}
            onExecutionStatusUpdated={setScheduleExecution}
            onScheduleUpdated={handleScheduleUpdated}
            onNotify={notify}
          />
        )}
        {activeView === 'codecs' && (
          <CodecsView
            onNavigate={navigateTo}
            onCodecsUpdated={setCodecsState}
            onNotify={notify}
          />
        )}
        {activeView === 'optimizer' && (
          <OptimizeView
            onOptimizerUpdated={setOptimizerState}
            onNotify={notify}
          />
        )}
        {activeView === 'settings' && (
          <SettingsView
            themeMode={themeMode}
            systemTheme={systemTheme}
            onThemeChange={(mode) => void setTheme(mode)}
            updateStatus={updateStatus}
            onUpdateStatusChanged={setUpdateStatus}
            onOpenUpdateModal={() => setUpdateModalOpen(true)}
            onNavigate={navigateTo}
            onNotify={notify}
          />
        )}
      </Shell>

      <ToastRegion toasts={toasts} onDismiss={dismissToast} />

      <UpdateModal
        open={updateModalOpen}
        currentVersion={bootstrap?.version ?? ''}
        updateStatus={updateStatus}
        progress={updateProgress}
        onStatusUpdated={setUpdateStatus}
        onClearProgress={() => setUpdateProgress(null)}
        onClose={() => setUpdateModalOpen(false)}
      />
    </CacheTelemetryProvider>
  );
}
export default App;
