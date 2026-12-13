#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using WinThumbsPreloader.Services.Commands;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    public sealed class WebBridgeResponse
    {
        public string? Id { get; init; }
        public bool Ok { get; init; }
        public object? Data { get; init; }
        public WebBridgeError? Error { get; init; }
    }

    public sealed class WebBridgeError
    {
        public string Code { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// Pure, testable JSON IPC router for WebView2 messages. Enforces origin allowlisting,
    /// payload size bounds (256 KB), JSON depth bounds (MaxDepth = 16), and command allowlisting.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public sealed class WebBridge
    {
        public const string TrustedHost = "app.winthumbspreloader.local";
        public const string TrustedOrigin = "https://app.winthumbspreloader.local";
        public const int MaxIpcMessageBytes = 262_144; // 256 KB
        public const int MaxJsonDepth = 16;
        public const int MaxPathArrayItems = 2048;

        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            MaxDepth = MaxJsonDepth,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never
        };

        private static readonly JsonDocumentOptions ParseOptions = new()
        {
            MaxDepth = MaxJsonDepth,
            AllowTrailingCommas = false
        };

        private readonly IpcCommandContext _context;
        private readonly IReadOnlyDictionary<string, IpcCommandHandler> _handlers;

        public WebBridge(
            CacheService cacheService,
            PreloadService preloadService,
            ScheduleService scheduleService,
            SettingsService settingsService,
            OptimizerService optimizerService,
            CodecsService codecsService,
            UpdateService updateService,
            Func<IWin32Window?>? ownerProvider = null,
            Func<Func<object?>, Task<object?>>? uiInvokeAsync = null,
            Func<string, Task>? emitEventAsync = null,
            Action<string>? onThemeChanged = null,
            Action? onMinimizeToTray = null,
            Action? onQuit = null,
            Func<string>? getInitialView = null,
            OrphanThumbnailService? orphanService = null,
            OrphanScheduleService? orphanScheduleService = null,
            Action? onBootstrapRequested = null)
        {
            ArgumentNullException.ThrowIfNull(cacheService);
            ArgumentNullException.ThrowIfNull(preloadService);
            ArgumentNullException.ThrowIfNull(scheduleService);
            ArgumentNullException.ThrowIfNull(settingsService);
            ArgumentNullException.ThrowIfNull(optimizerService);
            ArgumentNullException.ThrowIfNull(codecsService);
            ArgumentNullException.ThrowIfNull(updateService);

            var resolvedOrphanService = orphanService ?? new OrphanThumbnailService();
            var resolvedOrphanScheduleService = orphanScheduleService ?? new OrphanScheduleService();

            _context = new IpcCommandContext(ownerProvider, uiInvokeAsync, emitEventAsync);

            var table = new Dictionary<string, IpcCommandHandler>(StringComparer.Ordinal);
            new AppCommands().Register(
                table,
                _context,
                updateService,
                codecsService,
                optimizerService,
                onThemeChanged,
                onMinimizeToTray,
                onQuit,
                getInitialView,
                onBootstrapRequested);
            PreloadCommands.Register(table, _context, preloadService);
            CacheCommands.Register(table, _context, cacheService);
            OrphanCommands.Register(table, resolvedOrphanService, resolvedOrphanScheduleService);
            ScheduleCommands.Register(table, scheduleService);
            SettingsCommands.Register(table, _context, settingsService);
            _handlers = table;
        }

        public static bool IsTrustedWebOrigin(string? sourceUri)
        {
            if (string.IsNullOrWhiteSpace(sourceUri))
                return false;

            if (!Uri.TryCreate(sourceUri.Trim(), UriKind.Absolute, out Uri? uri))
                return false;

            return uri.Scheme == Uri.UriSchemeHttps &&
                   uri.Host.Equals(TrustedHost, StringComparison.OrdinalIgnoreCase) &&
                   uri.IsDefaultPort &&
                   string.IsNullOrEmpty(uri.UserInfo);
        }

        internal static string GetAppVersion()
        {
            Assembly asm = typeof(WebBridge).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plusIndex = info.IndexOf('+');
                string clean = plusIndex > 0 ? info.Substring(0, plusIndex) : info.Trim();
                if (!string.IsNullOrWhiteSpace(clean))
                    return clean;
            }

            return asm.GetName().Version?.ToString(3) ?? "3.6.1";
        }

        public static string SerializeEvent(string eventName, object? payload)
        {
            var envelope = new
            {
                @event = eventName,
                payload
            };
            return JsonSerializer.Serialize(envelope, JsonOptions);
        }

        public async Task<string> HandleMessageJsonAsync(
            string rawJson,
            string? sourceUri,
            IReadOnlyList<string>? droppedPaths = null,
            CancellationToken cancellationToken = default)
        {
            if (!IsTrustedWebOrigin(sourceUri))
            {
                WriteLine($"Blocked WebView2 IPC from untrusted origin: '{sourceUri}'", LoggingFrequency.GUILogging);
                return SerializeError(null, "untrusted_origin", "Untrusted WebView2 message origin.");
            }

            if (string.IsNullOrWhiteSpace(rawJson))
                return SerializeError(null, "invalid_payload", "Empty IPC payload.");

            if (Encoding.UTF8.GetByteCount(rawJson) > MaxIpcMessageBytes)
                return SerializeError(null, "payload_too_large", "IPC payload exceeds 256 KB limit.");

            string? requestId = null;
            string command;
            JsonElement payloadElement = default;
            bool hasPayload = false;

            try
            {
                using JsonDocument doc = JsonDocument.Parse(rawJson, ParseOptions);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return SerializeError(null, "invalid_payload", "IPC message root must be a JSON object.");

                if (root.TryGetProperty("id", out JsonElement idEl))
                {
                    requestId = idEl.ValueKind switch
                    {
                        JsonValueKind.String => idEl.GetString(),
                        JsonValueKind.Number => idEl.GetRawText(),
                        _ => null
                    };
                    if (requestId != null && requestId.Length > 128)
                        requestId = requestId.Substring(0, 128);
                }

                if (!root.TryGetProperty("cmd", out JsonElement cmdEl) || cmdEl.ValueKind != JsonValueKind.String)
                    return SerializeError(requestId, "invalid_command", "Missing required string 'cmd' field.");

                command = cmdEl.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(command) || command.Length > 128)
                    return SerializeError(requestId, "invalid_command", "Command name is invalid.");

                if (root.TryGetProperty("payload", out JsonElement payloadProp))
                {
                    if (payloadProp.ValueKind != JsonValueKind.Object &&
                        payloadProp.ValueKind != JsonValueKind.Null &&
                        payloadProp.ValueKind != JsonValueKind.Undefined)
                    {
                        return SerializeError(requestId, "invalid_payload", "'payload' must be a JSON object or null.");
                    }

                    if (payloadProp.ValueKind == JsonValueKind.Object)
                    {
                        payloadElement = payloadProp.Clone();
                        hasPayload = true;
                    }
                }
            }
            catch (JsonException ex)
            {
                return SerializeError(requestId, "invalid_json", "Invalid JSON IPC message: " + ex.Message);
            }

            if (!_handlers.TryGetValue(command, out IpcCommandHandler? handler))
                return SerializeError(requestId, "unknown_command", $"Unsupported IPC command: '{command}'.");

            try
            {
                var request = new IpcCommandRequest
                {
                    Payload = payloadElement,
                    HasPayload = hasPayload,
                    DroppedPaths = droppedPaths,
                    CancellationToken = cancellationToken
                };

                object? result = await handler(request).ConfigureAwait(false);
                return SerializeOk(requestId, result);
            }
            catch (IpcCommandException ex)
            {
                return SerializeError(requestId, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                WriteLine($"IPC command '{command}' failed: {ex.Message}", LoggingFrequency.GUILogging);
                return SerializeError(requestId, "command_failed", "The requested command failed due to an internal error.");
            }
        }

        internal Task<TResult> ExecuteProgressOperationAsync<TResult>(
            string operation,
            Func<IProgress<int>, Task<TResult>> work,
            Func<TResult, object?>? getTelemetry = null)
            => _context.ExecuteProgressOperationAsync(operation, work, getTelemetry);

        internal static object MapOrphanStatusDto(OrphanJobStatus status)
            => OrphanStatusMapper.Map(status);

        private static string SerializeOk(string? id, object? data)
        {
            var response = new WebBridgeResponse
            {
                Id = id,
                Ok = true,
                Data = data,
                Error = null
            };
            return JsonSerializer.Serialize(response, JsonOptions);
        }

        private static string SerializeError(string? id, string code, string message)
        {
            var response = new WebBridgeResponse
            {
                Id = id,
                Ok = false,
                Data = null,
                Error = new WebBridgeError
                {
                    Code = code,
                    Message = message
                }
            };
            return JsonSerializer.Serialize(response, JsonOptions);
        }
    }
}
