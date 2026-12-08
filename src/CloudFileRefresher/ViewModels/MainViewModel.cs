using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Processing;
using CloudFileRefresher.Core.Scanning;
using CloudFileRefresher.Core.Settings;
using Microsoft.Win32;

namespace CloudFileRefresher.ViewModels;

public sealed record ModeOption(ProcessingMode Mode, string Label);

public sealed class MainViewModel : ObservableObject
{
    private readonly SettingsStore _store;
    private readonly ICloudFileApi _api;
    private CancellationTokenSource? _cts;

    private string _rootFolder = "";
    private string _fileTypes = "";
    private string _nameFilter = "";
    private bool _excludeRevitBackups;
    private string _excludeFolders = "";
    private string _excludeNames = "";
    private ProcessingMode _mode;
    private bool _includeOnDevice;
    private bool _includeAlwaysOnDevice;
    private bool _includePartlyOnDevice;
    private bool _includeOnlineOnly;
    private int _freeUpParallel;
    private int _downloadParallel;
    private bool _waitForDownload;
    private bool _forceIfProviderStalls;
    private int _providerGraceSeconds;
    private int _timeoutMinutes;

    private ObservableCollection<FileItem> _items = [];
    private bool _isBusy;
    private string _statusText = "Choose a folder, then click Scan to list the files (or Start to scan and process in one go).";
    private string _providerText = "";
    private double _overallPercent;
    private string? _lastLogPath;

    private int _finished, _done, _skipped, _failed, _canceled, _total;

