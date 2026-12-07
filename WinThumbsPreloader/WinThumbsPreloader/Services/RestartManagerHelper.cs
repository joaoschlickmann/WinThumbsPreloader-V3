#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WinThumbsPreloader.Services
{
    public enum LockingAppType
    {
        Unknown = 0,
        MainWindow = 1,
        OtherWindow = 2,
        Service = 3,
        Explorer = 4,
        Console = 5,
        Critical = 1000
    }

    public sealed class LockingProcessInfo
    {
        public int ProcessId { get; init; }
        public string AppName { get; init; } = string.Empty;
        public string ServiceName { get; init; } = string.Empty;
        public LockingAppType AppType { get; init; }
        public bool IsRestartable { get; init; }
    }

    /// <summary>
    /// Queries Windows Restart Manager (<c>rstrtmgr.dll</c>) to identify processes holding open handles
    /// or memory-mapped sections on Explorer <c>thumbcache_*.db</c> files before swap/compaction.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class RestartManagerHelper
    {
        private const int CchRmSessionKey = 32;
        private const int CchRmMaxAppName = 255;
        private const int CchRmMaxSvcName = 63;
        private const uint ERROR_SUCCESS = 0;
        private const uint ERROR_MORE_DATA = 234;

        [StructLayout(LayoutKind.Sequential)]
        private struct RM_UNIQUE_PROCESS
        {
            public uint dwProcessId;
            public uint dwLowDateTime;
            public uint dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RM_PROCESS_INFO
        {
            public RM_UNIQUE_PROCESS Process;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxAppName + 1)]
            public string strAppName;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchRmMaxSvcName + 1)]
            public string strServiceShortName;

            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;

            [MarshalAs(UnmanagedType.Bool)]
            public bool bRestartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint RmStartSession(
            out uint pSessionHandle,
            uint dwSessionFlags,
            [Out] char[] strSessionKey);

        [DllImport("rstrtmgr.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint RmEndSession(uint dwSessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint RmRegisterResources(
            uint dwSessionHandle,
            uint nFiles,
            string[] rgsFileNames,
            uint nApplications,
            IntPtr rgApplications,
            uint nServices,
            IntPtr rgsServiceNames);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint RmGetList(
            uint dwSessionHandle,
            out uint pnProcInfoNeeded,
            ref uint pnProcInfo,
            [In, Out] RM_PROCESS_INFO[]? rgAffectedApps,
            out uint lpdwRebootReasons);

        public static IReadOnlyList<LockingProcessInfo> GetLockingProcesses(IReadOnlyList<string> filePaths)
        {
            if (filePaths == null || filePaths.Count == 0)
                return Array.Empty<LockingProcessInfo>();

            string[] existingPaths = filePaths
                .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && !PathSecurity.IsReparsePoint(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (existingPaths.Length == 0)
                return Array.Empty<LockingProcessInfo>();

            char[] sessionKey = new char[CchRmSessionKey + 1];
            uint rc = RmStartSession(out uint sessionHandle, 0, sessionKey);
            if (rc != ERROR_SUCCESS)
                return Array.Empty<LockingProcessInfo>();

            try
            {
                rc = RmRegisterResources(
                    sessionHandle,
                    (uint)existingPaths.Length,
                    existingPaths,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero);

                if (rc != ERROR_SUCCESS)
                    return Array.Empty<LockingProcessInfo>();

                uint count = 0;
                uint needed = 0;
                RM_PROCESS_INFO[]? apps = null;

                for (int attempt = 0; attempt < 4; attempt++)
                {
                    rc = RmGetList(sessionHandle, out needed, ref count, apps, out _);
                    if (rc == ERROR_SUCCESS)
                        break;

                    if (rc != ERROR_MORE_DATA || needed == 0)
                        return Array.Empty<LockingProcessInfo>();

                    count = needed;
                    apps = new RM_PROCESS_INFO[count];
                }

                if (rc != ERROR_SUCCESS || apps == null || count == 0)
                    return Array.Empty<LockingProcessInfo>();

                int currentPid = Environment.ProcessId;
                var results = new List<LockingProcessInfo>((int)count);
                var seenPids = new HashSet<int>();

                for (int i = 0; i < (int)count && i < apps.Length; i++)
                {
                    int pid = unchecked((int)apps[i].Process.dwProcessId);
                    if (pid <= 0 || pid == currentPid || !seenPids.Add(pid))
                        continue;

                    LockingAppType appType = Enum.IsDefined(typeof(LockingAppType), apps[i].ApplicationType)
                        ? (LockingAppType)apps[i].ApplicationType
                        : LockingAppType.Unknown;

                    results.Add(new LockingProcessInfo
                    {
                        ProcessId = pid,
                        AppName = apps[i].strAppName ?? string.Empty,
                        ServiceName = apps[i].strServiceShortName ?? string.Empty,
                        AppType = appType,
                        IsRestartable = apps[i].bRestartable
                    });
                }

                return results;
            }
            catch
            {
                return Array.Empty<LockingProcessInfo>();
            }
            finally
            {
                RmEndSession(sessionHandle);
            }
        }
    }
}
