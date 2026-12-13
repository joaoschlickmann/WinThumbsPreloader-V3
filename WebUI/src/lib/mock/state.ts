import { formatBytes } from '../format';
import {
  buildInitialCodecsState,
  buildInitialOptimizerState,
  buildInitialSettingsState,
} from '../mockData';
import type {
  BridgeEventMap,
  BridgeEventName,
  BulkPreset,
  CacheBucketInfo,
  CacheSnapshot,
  CodecsStateDto,
  OptimizerStateDto,
  OrphanAnalysisReportDto,
  OrphanJobStatusDto,
  OrphanScheduleState,
  ScheduleDriveInfo,
  ScheduleState,
  SettingsStateDto,
  ThemeMode,
} from '../types';

export type MockEmitEvent = <K extends BridgeEventName>(
  eventName: K,
  payload: BridgeEventMap[K]
) => void;

export type MockCommandHandler = (
  payload: Record<string, unknown>,
  emitEvent?: MockEmitEvent
) => unknown;

const STREAM_NAMES = [
  '16',
  '32',
  '48',
  '96',
  '256',
  '768',
  '1280',
  '1920',
  '2560',
  'sr',
  'wide',
  'exif',
  'wide_alternate',
  'custom_stream',
];

const SOFT_LIMIT = 1_600 * 1024 * 1024;

function buildBuckets(): CacheBucketInfo[] {
  const sizesMb: Record<string, number> = {
    '16': 12,
    '32': 24,
    '48': 36,
    '96': 142,
    '256': 418,
    '768': 210,
    '1280': 64,
    '1920': 0,
    '2560': 0,
    sr: 4,
    wide: 18,
    exif: 6,
    wide_alternate: 2,
    custom_stream: 0,
  };
  return STREAM_NAMES.map((size) => {
    const sizeBytes = (sizesMb[size] ?? 0) * 1024 * 1024;
    return {
      size,
      sizeBytes,
      softLimitBytes: SOFT_LIMIT,
      saturated: sizeBytes >= SOFT_LIMIT,
    };
  });
}

function buildAvailableDrives(): ScheduleDriveInfo[] {
  const mounted: Record<string, { driveType: string; label: string }> = {
    C: { driveType: 'Fixed', label: 'System' },
    D: { driveType: 'Fixed', label: 'Media Archive' },
    E: { driveType: 'Removable', label: 'Photos SD' },
    Z: { driveType: 'Network', label: 'NAS Share' },
  };
  return 'ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split('').map((letter) => {
    const info = mounted[letter];
    return {
      letter,
      root: `${letter}:\\`,
      isMounted: Boolean(info),
      driveType: info?.driveType ?? 'Unmounted',
      label: info?.label ?? '',
    };
  });
}

export interface MockState {
  theme: ThemeMode;
  presets: BulkPreset[];
  cache: CacheSnapshot;
  orphanStatus: OrphanJobStatusDto;
  orphanSchedule: OrphanScheduleState;
  schedule: ScheduleState;
  codecs: CodecsStateDto;
  optimizer: OptimizerStateDto;
  settings: SettingsStateDto;
}

