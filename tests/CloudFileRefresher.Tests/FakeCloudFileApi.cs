using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Processing;

namespace CloudFileRefresher.Tests;

/// <summary>
/// Simulates Windows Cloud Files plus a sync app (like Desktop Connector) that reacts to pin changes
/// each time the file's state is polled.
/// </summary>
internal sealed class FakeCloudFileApi : ICloudFileApi
{
    private readonly object _gate = new();
    private readonly List<string> _calls = [];

    public sealed class FakeFile
    {
        public bool Exists { get; set; } = true;
        public bool IsPlaceholder { get; set; } = true;
        public long Size { get; set; } = 1000;
        public long OnDisk { get; set; } = 1000;
        public CloudPinState Pin { get; set; } = CloudPinState.Unspecified;
        public CloudInSyncState InSync { get; set; } = CloudInSyncState.InSync;
        public bool InUse { get; set; }

        /// <summary>The sync app frees up space after "Free up space".</summary>
        public bool ProviderHandlesUnpin { get; set; } = true;

        /// <summary>The sync app downloads after "Always keep on this device".</summary>
        public bool ProviderHandlesPin { get; set; } = true;

        /// <summary>Bytes the sync app downloads per poll.</summary>
        public long DownloadChunk { get; set; } = long.MaxValue;

        /// <summary>The next this many state reads fail, like during a sync app restart.</summary>
        public int ReadErrors { get; set; }

        /// <summary>If set, a direct download blocks until this is set, like a real one that lasts the whole download.</summary>
        public ManualResetEventSlim? HydrateGate { get; set; }

        public Exception? DehydrateError { get; set; }
        public Exception? HydrateError { get; set; }
    }

    public Dictionary<string, FakeFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> Calls
    {
        get { lock (_gate) return _calls.ToList(); }
    }

    public FakeFile Add(string path, Action<FakeFile>? configure = null)
    {
        var file = new FakeFile();
        configure?.Invoke(file);
        Files[path] = file;
        return file;
    }

    public CloudFileInfo GetInfo(string path)
    {
        lock (_gate)
        {
            if (!Files.TryGetValue(path, out var f) || !f.Exists) return CloudFileInfo.Missing(path);
            if (f.ReadErrors > 0)
            {
                f.ReadErrors--;
                throw new IOException("The cloud sync provider is not running.");
            }

            if (f.IsPlaceholder)
            {
                if (f.Pin == CloudPinState.Unpinned && f.ProviderHandlesUnpin) f.OnDisk = 0;
                if (f.Pin == CloudPinState.Pinned && f.ProviderHandlesPin && f.OnDisk < f.Size)
                    f.OnDisk = f.Size - f.OnDisk <= f.DownloadChunk ? f.Size : f.OnDisk + f.DownloadChunk;
            }

            var attributes = FileAttributes.Archive;
            if (f.IsPlaceholder && f.OnDisk < f.Size) attributes |= CloudAttributes.RecallOnDataAccess;
            if (f.IsPlaceholder && f.OnDisk == 0) attributes |= FileAttributes.Offline;
            if (f.Pin == CloudPinState.Pinned) attributes |= CloudAttributes.Pinned;
            if (f.Pin == CloudPinState.Unpinned) attributes |= CloudAttributes.Unpinned;

            return new CloudFileInfo
            {
                Path = path,
                Exists = true,
                IsPlaceholder = f.IsPlaceholder,
                FileSize = f.Size,
                OnDiskBytes = f.IsPlaceholder ? f.OnDisk : f.Size,
                PinState = f.Pin,
                InSync = f.InSync,
                Attributes = attributes,
            };
        }
    }

    public void SetPinState(string path, CloudPinState state)
    {
        lock (_gate)
        {
            _calls.Add($"Pin:{state}");
            Files[path].Pin = state;
        }
    }

    public void Dehydrate(string path)
    {
        lock (_gate)
        {
            _calls.Add("Dehydrate");
            var f = Files[path];
            if (f.DehydrateError is { } error) throw error;
            f.OnDisk = 0;
        }
    }

    public void Hydrate(string path)
    {
        ManualResetEventSlim? hydrateGate;
        lock (_gate)
        {
            _calls.Add("Hydrate");
            hydrateGate = Files[path].HydrateGate;
        }
        hydrateGate?.Wait();
        lock (_gate)
        {
            var f = Files[path];
            if (f.HydrateError is { } error) throw error;
            f.OnDisk = f.Size;
        }
    }

    public bool IsInUse(string path)
    {
        lock (_gate) return Files[path].InUse;
    }

    public SyncRootInfo? GetSyncRootInfo(string path) => new("Fake Sync", "1.0", 1);
}

/// <summary>Records progress reports synchronously (unlike Progress&lt;T&gt;).</summary>
internal sealed class RecordingProgress : IProgress<FileProgress>
{
    private readonly object _gate = new();
    private readonly List<FileProgress> _reports = [];

    public IReadOnlyList<FileProgress> Reports
    {
        get { lock (_gate) return _reports.ToList(); }
    }

    public void Report(FileProgress value)
    {
        lock (_gate) _reports.Add(value);
    }
}
