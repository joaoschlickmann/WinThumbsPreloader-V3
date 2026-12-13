import { formatBytes } from '../format';
import type {
  OrphanAnalysisReportDto,
  OrphanCleanupMode,
  OrphanScheduleSaveRequest,
} from '../types';
import {
  buildInitialOrphanAnalysis,
  getMockState,
  syncCacheFormatting,
  type MockCommandHandler,
} from './state';

export const orphanHandlers: Record<string, MockCommandHandler> = {
  'cache.getOrphanStatus': () => ({ ...getMockState().orphanStatus }),

  'cache.startOrphanAnalysis': (_p, emitEvent) => {
    const state = getMockState();
    const nextReport = buildInitialOrphanAnalysis(state.cache.explorerSizeBytes);
    state.orphanStatus = {
      ...state.orphanStatus,
      state: 'completed',
      jobKind: 'analyze',
      percent: 100,
      phase: 'Analysis complete',
      message: `Found ${nextReport.confirmedOrphanCount} confirmed orphans and ${nextReport.protectedOfflineCount} protected offline entries.`,
      lastAnalysis: nextReport,
    };
    emitEvent?.('cache:orphanProgress', state.orphanStatus);
    return { started: true, status: { ...state.orphanStatus } };
  },

  'cache.startCatalogIndex': (_p, emitEvent) => {
    const state = getMockState();
    state.orphanStatus = {
      ...state.orphanStatus,
      state: 'completed',
      jobKind: 'catalog',
      percent: 100,
      phase: 'Catalog complete',
      message: 'Cataloged 19,540 items across 1 connected volume(s).',
      catalogStats: {
        ...(state.orphanStatus.catalogStats ?? {
          databasePath: 'thumb-catalog.db',
          totalEntries: 26380,
          distinctHashes: 26380,
          volumeCount: 3,
          pinnedVolumeCount: 1,
          databaseBytes: 4_820_000,
          databaseSizeFormatted: '4.60 MB',
          lastIndexedIso: new Date().toISOString(),
        }),
        lastIndexedIso: new Date().toISOString(),
      },
      lastCatalogResult: {
        ok: true,
        canceled: false,
        itemsScanned: 19540,
        itemsCataloged: 19540,
        volumesUpdated: 1,
        elapsedMs: 420,
        failureReason: null,
      },
    };
    emitEvent?.('cache:orphanProgress', state.orphanStatus);
    return { started: true, status: { ...state.orphanStatus } };
  },

  'cache.startOrphanCleanup': (p, emitEvent) => {
    const state = getMockState();
    const mode: OrphanCleanupMode =
      p.mode === 'logicalOnly' ? 'logicalOnly' : 'compact';
    const includeLegacy = Boolean(p.includeUnattributedLegacy);
    const syncBackup = p.syncBackupAfterClean !== false;
    const beforeBytes = state.cache.explorerSizeBytes;
    const prev = state.orphanStatus.lastAnalysis;
    const removedCount =
      (prev?.confirmedOrphanCount ?? 0) +
      (includeLegacy ? (prev?.unattributedLegacyCount ?? 0) : 0);
    const reclaimable =
      mode === 'compact'
        ? includeLegacy
          ? (prev?.withLegacyReclaimableBytes ?? 0)
          : (prev?.defaultReclaimableBytes ?? 0)
        : 0;
    const afterBytes = Math.max(0, beforeBytes - reclaimable);

    if (mode === 'compact' && reclaimable > 0) {
      state.cache.explorerSizeBytes = afterBytes;
      if (syncBackup && state.cache.backupFolderPath) {
        state.cache.backupSizeBytesNullable = afterBytes;
        state.cache.lastBackupDateTimeIso = new Date().toISOString();
      }
      syncCacheFormatting();
    }

    const fmt = state.cache.cacheSizeFormat;
    const remainingLegacyBytes = includeLegacy
      ? 0
      : (prev?.unattributedLegacyBytes ?? 0);
    const slackBytes = mode === 'compact' ? 0 : (prev?.internalSlackBytes ?? 0);

    const refreshed: OrphanAnalysisReportDto = {
      ...(prev ?? buildInitialOrphanAnalysis(afterBytes)),
      analyzedAtIso: new Date().toISOString(),
      totalCacheBytes: afterBytes,
      totalCacheFormatted: formatBytes(afterBytes, fmt),
      confirmedOrphanCount: 0,
      confirmedOrphanBytes: 0,
      confirmedOrphanFormatted: '0.00 MB',
      unattributedLegacyCount: includeLegacy
        ? 0
        : (prev?.unattributedLegacyCount ?? 0),
      unattributedLegacyBytes: remainingLegacyBytes,
      unattributedLegacyFormatted: includeLegacy
        ? '0.00 MB'
        : (prev?.unattributedLegacyFormatted ?? '0.00 MB'),
      internalSlackBytes: slackBytes,
      internalSlackFormatted:
        mode === 'compact'
          ? '0.00 MB'
          : (prev?.internalSlackFormatted ?? '0.00 MB'),
      defaultReclaimableBytes: slackBytes,
      defaultReclaimableFormatted:
        mode === 'compact'
          ? '0.00 MB'
          : (prev?.internalSlackFormatted ?? '0.00 MB'),
      withLegacyReclaimableBytes:
        mode === 'compact' ? 0 : slackBytes + remainingLegacyBytes,
      withLegacyReclaimableFormatted:
        mode === 'compact'
          ? '0.00 MB'
          : formatBytes(slackBytes + remainingLegacyBytes, fmt),
    };

    const reclaimed = beforeBytes - afterBytes;
    const preserved = prev?.protectedOfflineCount ?? 0;

    state.orphanStatus = {
      ...state.orphanStatus,
      state: 'completed',
      jobKind: 'clean',
      percent: 100,
      phase: 'Cleanup complete',
      message: `Removed ${removedCount} orphaned entries while preserving ${preserved} protected offline entries.`,
      lastAnalysis: refreshed,
      lastCleanResult: {
        ok: true,
        canceled: false,
        rolledBack: false,
        explorerWasRestarted: mode === 'compact',
        backupSynced: syncBackup && Boolean(state.cache.backupFolderPath),
        mode,
        includedUnattributedLegacy: includeLegacy,
        removedEntriesCount: removedCount,
        protectedEntriesPreservedCount: preserved,
        beforeBytes,
        beforeFormatted: formatBytes(beforeBytes, fmt),
        afterBytes,
        afterFormatted: formatBytes(afterBytes, fmt),
        reclaimedBytes: reclaimed,
        reclaimedFormatted: formatBytes(reclaimed, fmt),
        message: `Removed ${removedCount} orphaned entries (${formatBytes(reclaimed, fmt)} reclaimed) while preserving ${preserved} protected offline entries.`,
        failureReason: null,
      },
    };
    emitEvent?.('cache:orphanProgress', state.orphanStatus);
    emitEvent?.('cache:telemetry', { ...state.cache });
    return { started: true, status: { ...state.orphanStatus } };
  },

  'cache.cancelOrphanJob': (_p, emitEvent) => {
    const state = getMockState();
    state.orphanStatus = {
      ...state.orphanStatus,
      state: 'canceled',
      percent: 0,
      phase: 'Canceled',
      message: 'Orphan maintenance job canceled.',
      canceling: false,
    };
    emitEvent?.('cache:orphanProgress', { ...state.orphanStatus });
    return { ok: true, status: { ...state.orphanStatus } };
  },

  'cache.setVolumePinned': (p, emitEvent) => {
    const state = getMockState();
    const volId = String(p.volumeId ?? '');
    const pinned = Boolean(p.pinned);
    const analysis = state.orphanStatus.lastAnalysis;
    if (analysis) {
      const nextVolumes = analysis.volumes.map((v) =>
        v.volumeId === volId
          ? {
              ...v,
              isPinned: pinned,
              protectionReason: pinned
                ? 'Pinned (Always Protected)'
                : v.status === 'Online'
                  ? null
                  : 'Disconnected / Offline',
            }
          : v
      );
      state.orphanStatus = {
        ...state.orphanStatus,
        catalogStats: state.orphanStatus.catalogStats
          ? {
              ...state.orphanStatus.catalogStats,
              pinnedVolumeCount: nextVolumes.filter((v) => v.isPinned).length,
            }
          : null,
        lastAnalysis: {
          ...analysis,
          volumes: nextVolumes,
        },
      };
    }
    emitEvent?.('cache:orphanProgress', state.orphanStatus);
    return { ok: true, status: { ...state.orphanStatus } };
  },

  'cache.getOrphanSchedule': () => ({ ...getMockState().orphanSchedule }),

  'cache.setOrphanSchedule': (p) => {
    const state = getMockState();
    const req = p as unknown as OrphanScheduleSaveRequest;
    state.orphanSchedule = {
      ...state.orphanSchedule,
      taskExists: true,
      enabled: req.enabled !== false,
      frequency: req.frequency || 'Week',
      hour: Number(req.hour ?? 3),
      minute: Number(req.minute ?? 0),
      dayOfWeek: Number(req.dayOfWeek ?? 0),
      dayOfMonth: Number(req.dayOfMonth ?? 1),
      onIdle: req.onIdle !== false,
      onlyOnAcPower: req.onlyOnAcPower !== false,
      cleanupMode:
        req.cleanupMode === 'LogicalOnly' ? 'LogicalOnly' : 'Compact',
      syncBackupAfterClean: req.syncBackupAfterClean !== false,
      nextRunTimeText: 'Tomorrow at 03:00 AM',
      statusMessage: 'Scheduled orphan cleanup task saved.',
    };
    return {
      ok: true,
      message: 'Scheduled orphan cleanup task saved.',
      state: { ...state.orphanSchedule },
    };
  },

  'cache.deleteOrphanSchedule': () => {
    const state = getMockState();
    state.orphanSchedule = {
      ...state.orphanSchedule,
      taskExists: false,
      enabled: false,
      nextRunTimeText: 'N/A',
      statusMessage: 'Orphan cleanup schedule deleted.',
    };
    return {
      ok: true,
      message: 'Orphan cleanup schedule deleted.',
      state: { ...state.orphanSchedule },
    };
  },
};
