using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Processing;
using CloudFileRefresher.Core.Settings;

namespace CloudFileRefresher.Tests;

public class CloudFileProcessorTests
{
    private const string FilePath = @"C:\DC\ACCDocs\Co\Project\Model.rvt";

    private static readonly ProcessingOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        ProviderGracePeriod = TimeSpan.FromMilliseconds(80),
        FreeUpGracePeriod = TimeSpan.FromMilliseconds(80),
        StepTimeout = TimeSpan.FromSeconds(5),
    };

    private readonly FakeCloudFileApi _api = new();

    private Task<FileResult> Run(ProcessingOptions? options = null, IProgress<FileProgress>? progress = null,
        CancellationToken ct = default) =>
        new CloudFileProcessor(_api).ProcessAsync(FilePath, options ?? Fast, progress, ct);

    [Fact]
    public async Task Refresh_FreesUpSpace_ThenKeepsOnDevice_ViaTheSyncApp()
    {
        var file = _api.Add(FilePath);
        var progress = new RecordingProgress();

        var result = await Run(progress: progress);

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Unpinned", "Pin:Pinned"], _api.Calls);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(file.Size, file.OnDisk);

        var stages = progress.Reports.Select(r => r.Stage).Distinct().ToList();
        Assert.True(stages.IndexOf(FileStage.FreeingUpSpace) < stages.IndexOf(FileStage.OnlineOnly));
        Assert.True(stages.IndexOf(FileStage.OnlineOnly) < stages.IndexOf(FileStage.Downloading));
    }

    [Fact]
    public async Task FreeUpSlotsFull_FileWaitsWithoutChanges_ThenRuns()
    {
        _api.Add(FilePath);
        using var freeUp = new SemaphoreSlim(1);
        using var download = new SemaphoreSlim(1);
        await freeUp.WaitAsync(); // another file holds the only free-up slot
        var progress = new RecordingProgress();

        var run = Run(Fast with { FreeUpSlots = freeUp, DownloadSlots = download }, progress);
        await WaitUntil(() => progress.Reports.Any(r => r.Message.Contains("free-up slot")));
        Assert.Empty(_api.Calls);
        Assert.False(run.IsCompleted);

        freeUp.Release();
        var result = await run;

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Unpinned", "Pin:Pinned"], _api.Calls);
        Assert.Equal(1, freeUp.CurrentCount);   // both slots given back
        Assert.Equal(1, download.CurrentCount);
    }

    [Fact]
    public async Task DownloadSlotsFull_FileWaitsOnlineOnly_ThenDownloads()
    {
        var file = _api.Add(FilePath);
        using var freeUp = new SemaphoreSlim(1);
        using var download = new SemaphoreSlim(1);
        await download.WaitAsync(); // another file is downloading
        var progress = new RecordingProgress();

        var run = Run(Fast with { FreeUpSlots = freeUp, DownloadSlots = download }, progress);
        await WaitUntil(() => progress.Reports.Any(r => r.Message.Contains("download slot")));
        Assert.Equal(["Pin:Unpinned"], _api.Calls);
        Assert.Equal(0, file.OnDisk);
        Assert.Equal(1, freeUp.CurrentCount); // free-up slot already given back for the next file

        download.Release();
        var result = await run;

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(file.Size, file.OnDisk);
        Assert.Equal(1, download.CurrentCount);
    }

    [Fact]
    public async Task CanceledWhileWaitingForDownloadSlot_SetsFileBack()
    {
        var file = _api.Add(FilePath);
        using var download = new SemaphoreSlim(1);
        await download.WaitAsync();
        var progress = new RecordingProgress();
        using var cts = new CancellationTokenSource();

        var run = Run(Fast with { DownloadSlots = download }, progress, cts.Token);
        await WaitUntil(() => progress.Reports.Any(r => r.Message.Contains("download slot")));
        cts.Cancel();
        var result = await run;

        Assert.Equal(FileStage.Canceled, result.Stage);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(0, download.CurrentCount); // never took the other file's slot
    }

    [Fact]
    public async Task DirectDownloadStillRunning_KeepsItsSlot_AndIsNotStartedTwice()
    {
        const string path = @"C:\DC\Slow\Tower.rvt";
        using var gate = new ManualResetEventSlim(false);
        var file = _api.Add(path, f => { f.ProviderHandlesPin = false; f.HydrateGate = gate; });
        using var download = new SemaphoreSlim(1);
        var options = Fast with { DownloadSlots = download, StepTimeout = TimeSpan.FromMilliseconds(400) };
        var processor = new CloudFileProcessor(_api);
        try
        {
            var first = await processor.ProcessAsync(path, options);

            Assert.Equal(FileStage.Failed, first.Stage); // timed out while the direct download kept going
            Assert.Equal(0, download.CurrentCount);    // ...and it still holds its download slot

            // A retry (e.g. "Tick problems" then Start) while the first direct download is still running.
            var retry = await processor.ProcessAsync(path, options with { DownloadSlots = null });
            Assert.Equal(FileStage.Failed, retry.Stage);
            Assert.Equal(1, _api.Calls.Count(c => c == "Hydrate")); // joined the running request instead of a second one
        }
        finally
        {
            gate.Set();
        }

        await WaitUntil(() => CloudFileProcessor.RunningDirectRequest(path) is null);
        await WaitUntil(() => download.CurrentCount == 1); // slot given back when the download ended
        Assert.Equal(file.Size, file.OnDisk);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Refresh_ReportsDownloadPercent()
    {
        _api.Add(FilePath, f => f.DownloadChunk = 250);
        var progress = new RecordingProgress();

        // Generous grace period so a slow test machine never looks like a stalled download.
        var result = await Run(Fast with { ProviderGracePeriod = TimeSpan.FromSeconds(3) }, progress);

        Assert.Equal(FileStage.Done, result.Stage);
        var percents = progress.Reports.Where(r => r.Stage == FileStage.Downloading && r.Percent > 0)
            .Select(r => r.Percent!.Value).ToList();
        Assert.Contains(25d, percents);
        Assert.DoesNotContain("Hydrate", _api.Calls); // steady progress: no need to step in
    }

    [Fact]
    public async Task Refresh_AlreadyOnlineOnly_OnlyKeepsOnDevice()
    {
        var file = _api.Add(FilePath, f => { f.OnDisk = 0; f.Pin = CloudPinState.Unpinned; });

        var result = await Run();

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Pinned"], _api.Calls);
        Assert.Equal(file.Size, file.OnDisk);
    }

    [Fact]
    public async Task SyncAppNotResponding_StepsAreRequestedDirectly()
    {
        var file = _api.Add(FilePath, f => { f.ProviderHandlesUnpin = false; f.ProviderHandlesPin = false; });

        var result = await Run();

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Unpinned", "Dehydrate", "Pin:Pinned", "Hydrate"], _api.Calls);
        Assert.Equal(file.Size, file.OnDisk);
    }

    [Fact]
    public async Task SyncAppNotResponding_ForceDisabled_TimesOutAndSetsFileBack()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesUnpin = false);

        var result = await Run(Fast with { ForceIfProviderStalls = false, StepTimeout = TimeSpan.FromMilliseconds(300) });

        Assert.Equal(FileStage.Failed, result.Stage);
        Assert.StartsWith("Timed out", result.Message);
        Assert.DoesNotContain("Dehydrate", _api.Calls);
        Assert.Equal(CloudPinState.Pinned, file.Pin); // not left half-way as "Free up space"
    }

    [Fact]
    public async Task DirectFreeUpSpaceFails_ReportsWindowsError_AndSetsFileBack()
    {
        var file = _api.Add(FilePath, f =>
        {
            f.ProviderHandlesUnpin = false;
            f.DehydrateError = new IOException("The cloud file provider is not running.");
        });

        var result = await Run();

        Assert.Equal(FileStage.Failed, result.Stage);
        Assert.StartsWith("The cloud file provider is not running.", result.Message);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(file.Size, file.OnDisk); // local copy untouched
    }

    [Fact]
    public async Task DirectDownloadFails_ReportsError_FileStaysPinned()
    {
        var file = _api.Add(FilePath, f =>
        {
            f.ProviderHandlesPin = false;
            f.HydrateError = new IOException("The cloud operation was unsuccessful.");
        });

        var result = await Run();

        Assert.Equal(FileStage.Failed, result.Stage);
        Assert.Contains("unsuccessful", result.Message);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(Fast.DirectDownloadAttempts, _api.Calls.Count(c => c == "Hydrate")); // retried before giving up
    }

    [Fact]
    public async Task SyncAppStoppedWorking_NoNewFilesAreStarted()
    {
        var monitor = new RunMonitor { FailureLimit = 2 };
        var options = Fast with { Monitor = monitor };
        var processor = new CloudFileProcessor(_api);
        for (int i = 0; i < 2; i++)
            _api.Add($@"C:\DC\Bad{i}.rvt", f => { f.ProviderHandlesPin = false; f.HydrateError = new IOException("Provider offline."); });
        var good = _api.Add(@"C:\DC\Good.rvt");

        Assert.Equal(FileStage.Failed, (await processor.ProcessAsync(@"C:\DC\Bad0.rvt", options)).Stage);
        Assert.Equal(FileStage.Failed, (await processor.ProcessAsync(@"C:\DC\Bad1.rvt", options)).Stage);
        Assert.True(monitor.Tripped);
        int callsBefore = _api.Calls.Count;

        var result = await processor.ProcessAsync(@"C:\DC\Good.rvt", options);

        Assert.Equal(FileStage.Canceled, result.Stage);
        Assert.Contains("Not started", result.Message);
        Assert.Equal(callsBefore, _api.Calls.Count); // the file wasn't touched
        Assert.True(good.OnDisk > 0);
    }

    [Fact]
    public async Task SuccessfulStep_ResetsFailureCount()
    {
        var monitor = new RunMonitor { FailureLimit = 2 };
        monitor.ReportStepFailed();
        _api.Add(FilePath);

        var result = await Run(Fast with { Monitor = monitor });

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(0, monitor.FailuresInARow);
    }

    [Fact]
    public async Task DownloadQueuedBehindOthers_IsNotForcedWhileTheRunMakesProgress()
    {
        _api.Add(FilePath, f => f.ProviderHandlesPin = false);
        var monitor = new RunMonitor();
        var options = Fast with { Monitor = monitor, ProviderGracePeriod = TimeSpan.FromMilliseconds(100), QueuedStallFactor = 50 };
        using var othersDownloading = new CancellationTokenSource();
        var others = Task.Run(async () =>
        {
            while (!othersDownloading.IsCancellationRequested)
            {
                monitor.ReportProgress(); // other files keep making progress
                await Task.Delay(10);
            }
        });

        var run = Run(options);
        await Task.Delay(600); // six grace periods
        Assert.DoesNotContain("Hydrate", _api.Calls);

        othersDownloading.Cancel();
        await others;
        var result = await run;

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Contains("Hydrate", _api.Calls); // forced once the whole run stopped making progress
    }

    [Fact]
    public async Task BriefReadErrors_AreTolerated()
    {
        var file = _api.Add(FilePath);
        var run = Run();
        await WaitUntil(() => _api.Calls.Contains("Pin:Unpinned"));
        file.ReadErrors = 5;

        var result = await run;

        Assert.Equal(FileStage.Done, result.Stage);
    }

    [Fact]
    public async Task LastingReadErrors_FailAndSetFileBack()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesUnpin = false);
        var run = Run(Fast with { TransientErrorTolerance = TimeSpan.FromMilliseconds(100), ForceIfProviderStalls = false });
        await WaitUntil(() => _api.Calls.Contains("Pin:Unpinned"));
        file.ReadErrors = int.MaxValue;

        var result = await run;
        file.ReadErrors = 0;

        Assert.Equal(FileStage.Failed, result.Stage);
        Assert.Contains("not running", result.Message);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
    }

    [Fact]
    public async Task FileOpenedWhileWaiting_IsNotFreedUpByForce()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesUnpin = false);
        var run = Run(Fast with { FreeUpGracePeriod = TimeSpan.FromMilliseconds(300) });
        await WaitUntil(() => _api.Calls.Contains("Pin:Unpinned"));
        file.InUse = true; // opened in Revit before the direct free-up

        var result = await run;

        Assert.Equal(FileStage.Skipped, result.Stage);
        Assert.Contains("Open in another program", result.Message);
        Assert.DoesNotContain("Dehydrate", _api.Calls);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(file.Size, file.OnDisk);
    }

    [Fact]
    public async Task StuckPinnedDownload_IsRequestedAgain()
    {
        var file = _api.Add(FilePath, f => { f.Pin = CloudPinState.Pinned; f.OnDisk = 0; f.ProviderHandlesPin = false; });
        // The fake sync app only reacts to a change of pin state, like a real one that missed the first request.
        var result = await Run(Fast with { Mode = ProcessingMode.KeepOnDeviceOnly, ForceIfProviderStalls = false,
                                           StepTimeout = TimeSpan.FromMilliseconds(300) });

        Assert.Equal(["Pin:Unspecified", "Pin:Pinned"], _api.Calls);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Equal(FileStage.Failed, result.Stage); // fake never downloads; only the requests matter here
    }

    [Fact]
    public async Task NotACloudFile_IsSkippedUntouched()
    {
        _api.Add(FilePath, f => f.IsPlaceholder = false);

        var result = await Run();

        Assert.Equal(FileStage.Skipped, result.Stage);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task UnsyncedLocalChanges_AreNeverFreedUp()
    {
        _api.Add(FilePath, f => f.InSync = CloudInSyncState.NotInSync);

        var result = await Run();

        Assert.Equal(FileStage.Skipped, result.Stage);
        Assert.Contains("haven't uploaded", result.Message);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task FileOpenInRevit_IsSkippedUntouched()
    {
        _api.Add(FilePath, f => f.InUse = true);

        var result = await Run();

        Assert.Equal(FileStage.Skipped, result.Stage);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task MissingFile_Fails()
    {
        var result = await Run();

        Assert.Equal(FileStage.Failed, result.Stage);
        Assert.Empty(_api.Calls);
    }

    [Fact]
    public async Task FreeUpSpaceOnly_LeavesFileOnlineOnly()
    {
        var file = _api.Add(FilePath);

        var result = await Run(Fast with { Mode = ProcessingMode.FreeUpSpaceOnly });

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Unpinned"], _api.Calls);
        Assert.Equal(0, file.OnDisk);
        Assert.True(result.FinalInfo!.IsOnlineOnly);
    }

    [Fact]
    public async Task KeepOnDeviceOnly_DownloadsWithoutFreeingUpSpace()
    {
        var file = _api.Add(FilePath, f => { f.OnDisk = 0; f.InUse = true; });

        var result = await Run(Fast with { Mode = ProcessingMode.KeepOnDeviceOnly });

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Pinned"], _api.Calls);
        Assert.Equal(file.Size, file.OnDisk);
    }

    [Fact]
    public async Task NotWaitingForDownload_FinishesRightAfterKeepOnDevice()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesPin = false);

        var result = await Run(Fast with { WaitForDownload = false });

        Assert.Equal(FileStage.Done, result.Stage);
        Assert.Equal(["Pin:Unpinned", "Pin:Pinned"], _api.Calls);
        Assert.Equal(0, file.OnDisk);
    }

    [Fact]
    public async Task Cancel_WhileFreeingUpSpace_SetsFileBackToKeepOnDevice()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesUnpin = false);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));

        var result = await Run(Fast with { ForceIfProviderStalls = false }, ct: cts.Token);

        Assert.Equal(FileStage.Canceled, result.Stage);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Contains("set back", result.Message);
    }

    [Fact]
    public async Task Cancel_WhileDownloading_FileStaysPinned()
    {
        var file = _api.Add(FilePath, f => f.ProviderHandlesPin = false);
        using var cts = new CancellationTokenSource();
        var progress = new CancelOnStage(FileStage.Downloading, cts);

        var result = await Run(Fast with { ForceIfProviderStalls = false }, progress, cts.Token);

        Assert.Equal(FileStage.Canceled, result.Stage);
        Assert.Equal(CloudPinState.Pinned, file.Pin);
        Assert.Contains("keeps downloading", result.Message);
    }

    private sealed class CancelOnStage(FileStage stage, CancellationTokenSource cts) : IProgress<FileProgress>
    {
        public void Report(FileProgress value)
        {
            if (value.Stage == stage) cts.Cancel();
        }
    }

    [Fact]
    public void Info_StateHelpers()
    {
        var online = new CloudFileInfo
        {
            Path = "x", Exists = true, IsPlaceholder = true, FileSize = 10, OnDiskBytes = 0,
            Attributes = CloudAttributes.RecallOnDataAccess | CloudAttributes.Unpinned,
        };
        var partial = online with { OnDiskBytes = 5 };
        var local = online with { OnDiskBytes = 10, Attributes = CloudAttributes.Pinned, PinState = CloudPinState.Pinned };

        Assert.True(online.IsOnlineOnly);
        Assert.False(online.IsFullyLocal);
        Assert.False(partial.IsOnlineOnly);
        Assert.False(partial.IsFullyLocal);
        Assert.Equal(50, partial.LocalPercent);
        Assert.True(local.IsFullyLocal);
        Assert.Equal("Always on this device", local.StateText);
        Assert.Equal("Online-only", CloudAttributes.Describe(online.Attributes));
    }
}