export function buildInitialOrphanAnalysis(
  explorerBytes: number
): OrphanAnalysisReportDto {
  const orphanBytes = 148 * 1024 * 1024;
  const slackBytes = 64 * 1024 * 1024;
  const protectedBytes = 310 * 1024 * 1024;
  const legacyBytes = 92 * 1024 * 1024;
  const aliveBytes = Math.max(
    0,
    explorerBytes - orphanBytes - slackBytes - protectedBytes - legacyBytes
  );

  return {
    valid: true,
    failureReason: '',
    analyzedAtIso: new Date(Date.now() - 1_800_000).toISOString(),
    totalCacheBytes: explorerBytes,
    totalCacheFormatted: formatBytes(explorerBytes, 'MB'),
    activeEntriesCount: 28410,
    aliveCount: 16420,
    aliveBytes,
    aliveFormatted: formatBytes(aliveBytes, 'MB'),
    protectedOfflineCount: 6840,
    protectedOfflineBytes: protectedBytes,
    protectedOfflineFormatted: formatBytes(protectedBytes, 'MB'),
    confirmedOrphanCount: 3120,
    confirmedOrphanBytes: orphanBytes,
    confirmedOrphanFormatted: formatBytes(orphanBytes, 'MB'),
    unattributedLegacyCount: 2030,
    unattributedLegacyBytes: legacyBytes,
    unattributedLegacyFormatted: formatBytes(legacyBytes, 'MB'),
    internalSlackBytes: slackBytes,
    internalSlackFormatted: formatBytes(slackBytes, 'MB'),
    defaultReclaimableBytes: orphanBytes + slackBytes,
    defaultReclaimableFormatted: formatBytes(orphanBytes + slackBytes, 'MB'),
    withLegacyReclaimableBytes: orphanBytes + slackBytes + legacyBytes,
    withLegacyReclaimableFormatted: formatBytes(
      orphanBytes + slackBytes + legacyBytes,
      'MB'
    ),
    buckets: [
      {
        bucket: '256',
        fileBytes: 418 * 1024 * 1024,
        fileFormatted: '418 MB',
        aliveBytes: 170 * 1024 * 1024,
        protectedOfflineBytes: 138 * 1024 * 1024,
        confirmedOrphanBytes: 72 * 1024 * 1024,
        unattributedLegacyBytes: 18 * 1024 * 1024,
        slackBytes: 20 * 1024 * 1024,
        defaultReclaimableBytes: 92 * 1024 * 1024,
        defaultReclaimableFormatted: '92 MB',
      },
      {
        bucket: '768',
        fileBytes: 210 * 1024 * 1024,
        fileFormatted: '210 MB',
        aliveBytes: 82 * 1024 * 1024,
        protectedOfflineBytes: 74 * 1024 * 1024,
        confirmedOrphanBytes: 36 * 1024 * 1024,
        unattributedLegacyBytes: 8 * 1024 * 1024,
        slackBytes: 10 * 1024 * 1024,
        defaultReclaimableBytes: 46 * 1024 * 1024,
        defaultReclaimableFormatted: '46 MB',
      },
    ],
    volumes: [
      {
        volumeId: 'vol:\\\\?\\VOLUME{11111111-1111-1111-1111-111111111111}\\',
        displayName: 'C:\\ (System NVMe)',
        kind: 'FixedLocal',
        status: 'Online',
        isPinned: false,
        promotedFailClosed: false,
        driveLetter: 'C:',
        uncRoot: null,
        catalogedEntriesCount: 19540,
        protectedSlotsCount: 0,
        orphanSlotsCount: 3120,
        protectionReason: null,
      },
      {
        volumeId: 'vol:\\\\?\\VOLUME{22222222-2222-2222-2222-222222222222}\\',
        displayName: 'E: (MyPassport 4TB USB)',
        kind: 'ExternalRemovable',
        status: 'OfflineDisconnected',
        isPinned: true,
        promotedFailClosed: false,
        driveLetter: 'E:',
        uncRoot: null,
        catalogedEntriesCount: 4120,
        protectedSlotsCount: 4120,
        orphanSlotsCount: 0,
        protectionReason: 'Pinned (Always Protected)',
      },
      {
        volumeId: 'unc:\\\\nas\\photography',
        displayName: '\\\\nas\\photography',
        kind: 'NetworkShare',
        status: 'OfflineDisconnected',
        isPinned: false,
        promotedFailClosed: false,
        driveLetter: 'Z:',
        uncRoot: '\\\\nas\\photography',
        catalogedEntriesCount: 2720,
        protectedSlotsCount: 2720,
        orphanSlotsCount: 0,
        protectionReason: 'Network share unreachable',
      },
    ],
    offlineHints: [
      {
        volumeId: 'unc:\\\\nas\\photography',
        displayName: '\\\\nas\\photography',
        kind: 'NetworkShare',
        status: 'OfflineDisconnected',
        driveLetter: 'Z:',
        uncRoot: '\\\\nas\\photography',
        sourceHint: 'MappedOrRememberedNetworkShare',
        errorReason: 'The network path was not found.',
      },
    ],
  };
}

