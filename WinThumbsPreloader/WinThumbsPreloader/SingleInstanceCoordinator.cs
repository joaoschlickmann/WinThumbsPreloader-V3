using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader
{
    public enum SingleInstanceActivationKind
    {
        None = 0,
        ShowMainWindow = 1,
        ReopenSettings = 2,
        ReopenOptimizer = 3,
        Shutdown = 4,
        ReopenCodecs = 5,
        OpenBulkPreloader = 6
    }

    internal sealed class SingleInstanceCoordinator : IDisposable
    {
        public const string DefaultScopeId = "WinThumbsPreloader_SingleInstance_v3_CF49DD18-AA76-4E79-97C2-4FEAED1AED5F";
        private const uint EVENT_MODIFY_STATE = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenEventW(uint dwDesiredAccess, bool bInheritHandle, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetEvent(IntPtr hEvent);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private sealed class RegisteredEventChannel
        {
            public EventWaitHandle EventHandle;
            public RegisteredWaitHandle WaitRegistration;
        }

        private static readonly (SingleInstanceActivationKind Kind, string EventSuffix)[] ActivationChannels =
        [
            (SingleInstanceActivationKind.ShowMainWindow, "Activate"),
            (SingleInstanceActivationKind.ReopenSettings, "ReopenSettings"),
            (SingleInstanceActivationKind.ReopenOptimizer, "ReopenOptimizer"),
            (SingleInstanceActivationKind.ReopenCodecs, "ReopenCodecs"),
            (SingleInstanceActivationKind.OpenBulkPreloader, "OpenBulkPreloader"),
            (SingleInstanceActivationKind.Shutdown, "Shutdown")
        ];

        private static readonly object LocalScopesLock = new();
        private static readonly HashSet<string> ActiveLocalScopes = new(StringComparer.OrdinalIgnoreCase);

        private readonly string _scopeId;
        private readonly Action<SingleInstanceActivationKind> _onActivate;
        private readonly List<RegisteredEventChannel> _registeredChannels = new(ActivationChannels.Length);
        private Mutex _mutex;
        private bool _ownsMutex;
        private int _disposed;

        public bool IsPrimaryInstance => _ownsMutex;
        public string ScopeId => _scopeId;

        private SingleInstanceCoordinator(
            string scopeId,
            Mutex mutex,
            bool ownsMutex,
            Action<SingleInstanceActivationKind> onActivate)
        {
            _scopeId = scopeId;
            _mutex = mutex;
            _ownsMutex = ownsMutex;
            _onActivate = onActivate;

            if (_ownsMutex)
                InitializeWaitHandles();
        }

        private static string GetMutexName(string scopeId) => $"Local\\{scopeId}_Mutex";

        private static string GetEventName(SingleInstanceActivationKind kind, string scopeId)
        {
            foreach (var (channelKind, suffix) in ActivationChannels)
            {
                if (channelKind == kind)
                    return $"Local\\{scopeId}_{suffix}";
            }

            return $"Local\\{scopeId}_Activate";
        }

        public static string GetEffectiveScopeId(string scopeId = null)
        {
            if (!string.IsNullOrWhiteSpace(scopeId) && IsSafeScopeIdentifier(scopeId))
                return scopeId.Trim();

            string envScope = Environment.GetEnvironmentVariable("WTP_SINGLE_INSTANCE_SCOPE");
            if (!string.IsNullOrWhiteSpace(envScope) && IsSafeScopeIdentifier(envScope))
                return envScope.Trim();

            return DefaultScopeId;
        }

        private static bool IsSafeScopeIdentifier(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;

            string trimmed = value.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 80)
                return false;

            if (!trimmed.StartsWith("WinThumbsPreloader_", StringComparison.Ordinal) &&
                !trimmed.StartsWith("WTP_", StringComparison.Ordinal))
            {
                return false;
            }

            foreach (char c in trimmed)
            {
                bool isAsciiAlphaNum = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
                if (!isAsciiAlphaNum && c != '_' && c != '-')
                    return false;
            }

            return true;
        }

        public static SingleInstanceCoordinator TryAcquire(
            string scopeId = null,
            Action<SingleInstanceActivationKind> onActivate = null)
        {
            scopeId = GetEffectiveScopeId(scopeId);

            lock (LocalScopesLock)
            {
                if (ActiveLocalScopes.Contains(scopeId))
                    return null;

                Mutex mutex = CreatePermissiveMutex(GetMutexName(scopeId), out _);
                bool acquired;
                try
                {
                    acquired = mutex.WaitOne(0, false);
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to wait on single-instance mutex: " + ex.Message, LoggingFrequency.DebugLogging);
                    mutex.Dispose();
                    return null;
                }

                if (!acquired)
                {
                    mutex.Dispose();
                    return null;
                }

                ActiveLocalScopes.Add(scopeId);
                return new SingleInstanceCoordinator(scopeId, mutex, ownsMutex: true, onActivate);
            }
        }

        public static bool TryAcquireOrNotifyExisting(
            Options options,
            out SingleInstanceCoordinator coordinator,
            Action<SingleInstanceActivationKind> onActivate,
            string scopeId = null)
        {
            scopeId = GetEffectiveScopeId(scopeId);
            coordinator = TryAcquire(scopeId, onActivate);
            if (coordinator != null)
                return true;

            if (options != null && options.startMinimized)
            {
                WriteLine("Existing GUI instance detected; ignoring duplicate -startminimized launch.", LoggingFrequency.GUILogging);
                return false;
            }

            SingleInstanceActivationKind kind = SingleInstanceActivationKind.ShowMainWindow;
            if (options != null)
            {
                if (options.reopenSettings) kind = SingleInstanceActivationKind.ReopenSettings;
                else if (options.reopenOptimizer) kind = SingleInstanceActivationKind.ReopenOptimizer;
                else if (options.reopenCodecs) kind = SingleInstanceActivationKind.ReopenCodecs;
                else if (options.openBulkPreloader) kind = SingleInstanceActivationKind.OpenBulkPreloader;
            }

            SignalExistingInstance(kind, scopeId);
            return false;
        }

        public static bool SignalExistingInstance(SingleInstanceActivationKind kind, string scopeId = null)
        {
            scopeId = GetEffectiveScopeId(scopeId);
            if (kind != SingleInstanceActivationKind.Shutdown)
                GrantForegroundPermissionToPeerInstances();

            try
            {
                IntPtr eventHandle = OpenEventW(EVENT_MODIFY_STATE, false, GetEventName(kind, scopeId));
                if (eventHandle == IntPtr.Zero)
                    return false;

                try
                {
                    if (!SetEvent(eventHandle))
                        return false;
                }
                finally
                {
                    CloseHandle(eventHandle);
                }

                WriteLine($"Signaled existing instance with {kind}.", LoggingFrequency.GUILogging);
                return true;
            }
            catch (Exception ex)
            {
                WriteLine($"Failed to signal existing instance ({kind}): " + ex.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        private static void GrantForegroundPermissionToPeerInstances()
        {
            try
            {
                int currentPid = Environment.ProcessId;
                foreach (Process peer in Process.GetProcessesByName("WinThumbsPreloader"))
                {
                    using (peer)
                    {
                        if (peer.Id != currentPid)
                        {
                            try { AllowSetForegroundWindow(peer.Id); } catch { }
                        }
                    }
                }
            }
            catch { }
        }

        public static bool SignalShutdown(string scopeId = null) =>
            SignalExistingInstance(SingleInstanceActivationKind.Shutdown, scopeId);

        private void InitializeWaitHandles()
        {
            try
            {
                foreach (var (kind, suffix) in ActivationChannels)
                {
                    EventWaitHandle evt = CreateOrOpenPermissiveEvent($"Local\\{_scopeId}_{suffix}");
                    SingleInstanceActivationKind capturedKind = kind;
                    try
                    {
                        RegisteredWaitHandle reg = ThreadPool.RegisterWaitForSingleObject(
                            evt,
                            (_, timedOut) =>
                            {
                                if (!timedOut && Volatile.Read(ref _disposed) == 0)
                                    _onActivate?.Invoke(capturedKind);
                            },
                            null,
                            Timeout.Infinite,
                            executeOnlyOnce: false);

                        _registeredChannels.Add(new RegisteredEventChannel { EventHandle = evt, WaitRegistration = reg });
                    }
                    catch
                    {
                        try { evt.Dispose(); } catch { }
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Failed to initialize single-instance wait handles: " + ex.Message, LoggingFrequency.DebugLogging);
            }
        }

        private static void PopulateSecurityRules(Action<SecurityIdentifier, bool> addRule)
        {
            addRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), true);
            addRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), true);
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User != null)
                addRule(identity.User, false);
        }

        private static Mutex CreatePermissiveMutex(string name, out bool createdNew)
        {
            try
            {
                var security = new MutexSecurity();
                PopulateSecurityRules((sid, full) => security.AddAccessRule(new MutexAccessRule(
                    sid,
                    full ? MutexRights.FullControl : MutexRights.Synchronize | MutexRights.Modify,
                    AccessControlType.Allow)));
                return MutexAcl.Create(initiallyOwned: false, name, out createdNew, security);
            }
            catch
            {
                return new Mutex(initiallyOwned: false, name, out createdNew);
            }
        }

        private static EventWaitHandle CreateOrOpenPermissiveEvent(string name)
        {
            try
            {
                var security = new EventWaitHandleSecurity();
                PopulateSecurityRules((sid, full) => security.AddAccessRule(new EventWaitHandleAccessRule(
                    sid,
                    full ? EventWaitHandleRights.FullControl : EventWaitHandleRights.Synchronize | EventWaitHandleRights.Modify,
                    AccessControlType.Allow)));
                return EventWaitHandleAcl.Create(initialState: false, EventResetMode.AutoReset, name, out _, security);
            }
            catch
            {
                return new EventWaitHandle(false, EventResetMode.AutoReset, name);
            }
        }

        private static void UnregisterWaitHandle(ref RegisteredWaitHandle waitReg)
        {
            RegisteredWaitHandle handle = Interlocked.Exchange(ref waitReg, null);
            if (handle == null)
                return;

            try
            {
                using var waitDone = new ManualResetEvent(false);
                if (handle.Unregister(waitDone))
                    waitDone.WaitOne(TimeSpan.FromSeconds(2));
            }
            catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            foreach (RegisteredEventChannel channel in _registeredChannels)
                UnregisterWaitHandle(ref channel.WaitRegistration);

            foreach (RegisteredEventChannel channel in _registeredChannels)
            {
                try { channel.EventHandle?.Dispose(); } catch { }
                channel.EventHandle = null;
            }
            _registeredChannels.Clear();

            lock (LocalScopesLock)
            {
                ActiveLocalScopes.Remove(_scopeId);

                if (_mutex != null)
                {
                    if (_ownsMutex)
                    {
                        try { _mutex.ReleaseMutex(); } catch { }
                        _ownsMutex = false;
                    }
                    try { _mutex.Dispose(); } catch { }
                    _mutex = null;
                }
            }
        }
    }
}
