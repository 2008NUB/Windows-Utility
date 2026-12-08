using System.Diagnostics;
using System.IO.Enumeration;
using CloudFileRefresher.Core.CloudFiles;

namespace CloudFileRefresher.Core.Scanning;

public sealed record ScannedFile(string FullPath, string Name, string RelativeFolder, long Length, FileAttributes Attributes)
{
    public CloudState State { get; init; } = CloudAttributes.Classify(Attributes);
}

public readonly record struct ScanProgress(int FoldersSearched, int MatchingFiles);

public sealed record ScanResult(
    IReadOnlyList<ScannedFile> Files,
    int FoldersSearched,
    int SkippedFolders,
    int SkippedBackups,
    int SkippedByName,
    int SkippedByCloudState = 0);

/// <summary>
/// Walks a folder tree and returns the matching files. Only reads directory listings - never file data.
/// Several folders are read at the same time: in a cloud-synced folder, listing a folder for the first time can mean
/// a round trip to the sync app, so reading them one by one is slow on big project trees.
/// </summary>
public static class FileScanner
{
    /// <summary>How many folders are read at the same time.</summary>
    public const int DefaultWorkers = 8;

    private const int MaxDepth = 128;

    /// <param name="classify">
    /// Works out a file's cloud state when the filter needs it. Defaults to attributes only; the app passes one
    /// that also tells partly downloaded files from online-only ones. Called from several threads at once.
    /// </param>
    public static ScanResult Scan(string rootFolder, FileFilter filter, IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default, Func<ScannedFile, CloudState>? classify = null,
        int workers = DefaultWorkers)
    {
        string root = Path.GetFullPath(rootFolder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Folder not found: {root}");

        var state = new ScanState(root, filter, progress, classify, cancellationToken);
        state.Enqueue(root, 0);

        var threads = Enumerable.Range(0, Math.Max(1, workers))
            .Select(_ => new Thread(state.Work) { IsBackground = true, Name = "Folder scan" })
            .ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        if (state.Error is { } error) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        cancellationToken.ThrowIfCancellationRequested();

        var files = state.Files.ToList();
        files.Sort((a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
        progress?.Report(new ScanProgress(state.Folders, files.Count));
        return new ScanResult(files, state.Folders, state.SkippedFolders, state.Backups, state.ExcludedNames,
            state.ExcludedStates);
    }

    private sealed class ScanState(string root, FileFilter filter, IProgress<ScanProgress>? progress,
        Func<ScannedFile, CloudState>? classify, CancellationToken ct)
    {
        private static readonly EnumerationOptions ListOneFolder = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };

        private readonly System.Collections.Concurrent.ConcurrentQueue<(string Path, int Depth)> _queue = new();
        private readonly object _reportGate = new();
        private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
        private int _pending; // folders queued or being read
        private int _folders, _skippedFolders, _backups, _excludedNames, _excludedStates;

        public System.Collections.Concurrent.ConcurrentBag<ScannedFile> Files { get; } = [];
        public Exception? Error { get; private set; }
        public int Folders => _folders;
        public int SkippedFolders => _skippedFolders;
        public int Backups => _backups;
        public int ExcludedNames => _excludedNames;
        public int ExcludedStates => _excludedStates;

        public void Enqueue(string path, int depth)
        {
            Interlocked.Increment(ref _pending);
            Interlocked.Increment(ref _folders);
            _queue.Enqueue((path, depth));
        }

        public void Work()
        {
            var spin = new SpinWait();
            while (Volatile.Read(ref _pending) > 0 && Error is null && !ct.IsCancellationRequested)
            {
                if (!_queue.TryDequeue(out var folder))
                {
                    spin.SpinOnce(); // another worker is still reading a folder that may add more
                    continue;
                }
                spin.Reset();
                try
                {
                    ReadFolder(folder.Path, folder.Depth);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    // A folder that can't be read (removed, no access) is left out, as before.
                }
                catch (Exception ex)
                {
                    Error ??= ex;
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }

        private void ReadFolder(string path, int depth)
        {
            var entries = new FileSystemEnumerable<(ScannedFile? File, string? Folder)>(path,
                (ref FileSystemEntry e) => e.IsDirectory
                    ? (null, e.ToFullPath())
                    : (new ScannedFile(e.ToFullPath(), e.FileName.ToString(),
                        RelativeFolder(root, e.Directory.ToString()), e.Length, e.Attributes), null),
                ListOneFolder)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (e.IsDirectory)
                    {
                        if (depth >= MaxDepth) return false;
                        if (filter.ShouldSearchFolder(e.FileName)) return true;
                        Interlocked.Increment(ref _skippedFolders);
                        return false;
                    }
                    switch (filter.Evaluate(e.FileName))
                    {
                        case FilterDecision.Include:
                            return true;
                        case FilterDecision.RevitBackup:
                            Interlocked.Increment(ref _backups);
                            return false;
                        case FilterDecision.ExcludedName:
                            Interlocked.Increment(ref _excludedNames);
                            return false;
                        default:
                            return false;
                    }
                },
            };

            foreach (var (found, folder) in entries)
            {
                if (folder is not null)
                {
                    Enqueue(folder, depth + 1);
                    continue;
                }

                var file = found!;
                if (classify is not null || filter.FiltersCloudState)
                {
                    file = file with { State = classify?.Invoke(file) ?? file.State };
                    if (!filter.CloudStates.Contains(file.State))
                    {
                        Interlocked.Increment(ref _excludedStates);
                        continue;
                    }
                }
                Files.Add(file);
                ReportProgress();
            }
        }

        private void ReportProgress()
        {
            if (progress is null || _sinceReport.ElapsedMilliseconds <= 200) return;
            lock (_reportGate)
            {
                if (_sinceReport.ElapsedMilliseconds <= 200) return;
                _sinceReport.Restart();
                progress.Report(new ScanProgress(Folders, Files.Count));
            }
        }
    }

    private static string RelativeFolder(string root, string directory)
    {
        string relative = Path.GetRelativePath(root, directory);
        return relative == "." ? "" : relative;
    }
}
