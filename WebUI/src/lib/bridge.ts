import type {
  AdvancedCacheSettingsRequest,
  BootstrapData,
  BridgeEventMap,
  BridgeEventName,
  BulkPreset,
  CacheFolderPickResult,
  CacheOperationSummary,
  CacheSnapshot,
  ClearLogsResult,
  CodecsActionResult,
  CodecsStateDto,
  DragDropResolveResult,
  ExtensionsImportResult,
  ExtensionsSaveRequest,
  GeneralSettingsSaveRequest,
  LogFolderStatusDto,
  LoggerFolderPickResult,
  LoggingSaveRequest,
  OkResult,
  OpenUrlResult,
  OptimizerActionResult,
  OptimizerProfileDto,
  OptimizerStateDto,
  OrphanCleanupMode,
  OrphanJobStartResult,
  OrphanJobStatusDto,
  OrphanPinResult,
  OrphanScheduleActionResult,
  OrphanScheduleSaveRequest,
  OrphanScheduleState,
  PreloadExportResult,
  PreloadFolderPickResult,
  PreloadInitialState,
  PreloadPresetsResult,
  PreloadRunRequest,
  PreloadStartResult,
  PreloadValidateResult,
  ScheduleActionResult,
  ScheduleExecutionStatus,
  ScheduleSaveRequest,
  ScheduleState,
  SetBackupFolderResult,
  SetThemeResult,
  SettingsActionResult,
  SettingsStateDto,
  ThemeMode,
  UpdateInstallResult,
  UpdateStatusDto,
} from './types';

export class HostBridgeUnavailableError extends Error {
  constructor(cmd: string) {
    super(
      `WinThumbsPreloader host WebView2 bridge is unavailable for command '${cmd}'.`
    );
    this.name = 'HostBridgeUnavailableError';
  }
}

export const TRUSTED_ORIGIN = 'https://app.winthumbspreloader.local';
const REQUEST_TIMEOUT_MS = 30_000;

interface WebView2Bridge {
  postMessage: (message: unknown) => void;
  postMessageWithAdditionalObjects?: (message: unknown, additionalObjects: unknown[]) => void;
  addEventListener: (type: 'message', listener: (event: MessageEvent) => void) => void;
  removeEventListener: (type: 'message', listener: (event: MessageEvent) => void) => void;
}

declare global {
  interface Window {
    chrome?: {
      webview?: WebView2Bridge;
    };
  }
}

interface OriginLike {
  isSameOrigin(other: OriginLike): boolean;
}

interface OriginStatic {
  from(value: unknown): OriginLike;
}

function getGlobalOriginCtor(): OriginStatic | undefined {
  const ctor = (globalThis as { Origin?: unknown }).Origin;
  if (
    typeof ctor === 'function' &&
    typeof (ctor as { from?: unknown }).from === 'function'
  ) {
    return (ctor as unknown) as OriginStatic;
  }
  return undefined;
}

function extractUrlString(candidate: unknown): string {
  if (typeof candidate === 'string') return candidate;
  if (typeof MessageEvent !== 'undefined' && candidate instanceof MessageEvent) {
    return candidate.origin;
  }
  if (candidate && typeof candidate === 'object' && 'href' in candidate) {
    const href = (candidate as { href?: unknown }).href;
    return typeof href === 'string' ? href : '';
  }
  return '';
}

function extractOrigin(originCtor: OriginStatic, candidate: unknown): OriginLike {
  try {
    return originCtor.from(candidate);
  } catch (err) {
    if (typeof MessageEvent !== 'undefined' && candidate instanceof MessageEvent) {
      return originCtor.from(candidate.origin);
    }
    throw err;
  }
}

/**
 * Validates incoming message/URL origins using Origin.from() with URL fallback,
 * explicitly rejecting opaque "null" origins and untrusted schemes/hosts.
 */
export function isTrustedMessageOrigin(
  candidate: unknown,
  trustedUrl: string = TRUSTED_ORIGIN
): boolean {
  try {
    const originCtor = getGlobalOriginCtor();
    if (originCtor) {
      return extractOrigin(originCtor, candidate).isSameOrigin(
        originCtor.from(trustedUrl)
      );
    }
    const candidateUrl = new URL(extractUrlString(candidate));
    const targetUrl = new URL(trustedUrl);
    return (
      candidateUrl.origin !== 'null' &&
      candidateUrl.origin === targetUrl.origin
    );
  } catch {
    return false;
  }
}

