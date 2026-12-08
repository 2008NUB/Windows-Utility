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

    /// <summary>
    /// Grace period before freeing up space directly. Shorter than <see cref="ProviderGracePeriod"/>: freeing up an
    /// in-sync file moves no data, so there is nothing to gain from waiting long.
    /// </summary>
    public TimeSpan FreeUpGracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A download makes no progress while it is queued behind others in the sync app. While other files of the run
    /// are making progress, a file is only treated as stalled after this many grace periods.
    /// </summary>
    public int QueuedStallFactor { get; init; } = 4;

    /// <summary>How many times a download is requested directly before its error is reported.</summary>
    public int DirectDownloadAttempts { get; init; } = 3;

    /// <summary>Errors reading a file's state are ignored for this long (e.g. while the sync app restarts).</summary>
    public TimeSpan TransientErrorTolerance { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>A pause between two checks this much longer than expected means the PC was asleep.</summary>
    public TimeSpan SleepDetectionGap { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Time limit for each step (free up space / download) of one file.</summary>
    public TimeSpan StepTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>The longest time between two checks of a file.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(750);

    /// <summary>The first checks are quick, so small files finish fast; the interval then grows to <see cref="PollInterval"/>.</summary>
    public TimeSpan FirstPollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Shared by all files of a run; see <see cref="RunMonitor"/>. Null: each file on its own.</summary>
    public RunMonitor? Monitor { get; init; }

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
        FreeUpGracePeriod = TimeSpan.FromSeconds(Math.Min(5, s.ProviderGraceSeconds)),
        StepTimeout = TimeSpan.FromMinutes(s.TimeoutMinutes),
    };
}
