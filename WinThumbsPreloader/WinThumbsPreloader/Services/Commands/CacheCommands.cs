#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>cache.*</c> backup, restore, telemetry, and folder WebView2 IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class CacheCommands
    {
        public static void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            IpcCommandContext context,
            CacheService cacheService)
        {
            handlers["cache.getState"] = async req =>
                await Task.Run(() => cacheService.GetSnapshot(), req.CancellationToken).ConfigureAwait(false);

            handlers["cache.backup"] = async req =>
                await context.ExecuteProgressOperationAsync(
                    "backup",
                    progress => cacheService.BackupAsync(progress, req.CancellationToken),
                    res => res.Snapshot).ConfigureAwait(false);

            handlers["cache.restore"] = async req =>
            {
                bool force = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "force", false);
                return await context.ExecuteProgressOperationAsync(
                    "restore",
                    progress => cacheService.RestoreAsync(force, progress),
                    res => res.Snapshot).ConfigureAwait(false);
            };

            handlers["cache.clearBackup"] = async _ =>
            {
                var res = await cacheService.ClearBackupAsync().ConfigureAwait(false);
                if (res.Snapshot != null)
                    await context.EmitEventSafeAsync("cache:telemetry", res.Snapshot).ConfigureAwait(false);
                return res;
            };

            handlers["cache.clearCache"] = async _ =>
            {
                var res = await cacheService.ClearExplorerCacheAsync().ConfigureAwait(false);
                if (res.Snapshot != null)
                    await context.EmitEventSafeAsync("cache:telemetry", res.Snapshot).ConfigureAwait(false);
                return res;
            };

            handlers["cache.pickBackupFolder"] = async _ =>
                await context.RunOnUiAsync(owner => cacheService.PickBackupFolder(owner)).ConfigureAwait(false);

            handlers["cache.setBackupFolder"] = async req =>
            {
                string? path = IpcCommandContext.GetNullableString(req.Payload, req.HasPayload, "path");
                bool confirmAdmin = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "confirmAdminWarning", false);
                var res = await Task.Run(() => cacheService.SetBackupFolder(path, confirmAdmin), req.CancellationToken)
                    .ConfigureAwait(false);
                await context.EmitEventSafeAsync("cache:telemetry", cacheService.GetSnapshot()).ConfigureAwait(false);
                return res;
            };

            handlers["cache.openCacheFolder"] = async req =>
                await Task.Run(() => cacheService.OpenCacheFolder(), req.CancellationToken).ConfigureAwait(false);

            handlers["cache.openBackupFolder"] = async req =>
                await Task.Run(() => cacheService.OpenBackupFolder(), req.CancellationToken).ConfigureAwait(false);

            handlers["cache.setStartWithWindows"] = async req =>
            {
                bool enabled = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "enabled", false);
                return await Task.Run(() => cacheService.SetStartWithWindows(enabled), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["cache.setAutoFlags"] = async req =>
            {
                bool? autoBackup = IpcCommandContext.GetNullableBool(req.Payload, req.HasPayload, "autoBackup");
                bool? autoRestore = IpcCommandContext.GetNullableBool(req.Payload, req.HasPayload, "autoRestore");
                bool? alertOnReset = IpcCommandContext.GetNullableBool(req.Payload, req.HasPayload, "alertOnReset");
                return await Task.Run(() => cacheService.SetAutoFlags(autoBackup, autoRestore, alertOnReset), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["cache.saveAdvanced"] = async req =>
            {
                var saveReq = IpcCommandContext.DeserializePayload<AdvancedCacheSettingsRequest>(req.Payload, req.HasPayload)
                    ?? new AdvancedCacheSettingsRequest();
                return await Task.Run(() => cacheService.SaveAdvancedCacheSettings(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["cache.resetAdvanced"] = async req =>
            {
                string scope = IpcCommandContext.GetString(req.Payload, req.HasPayload, "scope", "all");
                return await Task.Run(() => cacheService.ResetAdvancedCacheDefaults(scope), req.CancellationToken)
                    .ConfigureAwait(false);
            };
        }
    }
}
