#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Tasks;

namespace WinThumbsPreloader.Services.Commands
{
    /// <summary>
    /// Registers <c>app.*</c>, <c>codecs.*</c>, and <c>optimizer.*</c> WebView2 IPC commands.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class AppCommands
    {
        private bool _launchWarningConsumed;

        public void Register(
            IDictionary<string, IpcCommandHandler> handlers,
            IpcCommandContext context,
            UpdateService updateService,
            CodecsService codecsService,
            OptimizerService optimizerService,
            Action<string>? onThemeChanged,
            Action? onMinimizeToTray,
            Action? onQuit,
            Func<string>? getInitialView,
            Action? onBootstrapRequested)
        {
            // ---- App & Shell ----
            handlers["app.getBootstrap"] = _ =>
            {
                string theme = ThemeHelper.GetSavedTheme();
                string? invalidWarning = !_launchWarningConsumed &&
                                          Program.AppOptions?.invalidPathProvided == true &&
                                          !string.IsNullOrWhiteSpace(Program.AppOptions.invalidPath)
                    ? Program.AppOptions.invalidPath.Replace("\r", " ").Replace("\n", " ").Trim()
                    : null;
                if (!string.IsNullOrWhiteSpace(invalidWarning))
                    _launchWarningConsumed = true;

                onBootstrapRequested?.Invoke();

                return Task.FromResult<object?>(new
                {
                    appName = "WinThumbsPreloader",
                    version = WebBridge.GetAppVersion(),
                    isRunningAsAdmin = Program.IsRunningAsAdministrator(),
                    theme,
                    effectiveDarkMode = ThemeHelper.ResolveEffectiveDarkMode(theme),
                    initialView = getInitialView?.Invoke() ?? "overview",
                    isWebView2 = true,
                    invalidLaunchPathWarning = invalidWarning
                });
            };

            handlers["app.setTheme"] = req =>
            {
                string rawTheme = IpcCommandContext.GetString(req.Payload, req.HasPayload, "theme", "dark");
                string saved = ThemeHelper.SaveTheme(rawTheme);
                bool dark = ThemeHelper.ResolveEffectiveDarkMode(saved);
                onThemeChanged?.Invoke(saved);
                return Task.FromResult<object?>(new { ok = true, theme = saved, effectiveDarkMode = dark });
            };

            handlers["app.minimizeToTray"] = _ =>
            {
                onMinimizeToTray?.Invoke();
                return Task.FromResult<object?>(new { ok = true });
            };

            handlers["app.quit"] = _ =>
            {
                onQuit?.Invoke();
                return Task.FromResult<object?>(new { ok = true });
            };

            handlers["app.openExternalUrl"] = req =>
            {
                string url = IpcCommandContext.GetString(req.Payload, req.HasPayload, "url", string.Empty);
                if (!UpdateService.IsAllowedExternalUrl(url))
                    throw new IpcCommandException("untrusted_url", "URL is not an allowed GitHub repository or release URL.");

                bool opened = updateService.OpenReleasePage(url);
                return Task.FromResult<object?>(new { ok = opened, url });
            };

            handlers["app.checkForUpdates"] = async req =>
                await updateService.CheckForUpdatesAsync(req.CancellationToken).ConfigureAwait(false);

            handlers["app.downloadAndInstallUpdate"] = async req =>
            {
                bool restartMinimized = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "restartMinimized", false);
                return await updateService.DownloadAndInstallAsync(
                    restartMinimized,
                    onProgress: (percent, status) => _ = context.EmitEventSafeAsync("update:progress", new { percent, status }),
                    onWillExit: () => onQuit?.Invoke(),
                    cancellationToken: req.CancellationToken).ConfigureAwait(false);
            };

            // ---- Codecs ----
            handlers["codecs.getState"] = async req =>
                await Task.Run(() => codecsService.GetState(), req.CancellationToken).ConfigureAwait(false);

            handlers["codecs.apply"] = async req =>
            {
                int mask = IpcCommandContext.GetInt(req.Payload, req.HasPayload, "mask", 0);
                bool elevateViaUac = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "elevateViaUac", false);
                bool syncExtensions = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "syncExtensions", true);
                return await Task.Run(() => codecsService.Apply(mask, elevateViaUac, syncExtensions), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["codecs.uninstallAll"] = async req =>
                await Task.Run(() => codecsService.UninstallAll(), req.CancellationToken).ConfigureAwait(false);

            // ---- Windows Optimizer ----
            handlers["optimizer.getState"] = async req =>
                await Task.Run(() => optimizerService.GetState(), req.CancellationToken).ConfigureAwait(false);

            handlers["optimizer.getRecommended"] = _ =>
                Task.FromResult<object?>(optimizerService.GetRecommendedProfile());

            handlers["optimizer.apply"] = async req =>
            {
                OptimizerProfileDto profile = req.HasPayload &&
                                              req.Payload.TryGetProperty("profile", out JsonElement profileEl) &&
                                              profileEl.ValueKind == JsonValueKind.Object
                    ? (IpcCommandContext.DeserializeElement<OptimizerProfileDto>(profileEl) ?? new OptimizerProfileDto())
                    : (IpcCommandContext.DeserializePayload<OptimizerProfileDto>(req.Payload, req.HasPayload) ?? new OptimizerProfileDto());
                bool elevateViaUac = IpcCommandContext.GetBool(req.Payload, req.HasPayload, "elevateViaUac", false);
                return await Task.Run(() => optimizerService.Apply(profile, elevateViaUac), req.CancellationToken)
                    .ConfigureAwait(false);
            };

            handlers["optimizer.restoreDefaults"] = async req =>
                await Task.Run(() => optimizerService.RestoreDefaults(), req.CancellationToken).ConfigureAwait(false);

            handlers["optimizer.registerContextMenu"] = async req =>
                await Task.Run(() => optimizerService.RegisterContextMenu(), req.CancellationToken).ConfigureAwait(false);

            handlers["optimizer.unregisterContextMenu"] = async req =>
                await Task.Run(() => optimizerService.UnregisterContextMenu(), req.CancellationToken).ConfigureAwait(false);

            handlers["optimizer.rebuildIconCache"] = async req =>
                await Task.Run(() => optimizerService.RebuildIconCacheOnly(), req.CancellationToken).ConfigureAwait(false);

            handlers["optimizer.restartExplorer"] = async req =>
                await Task.Run(() => optimizerService.RestartExplorer(), req.CancellationToken).ConfigureAwait(false);
        }
    }
}
