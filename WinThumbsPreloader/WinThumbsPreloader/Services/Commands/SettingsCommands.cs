#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>settings.*</c> WebView2 IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class SettingsCommands
    {
        public static void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            IpcCommandContext context,
            SettingsService settingsService)
        {
            handlers["settings.getState"] = async req =>
                await Task.Run(() => settingsService.GetState(), req.CancellationToken).ConfigureAwait(false);

            handlers["settings.saveGeneral"] = async req =>
            {
                var saveReq = IpcCommandContext.DeserializePayload<GeneralSettingsSaveRequest>(req.Payload, req.HasPayload)
                    ?? new GeneralSettingsSaveRequest();
                return await Task.Run(() => settingsService.SaveGeneral(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["settings.resetGeneral"] = async req =>
                await Task.Run(() => settingsService.ResetGeneralDefaults(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["settings.requestAdminElevation"] = async _ =>
                await context.RunOnUiAsync(_ => settingsService.RequestAdminElevation()).ConfigureAwait(false);

            handlers["settings.organizeExtensions"] = req =>
            {
                string text = IpcCommandContext.GetString(req.Payload, req.HasPayload, "text", string.Empty);
                string method = IpcCommandContext.GetString(req.Payload, req.HasPayload, "method", "Disabled");
                return Task.FromResult<object?>(new { text = settingsService.OrganizeExtensions(text, method) });
            };

            handlers["settings.saveExtensions"] = async req =>
            {
                var saveReq = IpcCommandContext.DeserializePayload<ExtensionsSaveRequest>(req.Payload, req.HasPayload)
                    ?? new ExtensionsSaveRequest();
                return await Task.Run(() => settingsService.SaveExtensions(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["settings.restoreDefaultExtensions"] = async req =>
                await Task.Run(() => settingsService.RestoreDefaultExtensions(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["settings.importExtensions"] = async _ =>
                await context.RunOnUiAsync(owner => settingsService.ImportExtensionsFromDialog(owner))
                    .ConfigureAwait(false);

            handlers["settings.importDroppedExtensions"] = async req =>
            {
                // Strictly consumes native CoreWebView2File paths extracted from e.AdditionalObjects (never arbitrary JS paths).
                string? droppedFile = req.DroppedPaths?.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
                if (string.IsNullOrWhiteSpace(droppedFile))
                    return new ExtensionsImportResult { Ok = false, Message = "No dropped file was received." };

                return await Task.Run(() => settingsService.ReadExtensionsFile(droppedFile), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["settings.exportExtensions"] = async req =>
            {
                string text = IpcCommandContext.GetString(req.Payload, req.HasPayload, "text", string.Empty);
                return await context.RunOnUiAsync(owner => settingsService.ExportExtensionsWithDialog(owner, text))
                    .ConfigureAwait(false);
            };

            handlers["settings.saveLogging"] = async req =>
            {
                var saveReq = IpcCommandContext.DeserializePayload<LoggingSaveRequest>(req.Payload, req.HasPayload)
                    ?? new LoggingSaveRequest();
                return await Task.Run(() => settingsService.SaveLogging(saveReq), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["settings.resetLogging"] = async req =>
                await Task.Run(() => settingsService.ResetLoggingDefaults(), req.CancellationToken)
                    .ConfigureAwait(false);

            handlers["settings.pickLoggerFolder"] = async _ =>
                await context.RunOnUiAsync(owner => settingsService.PickLoggerFolder(owner)).ConfigureAwait(false);

            handlers["settings.getLogFolderStatus"] = async req =>
            {
                string path = IpcCommandContext.GetString(req.Payload, req.HasPayload, "path", string.Empty);
                return await Task.Run(() => settingsService.GetLogFolderStatus(path), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["settings.openLogsFolder"] = async req =>
                await Task.Run(() => settingsService.OpenLogsFolder(), req.CancellationToken).ConfigureAwait(false);

            handlers["settings.clearLogs"] = async req =>
                await Task.Run(() => settingsService.ClearLogs(), req.CancellationToken).ConfigureAwait(false);
        }
    }
}
