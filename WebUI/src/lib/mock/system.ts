import { buildOptimizerTweaks, organizeExtensionsMock } from '../mockData';
import type { BootstrapData, OptimizerProfileDto, ThemeMode } from '../types';
import { getMockState, type MockCommandHandler } from './state';

export const systemHandlers: Record<string, MockCommandHandler> = {
  'app.getBootstrap': () => {
    const state = getMockState();
    const dark =
      state.theme === 'dark' ||
      (state.theme === 'system' &&
        typeof window !== 'undefined' &&
        window.matchMedia?.('(prefers-color-scheme: dark)').matches);
    return {
      appName: 'WinThumbsPreloader',
      version: '3.6.1',
      isRunningAsAdmin: false,
      theme: state.theme,
      effectiveDarkMode: Boolean(dark),
      initialView: 'overview',
      isWebView2: false,
      invalidLaunchPathWarning: null,
    } satisfies BootstrapData;
  },

  'app.setTheme': (p) => {
    const state = getMockState();
    const theme = (p.theme as ThemeMode) || 'dark';
    state.theme = theme;
    const effectiveDarkMode =
      theme === 'dark' ||
      (theme === 'system' &&
        typeof window !== 'undefined' &&
        Boolean(window.matchMedia?.('(prefers-color-scheme: dark)').matches));
    return { ok: true, theme, effectiveDarkMode };
  },

  'app.minimizeToTray': () => ({ ok: true }),
  'app.quit': () => ({ ok: true }),
  'app.openExternalUrl': (p) => ({ ok: true, url: String(p.url ?? '') }),

  'app.checkForUpdates': () => ({
    state: 'Updated',
    currentVersion: '3.6.1',
    latestVersion: '3.6.1',
    releaseTag: 'v3.6.1',
    releasePageUrl:
      'https://github.com/joaoschlickmann/WinThumbsPreloader-V3/releases',
    hasInstallerAsset: false,
    installerFileName: '',
    installerSize: 0,
    isUpdateAvailable: false,
  }),

  'app.downloadAndInstallUpdate': () => ({
    ok: false,
    launched: false,
    cancelledByUser: false,
    openedReleasePageFallback: false,
    message: 'WinThumbsPreloader is already up to date.',
    releasePageUrl: null,
  }),

  'codecs.getState': () => ({ ...getMockState().codecs }),

  'codecs.apply': (p) => {
    const state = getMockState();
    const mask = Number(p.mask ?? 0) & 0x3ff;
    const elevateViaUac = Boolean(p.elevateViaUac);
    const syncExtensions = Boolean(p.syncExtensions);
    const addedExts: string[] = [];

    state.codecs = {
      ...state.codecs,
      enabledMask: mask,
      hasMachineLevelCodecsOrBackup:
        state.codecs.hasMachineLevelCodecsOrBackup || elevateViaUac,
      families: state.codecs.families.map((f) => {
        const on = (mask & (1 << f.bitIndex)) !== 0;
        if (on) {
          for (const ext of f.extensions) {
            addedExts.push(ext.replace(/^\./, ''));
          }
        }
        return {
          ...f,
          isEnabled: on,
          isPartiallyEnabled: false,
          hasExternalHandler: !on && f.hasExternalHandler,
          currentHandlerName: on
            ? 'WinThumbsCodecs'
            : f.hasExternalHandler
              ? f.currentHandlerName
              : 'None',
          statusText: on
            ? 'Active'
            : f.hasExternalHandler
              ? 'External'
              : 'Not Installed',
        };
      }),
    };

    if (syncExtensions && mask !== 0) {
      const current = state.settings.extensions.extensionsText
        .split(/[,\s\r\n]+/)
        .map((s) => s.trim().toLowerCase())
        .filter(Boolean);
      for (const ext of addedExts) {
        if (!current.includes(ext.toLowerCase())) {
          current.push(ext.toLowerCase());
        }
      }
      state.settings.extensions.extensionsText = organizeExtensionsMock(
        current.join(', '),
        state.settings.extensions.extensionsAutoFormatting === 'Disabled'
          ? 'CommasAndSpaces'
          : state.settings.extensions.extensionsAutoFormatting
      );
    }

    const hexMask = mask.toString(16).toUpperCase().padStart(3, '0');
    return {
      ok: true,
      uacCancelled: false,
      machineUninstallSkipped: false,
      extensionsSynced: syncExtensions && mask !== 0,
      appliedMask: mask,
      message: `Thumbnail codecs updated (mask 0x${hexMask}).`,
      scopeNotice:
        !elevateViaUac &&
        !state.codecs.isElevated &&
        state.settings.general.admin
          ? "'Run As Admin' is enabled in Settings. Use 'Elevate & Apply (UAC)' so elevated preload processes also see these codecs."
          : null,
      state: { ...state.codecs },
    };
  },

  'codecs.uninstallAll': () => {
    const state = getMockState();
    state.codecs = {
      ...state.codecs,
      enabledMask: 0,
      hasMachineLevelCodecsOrBackup: false,
      families: state.codecs.families.map((f) => ({
        ...f,
        isEnabled: false,
        isPartiallyEnabled: false,
        currentHandlerName: f.hasExternalHandler ? f.currentHandlerName : 'None',
        statusText: f.hasExternalHandler ? 'External' : 'Not Installed',
      })),
    };
    return {
      ok: true,
      uacCancelled: false,
      machineUninstallSkipped: false,
      extensionsSynced: false,
      appliedMask: 0,
      message:
        'All built-in codecs were uninstalled and backed-up handlers have been restored.',
      scopeNotice: null,
      state: { ...state.codecs },
    };
  },

  'optimizer.getState': () => ({ ...getMockState().optimizer }),

  'optimizer.getRecommended': () =>
    ({
      enforceOnStartup: true,
      preventThumbCacheCleanup: true,
      clearDiskCleanupFlags: true,
      disableSilentCleanupTask: false,
      disableNetworkThumbsDb: true,
      forceThumbnailPreviews: true,
      disableFolderTypeDiscovery: true,
      expandBagMruSize: true,
      expandIconCache: true,
      iconCacheSizeKb: 8192,
    }) satisfies OptimizerProfileDto,

  'optimizer.apply': (p) => {
    const state = getMockState();
    const profile = (p.profile ?? state.optimizer.profile) as OptimizerProfileDto;
    const elevateViaUac = Boolean(p.elevateViaUac);
    const adminOnlyIds = new Set([
      'preventThumbCacheCleanup',
      'clearDiskCleanupFlags',
      'disableSilentCleanupTask',
      'expandIconCache',
    ]);
    const appliedStates: Record<
      string,
      'Default' | 'PartiallyOptimized' | 'Optimized'
    > = {};
    (Object.keys(profile) as Array<keyof OptimizerProfileDto>).forEach((k) => {
      if (k === 'iconCacheSizeKb') return;
      const on = Boolean(profile[k]);
      if (!on) {
        appliedStates[k] = 'Default';
      } else if (
        adminOnlyIds.has(k) &&
        !elevateViaUac &&
        !state.optimizer.isElevated
      ) {
        appliedStates[k] = 'PartiallyOptimized';
      } else {
        appliedStates[k] = 'Optimized';
      }
    });

    const needsElev =
      !elevateViaUac &&
      !state.optimizer.isElevated &&
      (profile.preventThumbCacheCleanup ||
        profile.clearDiskCleanupFlags ||
        profile.disableSilentCleanupTask ||
        profile.expandIconCache);

    state.optimizer = {
      ...state.optimizer,
      needsElevationForProfile: needsElev,
      configuredIconCacheSizeKb: profile.iconCacheSizeKb,
      currentIconCacheSizeKb: profile.expandIconCache
        ? profile.iconCacheSizeKb
        : state.optimizer.currentIconCacheSizeKb,
      enforceOnStartup: profile.enforceOnStartup,
      profile: { ...profile },
      tweaks: buildOptimizerTweaks(profile, appliedStates),
    };

    return {
      ok: true,
      requiresElevationForFullCoverage: needsElev,
      uacCancelled: false,
      message: elevateViaUac
        ? 'System-wide (HKLM & Scheduled Task) optimizations were applied with Administrator privileges.'
        : needsElev
          ? 'User-level (HKCU) optimizations applied. Some system-wide settings require Administrator elevation.'
          : 'All selected Windows optimizations have been applied successfully.',
      state: { ...state.optimizer },
    };
  },

  'optimizer.restoreDefaults': () => {
    const state = getMockState();
    const emptyProfile: OptimizerProfileDto = {
      enforceOnStartup: false,
      preventThumbCacheCleanup: false,
      clearDiskCleanupFlags: false,
      disableSilentCleanupTask: false,
      disableNetworkThumbsDb: false,
      forceThumbnailPreviews: false,
      disableFolderTypeDiscovery: false,
      expandBagMruSize: false,
      expandIconCache: false,
      iconCacheSizeKb: 8192,
    };
    state.optimizer = {
      ...state.optimizer,
      needsElevationForProfile: false,
      currentIconCacheSizeKb: 500,
      configuredIconCacheSizeKb: 8192,
      enforceOnStartup: false,
      profile: emptyProfile,
      tweaks: buildOptimizerTweaks(emptyProfile, {}),
    };
    return {
      ok: true,
      requiresElevationForFullCoverage: false,
      uacCancelled: false,
      message: 'Windows default settings have been restored.',
      state: { ...state.optimizer },
    };
  },

  'optimizer.registerContextMenu': () => {
    const state = getMockState();
    state.optimizer = { ...state.optimizer, contextMenuRegistered: true };
    return {
      ok: true,
      requiresElevationForFullCoverage: false,
      uacCancelled: false,
      message: 'WinThumbsPreloader right-click context menu has been registered.',
      state: { ...state.optimizer },
    };
  },

  'optimizer.unregisterContextMenu': () => {
    const state = getMockState();
    state.optimizer = { ...state.optimizer, contextMenuRegistered: false };
    return {
      ok: true,
      requiresElevationForFullCoverage: false,
      uacCancelled: false,
      message: 'WinThumbsPreloader right-click context menu has been removed.',
      state: { ...state.optimizer },
    };
  },

  'optimizer.rebuildIconCache': () => ({
    ok: true,
    requiresElevationForFullCoverage: false,
    uacCancelled: false,
    message:
      'Windows Icon Cache rebuild triggered (4 unlocked iconcache_*.db file(s) removed). Preloaded thumbcache_*.db files kept intact.',
    state: { ...getMockState().optimizer },
  }),

  'optimizer.restartExplorer': () => ({
    ok: true,
    requiresElevationForFullCoverage: false,
    uacCancelled: false,
    message: 'Windows Explorer restarted.',
    state: { ...getMockState().optimizer },
  }),
};