function createInitialMockState(): MockState {
  const recommendedBackup =
    'C:\\Users\\Demo\\AppData\\Local\\WinThumbsPreloader\\CacheBackup';
  const buckets = buildBuckets();
  const explorerBytes = buckets.reduce((acc, b) => acc + b.sizeBytes, 0);
  const backupBytes = Math.round(explorerBytes * 0.92);

  return {
    theme: 'dark',
    presets: [
      {
        name: 'Photography Archive',
        paths: ['D:\\Photos\\2025', 'D:\\Photos\\2026'],
        recursive: true,
        multiThreaded: true,
        threads: 0,
        maximumInstances: 0,
        method: 'Sequentially',
      },
      {
        name: 'NAS Renders',
        paths: ['\\\\NAS\\Renders\\Showcase'],
        recursive: true,
        multiThreaded: true,
        threads: 8,
        maximumInstances: 2,
        method: 'Simultaneously',
      },
    ],
    cache: {
      explorerSizeBytes: explorerBytes,
      explorerSizeFormatted: formatBytes(explorerBytes, 'MB'),
      backupSizeBytesNullable: backupBytes,
      backupSizeFormatted: formatBytes(backupBytes, 'MB'),
      backupFolderPath: recommendedBackup,
      backupFolderStatus: {
        status: 'Writable',
        message: 'Status: Writable.',
        normalizedPath: recommendedBackup,
        isRunningAsAdmin: false,
        canUseForBackup: true,
      },
      recommendedDefaultBackupPath: recommendedBackup,
      lastBackupDateTimeIso: new Date(Date.now() - 3_600_000).toISOString(),
      resetRecognized: false,
      backupLargerThanExplorer: false,
      lockHeld: false,
      startWithWindows: true,
      autoBackup: true,
      autoRestore: false,
      alertOnReset: true,
      autoBackupAfterPreload: true,
      backupRestoreClearSafety: 'Allow Partial Copy',
      explorerCacheDeletionMethod: 'Manual Deletion',
      explorerCloseFrequency: 'On Every File',
      cacheSizeFormat: 'MB',
      cacheUpdateIntervalMs: 250,
      autoBackupIntervalMs: 5000,
      autoRestoreIntervalMs: 5000,
      buckets,
    },
    orphanStatus: {
      state: 'idle',
      jobKind: null,
      percent: 0,
      phase: 'Ready',
      message: null,
      catalogStats: {
        databasePath:
          'C:\\Users\\Demo\\AppData\\Local\\WinThumbsPreloader\\Catalog\\thumb-catalog.db',
        totalEntries: 26380,
        distinctHashes: 26380,
        volumeCount: 3,
        pinnedVolumeCount: 1,
        databaseBytes: 4_820_000,
        databaseSizeFormatted: '4.60 MB',
        lastIndexedIso: new Date(Date.now() - 3_600_000).toISOString(),
      },
      lastAnalysis: buildInitialOrphanAnalysis(explorerBytes),
      lastCleanResult: null,
      lastCatalogResult: null,
    },
    orphanSchedule: {
      taskExists: false,
      enabled: false,
      frequency: 'Week',
      hour: 3,
      minute: 0,
      dayOfWeek: 0,
      dayOfMonth: 1,
      onIdle: true,
      onlyOnAcPower: true,
      cleanupMode: 'Compact',
      syncBackupAfterClean: true,
      lastRunTimeText: 'Never',
      nextRunTimeText: 'N/A',
      lastTaskResult: 0,
      statusMessage: 'Orphan cleanup schedule not configured.',
    },
    schedule: {
      taskExists: true,
      enabled: true,
      frequency: 'Day',
      hour: 3,
      minute: 0,
      onIdle: true,
      multithreaded: true,
      threads: 0,
      drives: ['D'],
      customPaths: ['D:\\Media\\Incoming'],
      lastRunTimeText: 'Last run time: Today at 3:00 AM',
      nextRunTimeText: 'Next run time: Tomorrow at 3:00 AM',
      statusMessage: 'Task is scheduled and enabled.',
      driveSelectionEnabled: true,
      driveSortChoice: 'Vertical',
      twentyFourHourMode: false,
      detailedTimeMode: false,
      availableDrives: buildAvailableDrives(),
      executionStatus: {
        isTaskRunningInScheduler: false,
        isPreloadingActive: false,
        taskStateText: 'Ready',
        activeRuns: [],
        lastCompletedRun: null,
      },
    },
    codecs: buildInitialCodecsState(),
    optimizer: buildInitialOptimizerState(),
    settings: buildInitialSettingsState(),
  };
}

let mockState: MockState = createInitialMockState();

export function getMockState(): MockState {
  return mockState;
}

export function resetMockState(): void {
  mockState = createInitialMockState();
}

export function syncCacheFormatting(): void {
  const c = mockState.cache;
  c.explorerSizeFormatted = formatBytes(c.explorerSizeBytes, c.cacheSizeFormat);
  c.backupSizeFormatted =
    c.backupSizeBytesNullable !== null
      ? formatBytes(c.backupSizeBytesNullable, c.cacheSizeFormat)
      : 'N/A';
  c.backupLargerThanExplorer =
    c.backupSizeBytesNullable !== null &&
    c.backupSizeBytesNullable > c.explorerSizeBytes;
}
