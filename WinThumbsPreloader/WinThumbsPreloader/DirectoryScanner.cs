using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using WinThumbsPreloader.Properties;
using static WinThumbsPreloader.Logger;

#nullable enable

namespace WinThumbsPreloader
{
    public readonly record struct ScannedItem(
        string FullPath,
        string? ParentDirectory,
        string? RelativeName,
        bool IsDirectory,
        bool IsNetworkPath,
        FileAttributes Attributes = FileAttributes.Normal,
        long LastWriteUtcTicks = 0
    );

    [SupportedOSPlatform("windows")]
    sealed class DirectoryScanner
    {
        public const int MaxDirectoryDepth = 128;

        private readonly record struct PendingDirectory(
            string FullPath,
            string CanonicalKey,
            string? ParentPath,
            string? FolderName,
            int Depth,
            long LastWriteUtcTicks);

        public volatile bool cancelled = false;
        public int totalItemsCount = 0;
        public volatile bool scanCompleted = false;

        private readonly bool includeNestedDirectories;
        private readonly bool multiThreaded;
        private readonly string path;
        private readonly bool isNetworkPath;
        private readonly bool preloadAllFolders;
        private readonly bool preloadFolderIcons;
        private readonly int threadCount;
        private readonly HashSet<string> thumbnailExtensions;
        private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> thumbnailExtensionsSpanLookup;
        private readonly FileSystemEnumerable<bool>.FindPredicate matchFileOnlyPredicate;
        private readonly FileSystemEnumerable<(string Name, bool IsDirectory, FileAttributes Attributes, long LastWriteUtcTicks)>.FindPredicate includeDirsPredicate;
        private readonly FileSystemEnumerable<(string Name, bool IsDirectory, FileAttributes Attributes, long LastWriteUtcTicks)>.FindPredicate filesOnlyPredicate;
        private readonly Func<string, bool>? directoryPrunePredicate;

        public DirectoryScanner(
            string path,
            bool includeNestedDirectories,
            bool multiThreaded,
            int threadCount,
            Func<string, bool>? directoryPrunePredicate = null)
        {
            WriteLine("Initializing Directory Scanner - DirectoryScanner(string, bool, bool, int)", LoggingFrequency.PreloaderLogging);
            this.directoryPrunePredicate = directoryPrunePredicate;
            thumbnailExtensions = LoadExtensions();
            thumbnailExtensionsSpanLookup = thumbnailExtensions.GetAlternateLookup<ReadOnlySpan<char>>();
            matchFileOnlyPredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && ShouldIncludeFileName(entry.FileName);
            includeDirsPredicate = (ref FileSystemEntry entry) => entry.IsDirectory || ShouldIncludeFileName(entry.FileName);
            filesOnlyPredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && ShouldIncludeFileName(entry.FileName);
            this.path = NetworkPathResolver.NormalizeAndResolvePath(path) ?? path;
            this.isNetworkPath = NetworkPathResolver.IsNetworkOrMappedPath(this.path);
            this.includeNestedDirectories = includeNestedDirectories;
            this.multiThreaded = multiThreaded;
            this.threadCount = Math.Max(1, threadCount);
            this.preloadFolderIcons = Settings.Default.PreloadFolderIcons;
            this.preloadAllFolders = Settings.Default.PreloadAllFolders;
            WriteLine($"Resolved Scanner Path: {this.path} (Network/Mapped: {this.isNetworkPath})", LoggingFrequency.PreloaderLogging);
            WriteLine("IncludeNestedDirectories: " + includeNestedDirectories, LoggingFrequency.PreloaderLogging);
            WriteLine("preloadFolderIcons: " + preloadFolderIcons, LoggingFrequency.PreloaderLogging);
            WriteLine("preloadAllFolders: " + preloadAllFolders, LoggingFrequency.PreloaderLogging);
        }

