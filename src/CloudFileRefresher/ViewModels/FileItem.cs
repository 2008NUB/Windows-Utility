using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Processing;
using CloudFileRefresher.Core.Scanning;

namespace CloudFileRefresher.ViewModels;

/// <summary>One row in the file list. Progress reports may come from any thread; they're applied on the UI thread.</summary>
public sealed class FileItem : ObservableObject, IProgress<FileProgress>
{
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private bool _isSelected = true;
    private FileStage _stage = FileStage.Pending;
    private string _message = "";
    private double _percent;
    private bool _isIndeterminate;
    private string _cloudState;
    private readonly object _pendingGate = new();
    private FileProgress? _pending;
    private bool _updatePosted;

    public FileItem(ScannedFile file)
    {
        FullPath = file.FullPath;
        Name = file.Name;
        Folder = file.RelativeFolder;
        Size = file.Length;
        _cloudState = file.State.ToText();
    }

    public string FullPath { get; }
    public string Name { get; }
    public string Folder { get; }
    public long Size { get; }
    public string SizeText => FormatSize(Size);

    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    public FileStage Stage { get => _stage; private set => SetProperty(ref _stage, value); }

    public string Message { get => _message; private set => SetProperty(ref _message, value); }

    public double Percent { get => _percent; private set => SetProperty(ref _percent, value); }

    public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }

    public string CloudState { get => _cloudState; private set => SetProperty(ref _cloudState, value); }

    public bool IsFinished => Stage is FileStage.Done or FileStage.Skipped or FileStage.Failed or FileStage.Canceled;

    /// <summary>Called on the UI thread before a run.</summary>
    public void Queue()
    {
        Stage = FileStage.Queued;
        Message = "Waiting…";
        Percent = 0;
        IsIndeterminate = false;
    }

    /// <summary>Called on the UI thread for queued files that never started because the run was canceled.</summary>
    public void MarkNotStarted()
    {
        Stage = FileStage.Canceled;
        Message = "Not started (run canceled).";
        IsIndeterminate = false;
    }

    /// <summary>
    /// Reports from the worker threads are merged: only the latest is shown, with at most one update per row waiting
    /// on the UI thread. Thousands of quick files then don't flood the window with updates.
    /// </summary>
    public void Report(FileProgress value)
    {
        if (_ui is null || SynchronizationContext.Current == _ui)
        {
            Apply(value);
            return;
        }
        lock (_pendingGate)
        {
            _pending = value;
            if (_updatePosted) return;
            _updatePosted = true;
        }
        _ui.Post(static state => ((FileItem)state!).ApplyPending(), this);
    }

    private void ApplyPending()
    {
        FileProgress value;
        lock (_pendingGate)
        {
            _updatePosted = false;
            if (_pending is not { } pending) return;
            value = pending;
            _pending = null;
        }
        Apply(value);
    }

    private void Apply(FileProgress value)
    {
        Stage = value.Stage;
        Message = value.Message;
        if (value.Percent is double p)
        {
            Percent = p;
            IsIndeterminate = false;
        }
        else
        {
            IsIndeterminate = value.Stage is FileStage.Checking or FileStage.FreeingUpSpace or FileStage.Downloading;
        }
    }

    public void Complete(FileResult result) => OnUi(() =>
    {
        lock (_pendingGate) _pending = null; // an older progress report must not overwrite the result
        Stage = result.Stage;
        Message = result.Message;
        IsIndeterminate = false;
        if (result.Stage == FileStage.Done) Percent = 100;
        if (result.FinalInfo is { } info) CloudState = info.StateText;
    });

    private void OnUi(Action action)
    {
        if (_ui is null || SynchronizationContext.Current == _ui) action();
        else _ui.Post(static state => ((Action)state!)(), action);
    }

    internal static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{size:0.#} {units[unit]}";
    }
}
