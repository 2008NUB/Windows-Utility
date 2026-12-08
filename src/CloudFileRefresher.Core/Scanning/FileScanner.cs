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

/// <summary>Walks a folder tree and returns the matching files. Only reads directory listings - never file data.</summary>
public static class FileScanner
{
    /// <param name="classify">
    /// Works out a file's cloud state when the filter needs it. Defaults to attributes only; the app passes one
    /// that also tells partly downloaded files from online-only ones.
    /// </param>
    public static ScanResult Scan(string rootFolder, FileFilter filter, IProgress<ScanProgress>? progress = null,
        CancellationToken cancellationToken = default, Func<ScannedFile, CloudState>? classify = null)
    {
        string root = Path.GetFullPath(rootFolder);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Folder not found: {root}");

        int folders = 1, skippedFolders = 0, backups = 0, excludedNames = 0, excludedStates = 0;
        var files = new List<ScannedFile>();
        var sinceReport = Stopwatch.StartNew();

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            MaxRecursionDepth = 128,
        };

        var enumerable = new FileSystemEnumerable<ScannedFile>(root,
            (ref FileSystemEntry e) => new ScannedFile(
                e.ToFullPath(),
                e.FileName.ToString(),
                RelativeFolder(root, e.Directory.ToString()),
                e.Length,
                e.Attributes),
            options)
        {
            ShouldRecursePredicate = (ref FileSystemEntry e) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!filter.ShouldSearchFolder(e.FileName))
                {
                    skippedFolders++;
                    return false;
                }
                folders++;
                return true;
            },
            ShouldIncludePredicate = (ref FileSystemEntry e) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (e.IsDirectory) return false;
                switch (filter.Evaluate(e.FileName))
                {
                    case FilterDecision.Include:
                        return true;
                    case FilterDecision.RevitBackup:
                        backups++;
                        return false;
                    case FilterDecision.ExcludedName:
                        excludedNames++;
                        return false;
                    default:
                        return false;
                }
            },
        };

        foreach (var found in enumerable)
        {
            var file = found;
            if (classify is not null || filter.FiltersCloudState)
            {
                file = found with { State = classify?.Invoke(found) ?? found.State };
                if (!filter.CloudStates.Contains(file.State))
                {
                    excludedStates++;
                    continue;
                }
            }
            files.Add(file);
            if (progress is not null && sinceReport.ElapsedMilliseconds > 200)
            {
                progress.Report(new ScanProgress(folders, files.Count));
                sinceReport.Restart();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        files.Sort((a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
        progress?.Report(new ScanProgress(folders, files.Count));
        return new ScanResult(files, folders, skippedFolders, backups, excludedNames, excludedStates);
    }

    private static string RelativeFolder(string root, string directory)
    {
        string relative = Path.GetRelativePath(root, directory);
        return relative == "." ? "" : relative;
    }
}
