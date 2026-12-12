using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    internal static class ExplorerShellController
    {
        private const string TempRestartExplorerTaskName = "WinThumbsPreloader_RestartExplorer_Temp";

        internal static Func<bool> RestartCleanlyOverrideForTesting { get; set; }

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        private static bool IsProcessInSession(Process process, int sessionId)
        {
            try
            {
                return process.SessionId == sessionId;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsExplorerRunningInSession(int sessionId)
        {
            Process[] existing = Process.GetProcessesByName("explorer");
            try
            {
                foreach (Process p in existing)
                {
                    if (IsProcessInSession(p, sessionId))
                        return true;
                }
                return false;
            }
            finally
            {
                foreach (Process p in existing)
                    p.Dispose();
            }
        }

        internal static bool TryResolveSafeExplorerExecutable(string windowsDirectory, out string explorerExe)
        {
            explorerExe = string.IsNullOrWhiteSpace(windowsDirectory)
                ? string.Empty
                : Path.Combine(windowsDirectory, "explorer.exe");

            if (string.IsNullOrWhiteSpace(explorerExe) ||
                !File.Exists(explorerExe) ||
                PathSecurity.HasReparsePointOrJunctionInPath(explorerExe))
            {
                explorerExe = string.Empty;
                return false;
            }

            return true;
        }

        internal static async Task CloseExplorerAsync()
        {
            bool anyClosed = false;
            int currentSessionId = Process.GetCurrentProcess().SessionId;

            await Task.Run(() =>
            {
                var processes = Process.GetProcessesByName("explorer");
                try
                {
                    var sessionExplorers = processes.Where(p => IsProcessInSession(p, currentSessionId)).ToArray();
                    if (sessionExplorers.Length > 0)
                    {
                        WriteLine("Closing Explorer...", LoggingFrequency.GUILogging);
                    }

                    foreach (var process in sessionExplorers)
                    {
                        try
                        {
                            // Exit code 1 prevents winlogon.exe from treating the termination as an unexpected crash (Event ID 1002)
                            // and immediately respawning explorer.exe mid-restore via userinit.exe.
                            if (!TerminateProcess(process.Handle, 1))
                            {
                                process.Kill();
                            }
                            anyClosed = true;
                        }
                        catch (Exception ex)
                        {
                            WriteLine("Failed to kill explorer: " + ex.Message, LoggingFrequency.GUILogging);
                        }
                    }

                    foreach (var process in sessionExplorers)
                    {
                        try
                        {
                            process.WaitForExit(5000);
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var process in processes)
                    {
                        process.Dispose();
                    }
                }

                // Also stop any COM surrogate dllhost.exe instances in the current session hosting thumbcache.dll
                var dllHosts = Process.GetProcessesByName("dllhost");
                try
                {
                    foreach (var dllHost in dllHosts)
                    {
                        if (!IsProcessInSession(dllHost, currentSessionId))
                            continue;

                        try
                        {
                            bool hasThumbCache = false;
                            foreach (ProcessModule module in dllHost.Modules)
                            {
                                if (string.Equals(module.ModuleName, "thumbcache.dll", StringComparison.OrdinalIgnoreCase))
                                {
                                    hasThumbCache = true;
                                    break;
                                }
                            }

                            if (hasThumbCache)
                            {
                                dllHost.Kill();
                                dllHost.WaitForExit(2000);
                                anyClosed = true;
                            }
                        }
                        catch { }
                    }
                }
                finally
                {
                    foreach (var dllHost in dllHosts)
                    {
                        dllHost.Dispose();
                    }
                }
            });

            if (anyClosed)
            {
                // Allow OS to clean up COM shell components
                await Task.Delay(300);
            }
        }

        private static bool TryLaunchExplorerUnelevatedViaTaskScheduler(string explorerExe, int currentSessionId)
        {
            string tempTaskName = $"{TempRestartExplorerTaskName}_{Guid.NewGuid():N}";
            try
            {
                using var ts = new Microsoft.Win32.TaskScheduler.TaskService();
                try
                {
                    var td = ts.NewTask();
                    td.RegistrationInfo.Description = "Temporary non-elevated Explorer restart helper";
                    td.Principal.LogonType = Microsoft.Win32.TaskScheduler.TaskLogonType.InteractiveToken;
                    td.Principal.RunLevel = Microsoft.Win32.TaskScheduler.TaskRunLevel.LUA;
                    td.Settings.AllowDemandStart = true;
                    td.Settings.DisallowStartIfOnBatteries = false;
                    td.Settings.StopIfGoingOnBatteries = false;
                    td.Settings.ExecutionTimeLimit = TimeSpan.FromMinutes(1);
                    td.Actions.Add(new Microsoft.Win32.TaskScheduler.ExecAction(explorerExe, null, null));

                    var registered = ts.RootFolder.RegisterTaskDefinition(tempTaskName, td);
                    registered.Run();

                    for (int i = 0; i < 20; i++)
                    {
                        if (IsExplorerRunningInSession(currentSessionId))
                            return true;
                        Thread.Sleep(100);
                    }

                    return IsExplorerRunningInSession(currentSessionId);
                }
                finally
                {
                    try { ts.RootFolder.DeleteTask(tempTaskName, exceptionOnNotExists: false); } catch { }
                }
            }
            catch (Exception ex)
            {
                WriteLine("Unelevated Explorer restart task failed: " + ex.Message, LoggingFrequency.DebugLogging);
                return false;
            }
        }

        internal static async Task<bool> RestartExplorerAsync()
        {
            try
            {
                int currentSessionId = Process.GetCurrentProcess().SessionId;
                bool explorerRunning = IsExplorerRunningInSession(currentSessionId);

                if (explorerRunning)
                {
                    WriteLine("Explorer already running, restarting cancelled.", LoggingFrequency.GUILogging);
                    return true;
                }

                string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!TryResolveSafeExplorerExecutable(windowsDir, out string explorerExe))
                {
                    WriteLine("Refusing Explorer restart: invalid or unsafe explorer.exe path.", LoggingFrequency.GUILogging);
                    return false;
                }

                WriteLine("Restarting Explorer...", LoggingFrequency.GUILogging);

                return await Task.Run(() =>
                {
                    if (Program.IsRunningAsAdministrator() &&
                        TryLaunchExplorerUnelevatedViaTaskScheduler(explorerExe, currentSessionId))
                    {
                        return true;
                    }

                    if (!IsExplorerRunningInSession(currentSessionId))
                    {
                        Process.Start(new ProcessStartInfo { FileName = explorerExe, UseShellExecute = true });
                    }
                    return true;
                });
            }
            catch (Exception e)
            {
                WriteLine("Failed to restart explorer: " + e.Message, LoggingFrequency.GUILogging);
                return false;
            }
        }

        internal static bool RestartExplorerCleanly()
        {
            var overrideFn = RestartCleanlyOverrideForTesting;
            if (overrideFn != null)
                return overrideFn();

            CloseExplorerAsync().GetAwaiter().GetResult();
            return RestartExplorerAsync().GetAwaiter().GetResult();
        }
    }
}
