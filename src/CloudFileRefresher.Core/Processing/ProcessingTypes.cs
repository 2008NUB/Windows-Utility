using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Settings;

namespace CloudFileRefresher.Core.Processing;

public enum FileStage
{
    /// <summary>Found by a scan, not processed yet.</summary>
    Pending,
    /// <summary>Waiting for a free slot.</summary>
    Queued,
    Checking,
    FreeingUpSpace,
    OnlineOnly,
    Downloading,
    Done,
    Skipped,
    Failed,
    Canceled,
}

public readonly record struct FileProgress(FileStage Stage, string Message, double? Percent = null);

public sealed record FileResult(FileStage Stage, string Message, CloudFileInfo? FinalInfo = null)
{
    public bool Succeeded => Stage == FileStage.Done;
}

public sealed record ProcessingOptions
{
    public ProcessingMode Mode { get; init; } = ProcessingMode.Refresh;

    /// <summary>Wait for the re-download to finish before reporting the file as done.</summary>
    public bool WaitForDownload { get; init; } = true;

    /// <summary>If the sync app makes no progress for <see cref="ProviderGracePeriod"/>, ask Windows to do the step directly.</summary>
    public bool ForceIfProviderStalls { get; init; } = true;

    public TimeSpan ProviderGracePeriod { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time limit for each step (free up space / download) of one file.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromMinutes(30);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(750);

    /// <summary>
    /// Shared by all files of a run: limits how many files free up space at the same time. Null means no limit.
    /// </summary>
    public SemaphoreSlim? FreeUpSlots { get; init; }

    /// <summary>
    /// Shared by all files of a run: limits how many files download at the same time. Null means no limit.
    /// </summary>
    public SemaphoreSlim? DownloadSlots { get; init; }

    public static ProcessingOptions FromSettings(AppSettings s) => new()
    {
        Mode = s.Mode,
        WaitForDownload = s.WaitForDownload,
        ForceIfProviderStalls = s.ForceIfProviderStalls,
        ProviderGracePeriod = TimeSpan.FromSeconds(s.ProviderGraceSeconds),
        StepTimeout = TimeSpan.FromMinutes(s.TimeoutMinutes),
    };
}
