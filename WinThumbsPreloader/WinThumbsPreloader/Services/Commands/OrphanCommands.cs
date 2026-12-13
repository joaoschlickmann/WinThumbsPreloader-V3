#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>cache.*Orphan*</c>, <c>cache.startCatalogIndex</c>, and <c>cache.setVolumePinned</c> IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class OrphanCommands
    {
        public static void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            OrphanThumbnailService orphanService,
            OrphanScheduleService orphanScheduleService)
        {
            handlers["cache.getOrphanStatus"] = async req =>
                await Task.Run(() => OrphanStatusMapper.Map(orphanService.GetCurrentStatus()), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["cache.startOrphanAnalysis"] = async req =>
            {
                bool started = await Task.Run(() => orphanService.StartAnalyzeJob(), req.CancellationToken)
                    .ConfigureAwait(false);
                return new { started, status = OrphanStatusMapper.Map(orphanService.GetCurrentStatus()) };
            };

            handlers["cache.startOrphanCleanup"] = async req =>
            {
                string modeRaw = IpcCommandContext.GetStrictString(req.Payload, req.HasPayload, "mode", "compact");
                bool logicalOnly = string.Equals(modeRaw, "logicalOnly", StringComparison.OrdinalIgnoreCase);
                bool compact = string.Equals(modeRaw, "compact", StringComparison.OrdinalIgnoreCase);
                if (!logicalOnly && !compact)
                    throw new IpcCommandException("invalid_payload", $"Unsupported orphan cleanup mode '{modeRaw}'.");

                bool includeLegacy = IpcCommandContext.GetStrictBool(req.Payload, req.HasPayload, "includeUnattributedLegacy", false);
                bool syncBackup = IpcCommandContext.GetStrictBool(req.Payload, req.HasPayload, "syncBackupAfterClean", true);
                bool started = await Task.Run(() => orphanService.StartCleanJob(new OrphanCleanOptions
                {
                    Mode = logicalOnly ? OrphanCleanupMode.LogicalOnly : OrphanCleanupMode.Compact,
                    IncludeUnattributedLegacy = includeLegacy,
                    SyncBackupAfterClean = syncBackup
                }), req.CancellationToken).ConfigureAwait(false);
                return new { started, status = OrphanStatusMapper.Map(orphanService.GetCurrentStatus()) };
            };

            handlers["cache.startCatalogIndex"] = async req =>
            {
                string[] rawRoots = IpcCommandContext.GetStrictStringArray(req.Payload, req.HasPayload, "roots");
                if (rawRoots.Length > 32)
                    throw new IpcCommandException("invalid_payload", "Too many catalog root paths specified (maximum 32).");

                foreach (string root in rawRoots)
                {
                    if (root.Length > 1024 ||
                        !Path.IsPathFullyQualified(root) ||
                        root.StartsWith(@"\\", StringComparison.Ordinal))
                    {
                        throw new IpcCommandException(
                            "invalid_payload",
                            $"Catalog root path must be a fully qualified local drive path under 1024 characters: '{root}'.");
                    }
                }

                bool started = await Task.Run(() => orphanService.StartCatalogJob(rawRoots.Length > 0 ? rawRoots : null), req.CancellationToken)
                    .ConfigureAwait(false);
                return new { started, status = OrphanStatusMapper.Map(orphanService.GetCurrentStatus()) };
            };

            handlers["cache.cancelOrphanJob"] = _ =>
            {
                orphanService.CancelActiveJob();
                return Task.FromResult<object?>(new { ok = true, status = OrphanStatusMapper.Map(orphanService.GetCurrentStatus()) });
            };

            handlers["cache.setVolumePinned"] = async req =>
            {
                string volumeId = IpcCommandContext.GetStrictString(req.Payload, req.HasPayload, "volumeId", string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(volumeId) || volumeId.Length > 512)
                    throw new IpcCommandException("invalid_payload", "Invalid volumeId.");

                bool pinned = IpcCommandContext.GetStrictBool(req.Payload, req.HasPayload, "pinned", true);
                bool ok = await Task.Run(() => orphanService.SetVolumePinned(volumeId, pinned), req.CancellationToken)
                    .ConfigureAwait(false);
                return new { ok, status = OrphanStatusMapper.Map(orphanService.GetCurrentStatus()) };
            };

            handlers["cache.getOrphanSchedule"] = async req =>
                await Task.Run(() => orphanScheduleService.GetState(), req.CancellationToken).ConfigureAwait(false);

            handlers["cache.setOrphanSchedule"] = async req =>
            {
                OrphanScheduleSaveRequest saveReq;
                try
                {
                    saveReq = IpcCommandContext.DeserializePayload<OrphanScheduleSaveRequest>(req.Payload, req.HasPayload)
                        ?? new OrphanScheduleSaveRequest();
                }
                catch (JsonException)
                {
                    throw new IpcCommandException("invalid_payload", "Invalid orphan schedule payload.");
                }
                return await Task.Run(() => orphanScheduleService.SaveSchedule(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["cache.deleteOrphanSchedule"] = async req =>
                await Task.Run(() => orphanScheduleService.DeleteSchedule(), req.CancellationToken).ConfigureAwait(false);
        }
    }
}
