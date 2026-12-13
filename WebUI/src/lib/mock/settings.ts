import { DEFAULT_EXTENSIONS_TEXT, organizeExtensionsMock } from '../mockData';
import type {
  ExtensionsSaveRequest,
  GeneralSettingsSaveRequest,
  LogFolderStatusDto,
  LoggingSaveRequest,
} from '../types';
import { getMockState, type MockCommandHandler } from './state';

function evaluateMockLogFolderStatus(rawPath: string): LogFolderStatusDto {
  const trimmed = rawPath.trim();
  if (!trimmed) {
    return {
      status: 'NotSelected',
      message: 'Status: No log folder selected.',
      normalizedPath: '',
      isRunningAsAdmin: false,
      usesDefaultPath: false,
      canUseForLogging: false,
    };
  }
  const isRestricted =
    trimmed.toLowerCase().includes('program files') ||
    trimmed.toLowerCase().includes('c:\\windows');
  if (isRestricted) {
    return {
      status: 'WritableAdmin',
      message:
        'Status: Administrator privileges may be required to write logs here.',
      normalizedPath: trimmed,
      isRunningAsAdmin: false,
      usesDefaultPath: false,
      canUseForLogging: true,
    };
  }
  return {
    status: 'Writable',
    message: 'Status: Writable.',
    normalizedPath: trimmed,
    isRunningAsAdmin: false,
    usesDefaultPath:
      trimmed.toLowerCase() ===
      getMockState().settings.logging.recommendedDefaultLogPath.toLowerCase(),
    canUseForLogging: true,
  };
}