        private HashSet<string> LoadExtensions()
        {
            try
            {
                var exts = Settings.Default.ExtensionsText
                    .Split([',', ' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(ext => "." + ext.Trim().TrimStart('.').ToLowerInvariant())
                    .Where(ext => ext.Length > 1)
                    .Distinct();

                return new HashSet<string>(exts, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                WriteLine("Failed to load extensions, using defaults: " + ex.Message, LoggingFrequency.PreloaderLogging);

                return new HashSet<string>(
                [
                    ".ai",".avi",".avif",".bmp",".gif",".heic",".heif",".jpg",".jpeg",
                    ".mkv",".mov",".mp4",".png",".psb",".psd",".svg",".tif",".tiff",".webp"
                ], StringComparer.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// Streams discovered items directly into a bounded/unbounded ChannelWriter so consumers can start
        /// extracting thumbnails immediately while directory enumeration is still running.
        /// </summary>
        public void ScanToChannel(ChannelWriter<ScannedItem> writer, CancellationToken cancellationToken = default)
        {
            try
            {
                if (!includeNestedDirectories)
                    ScanFirstLevelToChannel(writer, cancellationToken);
                else if (multiThreaded)
                    ScanNestedParallelToChannel(writer, cancellationToken);
                else
                    ScanNestedSequentialToChannel(writer, cancellationToken);
            }
            finally
            {
                scanCompleted = true;
                writer.TryComplete();
            }
        }

        private bool TryEnqueueScannedItem(ChannelWriter<ScannedItem> writer, in ScannedItem item, CancellationToken cancellationToken)
        {
            if (writer.TryWrite(item))
            {
                Interlocked.Increment(ref totalItemsCount);
                return true;
            }

            try
            {
                while (!cancelled && !cancellationToken.IsCancellationRequested)
                {
                    ValueTask<bool> waitTask = writer.WaitToWriteAsync(cancellationToken);
                    bool canWrite = waitTask.IsCompletedSuccessfully
                        ? waitTask.Result
                        : waitTask.AsTask().GetAwaiter().GetResult();

                    if (!canWrite)
                    {
                        cancelled = true;
                        return false;
                    }

                    if (writer.TryWrite(item))
                    {
                        Interlocked.Increment(ref totalItemsCount);
                        return true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }

            return false;
        }

        public ScannedItem[] GetScannedItems()
        {
            var channel = Channel.CreateUnbounded<ScannedItem>(new UnboundedChannelOptions
            {
                SingleWriter = !multiThreaded || !includeNestedDirectories,
                SingleReader = true
            });

            ScanToChannel(channel.Writer);

            var scannedList = new List<ScannedItem>();
            while (channel.Reader.TryRead(out ScannedItem item))
                scannedList.Add(item);

            if (multiThreaded && includeNestedDirectories)
                scannedList.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.FullPath, b.FullPath));

            return scannedList.ToArray();
        }

        private bool ShouldIncludeFileName(ReadOnlySpan<char> fileName)
        {
            ReadOnlySpan<char> ext = Path.GetExtension(fileName);
            return !ext.IsEmpty && (thumbnailExtensions.Count == 0 || thumbnailExtensionsSpanLookup.Contains(ext));
        }

        private bool DirectoryContainsMatchingFile(string directoryPath, EnumerationOptions enumOptions)
        {
            var enumerable = new FileSystemEnumerable<bool>(directoryPath, static (ref FileSystemEntry _) => true, enumOptions)
            {
                ShouldIncludePredicate = matchFileOnlyPredicate
            };

            foreach (bool _ in enumerable)
                return !cancelled;

            return false;
        }

        private FileSystemEnumerable<(string Name, bool IsDirectory, FileAttributes Attributes, long LastWriteUtcTicks)> CreateDirectoryEnumerable(
            string directoryPath,
            EnumerationOptions enumOptions,
            bool includeDirectories)
        {
            return new FileSystemEnumerable<(string Name, bool IsDirectory, FileAttributes Attributes, long LastWriteUtcTicks)>(
                directoryPath,
                static (ref FileSystemEntry entry) => (entry.FileName.ToString(), entry.IsDirectory, entry.Attributes, entry.LastWriteTimeUtc.UtcTicks),
                enumOptions)
            {
                ShouldIncludePredicate = includeDirectories ? includeDirsPredicate : filesOnlyPredicate
            };
        }

        private void ScanFirstLevelToChannel(ChannelWriter<ScannedItem> writer, CancellationToken cancellationToken)
        {
            WriteLine("Scanning items for only first level", LoggingFrequency.PreloaderLogging);
            var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, RecurseSubdirectories = false };

            try
            {
                string rootFullName = Path.GetFullPath(path);
                foreach (var (name, isDirectory, attributes, lastWriteUtcTicks) in CreateDirectoryEnumerable(rootFullName, enumOptions, preloadFolderIcons))
                {
                    if (cancelled || cancellationToken.IsCancellationRequested)
                        break;

                    string entryFullName = Path.Join(rootFullName, name);
                    if (isDirectory)
                    {
                        if (directoryPrunePredicate != null && directoryPrunePredicate(entryFullName))
                            continue;

                        if (preloadAllFolders)
                        {
                            TryEnqueueScannedItem(writer, new ScannedItem(entryFullName, rootFullName, name, true, isNetworkPath, attributes, lastWriteUtcTicks), cancellationToken);
                            continue;
                        }

                        try
                        {
                            if (DirectoryContainsMatchingFile(entryFullName, enumOptions))
                                TryEnqueueScannedItem(writer, new ScannedItem(entryFullName, rootFullName, name, true, isNetworkPath, attributes, lastWriteUtcTicks), cancellationToken);
                        }
                        catch (Exception e)
                        {
                            WriteLine("Exception thrown while scanning subdirectory: " + e.Message, LoggingFrequency.DebugLogging);
                        }
                    }
                    else
                    {
                        TryEnqueueScannedItem(writer, new ScannedItem(entryFullName, rootFullName, name, false, isNetworkPath, attributes, lastWriteUtcTicks), cancellationToken);
                    }
                }
            }
            catch (Exception e)
            {
                WriteLine("Exception thrown while scanning directory: " + e.Message, LoggingFrequency.DebugLogging);
            }
        }

        private PendingDirectory CreateRootDirectory(out string rootFullName, out string rootCanonical)
        {
            rootFullName = Path.GetFullPath(path);
            rootCanonical = PathSecurity.TryGetCanonicalPathKey(rootFullName, out string? rk) && rk != null
                ? rk
                : PathSecurity.NormalizePathKey(rootFullName);

            return new PendingDirectory(rootFullName, rootCanonical, Path.GetDirectoryName(rootFullName), Path.GetFileName(rootFullName), 0, 0);
        }

        private static string? TryResolveChildCanonicalKey(string parentCanonical, string entryFullName, string entryName, FileAttributes attributes)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                return PathSecurity.TryGetCanonicalPathKey(entryFullName, out string? resolvedKey) && !string.IsNullOrEmpty(resolvedKey)
                    ? resolvedKey
                    : null;
            }

            return PathSecurity.NormalizePathKey(Path.Join(parentCanonical, entryName));
        }

        private bool ProcessDirectoryEntries(
            in PendingDirectory currentDir,
            EnumerationOptions enumOptions,
            ChannelWriter<ScannedItem> writer,
            CancellationToken cancellationToken,
            Func<bool> shouldAbort,
            Func<string, bool> tryMarkVisited,
            Action<PendingDirectory> enqueueSubdirectory)
        {
            bool directoryContainsThumbnail = false;

            try
            {
                foreach (var (name, isDirectory, attributes, lastWriteUtcTicks) in CreateDirectoryEnumerable(currentDir.FullPath, enumOptions, includeDirectories: true))
                {
                    if (shouldAbort())
                        return false;

                    string entryFullName = Path.Join(currentDir.FullPath, name);
                    if (isDirectory)
                    {
                        int nextDepth = currentDir.Depth + 1;
                        if (nextDepth > MaxDirectoryDepth || (directoryPrunePredicate != null && directoryPrunePredicate(entryFullName)))
                            continue;

                        string? childCanonical = TryResolveChildCanonicalKey(currentDir.CanonicalKey, entryFullName, name, attributes);
                        if (childCanonical == null || !tryMarkVisited(childCanonical))
                            continue;

                        enqueueSubdirectory(new PendingDirectory(entryFullName, childCanonical, currentDir.FullPath, name, nextDepth, lastWriteUtcTicks));
                    }
                    else if (TryEnqueueScannedItem(writer, new ScannedItem(entryFullName, currentDir.FullPath, name, false, isNetworkPath, attributes, lastWriteUtcTicks), cancellationToken))
                    {
                        directoryContainsThumbnail = true;
                    }
                }
            }
            catch (Exception e)
            {
                WriteLine("Exception thrown while scanning directory: " + e.Message, LoggingFrequency.DebugLogging);
            }

            if (!shouldAbort() && !cancelled && !cancellationToken.IsCancellationRequested && preloadFolderIcons && (directoryContainsThumbnail || preloadAllFolders))
            {
                TryEnqueueScannedItem(writer, new ScannedItem(currentDir.FullPath, currentDir.ParentPath, currentDir.FolderName, true, isNetworkPath, FileAttributes.Directory, currentDir.LastWriteUtcTicks), cancellationToken);
            }

            return true;
        }

        private void ScanNestedSequentialToChannel(ChannelWriter<ScannedItem> writer, CancellationToken cancellationToken)
        {
            WriteLine("Scanning items for nested directories sequentially", LoggingFrequency.PreloaderLogging);
            var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            PendingDirectory rootDir = CreateRootDirectory(out string rootFullName, out string rootCanonical);

            var visitedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { PathSecurity.NormalizePathKey(rootFullName), rootCanonical };
            var queue = new Queue<PendingDirectory>();
            queue.Enqueue(rootDir);

            while (queue.Count > 0 && !cancelled && !cancellationToken.IsCancellationRequested)
            {
                ProcessDirectoryEntries(
                    queue.Dequeue(), enumOptions, writer, cancellationToken,
                    () => cancelled || cancellationToken.IsCancellationRequested,
                    visitedTargets.Add,
                    queue.Enqueue);
            }
        }

        private void ScanNestedParallelToChannel(ChannelWriter<ScannedItem> writer, CancellationToken cancellationToken)
        {
            // Cap SMB directory enumeration concurrency to avoid overwhelming network shares while keeping local NVMe at full speed
            int scannerDegree = isNetworkPath ? Math.Clamp(threadCount, 2, 8) : threadCount;
            WriteLine($"Scanning items for nested directories in parallel (degree={scannerDegree})", LoggingFrequency.PreloaderLogging);

            var enumOptions = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 };
            PendingDirectory rootDir = CreateRootDirectory(out string rootFullName, out string rootCanonical);

            var visitedTargets = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            visitedTargets.TryAdd(PathSecurity.NormalizePathKey(rootFullName), 0);
            visitedTargets.TryAdd(rootCanonical, 0);

            using var directoriesToProcess = new BlockingCollection<PendingDirectory> { rootDir };
            int pendingWork = 1;

            void AbortRemainingQueue()
            {
                try
                {
                    directoriesToProcess.CompleteAdding();
                    while (directoriesToProcess.TryTake(out _))
                        Interlocked.Decrement(ref pendingWork);
                }
                catch { }
            }

            Parallel.ForEach(
                Partitioner.Create(directoriesToProcess.GetConsumingEnumerable(), EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { MaxDegreeOfParallelism = scannerDegree },
                (currentDir, loopState) =>
                {
                    try
                    {
                        bool ShouldAbort() => cancelled || cancellationToken.IsCancellationRequested || loopState.ShouldExitCurrentIteration;
                        if (ShouldAbort() || !ProcessDirectoryEntries(
                            currentDir, enumOptions, writer, cancellationToken, ShouldAbort,
                            key => visitedTargets.TryAdd(key, 0),
                            subdir =>
                            {
                                Interlocked.Increment(ref pendingWork);
                                try { directoriesToProcess.Add(subdir); }
                                catch (InvalidOperationException) { Interlocked.Decrement(ref pendingWork); }
                            }))
                        {
                            AbortRemainingQueue();
                            loopState.Stop();
                        }
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref pendingWork) == 0)
                        {
                            try { directoriesToProcess.CompleteAdding(); }
                            catch { }
                        }
                    }
                });
        }
    }
}
