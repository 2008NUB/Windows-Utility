using System.Diagnostics;

namespace CloudFileRefresher.Core.Processing;

/// <summary>
/// Shared by all files of one run. Tells a file that is merely queued behind other downloads apart from a sync app
/// that has stopped working, and stops new files from being started once several files in a row have failed.
/// </summary>
public sealed class RunMonitor
{
    private long _lastProgress = Stopwatch.GetTimestamp();
    private int _failuresInARow;

    /// <summary>How many steps in a row may fail before no new files are started. Default 3.</summary>
    public int FailureLimit { get; init; } = 3;

    /// <summary>True once <see cref="FailureLimit"/> steps in a row have failed: the sync app isn't working.</summary>
    public bool Tripped => Volatile.Read(ref _failuresInARow) >= FailureLimit;

    public int FailuresInARow => Volatile.Read(ref _failuresInARow);

    /// <summary>Time since any file of the run last made progress.</summary>
    public TimeSpan SinceProgress => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastProgress));

    /// <summary>A file's local size changed or a step finished.</summary>
    public void ReportProgress() => Interlocked.Exchange(ref _lastProgress, Stopwatch.GetTimestamp());

    public void ReportStepSucceeded()
    {
        Interlocked.Exchange(ref _failuresInARow, 0);
        ReportProgress();
    }

    public void ReportStepFailed() => Interlocked.Increment(ref _failuresInARow);
}
