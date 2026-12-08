using System.Diagnostics;
using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Settings;

namespace CloudFileRefresher.Core.Processing;

/// <summary>
/// The per-file workflow:
/// <list type="number">
/// <item>"Free up space" (unpin) and wait until the file is online-only,</item>
/// <item>"Always keep on this device" (pin) and wait for the fresh download.</item>
/// </list>
/// The sync app (Desktop Connector) does the work, exactly as when using Explorer's context menu.
/// If it makes no progress for a while, the step is requested from Windows directly.
/// </summary>
public sealed class CloudFileProcessor(ICloudFileApi api)
{
    /// <summary>
    /// Direct requests still running, by file. A direct download blocks until the file is downloaded, so it can
    /// outlive the wait for it (time-out or cancel). It is never started twice for one file (e.g. on a retry), and it
    /// keeps its download slot until it ends.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> DirectRequests =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The direct request still running for a file, if any.</summary>
    internal static Task? RunningDirectRequest(string path) =>
        DirectRequests.TryGetValue(path, out Task? task) && !task.IsCompleted ? task : null;

    private const string LocalChangesMessage = "Has local changes that haven't uploaded yet – left alone so no work is lost.";
    private const string InUseMessage = "Open in another program (e.g. Revit) – close it and run again.";

    public async Task<FileResult> ProcessAsync(string path, ProcessingOptions options,
        IProgress<FileProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var total = Stopwatch.StartNew();
        bool repinIfInterrupted = false;
        bool pinned = false;
        Slot freeUpSlot = Slot.None, downloadSlot = Slot.None;
        try
        {
            if (options.Monitor is { Tripped: true } monitor)
                return NotStartedResult(monitor);

            progress?.Report(new(FileStage.Checking, "Checking…"));
            CloudFileInfo info = api.GetInfo(path);
            if (!info.Exists)
                return new(FileStage.Failed, "File not found – it may have been moved, renamed or deleted.", info);
            if (!info.IsPlaceholder)
                return new(FileStage.Skipped, "Not a cloud file – it isn't in a folder synced by Desktop Connector / Forma.", info);
            if (info.FileSize == 0)
                return new(FileStage.Skipped, "Empty file – nothing to refresh.", info);

            bool freeUp = options.Mode != ProcessingMode.KeepOnDeviceOnly;
            bool keep = options.Mode != ProcessingMode.FreeUpSpaceOnly;

            // Step 1: Free up space.
            if (freeUp && !info.IsOnlineOnly)
            {
                freeUpSlot = await Slot.AcquireAsync(options.FreeUpSlots,
                    () => progress?.Report(new(FileStage.Queued, "Waiting for a free-up slot…")), cancellationToken).ConfigureAwait(false);
                if (freeUpSlot.Waited)
                {
                    // Other files may have failed, or this file may have changed, while it waited for a slot.
                    if (options.Monitor is { Tripped: true } m) return NotStartedResult(m);
                    progress?.Report(new(FileStage.Checking, "Checking…"));
                    info = api.GetInfo(path);
                    if (!info.Exists)
                        return new(FileStage.Failed, "File not found – it may have been moved, renamed or deleted.", info);
                }
            }

            if (freeUp && !info.IsOnlineOnly)
            {
                if (info.InSync == CloudInSyncState.NotInSync)
                    return new(FileStage.Skipped, LocalChangesMessage, info);
                if (api.IsInUse(path))
                    return new(FileStage.Skipped, InUseMessage, info);

                progress?.Report(new(FileStage.FreeingUpSpace, "Freeing up space…"));
                repinIfInterrupted = keep; // in Refresh mode, never leave a file half-way if something goes wrong
                api.SetPinState(path, CloudPinState.Unpinned);

                WaitResult freed = await WaitForAsync(path,
                    isDone: i => i.IsOnlineOnly,
                    directAction: () => DehydrateIfStillSafe(path),
                    onTick: (_, direct) => progress?.Report(new(FileStage.FreeingUpSpace, direct
                        ? "Sync app didn't respond – freeing up space directly…"
                        : "Freeing up space – waiting for the sync app…")),
                    step: "free up space", options, isDownload: false, cancellationToken).ConfigureAwait(false);

                if (freed.SkipReason is { } skip)
                    return Finish(path, FileStage.Skipped, skip, freed.Info, repinIfInterrupted);
                if (freed.Error is { } error)
                {
                    options.Monitor?.ReportStepFailed();
                    return Finish(path, FileStage.Failed, error, freed.Info, repinIfInterrupted);
                }
                // Only a file that finishes completely resets the failure count: with the sync app down, a forced
                // free-up can still succeed while every download fails.
                if (keep) options.Monitor?.ReportProgress();
                else options.Monitor?.ReportStepSucceeded();
                info = freed.Info!;
            }
            freeUpSlot.Dispose();

            if (freeUp)
            {
                progress?.Report(new(FileStage.OnlineOnly, keep ? "Online-only – re-downloading…" : "Online-only"));
                if (!keep) return new(FileStage.Done, $"Space freed – file is online-only ({Elapsed(total)}).", info);
            }

            // Step 2: Always keep on this device (triggers a fresh download).
            downloadSlot = await Slot.AcquireAsync(options.DownloadSlots,
                () => progress?.Report(freeUp
                    ? new(FileStage.OnlineOnly, "Online-only – waiting for a download slot…")
                    : new(FileStage.Queued, "Waiting for a download slot…")), cancellationToken).ConfigureAwait(false);
            if (!freeUp && downloadSlot.Waited && options.Monitor is { Tripped: true } tripped)
                return NotStartedResult(tripped);

            progress?.Report(new(FileStage.Downloading, "Setting “Always keep on this device”…", 0));
            if (info.PinState == CloudPinState.Pinned && !info.IsFullyLocal)
            {
                // Already pinned but not downloaded (a stuck download): setting Pinned again would change nothing,
                // so the sync app would not notice. Clear the pin first so it sees a fresh request.
                api.SetPinState(path, CloudPinState.Unspecified);
            }
            api.SetPinState(path, CloudPinState.Pinned);
            repinIfInterrupted = false;
            pinned = true;

            if (!options.WaitForDownload)
                return new(FileStage.Done, "Set to “Always keep on this device” – the sync app downloads it in the background.", info);

            WaitResult local = await WaitForAsync(path,
                isDone: i => i.IsFullyLocal,
                directAction: () => api.Hydrate(path),
                onTick: (i, direct) => progress?.Report(new(FileStage.Downloading,
                    i.OnDiskBytes > 0 && i.LocalPercent is double p ? $"Downloading… {p:0}%"
                    : direct ? "No download progress yet – asking Windows to download it directly…"
                    : "Waiting for the download to start…",
                    i.OnDiskBytes > 0 ? i.LocalPercent : null)),
                step: "download", options, isDownload: true, cancellationToken).ConfigureAwait(false);

            if (local.Error is { } downloadError)
            {
                options.Monitor?.ReportStepFailed();
                return new(FileStage.Failed, $"{EndSentence(downloadError)} The file stays set to “Always keep on this device”, so the sync app will keep trying.", local.Info);
            }
            options.Monitor?.ReportStepSucceeded();

            return new(FileStage.Done, freeUp
                ? $"Refreshed – fresh copy downloaded ({Elapsed(total)})."
                : $"Available on this device ({Elapsed(total)}).", local.Info);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // A direct "free up space" may still be running: let it finish (it is quick) before setting the file back.
            if (repinIfInterrupted) RunningDirectRequest(path)?.Wait(TimeSpan.FromSeconds(5));
            if (repinIfInterrupted && TryPin(path))
                return new(FileStage.Canceled, "Canceled – set back to “Always keep on this device”.");
            return new(FileStage.Canceled, pinned
                ? "Canceled – the file stays set to “Always keep on this device” and keeps downloading in the background."
                : "Canceled.");
        }
        catch (Exception ex)
        {
            return Finish(path, FileStage.Failed, ex.Message, null, repinIfInterrupted);
        }
        finally
        {
            freeUpSlot.Dispose();
            // A direct download still running counts against the download limit until it ends.
            if (pinned && RunningDirectRequest(path) is { } running)
            {
                Slot slot = downloadSlot;
                running.ContinueWith(_ => slot.Dispose(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else
            {
                downloadSlot.Dispose();
            }
        }
    }

    private static FileResult NotStartedResult(RunMonitor monitor) => new(FileStage.Canceled,
        $"Not started – {monitor.FailuresInARow} files in a row failed, so the sync app doesn't seem to be working. " +
        "Check Desktop Connector, then use “Tick problems” and Start.");

    /// <summary>
    /// The direct "free up space" runs a while after the checks before unpinning. Check again right before it, so a
    /// file that was opened or changed in the meantime is never freed up by force.
    /// </summary>
    private void DehydrateIfStillSafe(string path)
    {
        CloudFileInfo now = api.GetInfo(path);
        if (now.InSync == CloudInSyncState.NotInSync) throw new SkipException(LocalChangesMessage);
        if (now.InSync != CloudInSyncState.InSync)
            throw new SkipException("Couldn't confirm it is fully uploaded – not freed up by force, so no work is lost.");
        if (api.IsInUse(path)) throw new SkipException(InUseMessage);
        api.Dehydrate(path);
    }

    private FileResult Finish(string path, FileStage stage, string message, CloudFileInfo? info, bool repin)
    {
        message = EndSentence(message);
        if (repin && TryPin(path)) message += " The file was set back to “Always keep on this device”.";
        return new(stage, message, info);
    }

    private bool TryPin(string path)
    {
        try
        {
            api.SetPinState(path, CloudPinState.Pinned);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed record WaitResult(CloudFileInfo? Info, string? Error = null, string? SkipReason = null);

    /// <summary>Thrown by a direct action that decided not to go ahead; the file is skipped, not failed.</summary>
    private sealed class SkipException(string message) : Exception(message);

    /// <summary>
    /// Polls the file until <paramref name="isDone"/>, quickly at first and then every <see cref="ProcessingOptions.PollInterval"/>.
    /// If the step stalls, runs <paramref name="directAction"/> in the background.
    /// <list type="bullet">
    /// <item>Free up space: stalled after <see cref="ProcessingOptions.FreeUpGracePeriod"/>; a failed direct attempt
    /// gets one more grace period (the sync app may still finish) before its error is returned.</item>
    /// <item>Download: stalled once nothing in the run has progressed for <see cref="ProcessingOptions.ProviderGracePeriod"/>
    /// (or this file alone for <see cref="ProcessingOptions.QueuedStallFactor"/> grace periods, as it may just be queued).
    /// A failed direct attempt is retried; its error is returned after <see cref="ProcessingOptions.DirectDownloadAttempts"/>
    /// attempts without progress.</item>
    /// </list>
    /// Errors reading the file are tolerated for <see cref="ProcessingOptions.TransientErrorTolerance"/>, and time spent
    /// asleep doesn't count.
    /// </summary>
    private async Task<WaitResult> WaitForAsync(
        string path,
        Func<CloudFileInfo, bool> isDone,
        Action directAction,
        Action<CloudFileInfo, bool> onTick,
        string step,
        ProcessingOptions options,
        bool isDownload,
        CancellationToken cancellationToken)
    {
        TimeSpan grace = isDownload ? options.ProviderGracePeriod : options.FreeUpGracePeriod;
        RunMonitor? monitor = options.Monitor;
        TimeSpan deadline = options.StepTimeout;
        var elapsed = Stopwatch.StartNew();
        var sinceChange = Stopwatch.StartNew();
        var sinceGoodRead = Stopwatch.StartNew();
        var sinceLastCheck = Stopwatch.StartNew();
        TimeSpan delay = options.FirstPollInterval < options.PollInterval ? options.FirstPollInterval : options.PollInterval;
        long lastOnDisk = long.MinValue;
        CloudFileInfo? lastInfo = null;
        string? lastReadError = null;
        Task? direct = null;
        int maxAttempts = isDownload ? Math.Max(1, options.DirectDownloadAttempts) : 1;
        int directAttempts = 0;
        var sinceDirectAttempt = new Stopwatch();
        Exception? directError = null;
        var sinceDirectError = new Stopwatch();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // A much longer pause than expected means the PC was asleep: don't count that time.
            TimeSpan gap = sinceLastCheck.Elapsed - delay;
            if (gap >= options.SleepDetectionGap)
            {
                deadline += gap;
                sinceChange.Restart();
                sinceGoodRead.Restart();
                if (directError is not null) sinceDirectError.Restart();
            }
            sinceLastCheck.Restart();

            CloudFileInfo? info = TryRead(path, ref lastReadError);
            if (info is not null)
            {
                sinceGoodRead.Restart();
                lastInfo = info;
                if (isDone(info)) return new(info);

                if (info.OnDiskBytes != lastOnDisk)
                {
                    if (lastOnDisk != long.MinValue)
                    {
                        monitor?.ReportProgress();
                        directAttempts = 0; // progress again: the sync app is working
                        directError = null;
                    }
                    lastOnDisk = info.OnDiskBytes;
                    sinceChange.Restart();
                }

                onTick(info, direct is not null || directError is not null);
            }
            else if (sinceGoodRead.Elapsed >= options.TransientErrorTolerance)
            {
                return new(lastInfo, lastReadError);
            }

            if (direct is { IsCompleted: true })
            {
                if (direct.IsFaulted)
                {
                    Exception error = direct.Exception!.GetBaseException();
                    if (error is SkipException skip) return new(lastInfo, SkipReason: skip.Message);
                    directError = error;
                    sinceDirectError.Restart();
                }
                direct = null;
            }

            if (directError is not null && directAttempts >= maxAttempts && sinceDirectError.Elapsed >= grace)
                return new(lastInfo, directError.Message);

            if (elapsed.Elapsed >= deadline)
            {
                string last = directError is null ? "" : $" Last error: {directError.Message}";
                return new(lastInfo, $"Timed out after {Format(options.StepTimeout)} waiting to {step}.{last}");
            }

            // Direct attempts are spaced at least two grace periods apart, so the sync app gets a chance in between.
            bool mayStartDirect = options.ForceIfProviderStalls && direct is null && info is not null
                && directAttempts < maxAttempts && (directAttempts == 0 || sinceDirectAttempt.Elapsed >= grace * 2);
            if (mayStartDirect && IsStalled(sinceChange.Elapsed, grace, isDownload, monitor, options.QueuedStallFactor))
            {
                directAttempts++;
                sinceDirectAttempt.Restart();
                directError = null;
                direct = StartDirect(path, directAction);
            }

            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            if (delay < options.PollInterval)
            {
                delay = TimeSpan.FromTicks((long)(delay.Ticks * 1.5));
                if (delay > options.PollInterval) delay = options.PollInterval;
            }
        }
    }

    /// <summary>Starts a direct request, or joins the one still running for this file.</summary>
    private static Task StartDirect(string path, Action directAction)
    {
        while (true)
        {
            if (RunningDirectRequest(path) is { } running) return running;

            var task = new Task(directAction, TaskCreationOptions.LongRunning);
            if (DirectRequests.TryGetValue(path, out Task? old))
            {
                if (!old.IsCompleted || !DirectRequests.TryUpdate(path, task, old)) continue;
            }
            else if (!DirectRequests.TryAdd(path, task))
            {
                continue;
            }

            // If we stop waiting (cancel/time-out) the request may fail later: observe it so it isn't unhandled.
            task.ContinueWith(t =>
            {
                _ = t.Exception;
                DirectRequests.TryRemove(new KeyValuePair<string, Task>(path, t));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            task.Start(TaskScheduler.Default);
            return task;
        }
    }

    private static bool IsStalled(TimeSpan sinceChange, TimeSpan grace, bool isDownload, RunMonitor? monitor, int queuedFactor)
    {
        if (sinceChange < grace) return false;
        if (!isDownload || monitor is null) return true;
        // Other files are downloading: this one may just be waiting its turn in the sync app.
        return monitor.SinceProgress >= grace || sinceChange >= grace * queuedFactor;
    }

    private CloudFileInfo? TryRead(string path, ref string? error)
    {
        try
        {
            CloudFileInfo info = api.GetInfo(path);
            if (info.Exists) return info;
            error = "The file disappeared while waiting.";
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>A place in <see cref="ProcessingOptions.FreeUpSlots"/> or <see cref="ProcessingOptions.DownloadSlots"/>.</summary>
    private sealed class Slot : IDisposable
    {
        public static readonly Slot None = new(null, waited: false);

        private SemaphoreSlim? _semaphore;

        private Slot(SemaphoreSlim? semaphore, bool waited)
        {
            _semaphore = semaphore;
            Waited = waited;
        }

        /// <summary>True if the file had to wait for the slot.</summary>
        public bool Waited { get; }

        /// <summary>Takes a slot, calling <paramref name="onWait"/> first if none is free. No limit: returns at once.</summary>
        public static async Task<Slot> AcquireAsync(SemaphoreSlim? semaphore, Action onWait, CancellationToken ct)
        {
            if (semaphore is null) return None;
            if (semaphore.Wait(0)) return new(semaphore, waited: false);
            onWait();
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new(semaphore, waited: true);
        }

        /// <summary>Frees the slot; safe to call more than once.</summary>
        public void Dispose()
        {
            try
            {
                Interlocked.Exchange(ref _semaphore, null)?.Release();
            }
            catch (ObjectDisposedException)
            {
                // The run has ended and its limits are gone.
            }
        }
    }

    private static string EndSentence(string text)
    {
        text = text.TrimEnd();
        return text.EndsWith('.') || text.EndsWith('!') || text.EndsWith('?') ? text : text + ".";
    }

    private static string Format(TimeSpan t) =>
        t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0.#} min" : $"{t.TotalSeconds:0} s";

    private static string Elapsed(Stopwatch sw) =>
        sw.Elapsed.TotalHours >= 1 ? sw.Elapsed.ToString(@"h\:mm\:ss") : sw.Elapsed.ToString(@"m\:ss");
}