export const settingsHandlers: Record<string, MockCommandHandler> = {
  'settings.getState': () => ({ ...getMockState().settings }),

  'settings.saveGeneral': (p) => {
    const state = getMockState();
    const req = p as unknown as GeneralSettingsSaveRequest;
    const sizes = (req.preloaderThumbnailSizes ?? '')
      .split(',')
      .map((s) => s.trim())
      .filter(Boolean);
    if (sizes.length === 0) {
      return {
        ok: false,
        cancelled: false,
        requiresConfirmation: false,
        relaunchRequired: false,
        message: 'Select at least one requested thumbnail size.',
        state: { ...state.settings },
      };
    }
    const nextAdmin = req.admin ?? state.settings.general.admin;
    const relaunchRequired = nextAdmin !== state.settings.general.isRunningAsAdmin;
    state.settings.general = {
      ...state.settings.general,
      admin: nextAdmin,
      multithreaded: Boolean(req.multithreaded),
      threadCount: Math.max(0, Math.min(512, Number(req.threadCount ?? 0))),
      preloaderThumbnailSizes: sizes.join(','),
      preloaderProcessPriority: req.preloaderProcessPriority || 'Below Normal',
      progressDialogUpdateSpeed: Math.max(
        100,
        Math.min(1000, Number(req.progressDialogUpdateSpeed ?? 250))
      ),
      waitAfterPreloading: Boolean(req.waitAfterPreloading),
      waitTimeAfterPreloading: Number(req.waitTimeAfterPreloading ?? 10),
      waitAfterPreloadingUnit: req.waitAfterPreloadingUnit || 'Seconds',
      waitAfterCacheBackup: Boolean(req.waitAfterCacheBackup),
      waitTimeAfterCacheBackup: Number(req.waitTimeAfterCacheBackup ?? 10),
      waitAfterCacheUnit: req.waitAfterCacheUnit || 'Seconds',
    };
    state.codecs.adminSettingEnabled = nextAdmin;
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired,
      message: relaunchRequired
        ? 'General settings saved. Relaunch required for privilege mode change.'
        : 'General settings saved.',
      state: { ...state.settings },
    };
  },

  'settings.resetGeneral': () => {
    const state = getMockState();
    state.settings.general = {
      ...state.settings.general,
      multithreaded: true,
      threadCount: 0,
      preloaderThumbnailSizes: '96,256',
      preloaderProcessPriority: 'Below Normal',
      progressDialogUpdateSpeed: 250,
      waitAfterPreloading: true,
      waitTimeAfterPreloading: 10,
      waitAfterPreloadingUnit: 'Seconds',
      waitAfterCacheBackup: true,
      waitTimeAfterCacheBackup: 10,
      waitAfterCacheUnit: 'Seconds',
    };
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'General settings reset to defaults.',
      state: { ...state.settings },
    };
  },

  'settings.requestAdminElevation': () => {
    const state = getMockState();
    state.settings.general.admin = true;
    state.codecs.adminSettingEnabled = true;
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: true,
      message: 'Restarting with Administrator privileges...',
      state: { ...state.settings },
    };
  },

  'settings.organizeExtensions': (p) => ({
    text: organizeExtensionsMock(
      String(p.text ?? ''),
      String(p.method ?? 'Disabled')
    ),
  }),

  'settings.saveExtensions': (p) => {
    const state = getMockState();
    const req = p as unknown as ExtensionsSaveRequest;
    const formatting = req.extensionsAutoFormatting || 'Disabled';
    const formattedText = organizeExtensionsMock(
      req.extensionsText ?? '',
      formatting
    ).slice(0, 10_000);
    state.settings.extensions = {
      ...state.settings.extensions,
      preloadFolderIcons: Boolean(req.preloadFolderIcons),
      preloadAllFolders: Boolean(req.preloadAllFolders),
      extensionsAutoFormatting: formatting,
      extensionsText: formattedText,
    };
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'Extension settings saved.',
      state: { ...state.settings },
    };
  },

  'settings.restoreDefaultExtensions': () => {
    const state = getMockState();
    state.settings.extensions.extensionsText = organizeExtensionsMock(
      DEFAULT_EXTENSIONS_TEXT,
      state.settings.extensions.extensionsAutoFormatting
    );
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'Default extensions restored.',
      state: { ...state.settings },
    };
  },

  'settings.importExtensions': () => ({
    ok: true,
    cancelled: false,
    text: 'jpg, png, psd, webp, avif',
    message: 'Extensions imported.',
  }),

  'settings.importDroppedExtensions': () => ({
    ok: true,
    cancelled: false,
    text: 'cr2, dng, nef, raf, svg',
    message: 'Extensions imported.',
  }),

  'settings.exportExtensions': () => ({
    ok: true,
    cancelled: false,
    path: 'C:\\Users\\Demo\\Documents\\ThumbnailExtensions.txt',
    message: 'Extensions exported.',
  }),

  'settings.saveLogging': (p) => {
    const state = getMockState();
    const req = p as unknown as LoggingSaveRequest;
    const freq = Math.max(0, Math.min(4, Number(req.loggingFrequency ?? 0)));
    const path = (req.loggerFolderPath ?? '').trim();
    if (freq !== 0 && !path) {
      return {
        ok: false,
        cancelled: false,
        requiresConfirmation: false,
        relaunchRequired: false,
        message: 'Choose a log folder or disable logging before saving.',
        state: { ...state.settings },
      };
    }
    const status = evaluateMockLogFolderStatus(path);
    if (status.status === 'WritableAdmin' && !req.confirmAdminWarning) {
      return {
        ok: false,
        cancelled: false,
        requiresConfirmation: true,
        relaunchRequired: false,
        message:
          'Logging may fail when WinThumbsPreloader is launched normally without administrator privileges. Use this folder anyway?',
        state: { ...state.settings },
      };
    }
    state.settings.logging = {
      ...state.settings.logging,
      loggingFrequency: freq,
      loggerFolderPath: path,
      logFolderStatus: status,
      logsSizeBytes: path ? 42_500 : 0,
      logsSizeFormatted: path ? '41.5 KB' : 'N/A',
      autoDeleteLogsByAge: Boolean(req.autoDeleteLogsByAge),
      logRetentionDays: Math.max(
        1,
        Math.min(3650, Number(req.logRetentionDays ?? 30))
      ),
      maxLogFileSizeMB: Math.max(
        1,
        Math.min(10240, Number(req.maxLogFileSizeMB ?? 1024))
      ),
    };
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'Log settings saved.',
      state: { ...state.settings },
    };
  },

  'settings.resetLogging': () => {
    const state = getMockState();
    state.settings.logging = {
      ...state.settings.logging,
      loggingFrequency: 0,
      autoDeleteLogsByAge: false,
      logRetentionDays: 30,
      maxLogFileSizeMB: 1024,
    };
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'Log defaults saved.',
      state: { ...state.settings },
    };
  },

  'settings.pickLoggerFolder': () => {
    const path = getMockState().settings.logging.recommendedDefaultLogPath;
    return {
      cancelled: false,
      path,
      logFolderStatus: evaluateMockLogFolderStatus(path),
    };
  },

  'settings.getLogFolderStatus': (p) =>
    evaluateMockLogFolderStatus(String(p.path ?? '')),

  'settings.openLogsFolder': () => {
    if (!getMockState().settings.logging.loggerFolderPath) {
      return {
        ok: false,
        cancelled: false,
        requiresConfirmation: false,
        relaunchRequired: false,
        message: 'Select and save a log folder before opening logs.',
        state: null,
      };
    }
    return {
      ok: true,
      cancelled: false,
      requiresConfirmation: false,
      relaunchRequired: false,
      message: 'Logs folder opened.',
      state: null,
    };
  },

  'settings.clearLogs': () => {
    const state = getMockState();
    state.settings.logging.logsSizeBytes = 0;
    state.settings.logging.logsSizeFormatted = state.settings.logging
      .loggerFolderPath
      ? '0.00 KB'
      : 'N/A';
    return {
      ok: true,
      deletedCount: 3,
      failedCount: 0,
      message: 'Cleared 3 log file(s).',
      logsSizeBytes: state.settings.logging.logsSizeBytes,
      logsSizeFormatted: state.settings.logging.logsSizeFormatted,
    };
  },
};