function createCorrelationId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `req-${Date.now()}-${Math.random().toString(16).slice(2)}`;
}

export interface InvokeOptions {
  timeoutMs?: number | null;
}

interface PendingRequest {
  resolve: (value: unknown) => void;
  reject: (reason: Error) => void;
  timer: ReturnType<typeof setTimeout> | null;
}

const pending = new Map<string, PendingRequest>();
const subscribers = new Map<BridgeEventName, Set<(payload: unknown) => void>>();
let listenerAttached = false;

function handleWebViewMessage(event: MessageEvent): void {
  if (typeof event.origin === 'string' && event.origin.length > 0) {
    if (!isTrustedMessageOrigin(event)) {
      return;
    }
  }

  let msg: unknown = event.data;
  if (typeof msg === 'string') {
    try {
      msg = JSON.parse(msg);
    } catch {
      return;
    }
  }

  if (!msg || typeof msg !== 'object') {
    return;
  }

  const record = msg as Record<string, unknown>;

  if (typeof record.event === 'string') {
    const handlers = subscribers.get(record.event as BridgeEventName);
    if (handlers) {
      for (const handler of handlers) {
        try {
          handler(record.payload);
        } catch {
          // Keep event fan-out isolated per subscriber.
        }
      }
    }
    return;
  }

  if (typeof record.id === 'string') {
    const req = pending.get(record.id);
    if (!req) return;
    pending.delete(record.id);
    if (req.timer !== null) {
      clearTimeout(req.timer);
    }

    if (record.ok === true) {
      req.resolve(record.data);
    } else {
      const errObj = record.error as { code?: string; message?: string } | undefined;
      const errMsg = errObj?.message || 'IPC command failed.';
      req.reject(new Error(errMsg));
    }
  }
}

function ensureWebViewListener(): WebView2Bridge | null {
  const webview = typeof window !== 'undefined' ? window.chrome?.webview : undefined;
  if (!webview) {
    return null;
  }
  if (!listenerAttached) {
    webview.addEventListener('message', handleWebViewMessage);
    listenerAttached = true;
  }
  return webview;
}

function sendCorrelatedRequest<T>(
  cmd: string,
  dispatch: (id: string) => void,
  timeoutLabel: string,
  options?: InvokeOptions
): Promise<T> {
  const id = createCorrelationId();
  const timeoutMs =
    options?.timeoutMs === undefined ? REQUEST_TIMEOUT_MS : options.timeoutMs;

  return new Promise<T>((resolve, reject) => {
    const timer =
      timeoutMs !== null && timeoutMs > 0
        ? setTimeout(() => {
            pending.delete(id);
            reject(new Error(`${timeoutLabel} after ${timeoutMs}ms for '${cmd}'.`));
          }, timeoutMs)
        : null;

    pending.set(id, {
      resolve: (data) => resolve(data as T),
      reject,
      timer,
    });

    try {
      dispatch(id);
    } catch (err) {
      pending.delete(id);
      if (timer !== null) {
        clearTimeout(timer);
      }
      reject(err instanceof Error ? err : new Error(String(err)));
    }
  });
}

async function invokeMockFallback<T>(cmd: string, payload: unknown): Promise<T> {
  if (import.meta.env.DEV || import.meta.env.MODE === 'test') {
    const mod = await import('./mockBridge');
    return mod.handleMockCommand<T>(cmd, payload, dispatchSyntheticBridgeEvent);
  }
  throw new HostBridgeUnavailableError(cmd);
}

export async function invoke<T = unknown>(
  cmd: string,
  payload: Record<string, unknown> | object | null = null,
  options?: InvokeOptions
): Promise<T> {
  const webview = ensureWebViewListener();
  if (!webview) {
    return invokeMockFallback<T>(cmd, payload);
  }

  return sendCorrelatedRequest<T>(
    cmd,
    (id) => webview.postMessage({ id, cmd, payload }),
    'IPC timeout',
    options
  );
}

