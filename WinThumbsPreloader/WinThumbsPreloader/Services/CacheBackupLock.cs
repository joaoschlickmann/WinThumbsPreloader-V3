#nullable enable
using System;
using System.IO;
using System.Security;
using static WinThumbsPreloader.Logger;

namespace WinThumbsPreloader.Services
{
    internal static class CacheBackupLock
    {
        private const string LockFileName = ".WinThumbsPreloader_BackupLock.lock";

        private const uint ErrorAccessDenied = 0x80070005;
        private const uint ErrorSharingViolation = 0x80070020;
        private const uint ErrorLockViolation = 0x80070021;

        private static FileStream? _handle;
        private static readonly object _sync = new();

        public static bool IsHeldByThisProcess
        {
            get
            {
                lock (_sync)
                {
                    return _handle != null;
                }
            }
        }

        internal enum AcquireResult
        {
            Acquired,
            AlreadyHeldByThisProcess,
            AlreadyHeldByAnotherProcess,
            PermissionDenied,
            InvalidPath,
            Failed
        }

        public static AcquireResult TryAcquire(string? backupFolder, out Exception? exception)
        {
            lock (_sync)
            {
                exception = null;

                if (_handle != null)
                {
                    WriteLine("Backup lock is already held by this process.", LoggingFrequency.DebugLogging);

                    return AcquireResult.AlreadyHeldByThisProcess;
                }

                if (string.IsNullOrWhiteSpace(backupFolder))
                {
                    exception = new ArgumentException("No backup folder was provided.", nameof(backupFolder));

                    return AcquireResult.InvalidPath;
                }

                try
                {
                    if (PathSecurity.HasReparsePointOrJunctionInPath(backupFolder, rejectAnyLeafOrParentReparsePoint: false) ||
                        PathSecurity.IsReparsePoint(backupFolder))
                    {
                        exception = new IOException("Backup lock refuses reparse-point or junction directories.");
                        return AcquireResult.InvalidPath;
                    }

                    DirectoryInfo lockDirInfo = Directory.CreateDirectory(backupFolder);
                    if ((lockDirInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        exception = new IOException("Backup lock directory cannot be a reparse point.");
                        return AcquireResult.InvalidPath;
                    }

                    string lockFilePath = Path.Combine(backupFolder, LockFileName);
                    if (PathSecurity.IsReparsePoint(lockFilePath))
                    {
                        exception = new IOException("Backup lock file cannot be a reparse point.");
                        return AcquireResult.InvalidPath;
                    }

                    _handle = new FileStream(
                        lockFilePath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        bufferSize: 4096,
                        FileOptions.DeleteOnClose
                    );

                    return AcquireResult.Acquired;
                }
                catch (IOException ex) when (IsSharingViolation(ex))
                {
                    exception = ex;

                    WriteLine("Backup lock is already held by another process.", LoggingFrequency.DebugLogging);

                    return AcquireResult.AlreadyHeldByAnotherProcess;
                }
                catch (UnauthorizedAccessException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Permission denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (SecurityException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Security permission denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (Exception ex) when (IsAccessDenied(ex))
                {
                    exception = ex;
                    LogAcquireFailure("Access denied", ex);
                    return AcquireResult.PermissionDenied;
                }
                catch (ArgumentException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Invalid backup lock path", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (NotSupportedException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Unsupported backup lock path", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (PathTooLongException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock path is too long", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (DirectoryNotFoundException ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock directory was not found", ex);
                    return AcquireResult.InvalidPath;
                }
                catch (Exception ex)
                {
                    exception = ex;
                    LogAcquireFailure("Backup lock acquisition failed", ex);
                    return AcquireResult.Failed;
                }
            }
        }

        private static bool IsSharingViolation(IOException exception)
        {
            uint hResult = unchecked((uint)exception.HResult);

            return hResult == ErrorSharingViolation ||
                   hResult == ErrorLockViolation;
        }

        private static bool IsAccessDenied(Exception exception)
        {
            return unchecked((uint)exception.HResult) == ErrorAccessDenied;
        }

        private static void LogAcquireFailure(string category, Exception exception)
        {
            WriteLine($"{category}: {exception.GetType().Name}: " + exception.Message, LoggingFrequency.GUILogging);
        }

        public static void Release()
        {
            lock (_sync)
            {
                try
                {
                    _handle?.Dispose();
                }
                catch (Exception ex)
                {
                    WriteLine("Failed to release backup lock: " + ex.Message, LoggingFrequency.DebugLogging);
                }
                finally
                {
                    _handle = null;
                }
            }
        }
    }
}
