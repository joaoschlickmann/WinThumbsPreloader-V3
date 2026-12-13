#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>dragDrop.resolve</c> and <c>preload.*</c> WebView2 IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class PreloadCommands
    {
        public static void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            IpcCommandContext context,
            PreloadService preloadService)
        {
            handlers["dragDrop.resolve"] = async req =>
            {
                var combined = new List<string>();
                if (req.DroppedPaths != null && req.DroppedPaths.Count > 0)
                {
                    foreach (string p in req.DroppedPaths)
                    {
                        if (!string.IsNullOrWhiteSpace(p) && !combined.Contains(p, StringComparer.OrdinalIgnoreCase))
                            combined.Add(p);
                    }
                }
                else
                {
                    string[] payloadPaths = IpcCommandContext.GetStringArray(req.Payload, req.HasPayload, "paths");
                    foreach (string p in payloadPaths)
                    {
                        string trimmed = p.Trim();
                        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
                            continue;
                        if (!string.IsNullOrWhiteSpace(trimmed) && !combined.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                            combined.Add(trimmed);
                    }
                }

                var items = await Task.Run(() => preloadService.ValidatePaths(combined.ToArray()), req.CancellationToken)
                    .ConfigureAwait(false);

                return new
                {
                    items,
                    paths = items.Where(i => i.Valid && !string.IsNullOrWhiteSpace(i.NormalizedPath))
                        .Select(i => i.NormalizedPath!)
                        .ToArray()
                };
            };

            handlers["preload.getState"] = async req =>
                await Task.Run(() => preloadService.GetInitialState(), req.CancellationToken).ConfigureAwait(false);

            handlers["preload.pickFolder"] = async req =>
            {
                bool multiSelect = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "multiSelect", false);
                return await context.RunOnUiAsync(owner => preloadService.PickFolder(owner, multiSelect))
                    .ConfigureAwait(false);
            };

            handlers["preload.validatePaths"] = async req =>
            {
                string[] rawPaths = IpcCommandContext.GetStringArray(req.Payload, req.HasPayload, "paths");
                var items = await Task.Run(() => preloadService.ValidatePaths(rawPaths), req.CancellationToken)
                    .ConfigureAwait(false);
                return new { items };
            };

            handlers["preload.start"] = async req =>
            {
                IpcCommandContext.EnsurePayloadArraysWithinBound(req.Payload, req.HasPayload);
                var runReq = IpcCommandContext.DeserializePayload<PreloadRunRequest>(req.Payload, req.HasPayload)
                    ?? new PreloadRunRequest();
                bool skipInvalid = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "skipInvalid", false);
                return await Task.Run(() => preloadService.StartPreload(runReq, skipInvalid), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["preload.savePreset"] = async req =>
            {
                IpcCommandContext.EnsurePayloadArraysWithinBound(req.Payload, req.HasPayload);
                var preset = IpcCommandContext.DeserializePayload<BulkPreset>(req.Payload, req.HasPayload)
                    ?? new BulkPreset();
                return await Task.Run(() => preloadService.SavePreset(preset), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["preload.deletePreset"] = async req =>
            {
                string name = IpcCommandContext.GetString(req.Payload, req.HasPayload, "name", string.Empty);
                return await Task.Run(() => preloadService.DeletePreset(name), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["preload.exportPaths"] = async req =>
            {
                string[] paths = IpcCommandContext.GetStringArray(req.Payload, req.HasPayload, "paths");
                return await context.RunOnUiAsync(owner => preloadService.ExportPaths(owner, paths))
                    .ConfigureAwait(false);
            };

            handlers["preload.exportPresets"] = async _ =>
                await context.RunOnUiAsync(owner => preloadService.ExportPresets(owner)).ConfigureAwait(false);
        }
    }
}