export async function invokeWithFiles<T = unknown>(
  cmd: string,
  payload: Record<string, unknown> | object | null,
  files: File[],
  options?: InvokeOptions
): Promise<T> {
  const webview = ensureWebViewListener();
  if (!webview) {
    const filePaths = files.map((f) => {
      const withPath = f as File & { path?: string };
      return withPath.path || f.name;
    });
    const mergedPayload = {
      ...(payload && typeof payload === 'object' ? payload : {}),
      paths: [
        ...((payload as { paths?: string[] } | null)?.paths ?? []),
        ...filePaths,
      ],
    };
    return invokeMockFallback<T>(cmd, mergedPayload);
  }

  const postFiles = webview.postMessageWithAdditionalObjects;
  if (typeof postFiles !== 'function') {
    return invoke<T>(cmd, payload, options);
  }

  return sendCorrelatedRequest<T>(
    cmd,
    (id) => postFiles.call(webview, { id, cmd, payload }, files),
    'IPC file timeout',
    options
  );
}

export function subscribe<K extends BridgeEventName>(
  eventName: K,
  handler: (payload: BridgeEventMap[K]) => void
): () => void {
  ensureWebViewListener();

  let set = subscribers.get(eventName);
  if (!set) {
    set = new Set();
    subscribers.set(eventName, set);
  }

  const targetSet = set;
  const wrapped = (payload: unknown) => handler(payload as BridgeEventMap[K]);
  targetSet.add(wrapped);

  return () => {
    targetSet.delete(wrapped);
    if (targetSet.size === 0) {
      subscribers.delete(eventName);
    }
  };
}

export function dispatchSyntheticBridgeEvent<K extends BridgeEventName>(
  eventName: K,
  payload: BridgeEventMap[K]
): void {
  const handlers = subscribers.get(eventName);
  if (handlers) {
    for (const handler of [...handlers]) {
      try {
        handler(payload);
      } catch {
        // Keep event fan-out isolated per subscriber.
      }
    }
  }
}

