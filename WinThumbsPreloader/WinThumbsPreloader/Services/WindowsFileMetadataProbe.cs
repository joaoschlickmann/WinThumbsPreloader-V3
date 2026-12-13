#nullable enable
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace WinThumbsPreloader.Services
{
    [SupportedOSPlatform("windows")]
    public sealed class WindowsFileMetadataProbe : IFileMetadataProbe
    {
        private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int FileAttributeRecallOnOpen = 0x00040000;
        private const int FileAttributeRecallOnDataAccess = 0x00400000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetFileAttributesW(string lpFileName);

        public IFileMetadataProbeSession BeginSession() => new Session(this);

        public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId) =>
            ProbeCore(fullPath, expectDirectory, computeLiveCacheId, staWorker: null);

        private FileProbeResult ProbeCore(
            string fullPath,
            bool expectDirectory,
            bool computeLiveCacheId,
            StaShellIdWorker? staWorker)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = 87 };

            try
            {
                string win32Path = ToWin32ExtendedPath(fullPath);
                uint rawAttrs = GetFileAttributesW(win32Path);
                if (rawAttrs == INVALID_FILE_ATTRIBUTES)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_PATH_NOT_FOUND &&
                        PathSecurity.HasReparsePointOrJunctionInPath(fullPath, rejectAnyLeafOrParentReparsePoint: false))
                    {
                        return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = err };
                    }

                    if (err == ERROR_FILE_NOT_FOUND || err == ERROR_PATH_NOT_FOUND)
                        return new FileProbeResult { Outcome = FileProbeOutcome.NotFound, Win32Error = err };

                    // Any transient, access, sharing, network, or device error must fail closed
                    return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = err };
                }

                FileAttributes attrs = (FileAttributes)rawAttrs;
                int attrBits = unchecked((int)rawAttrs);
                bool isCloudPlaceholder =
                    (attrs & FileAttributes.ReparsePoint) != 0 ||
                    (attrs & FileAttributes.Offline) != 0 ||
                    (attrBits & (FileAttributeRecallOnOpen | FileAttributeRecallOnDataAccess)) != 0;

                long mtimeTicks;
                try
                {
                    mtimeTicks = (attrs & FileAttributes.Directory) != 0
                        ? Directory.GetLastWriteTimeUtc(win32Path).Ticks
                        : File.GetLastWriteTimeUtc(win32Path).Ticks;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = ex.HResult };
                }

                ulong? liveId = null;
                if (computeLiveCacheId && !isCloudPlaceholder)
                {
                    liveId = staWorker != null
                        ? staWorker.QueryLiveCacheId(fullPath)
                        : TryReadLiveCacheIdOnSta(fullPath);
                }

                return new FileProbeResult { Outcome = FileProbeOutcome.Exists, LastWriteUtcTicks = mtimeTicks, LiveCacheId = liveId };
            }
            catch (Exception ex)
            {
                return new FileProbeResult { Outcome = FileProbeOutcome.TransientError, Win32Error = ex.HResult };
            }
        }

        private static string ToWin32ExtendedPath(string fullPath)
        {
            if (fullPath.Length < 260 || fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
                return fullPath;

            return fullPath.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + fullPath.Substring(2)
                : @"\\?\" + fullPath;
        }

        private static ulong? TryReadLiveCacheIdOnSta(string fullPath)
        {
            ulong result = 0;
            bool ok = false;
            bool allowSlow = !fullPath.StartsWith(@"\\", StringComparison.Ordinal);

            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                ok = ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out result, allowSlowFallback: allowSlow);
                return ok && result != 0 ? result : null;
            }

            var t = new Thread(() =>
            {
                try { ok = ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out result, allowSlowFallback: allowSlow); }
                finally { ThumbnailPreloader.CleanupCurrentThreadComObjects(); }
            }) { IsBackground = true };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();

            return ok && result != 0 ? result : null;
        }

        internal sealed class Session : IFileMetadataProbeSession
        {
            private readonly WindowsFileMetadataProbe _owner;
            private readonly StaShellIdWorker _worker = new();

            internal int SpawnedStaThreadCount => _worker.SpawnedStaThreadCount;

            public Session(WindowsFileMetadataProbe owner) => _owner = owner;

            public FileProbeResult Probe(string fullPath, bool expectDirectory, bool computeLiveCacheId) =>
                _owner.ProbeCore(fullPath, expectDirectory, computeLiveCacheId, _worker);

            public void Dispose() => _worker.Dispose();
        }

        private sealed class StaShellIdWorker : IDisposable
        {
            private sealed class RequestItem(string fullPath, bool allowSlow)
            {
                public readonly string FullPath = fullPath;
                public readonly bool AllowSlow = allowSlow;
                public readonly ManualResetEventSlim Done = new(false);
                public ulong? Result;
            }

            private readonly object _sync = new();
            private BlockingCollection<RequestItem>? _queue;
            private Thread? _staThread;
            private int _spawnedCount;
            private bool _disposed;

            public int SpawnedStaThreadCount => Volatile.Read(ref _spawnedCount);

            public ulong? QueryLiveCacheId(string fullPath)
            {
                bool allowSlow = !fullPath.StartsWith(@"\\", StringComparison.Ordinal);
                if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    return ThumbnailIdResolver.TryGetThumbnailCacheId(fullPath, out ulong result, allowSlowFallback: allowSlow) && result != 0
                        ? result
                        : null;
                }

                BlockingCollection<RequestItem> queue = EnsureStarted();
                var req = new RequestItem(fullPath, allowSlow);
                try
                {
                    if (!queue.TryAdd(req))
                        return null;

                    req.Done.Wait();
                    return req.Result;
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
                finally
                {
                    req.Done.Dispose();
                }
            }

            private BlockingCollection<RequestItem> EnsureStarted()
            {
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (_queue != null)
                        return _queue;

                    var q = new BlockingCollection<RequestItem>();
                    var thread = new Thread(() =>
                    {
                        using var shellSession = new ThumbnailIdResolver.ShellIdSession();
                        try
                        {
                            foreach (RequestItem req in q.GetConsumingEnumerable())
                            {
                                ulong? resolved = null;
                                try
                                {
                                    string? parentDir = Path.GetDirectoryName(req.FullPath);
                                    string? relName = Path.GetFileName(req.FullPath);
                                    bool ok = shellSession.TryGetThumbnailCacheIdFast(req.FullPath, parentDir, relName, out ulong val);
                                    if (!ok && req.AllowSlow)
                                        ok = ThumbnailIdResolver.TryGetThumbnailCacheId(req.FullPath, out val, allowSlowFallback: true);

                                    if (ok && val != 0)
                                        resolved = val;
                                }
                                catch { resolved = null; }
                                finally
                                {
                                    req.Result = resolved;
                                    try { req.Done.Set(); } catch { }
                                }
                            }
                        }
                        finally
                        {
                            ThumbnailPreloader.CleanupCurrentThreadComObjects();
                        }
                    }) { IsBackground = true, Name = "WTP-OrphanStaProbe" };

                    thread.SetApartmentState(ApartmentState.STA);
                    _queue = q;
                    _staThread = thread;
                    Interlocked.Increment(ref _spawnedCount);
                    thread.Start();
                    return q;
                }
            }

            public void Dispose()
            {
                BlockingCollection<RequestItem>? queue;
                Thread? thread;
                lock (_sync)
                {
                    if (_disposed)
                        return;

                    _disposed = true;
                    queue = _queue;
                    thread = _staThread;
                    _queue = null;
                    _staThread = null;
                }

                if (queue != null)
                {
                    try { queue.CompleteAdding(); } catch { }
                    try { thread?.Join(2000); } catch { }
                    try { queue.Dispose(); } catch { }
                }
            }
        }
    }
}