    public MainViewModel(SettingsStore store, ICloudFileApi api)
    {
        _store = store;
        _api = api;
        Apply(store.Load());

        BrowseCommand = new RelayCommand(Browse, () => IsIdle);
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => IsIdle);
        StartCommand = new AsyncRelayCommand(StartAsync, () => IsIdle);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy && _cts is { IsCancellationRequested: false });
        TickAllCommand = new RelayCommand(() => SetTicks(_ => true), () => IsIdle && Items.Count > 0);
        TickNoneCommand = new RelayCommand(() => SetTicks(_ => false), () => IsIdle && Items.Count > 0);
        TickProblemsCommand = new RelayCommand(
            () => SetTicks(i => i.Stage is FileStage.Failed or FileStage.Skipped or FileStage.Canceled),
            () => IsIdle && Items.Count > 0);
        OpenLogsCommand = new RelayCommand(OpenLogs);
    }

    public ICommand BrowseCommand { get; }
    public ICommand ScanCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand TickAllCommand { get; }
    public ICommand TickNoneCommand { get; }
    public ICommand TickProblemsCommand { get; }
    public ICommand OpenLogsCommand { get; }

    public IReadOnlyList<ModeOption> Modes { get; } =
    [
        new(ProcessingMode.Refresh, "Refresh: Free up space, then Always keep on this device"),
        new(ProcessingMode.FreeUpSpaceOnly, "Free up space only"),
        new(ProcessingMode.KeepOnDeviceOnly, "Always keep on this device only"),
    ];

    // ---- Settings (saved per user) ----

    public string RootFolder
    {
        get => _rootFolder;
        set
        {
            if (!SetProperty(ref _rootFolder, value) || IsBusy) return;
            if (Items.Count > 0) Items = [];
            ProviderText = "";
        }
    }

    public string FileTypes { get => _fileTypes; set => SetProperty(ref _fileTypes, value); }
    public string NameFilter { get => _nameFilter; set => SetProperty(ref _nameFilter, value); }
    public bool ExcludeRevitBackups { get => _excludeRevitBackups; set => SetProperty(ref _excludeRevitBackups, value); }
    public string ExcludeFolders { get => _excludeFolders; set => SetProperty(ref _excludeFolders, value); }
    public string ExcludeNames { get => _excludeNames; set => SetProperty(ref _excludeNames, value); }
    public ProcessingMode Mode { get => _mode; set => SetProperty(ref _mode, value); }

    public bool IncludeOnDevice { get => _includeOnDevice; set => SetStateFilter(ref _includeOnDevice, value); }
    public bool IncludeAlwaysOnDevice { get => _includeAlwaysOnDevice; set => SetStateFilter(ref _includeAlwaysOnDevice, value); }
    public bool IncludePartlyOnDevice { get => _includePartlyOnDevice; set => SetStateFilter(ref _includePartlyOnDevice, value); }
    public bool IncludeOnlineOnly { get => _includeOnlineOnly; set => SetStateFilter(ref _includeOnlineOnly, value); }

    /// <summary>The list was built with the old cloud-state choice, so it's cleared to avoid processing the wrong files.</summary>
    private void SetStateFilter(ref bool field, bool value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value, name) || IsBusy || Items.Count == 0) return;
        Items = [];
        OverallPercent = 0;
        StatusText = "Cloud states changed – click Scan to list the matching files again.";
    }
    public int FreeUpParallel { get => _freeUpParallel; set => SetProperty(ref _freeUpParallel, value); }
    public int DownloadParallel { get => _downloadParallel; set => SetProperty(ref _downloadParallel, value); }
    public bool WaitForDownload { get => _waitForDownload; set => SetProperty(ref _waitForDownload, value); }
    public bool ForceIfProviderStalls { get => _forceIfProviderStalls; set => SetProperty(ref _forceIfProviderStalls, value); }
    public int ProviderGraceSeconds { get => _providerGraceSeconds; set => SetProperty(ref _providerGraceSeconds, value); }
    public int TimeoutMinutes { get => _timeoutMinutes; set => SetProperty(ref _timeoutMinutes, value); }

    // ---- State ----

    public ObservableCollection<FileItem> Items { get => _items; private set => SetProperty(ref _items, value); }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsIdle => !IsBusy;
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ProviderText { get => _providerText; private set => SetProperty(ref _providerText, value); }
    public double OverallPercent { get => _overallPercent; private set => SetProperty(ref _overallPercent, value); }

    // ---- Commands ----

    public void SaveSettings()
    {
        try
        {
            AppSettings s = ToSettings();
            FreeUpParallel = s.FreeUpParallel;
            DownloadParallel = s.DownloadParallel;
            ProviderGraceSeconds = s.ProviderGraceSeconds;
            TimeoutMinutes = s.TimeoutMinutes;
            _store.Save(s);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText = $"Couldn't save settings: {ex.Message}";
        }
    }

    public void Cancel()
    {
        if (_cts is null || _cts.IsCancellationRequested) return;
        _cts.Cancel();
        StatusText = "Canceling… files in progress are being left in a safe state.";
        CommandManager.InvalidateRequerySuggested();
    }

    public static void ShowInExplorer(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    private void Browse()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the folder to search (e.g. a Desktop Connector project folder)",
            Multiselect = false,
        };
        if (Directory.Exists(RootFolder)) dialog.InitialDirectory = RootFolder;

        bool? ok = Application.Current?.MainWindow is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        if (ok != true) return;

        RootFolder = dialog.FolderName;
        StatusText = "Folder chosen – click Scan to list the matching files.";
        _ = ShowProviderAsync(RootFolder);
    }

    private async Task ShowProviderAsync(string folder)
    {
        SyncRootInfo? provider = await Task.Run(() => TryGetProvider(folder));
        if (folder == RootFolder) ProviderText = DescribeProvider(provider);
    }

    private async Task ScanAsync()
    {
        CancellationToken ct = BeginWork();
        try
        {
            await ScanCoreAsync(ct);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan canceled.";
        }
        finally
        {
            EndWork();
        }
    }

    private async Task<bool> ScanCoreAsync(CancellationToken ct)
    {
        string root = RootFolder.Trim().Trim('"');
        if (root.Length == 0 || !Directory.Exists(root))
        {
            Dialogs.ShowWarning(root.Length == 0 ? "Choose a folder to search first." : $"Folder not found:\n{root}");
            return false;
        }
        if (!(IncludeOnDevice || IncludeAlwaysOnDevice || IncludePartlyOnDevice || IncludeOnlineOnly))
        {
            Dialogs.ShowWarning("Tick at least one cloud state under Processing.");
            return false;
        }

        _rootFolder = root;
        OnPropertyChanged(nameof(RootFolder));
        SaveSettings();

        FileFilter filter = FileFilter.FromSettings(ToSettings());
        Items = [];
        OverallPercent = 0;
        StatusText = "Scanning…";

        bool scanning = true;
        var progress = new Progress<ScanProgress>(p =>
        {
            if (scanning) StatusText = $"Scanning… {p.FoldersSearched:N0} folders searched, {p.MatchingFiles:N0} matching files";
        });

        var (result, provider) = await Task.Run(
            () => (FileScanner.Scan(root, filter, progress, ct, ClassifyCloudState), TryGetProvider(root)), ct);
        scanning = false;

        // FileItems must be created on the UI thread (they capture it for progress updates).
        Items = new ObservableCollection<FileItem>(result.Files.Select(f => new FileItem(f)));
        ProviderText = DescribeProvider(provider);
        StatusText = DescribeScan(result);
        return true;
    }

    private async Task StartAsync()
    {
        CancellationToken ct = BeginWork();
        try
        {
            if (Items.Count == 0 && !await ScanCoreAsync(ct)) return;

            List<FileItem> files = Items.Where(i => i.IsSelected).ToList();
            if (files.Count == 0)
            {
                StatusText = Items.Count == 0 ? "No matching files found." : "No files are ticked.";
                return;
            }

            if (!Dialogs.Confirm(ConfirmText(files.Count)))
            {
                StatusText = "Not started.";
                return;
            }

            string root = _rootFolder;
            SyncRootInfo? provider = await Task.Run(() => TryGetProvider(root), ct);
            if (provider is { ReportsProblem: true } && !Dialogs.Confirm(
                    $"{provider.DisplayName} says it has {provider.StatusText}.\n\nFiles could be freed up but not downloaded again " +
                    "until it is working. Check Desktop Connector first.\n\nStart anyway?"))
            {
                StatusText = "Not started – check Desktop Connector.";
                return;
            }

            await RunAsync(files, ct);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Canceled.";
        }
        finally
        {
            EndWork();
        }
    }

    private async Task RunAsync(List<FileItem> files, CancellationToken ct)
    {
        AppSettings settings = ToSettings();
        SaveSettings();
        // Each step has its own limit. Enough files run at once to keep both steps busy; a file waits for a
        // slot before each step.
        using var freeUpSlots = new SemaphoreSlim(settings.FreeUpParallel);
        using var downloadSlots = new SemaphoreSlim(settings.DownloadParallel);
        // Notices when the sync app stops working for every file, and then stops new files from being started.
        var monitor = new RunMonitor();
        ProcessingOptions options = ProcessingOptions.FromSettings(settings) with
        {
            FreeUpSlots = freeUpSlots,
            DownloadSlots = downloadSlots,
            Monitor = monitor,
        };
        var processor = new CloudFileProcessor(_api);

        foreach (FileItem file in files) file.Queue();
        _total = files.Count;
        _finished = _done = _skipped = _failed = _canceled = 0;
        OverallPercent = 0;
        StatusText = ProgressText();
        var clock = Stopwatch.StartNew();

        using RunLog? log = TryCreateLog();
        log?.Write($"Mode: {settings.Mode} | Folder: {settings.RootFolder} | Files: {files.Count} | Free up at a time: {settings.FreeUpParallel} | Download at a time: {settings.DownloadParallel}");

        // A long run is unattended: keep the PC from going to sleep until it finishes.
        using var awake = KeepAwake.Start();

        // The overall progress is refreshed a few times a second from the counters, not once per file, so a burst of
        // quickly finished files doesn't flood the window with updates.
        var progressTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        progressTimer.Tick += (_, _) =>
        {
            OverallPercent = _total == 0 ? 100 : Volatile.Read(ref _finished) * 100.0 / _total;
            StatusText = ProgressText();
        };
        progressTimer.Start();

        try
        {
            await Parallel.ForEachAsync(files,
                new ParallelOptions { MaxDegreeOfParallelism = settings.FreeUpParallel + settings.DownloadParallel, CancellationToken = ct },
                async (item, token) =>
                {
                    FileResult result = await processor.ProcessAsync(item.FullPath, options, item, token).ConfigureAwait(false);
                    item.Complete(result);
                    log?.Write($"{result.Stage,-8}  {item.FullPath}  |  {result.Message}");
                    Count(result.Stage);
                });
        }
        catch (OperationCanceledException)
        {
            // Files already running finished safely; the rest never started.
        }
        finally
        {
            progressTimer.Stop();
        }

        foreach (FileItem file in files.Where(f => f.Stage == FileStage.Queued))
        {
            file.MarkNotStarted();
            Interlocked.Increment(ref _canceled);
        }

        string summary = $"Finished in {clock.Elapsed:h\\:mm\\:ss}: {_done:N0} done, {_skipped:N0} skipped, {_failed:N0} failed" +
                         (_canceled > 0 ? $", {_canceled:N0} canceled" : "") + ".";
        if (monitor.Tripped)
            summary += $" Stopped starting new files after {monitor.FailureLimit} failed in a row – check Desktop Connector.";
        if (_failed + _skipped + _canceled > 0) summary += " Use \"Tick problems\" then Start to retry those files.";
        log?.Write(summary);
        OverallPercent = 100;
        StatusText = summary;
    }

    private void Count(FileStage stage)
    {
        switch (stage)
        {
            case FileStage.Done: Interlocked.Increment(ref _done); break;
            case FileStage.Skipped: Interlocked.Increment(ref _skipped); break;
            case FileStage.Canceled: Interlocked.Increment(ref _canceled); break;
            default: Interlocked.Increment(ref _failed); break;
        }
        Interlocked.Increment(ref _finished);
    }

    private string ProgressText() =>
        $"Processed {Volatile.Read(ref _finished):N0} of {_total:N0} · {Volatile.Read(ref _done):N0} done · " +
        $"{Volatile.Read(ref _skipped):N0} skipped · {Volatile.Read(ref _failed):N0} failed";

    private RunLog? TryCreateLog()
    {
        try
        {
            RunLog log = RunLog.Create();
            _lastLogPath = log.FilePath;
            return log;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void OpenLogs()
    {
        if (_lastLogPath is not null && File.Exists(_lastLogPath))
        {
            ShowInExplorer(_lastLogPath);
            return;
        }
        Directory.CreateDirectory(RunLog.DefaultFolder);
        Process.Start(new ProcessStartInfo(RunLog.DefaultFolder) { UseShellExecute = true });
    }

    private void SetTicks(Func<FileItem, bool> predicate)
    {
        foreach (FileItem item in Items) item.IsSelected = predicate(item);
    }

    private CancellationToken BeginWork()
    {
        _cts = new CancellationTokenSource();
        IsBusy = true;
        return _cts.Token;
    }

    private void EndWork()
    {
        _cts?.Dispose();
        _cts = null;
        IsBusy = false;
    }

    private SyncRootInfo? TryGetProvider(string folder)
    {
        try
        {
            return _api.GetSyncRootInfo(folder);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Attributes can't tell partly downloaded from online-only; the placeholder info can.</summary>
    private CloudState ClassifyCloudState(ScannedFile file)
    {
        if (file.State != CloudState.OnlineOnly) return file.State;
        try
        {
            CloudFileInfo info = _api.GetInfo(file.FullPath);
            return info.Exists && info.IsPlaceholder ? info.State : file.State;
        }
        catch (Exception)
        {
            return file.State;
        }
    }

    private static string DescribeProvider(SyncRootInfo? provider) => provider is null
        ? "⚠ This folder isn't managed by a cloud sync app (Files On-Demand), so there's nothing to free up or re-download here."
        : $"Synced by: {provider.DisplayName}";

    private static string DescribeScan(ScanResult r)
    {
        string text = $"Found {r.Files.Count:N0} matching file(s) in {r.FoldersSearched:N0} folder(s)";
        if (r.SkippedBackups > 0) text += $" · skipped {r.SkippedBackups:N0} Revit backup(s)";
        if (r.SkippedByName > 0) text += $" · {r.SkippedByName:N0} excluded by name";
        if (r.SkippedByCloudState > 0) text += $" · {r.SkippedByCloudState:N0} hidden by cloud state";
        if (r.SkippedFolders > 0) text += $" · {r.SkippedFolders:N0} excluded folder(s)";
        return text + ". Untick any you want to leave alone, then click Start.";
    }

    private string ConfirmText(int count) => Mode switch
    {
        ProcessingMode.FreeUpSpaceOnly =>
            $"Free up space for {count:N0} file(s)?\n\nThe local copies are removed. The files stay in the cloud and download again when opened.\n\nFiles that are open, or have changes that haven't uploaded yet, are skipped.",
        ProcessingMode.KeepOnDeviceOnly =>
            $"Set {count:N0} file(s) to \"Always keep on this device\"?\n\nAny online-only files are downloaded.",
        _ =>
            $"Refresh {count:N0} file(s)?\n\nFor each file the local copy is removed (Free up space) and a fresh copy is downloaded from the cloud (Always keep on this device).\n\nFiles that are open, or have changes that haven't uploaded yet, are skipped.",
    };

    private void Apply(AppSettings s)
    {
        RootFolder = s.RootFolder;
        FileTypes = s.FileTypes;
        NameFilter = s.NameFilter;
        ExcludeRevitBackups = s.ExcludeRevitBackups;
        ExcludeFolders = s.ExcludeFolders;
        ExcludeNames = s.ExcludeNames;
        Mode = s.Mode;
        IncludeOnDevice = s.IncludeOnDevice;
        IncludeAlwaysOnDevice = s.IncludeAlwaysOnDevice;
        IncludePartlyOnDevice = s.IncludePartlyOnDevice;
        IncludeOnlineOnly = s.IncludeOnlineOnly;
        FreeUpParallel = s.FreeUpParallel;
        DownloadParallel = s.DownloadParallel;
        WaitForDownload = s.WaitForDownload;
        ForceIfProviderStalls = s.ForceIfProviderStalls;
        ProviderGraceSeconds = s.ProviderGraceSeconds;
        TimeoutMinutes = s.TimeoutMinutes;
    }

    private AppSettings ToSettings() => new AppSettings
    {
        RootFolder = RootFolder,
        FileTypes = FileTypes,
        NameFilter = NameFilter,
        ExcludeRevitBackups = ExcludeRevitBackups,
        ExcludeFolders = ExcludeFolders,
        ExcludeNames = ExcludeNames,
        Mode = Mode,
        IncludeOnDevice = IncludeOnDevice,
        IncludeAlwaysOnDevice = IncludeAlwaysOnDevice,
        IncludePartlyOnDevice = IncludePartlyOnDevice,
        IncludeOnlineOnly = IncludeOnlineOnly,
        FreeUpParallel = FreeUpParallel,
        DownloadParallel = DownloadParallel,
        WaitForDownload = WaitForDownload,
        ForceIfProviderStalls = ForceIfProviderStalls,
        ProviderGraceSeconds = ProviderGraceSeconds,
        TimeoutMinutes = TimeoutMinutes,
    }.Normalize();
}
