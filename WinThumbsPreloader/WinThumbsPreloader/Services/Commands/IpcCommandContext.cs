#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WinThumbsPreloader.Services.Commands
{
    internal sealed class IpcCommandException : Exception
    {
        public string Code { get; }

        public IpcCommandException(string code, string message) : base(message)
        {
            Code = code;
        }
    }

    internal readonly struct IpcCommandRequest
    {
        public JsonElement Payload { get; init; }
        public bool HasPayload { get; init; }
        public IReadOnlyList<string>? DroppedPaths { get; init; }
        public CancellationToken CancellationToken { get; init; }
    }

    internal delegate Task<object?> IpcCommandHandler(IpcCommandRequest request);

    /// <summary>
    /// Shared UI marshalling, WebView2 event emission, progress tracking, and validated
    /// JSON payload readers used by <see cref="WebBridge"/> command modules.
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal sealed class IpcCommandContext
    {
        private readonly Func<IWin32Window?>? _ownerProvider;
        private readonly Func<Func<object?>, Task<object?>>? _uiInvokeAsync;
        private readonly Func<string, Task>? _emitEventAsync;

        public IpcCommandContext(
            Func<IWin32Window?>? ownerProvider,
            Func<Func<object?>, Task<object?>>? uiInvokeAsync,
            Func<string, Task>? emitEventAsync)
        {
            _ownerProvider = ownerProvider;
            _uiInvokeAsync = uiInvokeAsync;
            _emitEventAsync = emitEventAsync;
        }

        public async Task<T?> RunOnUiAsync<T>(Func<IWin32Window?, T> action)
        {
            if (_uiInvokeAsync != null)
            {
                object? res = await _uiInvokeAsync(() => action(_ownerProvider?.Invoke())).ConfigureAwait(false);
                return res is T typed ? typed : default;
            }

            return action(_ownerProvider?.Invoke());
        }

        public async Task EmitEventSafeAsync(string eventName, object? payload)
        {
            if (_emitEventAsync == null)
                return;

            try
            {
                string json = WebBridge.SerializeEvent(eventName, payload);
                await _emitEventAsync(json).ConfigureAwait(false);
            }
            catch
            {
                // Ignore WebView2 closed/disposed event push failures
            }
        }

        public async Task<TResult> ExecuteProgressOperationAsync<TResult>(
            string operation,
            Func<IProgress<int>, Task<TResult>> work,
            Func<TResult, object?>? getTelemetry = null)
        {
            object gate = new();
            bool completed = false;
            var inFlightEmits = new List<Task>();

            var progress = new Progress<int>(percent =>
            {
                lock (gate)
                {
                    if (completed)
                        return;

                    inFlightEmits.Add(EmitEventSafeAsync(
                        "cache:progress",
                        new { operation, percent, done = false }));
                }
            });

            try
            {
                TResult res = await work(progress).ConfigureAwait(false);
                object? telemetry = getTelemetry?.Invoke(res);
                if (telemetry != null)
                    await EmitEventSafeAsync("cache:telemetry", telemetry).ConfigureAwait(false);
                return res;
            }
            finally
            {
                Task[] pending;
                lock (gate)
                {
                    completed = true;
                    pending = inFlightEmits.ToArray();
                }

                if (pending.Length > 0)
                    await Task.WhenAll(pending).ConfigureAwait(false);

                await EmitEventSafeAsync(
                    "cache:progress",
                    new { operation, percent = 100, done = true }).ConfigureAwait(false);
            }
        }

        public static T? DeserializePayload<T>(JsonElement payload, bool hasPayload)
        {
            if (!hasPayload)
                return default;

            return DeserializeElement<T>(payload);
        }

        public static T? DeserializeElement<T>(JsonElement element)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(element.GetRawText(), WebBridge.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new IpcCommandException("invalid_payload", "Malformed IPC payload: " + ex.Message);
            }
        }

        public static void EnsurePayloadArraysWithinBound(
            JsonElement payload,
            bool hasPayload,
            int maxItems = WebBridge.MaxPathArrayItems)
        {
            if (!hasPayload || payload.ValueKind != JsonValueKind.Object)
                return;

            foreach (JsonProperty prop in payload.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() > maxItems)
                {
                    throw new IpcCommandException(
                        "invalid_payload",
                        $"Property '{prop.Name}' exceeds maximum length ({maxItems}).");
                }
            }
        }

        public static string GetString(JsonElement payload, bool hasPayload, string propertyName, string fallback)
        {
            if (hasPayload &&
                payload.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString() ?? fallback;
            }
            return fallback;
        }

        public static string? GetNullableString(JsonElement payload, bool hasPayload, string propertyName)
        {
            if (!hasPayload || !payload.TryGetProperty(propertyName, out JsonElement prop))
                return null;

            return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
        }

        public static bool GetBool(JsonElement payload, bool hasPayload, string propertyName, bool fallback)
        {
            if (hasPayload && payload.TryGetProperty(propertyName, out JsonElement prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
            }
            return fallback;
        }

        public static bool? GetNullableBool(JsonElement payload, bool hasPayload, string propertyName)
        {
            if (hasPayload && payload.TryGetProperty(propertyName, out JsonElement prop))
            {
                if (prop.ValueKind == JsonValueKind.True) return true;
                if (prop.ValueKind == JsonValueKind.False) return false;
            }
            return null;
        }

        public static int GetInt(JsonElement payload, bool hasPayload, string propertyName, int fallback)
        {
            if (hasPayload &&
                payload.TryGetProperty(propertyName, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.Number &&
                prop.TryGetInt32(out int val))
            {
                return val;
            }
            return fallback;
        }

        public static string[] GetStringArray(
            JsonElement payload,
            bool hasPayload,
            string propertyName,
            int maxItems = WebBridge.MaxPathArrayItems)
        {
            if (!hasPayload ||
                !payload.TryGetProperty(propertyName, out JsonElement prop) ||
                prop.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            if (prop.GetArrayLength() > maxItems)
            {
                throw new IpcCommandException(
                    "invalid_payload",
                    $"Property '{propertyName}' exceeds maximum length ({maxItems}).");
            }

            var list = new List<string>();
            foreach (JsonElement item in prop.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        list.Add(s);
                }
            }
            return list.ToArray();
        }

        public static string GetStrictString(JsonElement payload, bool hasPayload, string propertyName, string fallback)
        {
            if (!hasPayload || !payload.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
                return fallback;

            if (prop.ValueKind != JsonValueKind.String)
                throw new IpcCommandException("invalid_payload", $"Property '{propertyName}' must be a string.");

            return prop.GetString() ?? fallback;
        }

        public static bool GetStrictBool(JsonElement payload, bool hasPayload, string propertyName, bool fallback)
        {
            if (!hasPayload || !payload.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
                return fallback;

            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;

            throw new IpcCommandException("invalid_payload", $"Property '{propertyName}' must be a boolean.");
        }

        public static string[] GetStrictStringArray(
            JsonElement payload,
            bool hasPayload,
            string propertyName,
            int maxItems = WebBridge.MaxPathArrayItems)
        {
            if (!hasPayload || !payload.TryGetProperty(propertyName, out JsonElement prop) || prop.ValueKind == JsonValueKind.Null)
                return Array.Empty<string>();

            if (prop.ValueKind != JsonValueKind.Array)
                throw new IpcCommandException("invalid_payload", $"Property '{propertyName}' must be an array of strings or null.");

            if (prop.GetArrayLength() > maxItems)
            {
                throw new IpcCommandException(
                    "invalid_payload",
                    $"Property '{propertyName}' exceeds maximum length ({maxItems}).");
            }

            var list = new List<string>();
            foreach (JsonElement item in prop.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new IpcCommandException("invalid_payload", $"All items in '{propertyName}' must be strings.");

                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s.Trim());
            }
            return list.ToArray();
        }
    }
}
