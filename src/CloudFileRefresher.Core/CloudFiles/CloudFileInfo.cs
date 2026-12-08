namespace CloudFileRefresher.Core.CloudFiles;

/// <summary>Pin state of a cloud placeholder (mirrors CF_PIN_STATE).</summary>
public enum CloudPinState
{
    Unspecified = 0,
    /// <summary>"Always keep on this device".</summary>
    Pinned = 1,
    /// <summary>"Free up space" (online-only).</summary>
    Unpinned = 2,
    Excluded = 3,
    Inherit = 4,
}

/// <summary>Whether the local copy matches the cloud (mirrors CF_IN_SYNC_STATE).</summary>
public enum CloudInSyncState
{
    Unknown = -1,
    NotInSync = 0,
    InSync = 1,
}

/// <summary>Where a file's data is, as shown by Explorer's Status column.</summary>
public enum CloudState
{
    OnDevice,
    AlwaysOnDevice,
    PartlyOnDevice,
    OnlineOnly,
}

public static class CloudStates
{
    public static readonly IReadOnlyList<CloudState> All =
        [CloudState.OnDevice, CloudState.AlwaysOnDevice, CloudState.PartlyOnDevice, CloudState.OnlineOnly];

    public static string ToText(this CloudState state) => state switch
    {
        CloudState.AlwaysOnDevice => "Always on this device",
        CloudState.PartlyOnDevice => "Partly on this device",
        CloudState.OnlineOnly => "Online-only",
        _ => "On this device",
    };
}

/// <summary>File attribute bits used by the Windows Cloud Files API (Files On-Demand).</summary>
public static class CloudAttributes
{
    public const FileAttributes Offline = FileAttributes.Offline;                        // 0x00001000
    public const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    public const FileAttributes Pinned = (FileAttributes)0x00080000;                     // "Always keep on this device"
    public const FileAttributes Unpinned = (FileAttributes)0x00100000;                   // "Free up space"
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;         // data not (fully) on this device

    /// <summary>True when the attributes say the file's data is not (fully) stored on this device.</summary>
    public static bool IsNotFullyLocal(FileAttributes attributes) =>
        (attributes & (RecallOnDataAccess | RecallOnOpen | Offline)) != 0;

    /// <summary>
    /// The state from attributes alone (no disk access). Attributes can't tell a partly downloaded file
    /// from an online-only one, so both come back as <see cref="CloudState.OnlineOnly"/>.
    /// </summary>
    public static CloudState Classify(FileAttributes attributes)
    {
        if (IsNotFullyLocal(attributes)) return CloudState.OnlineOnly;
        return (attributes & Pinned) != 0 ? CloudState.AlwaysOnDevice : CloudState.OnDevice;
    }

    public static string Describe(FileAttributes attributes) => Classify(attributes).ToText();
}

/// <summary>A snapshot of a file's cloud (placeholder) state.</summary>
public sealed record CloudFileInfo
{
    public required string Path { get; init; }
    public bool Exists { get; init; }

    /// <summary>True when the file is a Cloud Files placeholder, i.e. managed by a sync app such as Desktop Connector.</summary>
    public bool IsPlaceholder { get; init; }

    public long FileSize { get; init; }

    /// <summary>Bytes of the file's data actually stored on this device, or -1 when unknown.</summary>
    public long OnDiskBytes { get; init; } = -1;

    public CloudInSyncState InSync { get; init; } = CloudInSyncState.Unknown;
    public CloudPinState PinState { get; init; }
    public FileAttributes Attributes { get; init; }

    public bool HasRecallAttributes => CloudAttributes.IsNotFullyLocal(Attributes);

    /// <summary>The local copy is gone: the file is online-only (cloud icon in Explorer).</summary>
    public bool IsOnlineOnly => IsPlaceholder && HasRecallAttributes && OnDiskBytes <= 0;

    /// <summary>All of the file's data is on this device.</summary>
    public bool IsFullyLocal => !IsPlaceholder || !HasRecallAttributes;

    /// <summary>Percentage of the file stored locally, when known.</summary>
    public double? LocalPercent =>
        FileSize > 0 && OnDiskBytes >= 0 ? Math.Clamp(OnDiskBytes * 100.0 / FileSize, 0, 100) : null;

    public CloudState State
    {
        get
        {
            if (!IsPlaceholder) return CloudState.OnDevice;
            if (IsOnlineOnly) return CloudState.OnlineOnly;
            if (IsFullyLocal) return PinState == CloudPinState.Pinned ? CloudState.AlwaysOnDevice : CloudState.OnDevice;
            return CloudState.PartlyOnDevice;
        }
    }

    public string StateText
    {
        get
        {
            if (!Exists) return "Missing";
            if (!IsPlaceholder) return "Not a cloud file";
            if (State == CloudState.PartlyOnDevice && LocalPercent is double p) return $"Partly on this device ({p:0}%)";
            return State.ToText();
        }
    }

    public static CloudFileInfo Missing(string path) => new() { Path = path, Exists = false };
}

/// <summary>The sync app (cloud provider) that owns a folder.</summary>
public sealed record SyncRootInfo(string ProviderName, string ProviderVersion, uint ProviderStatus)
{
    public string DisplayName =>
        string.IsNullOrWhiteSpace(ProviderVersion) ? ProviderName : $"{ProviderName} {ProviderVersion}";

    // CF_SYNC_PROVIDER_STATUS values a sync app reports when it can't work.
    private const uint ConnectivityLost = 0x40;
    private const uint Terminated = 0xFFFFFFFE;
    private const uint Error = 0xFFFFFFFF;

    /// <summary>
    /// The sync app itself reports that it lost its connection, stopped or hit an error. Many sync apps never report
    /// a status at all (0, "disconnected"), so 0 is not treated as offline.
    /// </summary>
    public bool ReportsProblem => ProviderStatus is ConnectivityLost or Terminated or Error;

    public string StatusText => ProviderStatus switch
    {
        ConnectivityLost => "lost its connection",
        Terminated => "stopped",
        Error => "reported an error",
        _ => $"status 0x{ProviderStatus:X}",
    };
}
