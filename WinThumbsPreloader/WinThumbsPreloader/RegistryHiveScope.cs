#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace WinThumbsPreloader
{
    internal enum RegistryHiveTarget
    {
        User,
        Machine,
        MachineWow6432
    }

    /// <summary>
    /// Abstracts Registry hive access and Scheduled Task access so unit tests can run against
    /// an isolated temporary key under HKCU without needing Administrator privileges or altering
    /// real Windows settings.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public class RegistryHiveScope
    {
        private readonly RegistryKey _userBase;
        private readonly string _userPrefix;
        private readonly RegistryKey _machineBase;
        private readonly string _machinePrefix;
        private readonly RegistryKey _machineWowBase;
        private readonly string _machineWowPrefix;
        private readonly Func<bool> _querySilentCleanupDisabled;
        private readonly Func<bool, bool> _setSilentCleanupDisabled;

        public bool MachineWritable { get; }
        public bool IsSystemDefault { get; }

        protected RegistryHiveScope(
            RegistryKey userBase,
            string userPrefix,
            RegistryKey machineBase,
            string machinePrefix,
            RegistryKey machineWowBase,
            string machineWowPrefix,
            bool machineWritable,
            bool isSystemDefault,
            Func<bool>? querySilentCleanupDisabled = null,
            Func<bool, bool>? setSilentCleanupDisabled = null)
        {
            _userBase = userBase;
            _userPrefix = userPrefix;
            _machineBase = machineBase;
            _machinePrefix = machinePrefix;
            _machineWowBase = machineWowBase;
            _machineWowPrefix = machineWowPrefix;
            MachineWritable = machineWritable;
            IsSystemDefault = isSystemDefault;
            _querySilentCleanupDisabled = querySilentCleanupDisabled ?? (() => false);
            _setSilentCleanupDisabled = setSilentCleanupDisabled ?? (_ => false);
        }

        protected RegistryHiveScope(
            RegistryHiveScope template,
            Func<bool>? querySilentCleanupDisabled = null,
            Func<bool, bool>? setSilentCleanupDisabled = null)
            : this(
                template._userBase,
                template._userPrefix,
                template._machineBase,
                template._machinePrefix,
                template._machineWowBase,
                template._machineWowPrefix,
                template.MachineWritable,
                template.IsSystemDefault,
                querySilentCleanupDisabled ?? template._querySilentCleanupDisabled,
                setSilentCleanupDisabled ?? template._setSilentCleanupDisabled)
        {
        }

        public static RegistryHiveScope SystemDefault => CreateSystemDefault();

        internal static RegistryHiveScope CreateSystemDefault(
            Func<bool>? querySilentCleanupDisabled = null,
            Func<bool, bool>? setSilentCleanupDisabled = null) => new(
                userBase: Registry.CurrentUser,
                userPrefix: string.Empty,
                machineBase: Registry.LocalMachine,
                machinePrefix: string.Empty,
                machineWowBase: Registry.LocalMachine,
                machineWowPrefix: @"SOFTWARE\WOW6432Node",
                machineWritable: IsCurrentProcessElevated(),
                isSystemDefault: true,
                querySilentCleanupDisabled: querySilentCleanupDisabled,
                setSilentCleanupDisabled: setSilentCleanupDisabled);

        public static RegistryHiveScope CreateIsolatedForTesting(
            RegistryKey rootKey,
            string baseSubKeyPath,
            bool simulateMachineWritable,
            Func<bool>? querySilentCleanupDisabled = null,
            Func<bool, bool>? setSilentCleanupDisabled = null)
        {
            string trimmed = baseSubKeyPath.Trim('\\');
            return new RegistryHiveScope(
                userBase: rootKey,
                userPrefix: trimmed + @"\HKCU",
                machineBase: rootKey,
                machinePrefix: trimmed + @"\HKLM",
                machineWowBase: rootKey,
                machineWowPrefix: trimmed + @"\HKLM_WOW6432",
                machineWritable: simulateMachineWritable,
                isSystemDefault: false,
                querySilentCleanupDisabled: querySilentCleanupDisabled ?? (() => false),
                setSilentCleanupDisabled: setSilentCleanupDisabled ?? (_ => simulateMachineWritable));
        }

        public RegistryKey? OpenUserKey(string subKeyPath, bool writable)
        {
            string fullPath = CombinePath(_userPrefix, subKeyPath);
            return writable
                ? _userBase.CreateSubKey(fullPath, writable: true)
                : _userBase.OpenSubKey(fullPath, writable: false);
        }

        public void DeleteUserSubKeyTree(string subKeyPath)
        {
            string fullPath = CombinePath(_userPrefix, subKeyPath);
            _userBase.DeleteSubKeyTree(fullPath, throwOnMissingSubKey: false);
        }

        public void DeleteUserSubKey(string subKeyPath)
        {
            string fullPath = CombinePath(_userPrefix, subKeyPath);
            try
            {
                _userBase.DeleteSubKey(fullPath, throwOnMissingSubKey: false);
            }
            catch { }
        }

        public RegistryKey? OpenMachineKey(string subKeyPath, bool writable)
        {
            if (writable && !MachineWritable)
                return null;

            string fullPath = CombinePath(_machinePrefix, subKeyPath);
            try
            {
                return writable
                    ? _machineBase.CreateSubKey(fullPath, writable: true)
                    : _machineBase.OpenSubKey(fullPath, writable: false);
            }
            catch
            {
                return null;
            }
        }

        public void DeleteMachineSubKeyTree(string subKeyPath)
        {
            if (!MachineWritable)
                return;

            string fullPath = CombinePath(_machinePrefix, subKeyPath);
            try
            {
                _machineBase.DeleteSubKeyTree(fullPath, throwOnMissingSubKey: false);
            }
            catch { }
        }

        public void DeleteMachineSubKey(string subKeyPath)
        {
            if (!MachineWritable)
                return;

            string fullPath = CombinePath(_machinePrefix, subKeyPath);
            try
            {
                _machineBase.DeleteSubKey(fullPath, throwOnMissingSubKey: false);
            }
            catch { }
        }

        public RegistryKey? OpenMachineWow6432Key(string subKeyOfSoftware, bool writable)
        {
            if (writable && !MachineWritable)
                return null;

            string relative = subKeyOfSoftware;
            if (relative.StartsWith(@"SOFTWARE\", StringComparison.OrdinalIgnoreCase))
                relative = relative.Substring(@"SOFTWARE\".Length);

            string basePrefix = string.IsNullOrEmpty(_machineWowPrefix)
                ? @"SOFTWARE\WOW6432Node"
                : _machineWowPrefix;

            string fullPath = CombinePath(basePrefix, relative);
            try
            {
                return writable
                    ? _machineWowBase.CreateSubKey(fullPath, writable: true)
                    : _machineWowBase.OpenSubKey(fullPath, writable: false);
            }
            catch
            {
                return null;
            }
        }

        internal RegistryKey? OpenTargetKey(RegistryHiveTarget target, string subKeyPath, bool writable) => target switch
        {
            RegistryHiveTarget.User => OpenUserKey(subKeyPath, writable),
            RegistryHiveTarget.Machine => OpenMachineKey(subKeyPath, writable),
            RegistryHiveTarget.MachineWow6432 => OpenMachineWow6432Key(subKeyPath, writable),
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, null)
        };

        internal void DeleteTargetSubKey(RegistryHiveTarget target, string subKeyPath)
        {
            if (target == RegistryHiveTarget.Machine)
                DeleteMachineSubKey(subKeyPath);
            else if (target == RegistryHiveTarget.User)
                DeleteUserSubKey(subKeyPath);
            else
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }

        internal int? ReadDword(RegistryHiveTarget target, string subKeyPath, string valueName)
        {
            using RegistryKey? key = OpenTargetKey(target, subKeyPath, writable: false);
            if (key == null)
                return null;

            try
            {
                object? val = key.GetValue(valueName);
                if (val is int i)
                    return i;
                if (val != null && int.TryParse(val.ToString(), out int parsed))
                    return parsed;
            }
            catch { }
            return null;
        }

        internal string? ReadString(RegistryHiveTarget target, string subKeyPath, string valueName)
        {
            using RegistryKey? key = OpenTargetKey(target, subKeyPath, writable: false);
            if (key == null)
                return null;

            try
            {
                return key.GetValue(valueName)?.ToString();
            }
            catch
            {
                return null;
            }
        }

        internal int? ReadIntString(RegistryHiveTarget target, string subKeyPath, string valueName)
        {
            string? raw = ReadString(target, subKeyPath, valueName);
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return int.TryParse(raw.Trim(), out int parsed) ? parsed : null;
        }

        internal bool KeyExists(RegistryHiveTarget target, string subKeyPath)
        {
            using RegistryKey? key = OpenTargetKey(target, subKeyPath, writable: false);
            return key != null;
        }

        internal bool HasNonZeroDwordPrefix(RegistryHiveTarget target, string subKeyPath, string valuePrefix)
        {
            using RegistryKey? key = OpenTargetKey(target, subKeyPath, writable: false);
            if (key == null)
                return false;

            try
            {
                foreach (string name in key.GetValueNames())
                {
                    if (name.StartsWith(valuePrefix, StringComparison.OrdinalIgnoreCase) &&
                        key.GetValue(name) is int intVal && intVal != 0)
                    {
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        internal bool ZeroDwordsByPrefix(RegistryHiveTarget target, string subKeyPath, string valuePrefix)
        {
            using RegistryKey? key = OpenTargetKey(target, subKeyPath, writable: true);
            if (key == null)
                return false;

            try
            {
                foreach (string valueName in key.GetValueNames())
                {
                    if (valueName.StartsWith(valuePrefix, StringComparison.OrdinalIgnoreCase))
                        key.SetValue(valueName, 0, RegistryValueKind.DWord);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public bool QuerySilentCleanupDisabled() => _querySilentCleanupDisabled();

        public bool SetSilentCleanupDisabled(bool disable) => _setSilentCleanupDisabled(disable);

        internal static bool IsCurrentProcessElevated()
        {
            try
            {
                using WindowsIdentity identity = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        internal static void BroadcastShellSettingsChange()
        {
            try
            {
                SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0x0000 /* SHCNF_IDLIST */, IntPtr.Zero, IntPtr.Zero);
                SendMessageTimeout(
                    new IntPtr(0xFFFF) /* HWND_BROADCAST */,
                    0x001A /* WM_SETTINGCHANGE */,
                    IntPtr.Zero,
                    "ShellState",
                    0x0002 /* SMTO_ABORTIFHUNG */,
                    1000,
                    out _);
            }
            catch { }
        }

        private static string CombinePath(string prefix, string subKey)
        {
            string cleanSub = subKey.Trim('\\');
            if (string.IsNullOrEmpty(prefix))
                return cleanSub;
            if (string.IsNullOrEmpty(cleanSub))
                return prefix;
            return prefix + @"\" + cleanSub;
        }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            string lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);
    }
}
