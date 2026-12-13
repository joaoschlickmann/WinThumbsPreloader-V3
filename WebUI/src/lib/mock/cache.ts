import type { AdvancedCacheSettingsRequest } from '../types';
import {
  getMockState,
  syncCacheFormatting,
  type MockCommandHandler,
} from './state';

export const cacheHandlers: Record<string, MockCommandHandler> = {
  'cache.getState': () => {
    syncCacheFormatting();
    return { ...getMockState().cache };
  },

  'cache.backup': (_p, emitEvent) => {
    const c = getMockState().cache;
    if (!c.backupFolderPath) {
      return {
        ok: false,
        status: 'Failure',
        failureReason: 'BackupPathNotConfigured',
        message: 'Select a backup folder first.',
        snapshot: { ...c },
      };
    }
    emitEvent?.('cache:progress', { operation: 'backup', percent: 50 });
    c.backupSizeBytesNullable = c.explorerSizeBytes;
    c.lastBackupDateTimeIso = new Date().toISOString();
    c.resetRecognized = false;
    syncCacheFormatting();
    emitEvent?.('cache:progress', { operation: 'backup', percent: 100 });
    return {
      ok: true,
      status: 'Success',
      failureReason: 'None',
      message: 'Thumbnail cache backup finished.',
      snapshot: { ...c },
    };
  },

  'cache.restore': (p) => {
    const c = getMockState().cache;
    if (!c.backupFolderPath) {
      return {
        ok: false,
        status: 'Failure',
        failureReason: 'BackupPathNotConfigured',
        message: 'No backup folder selected.',
        snapshot: { ...c },
      };
    }
    const force = Boolean(p.force);
    c.explorerSizeBytes = c.backupSizeBytesNullable ?? c.explorerSizeBytes;
    c.resetRecognized = false;
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Success',
      failureReason: 'None',
      message: force
        ? 'Thumbnail cache force-restored.'
        : 'Thumbnail cache restored.',
      snapshot: { ...c },
    };
  },

  'cache.clearBackup': () => {
    const c = getMockState().cache;
    c.backupSizeBytesNullable = 0;
    c.lastBackupDateTimeIso = null;
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Success',
      failureReason: 'None',
      message: 'Backup cleared.',
      snapshot: { ...c },
    };
  },

  'cache.clearCache': () => {
    const c = getMockState().cache;
    c.explorerSizeBytes = 0;
    c.buckets = c.buckets.map((b) => ({
      ...b,
      sizeBytes: 0,
      saturated: false,
    }));
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Success',
      failureReason: 'None',
      message: 'Explorer cache cleared.',
      snapshot: { ...c },
    };
  },

  'cache.pickBackupFolder': () => {
    const picked =
      'C:\\Users\\Demo\\AppData\\Local\\WinThumbsPreloader\\CacheBackup';
    return {
      cancelled: false,
      path: picked,
      status: {
        status: 'Writable',
        message: 'Status: Writable.',
        normalizedPath: picked,
        isRunningAsAdmin: false,
        canUseForBackup: true,
      },
    };
  },

  'cache.setBackupFolder': (p) => {
    const c = getMockState().cache;
    const nextPath = typeof p.path === 'string' ? p.path.trim() : '';
    if (!nextPath) {
      const disabledAuto = c.autoBackup || c.autoRestore;
      c.backupFolderPath = '';
      c.backupSizeBytesNullable = null;
      c.autoBackup = false;
      c.autoRestore = false;
      c.backupFolderStatus = {
        status: 'NotSelected',
        message: 'Status: No backup folder selected.',
        normalizedPath: '',
        isRunningAsAdmin: false,
        canUseForBackup: false,
      };
      syncCacheFormatting();
      return {
        ok: true,
        status: 'NotSelected',
        message: disabledAuto
          ? 'Backup path cleared. Auto backup/restore disabled.'
          : 'Backup path cleared.',
        path: '',
        disabledAutoToggles: disabledAuto,
        requiresConfirmation: false,
      };
    }
    c.backupFolderPath = nextPath;
    c.backupFolderStatus = {
      status: 'Writable',
      message: 'Status: Writable.',
      normalizedPath: nextPath,
      isRunningAsAdmin: false,
      canUseForBackup: true,
    };
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Writable',
      message: 'Backup folder saved.',
      path: nextPath,
      disabledAutoToggles: false,
      requiresConfirmation: false,
    };
  },

  'cache.openCacheFolder': () => ({
    ok: true,
    status: 'Opened',
    failureReason: 'None',
    message: 'Explorer cache folder opened.',
    snapshot: null,
  }),

  'cache.openBackupFolder': () => {
    const c = getMockState().cache;
    return {
      ok: Boolean(c.backupFolderPath),
      status: c.backupFolderPath ? 'Opened' : 'Failed',
      failureReason: c.backupFolderPath ? 'None' : 'BackupPathNotConfigured',
      message: c.backupFolderPath
        ? 'Backup folder opened.'
        : 'No backup folder configured.',
      snapshot: null,
    };
  },

  'cache.setStartWithWindows': (p) => {
    const c = getMockState().cache;
    c.startWithWindows = Boolean(p.enabled);
    return {
      ok: true,
      status: 'Updated',
      failureReason: 'None',
      message: c.startWithWindows
        ? 'Start with Windows enabled.'
        : 'Start with Windows disabled.',
      snapshot: { ...c },
    };
  },

  'cache.setAutoFlags': (p) => {
    const c = getMockState().cache;
    const autoBackup = p.autoBackup as boolean | null | undefined;
    const autoRestore = p.autoRestore as boolean | null | undefined;
    const alertOnReset = p.alertOnReset as boolean | null | undefined;
    if ((autoBackup === true || autoRestore === true) && !c.backupFolderPath) {
      return {
        ok: false,
        status: 'BackupPathRequired',
        failureReason: 'BackupPathNotConfigured',
        message:
          'Select a backup folder before enabling Auto Backup or Auto Restore.',
        snapshot: { ...c },
      };
    }
    if (typeof autoBackup === 'boolean') c.autoBackup = autoBackup;
    if (typeof autoRestore === 'boolean') c.autoRestore = autoRestore;
    if (typeof alertOnReset === 'boolean') c.alertOnReset = alertOnReset;
    return {
      ok: true,
      status: 'Updated',
      failureReason: 'None',
      message: 'Cache automation flags updated.',
      snapshot: { ...c },
    };
  },

  'cache.saveAdvanced': (p) => {
    const c = getMockState().cache;
    const req = p as AdvancedCacheSettingsRequest;
    if (req.autoBackupAfterPreload !== undefined)
      c.autoBackupAfterPreload = req.autoBackupAfterPreload;
    if (req.explorerCacheDeletionMethod)
      c.explorerCacheDeletionMethod = req.explorerCacheDeletionMethod;
    if (req.explorerCloseFrequency)
      c.explorerCloseFrequency = req.explorerCloseFrequency;
    if (req.backupRestoreClearSafety)
      c.backupRestoreClearSafety = req.backupRestoreClearSafety;
    if (req.cacheSizeFormat) c.cacheSizeFormat = req.cacheSizeFormat;
    if (req.cacheUpdateIntervalMs !== undefined)
      c.cacheUpdateIntervalMs = req.cacheUpdateIntervalMs;
    if (req.autoBackupIntervalMs !== undefined)
      c.autoBackupIntervalMs = req.autoBackupIntervalMs;
    if (req.autoRestoreIntervalMs !== undefined)
      c.autoRestoreIntervalMs = req.autoRestoreIntervalMs;
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Saved',
      failureReason: 'None',
      message: 'Advanced cache settings saved.',
      snapshot: { ...c },
    };
  },

  'cache.resetAdvanced': (p) => {
    const c = getMockState().cache;
    const scope = String(p.scope ?? 'all').toLowerCase();
    if (scope === 'all' || scope === 'general') {
      c.cacheUpdateIntervalMs = 250;
      c.autoBackupIntervalMs = 5000;
      c.autoRestoreIntervalMs = 5000;
      c.cacheSizeFormat = 'MB';
    }
    if (scope === 'all' || scope === 'cache') {
      c.autoBackupAfterPreload = true;
      c.backupRestoreClearSafety = 'Allow Partial Copy';
      c.explorerCacheDeletionMethod = 'Manual Deletion';
      c.explorerCloseFrequency = 'On Every File';
    }
    if (scope === 'backup') {
      c.backupFolderPath = c.recommendedDefaultBackupPath;
    }
    syncCacheFormatting();
    return {
      ok: true,
      status: 'Reset',
      failureReason: 'None',
      message: 'Advanced cache defaults restored.',
      snapshot: { ...c },
    };
  },
};
