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
    public async Task<FileResult> ProcessAsync(string path, ProcessingOptions options,
        IProgress<FileProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var total = Stopwatch.StartNew();
        bool repinIfInterrupted = false;
        bool pinned = false;
        Slot freeUpSlot = Slot.None, downloadSlot = Slot.None;
        try
        {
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
                    // The file may have changed while it waited for a slot.
                    progress?.Report(new(FileStage.Checking, "Checking…"));
                    info = api.GetInfo(path);
                    if (!info.Exists)
                        return new(FileStage.Failed, "File not found – it may have been moved, renamed or deleted.", info);
                }
            }

            if (freeUp && !info.IsOnlineOnly)
            {
                if (info.InSync == CloudInSyncState.NotInSync)
                    return new(FileStage.Skipped, "Has local changes that haven't uploaded yet – left alone so no work is lost.", info);
                if (api.IsInUse(path))
                    return new(FileStage.Skipped, "Open in another program (e.g. Revit) – close it and run again.", info);

                progress?.Report(new(FileStage.FreeingUpSpace, "Freeing up space…"));
                repinIfInterrupted = keep; // in Refresh mode, never leave a file half-way if something goes wrong
                api.SetPinState(path, CloudPinState.Unpinned);

                var (freed, error) = await WaitForAsync(path,
                    isDone: i => i.IsOnlineOnly,
                    directAction: () => api.Dehydrate(path),
                    onTick: (_, direct) => progress?.Report(new(FileStage.FreeingUpSpace, direct
                        ? "Sync app didn't respond – freeing up space directly…"
                        : "Freeing up space – waiting for the sync app…")),
                    step: "free up space", options, cancellationToken).ConfigureAwait(false);

                if (error is not null) return Fail(path, error, freed, repinIfInterrupted);
                info = freed!;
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
            progress?.Report(new(FileStage.Downloading, "Setting “Always keep on this device”…", 0));
            api.SetPinState(path, CloudPinState.Pinned);
            repinIfInterrupted = false;
            pinned = true;

            if (!options.WaitForDownload)
                return new(FileStage.Done, "Set to “Always keep on this device” – the sync app downloads it in the background.", info);

            var (local, downloadError) = await WaitForAsync(path,
                isDone: i => i.IsFullyLocal,
                directAction: () => api.Hydrate(path),
                onTick: (i, direct) => progress?.Report(new(FileStage.Downloading,
                    i.OnDiskBytes > 0 && i.LocalPercent is double p ? $"Downloading… {p:0}%"
                    : direct ? "No download progress yet – asking Windows to download it directly…"
                    : "Waiting for the download to start…",
                    i.OnDiskBytes > 0 ? i.LocalPercent : null)),
                step: "download", options, cancellationToken).ConfigureAwait(false);

            if (downloadError is not null)
                return new(FileStage.Failed, $"{EndSentence(downloadError)} The file stays set to “Always keep on this device”, so the sync app will keep trying.", local);

            return new(FileStage.Done, freeUp
                ? $"Refreshed – fresh copy downloaded ({Elapsed(total)})."
                : $"Available on this device ({Elapsed(total)}).", local);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (repinIfInterrupted && TryPin(path))
                return new(FileStage.Canceled, "Canceled – set back to “Always keep on this device”.");
            return new(FileStage.Canceled, pinned
                ? "Canceled – the file stays set to “Always keep on this device” and keeps downloading in the background."
                : "Canceled.");
        }
        catch (Exception ex)
        {
            return Fail(path, ex.Message, null, repinIfInterrupted);
        }
        finally
        {
            freeUpSlot.Dispose();
            downloadSlot.Dispose();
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
        public void Dispose() => Interlocked.Exchange(ref _semaphore, null)?.Release();
    }

    private FileResult Fail(string path, string message, CloudFileInfo? info, bool repin)
    {
        message = EndSentence(message);
        if (repin && TryPin(path)) message += " The file was set back to “Always keep on this device”.";
        return new(FileStage.Failed, message, info);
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

    /// <summary>
    /// Polls the file until <paramref name="isDone"/>. If its local size hasn't changed for the grace period, runs
    /// <paramref name="directAction"/> once in the background. A failed direct attempt gets one more grace period
    /// (the sync app may still finish) before its error is returned.
    /// </summary>
    private async Task<(CloudFileInfo? Info, string? Error)> WaitForAsync(
        string path,
        Func<CloudFileInfo, bool> isDone,
        Action directAction,
        Action<CloudFileInfo, bool> onTick,
        string step,
        ProcessingOptions options,
        CancellationToken cancellationToken)
    {
        var elapsed = Stopwatch.StartNew();
        var sinceChange = Stopwatch.StartNew();
        long lastOnDisk = long.MinValue;
        Task? direct = null;
        Exception? directError = null;
        TimeSpan directErrorAt = TimeSpan.Zero;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            CloudFileInfo info = api.GetInfo(path);
            if (!info.Exists) return (info, "The file disappeared while waiting.");
            if (isDone(info)) return (info, null);

            if (info.OnDiskBytes != lastOnDisk)
            {
                lastOnDisk = info.OnDiskBytes;
                sinceChange.Restart();
            }

            if (direct is { IsFaulted: true } && directError is null)
            {
                directError = direct.Exception!.GetBaseException();
                directErrorAt = elapsed.Elapsed;
            }

            onTick(info, direct is not null);

            if (directError is not null && elapsed.Elapsed - directErrorAt >= options.ProviderGracePeriod)
                return (info, directError.Message);

            if (elapsed.Elapsed >= options.StepTimeout)
            {
                string last = directError is null ? "" : $" Last error: {directError.Message}";
                return (info, $"Timed out after {Format(options.StepTimeout)} waiting to {step}.{last}");
            }

            if (direct is null && options.ForceIfProviderStalls && sinceChange.Elapsed >= options.ProviderGracePeriod)
            {
                direct = Task.Factory.StartNew(directAction, CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default);
                // If we stop waiting (cancel/timeout) the attempt may fail later: observe it so it isn't unhandled.
                _ = direct.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            await Task.Delay(options.PollInterval, cancellationToken).ConfigureAwait(false);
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
