using System.Text.Json.Serialization;

namespace CloudFileRefresher.Core.Settings;

public enum ProcessingMode
{
    /// <summary>Free up space, wait until the file is online-only, then Always keep on this device (fresh download).</summary>
    Refresh,
    FreeUpSpaceOnly,
    KeepOnDeviceOnly,
}

/// <summary>Everything the user can set in the window. Saved per Windows user.</summary>
public sealed class AppSettings
{
    /// <summary>Revit projects and families.</summary>
    public const string DefaultFileTypes = ".rvt; .rfa";

    /// <summary>Version of the settings file format; see <see cref="SettingsStore.Load"/> for upgrades.</summary>
    public const int CurrentSettingsVersion = 3;

    /// <summary>Written by <see cref="SettingsStore.Save"/>; 0 for files saved before versioning was added.</summary>
    public int SettingsVersion { get; set; }

    public string RootFolder { get; set; } = "";

    /// <summary>File types to include, e.g. ".rvt; .rfa". "*" or empty means any type.</summary>
    public string FileTypes { get; set; } = DefaultFileTypes;

    /// <summary>Optional name terms separated by ';'. Plain text = "contains"; * and ? wildcards supported.</summary>
    public string NameFilter { get; set; } = "";

    /// <summary>Skip Revit backups such as Model.0001.rvt.</summary>
    public bool ExcludeRevitBackups { get; set; } = true;

    /// <summary>Folder names (or wildcards) not to search, separated by ';'.</summary>
    public string ExcludeFolders { get; set; } = "*_backup; Revit_temp";

    /// <summary>File name terms to skip, separated by ';'. Plain text = "contains"; wildcards supported.</summary>
    public string ExcludeNames { get; set; } = "";

    public ProcessingMode Mode { get; set; } = ProcessingMode.Refresh;

    // Cloud states to list and process. Default: files that are (at least partly) stored locally.
    public bool IncludeOnDevice { get; set; } = true;
    public bool IncludeAlwaysOnDevice { get; set; } = true;
    public bool IncludePartlyOnDevice { get; set; } = true;
    public bool IncludeOnlineOnly { get; set; }

    public IReadOnlySet<CloudFiles.CloudState> IncludedCloudStates()
    {
        var states = new HashSet<CloudFiles.CloudState>();
        if (IncludeOnDevice) states.Add(CloudFiles.CloudState.OnDevice);
        if (IncludeAlwaysOnDevice) states.Add(CloudFiles.CloudState.AlwaysOnDevice);
        if (IncludePartlyOnDevice) states.Add(CloudFiles.CloudState.PartlyOnDevice);
        if (IncludeOnlineOnly) states.Add(CloudFiles.CloudState.OnlineOnly);
        return states;
    }

    /// <summary>How many files free up space at the same time. Freeing up space moves no data, so it can be higher.</summary>
    public int FreeUpParallel { get; set; } = DefaultFreeUpParallel;

    /// <summary>How many files download at the same time. Each download is a full copy of the file.</summary>
    public int DownloadParallel { get; set; } = DefaultDownloadParallel;

    /// <summary>The single "files at a time" value of settings version 2 and older; only read, never written.</summary>
    [JsonPropertyName("MaxParallel")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LegacyMaxParallel { get; set; }

    /// <summary>Wait for each re-download to finish (shows download progress).</summary>
    public bool WaitForDownload { get; set; } = true;

    /// <summary>If the sync app doesn't act within <see cref="ProviderGraceSeconds"/>, ask Windows to do it directly.</summary>
    public bool ForceIfProviderStalls { get; set; } = true;

    public int ProviderGraceSeconds { get; set; } = 30;

    /// <summary>Per-step time limit for a single file.</summary>
    public int TimeoutMinutes { get; set; } = 30;

    public const int DefaultFreeUpParallel = 8;
    public const int DefaultDownloadParallel = 4;
    public const int MaxParallelLimit = 16;

    /// <summary>Clamps numbers into sensible ranges and fills in a default root folder.</summary>
    public AppSettings Normalize()
    {
        RootFolder = (RootFolder ?? "").Trim().Trim('"');
        if (RootFolder.Length == 0) RootFolder = SuggestRootFolder();
        FileTypes ??= "";
        NameFilter ??= "";
        ExcludeFolders ??= "";
        ExcludeNames ??= "";
        if (!Enum.IsDefined(Mode)) Mode = ProcessingMode.Refresh;
        FreeUpParallel = Math.Clamp(FreeUpParallel, 1, MaxParallelLimit);
        DownloadParallel = Math.Clamp(DownloadParallel, 1, MaxParallelLimit);
        ProviderGraceSeconds = Math.Clamp(ProviderGraceSeconds, 5, 600);
        TimeoutMinutes = Math.Clamp(TimeoutMinutes, 1, 24 * 60);
        return this;
    }

    /// <summary>Autodesk Desktop Connector's default workspace (%USERPROFILE%\DC) if it exists.</summary>
    public static string SuggestRootFolder()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) return "";
        string dc = Path.Combine(profile, "DC");
        return Directory.Exists(dc) ? dc : "";
    }
}