/* Typed convenience IPC methods matching WebBridge.cs */
export const bridge = {
  getBootstrap: () => invoke<BootstrapData>('app.getBootstrap'),
  setTheme: (theme: ThemeMode) => invoke<SetThemeResult>('app.setTheme', { theme }),
  minimizeToTray: () => invoke<OkResult>('app.minimizeToTray'),
  quit: () => invoke<OkResult>('app.quit'),
  openExternalUrl: (url: string) => invoke<OpenUrlResult>('app.openExternalUrl', { url }),
  checkForUpdates: () => invoke<UpdateStatusDto>('app.checkForUpdates'),
  downloadAndInstallUpdate: (restartMinimized = false) =>
    invoke<UpdateInstallResult>(
      'app.downloadAndInstallUpdate',
      { restartMinimized },
      { timeoutMs: null }
    ),

  resolveDrop: (paths: string[], files: File[] = [], options?: InvokeOptions) =>
    files.length > 0
      ? invokeWithFiles<DragDropResolveResult>('dragDrop.resolve', { paths }, files, options)
      : invoke<DragDropResolveResult>('dragDrop.resolve', { paths }, options),

  preload: {
    getState: () => invoke<PreloadInitialState>('preload.getState'),
    pickFolder: (multiSelect = true) =>
      invoke<PreloadFolderPickResult>(
        'preload.pickFolder',
        { multiSelect },
        { timeoutMs: null }
      ),
    validatePaths: (paths: string[]) =>
      invoke<PreloadValidateResult>('preload.validatePaths', { paths }),
    start: (req: PreloadRunRequest) =>
      invoke<PreloadStartResult>('preload.start', req),
    savePreset: (preset: BulkPreset) =>
      invoke<PreloadPresetsResult>('preload.savePreset', preset),
    deletePreset: (name: string) =>
      invoke<PreloadPresetsResult>('preload.deletePreset', { name }),
    exportPaths: (paths: string[]) =>
      invoke<PreloadExportResult>('preload.exportPaths', { paths }, { timeoutMs: null }),
    exportPresets: () =>
      invoke<PreloadExportResult>('preload.exportPresets', null, { timeoutMs: null }),
  },

  cache: {
    getState: () => invoke<CacheSnapshot>('cache.getState'),
    backup: () => invoke<CacheOperationSummary>('cache.backup', null, { timeoutMs: null }),
    restore: (force = false) =>
      invoke<CacheOperationSummary>('cache.restore', { force }, { timeoutMs: null }),
    clearBackup: () =>
      invoke<CacheOperationSummary>('cache.clearBackup', null, { timeoutMs: null }),
    clearCache: () =>
      invoke<CacheOperationSummary>('cache.clearCache', null, { timeoutMs: null }),
    pickBackupFolder: () =>
      invoke<CacheFolderPickResult>('cache.pickBackupFolder', null, { timeoutMs: null }),
    setBackupFolder: (path: string | null, confirmAdminWarning = false) =>
      invoke<SetBackupFolderResult>(
        'cache.setBackupFolder',
        {
          path,
          confirmAdminWarning,
        },
        confirmAdminWarning ? { timeoutMs: null } : undefined
      ),
    openCacheFolder: () => invoke<CacheOperationSummary>('cache.openCacheFolder'),
    openBackupFolder: () => invoke<CacheOperationSummary>('cache.openBackupFolder'),
    setStartWithWindows: (enabled: boolean) =>
      invoke<CacheOperationSummary>('cache.setStartWithWindows', { enabled }),
    setAutoFlags: (flags: {
      autoBackup?: boolean | null;
      autoRestore?: boolean | null;
      alertOnReset?: boolean | null;
    }) => invoke<CacheOperationSummary>('cache.setAutoFlags', flags),
    saveAdvanced: (req: AdvancedCacheSettingsRequest) =>
      invoke<CacheOperationSummary>('cache.saveAdvanced', req),
    resetAdvanced: (scope: 'all' | 'general' | 'cache' | 'backup' = 'all') =>
      invoke<CacheOperationSummary>('cache.resetAdvanced', { scope }),
    getOrphanStatus: () => invoke<OrphanJobStatusDto>('cache.getOrphanStatus'),
    startOrphanAnalysis: () =>
      invoke<OrphanJobStartResult>('cache.startOrphanAnalysis'),
    startOrphanCleanup: (options: {
      mode: OrphanCleanupMode;
      includeUnattributedLegacy: boolean;
      syncBackupAfterClean: boolean;
    }) => invoke<OrphanJobStartResult>('cache.startOrphanCleanup', options),
    startCatalogIndex: (roots: string[] = []) =>
      invoke<OrphanJobStartResult>('cache.startCatalogIndex', { roots }),
    cancelOrphanJob: () =>
      invoke<{ ok: boolean; status: OrphanJobStatusDto }>(
        'cache.cancelOrphanJob'
      ),
    setVolumePinned: (volumeId: string, pinned: boolean) =>
      invoke<OrphanPinResult>('cache.setVolumePinned', { volumeId, pinned }),
    getOrphanSchedule: () =>
      invoke<OrphanScheduleState>('cache.getOrphanSchedule'),
    setOrphanSchedule: (req: OrphanScheduleSaveRequest) =>
      invoke<OrphanScheduleActionResult>('cache.setOrphanSchedule', req),
    deleteOrphanSchedule: () =>
      invoke<OrphanScheduleActionResult>('cache.deleteOrphanSchedule'),
  },

  schedule: {
    getState: () => invoke<ScheduleState>('schedule.getState'),
    setEnabled: (enabled: boolean) =>
      invoke<ScheduleActionResult>('schedule.setEnabled', { enabled }),
    saveTask: (req: ScheduleSaveRequest) =>
      invoke<ScheduleActionResult>('schedule.saveTask', req),
    deleteTask: () => invoke<ScheduleActionResult>('schedule.deleteTask'),
    savePreferences: (prefs: {
      driveSelectionEnabled: boolean;
      driveSortChoice: 'Vertical' | 'Horizontal';
      twentyFourHourMode: boolean;
      detailedTimeMode: boolean;
    }) => invoke<ScheduleActionResult>('schedule.savePreferences', prefs),
    resetPreferences: () =>
      invoke<ScheduleActionResult>('schedule.resetPreferences'),
    openTaskScheduler: () =>
      invoke<ScheduleActionResult>('schedule.openTaskScheduler'),
    getProgress: () =>
      invoke<ScheduleExecutionStatus>('schedule.getProgress'),
    runNow: () =>
      invoke<ScheduleActionResult>('schedule.runNow'),
    stopRunning: () =>
      invoke<ScheduleActionResult>('schedule.stopRunning'),
  },

  codecs: {
    getState: () => invoke<CodecsStateDto>('codecs.getState'),
    apply: (mask: number, elevateViaUac: boolean, syncExtensions: boolean) =>
      invoke<CodecsActionResult>(
        'codecs.apply',
        {
          mask,
          elevateViaUac,
          syncExtensions,
        },
        { timeoutMs: null }
      ),
    uninstallAll: () =>
      invoke<CodecsActionResult>('codecs.uninstallAll', null, { timeoutMs: null }),
  },

  optimizer: {
    getState: () => invoke<OptimizerStateDto>('optimizer.getState'),
    getRecommended: () => invoke<OptimizerProfileDto>('optimizer.getRecommended'),
    apply: (profile: OptimizerProfileDto, elevateViaUac: boolean) =>
      invoke<OptimizerActionResult>(
        'optimizer.apply',
        {
          profile,
          elevateViaUac,
        },
        { timeoutMs: null }
      ),
    restoreDefaults: () =>
      invoke<OptimizerActionResult>('optimizer.restoreDefaults', null, { timeoutMs: null }),
    registerContextMenu: () =>
      invoke<OptimizerActionResult>('optimizer.registerContextMenu', null, { timeoutMs: null }),
    unregisterContextMenu: () =>
      invoke<OptimizerActionResult>('optimizer.unregisterContextMenu', null, { timeoutMs: null }),
    rebuildIconCache: () =>
      invoke<OptimizerActionResult>('optimizer.rebuildIconCache', null, { timeoutMs: null }),
    restartExplorer: () =>
      invoke<OptimizerActionResult>('optimizer.restartExplorer', null, { timeoutMs: null }),
  },

  settings: {
    getState: () => invoke<SettingsStateDto>('settings.getState'),
    saveGeneral: (req: GeneralSettingsSaveRequest) =>
      invoke<SettingsActionResult>('settings.saveGeneral', req),
    resetGeneral: () =>
      invoke<SettingsActionResult>('settings.resetGeneral'),
    requestAdminElevation: () =>
      invoke<SettingsActionResult>('settings.requestAdminElevation', null, { timeoutMs: null }),
    organizeExtensions: (text: string, method: string) =>
      invoke<{ text: string }>('settings.organizeExtensions', { text, method }),
    saveExtensions: (req: ExtensionsSaveRequest) =>
      invoke<SettingsActionResult>('settings.saveExtensions', req),
    restoreDefaultExtensions: () =>
      invoke<SettingsActionResult>('settings.restoreDefaultExtensions'),
    importExtensions: () =>
      invoke<ExtensionsImportResult>('settings.importExtensions', null, { timeoutMs: null }),
    importDroppedExtensions: (files: File[]) =>
      invokeWithFiles<ExtensionsImportResult>(
        'settings.importDroppedExtensions',
        null,
        files
      ),
    exportExtensions: (text: string) =>
      invoke<PreloadExportResult>('settings.exportExtensions', { text }, { timeoutMs: null }),
    saveLogging: (req: LoggingSaveRequest) =>
      invoke<SettingsActionResult>('settings.saveLogging', req),
    resetLogging: () =>
      invoke<SettingsActionResult>('settings.resetLogging'),
    pickLoggerFolder: () =>
      invoke<LoggerFolderPickResult>('settings.pickLoggerFolder', null, { timeoutMs: null }),
    getLogFolderStatus: (path: string) =>
      invoke<LogFolderStatusDto>('settings.getLogFolderStatus', { path }),
    openLogsFolder: () =>
      invoke<SettingsActionResult>('settings.openLogsFolder'),
    clearLogs: () => invoke<ClearLogsResult>('settings.clearLogs'),
  },
};
