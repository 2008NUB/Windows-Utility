using CloudFileRefresher.Core.CloudFiles;
using CloudFileRefresher.Core.Processing;
using CloudFileRefresher.Core.Scanning;
using CloudFileRefresher.Core.Settings;

namespace CloudFileRefresher.Tests;

public sealed class ScannerAndSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cfr-tests-" + Guid.NewGuid().ToString("N"));

    public ScannerAndSettingsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Touch(string relativePath, int bytes = 10)
    {
        string full = Path.Combine(_root, relativePath.Replace('\\', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
    }

    [Fact]
    public void Scan_SeveralWorkers_FindTheSameAsOne()
    {
        for (int a = 0; a < 6; a++)
        for (int b = 0; b < 5; b++)
        {
            Touch($@"P{a}\S{b}\Model{a}{b}.rvt");
            Touch($@"P{a}\S{b}\Model{a}{b}.0001.rvt");
            Touch($@"P{a}\S{b}\Deep\Er\Family{a}{b}.rfa");
            Touch($@"P{a}\S{b}\x_backup\Old.rvt");
        }
        var filter = FileFilter.FromSettings(new AppSettings());

        var one = FileScanner.Scan(_root, filter, workers: 1);
        var many = FileScanner.Scan(_root, filter, workers: 8);

        Assert.Equal(60, one.Files.Count);
        Assert.Equal(one.Files.Select(f => f.FullPath), many.Files.Select(f => f.FullPath)); // same files, same order
        Assert.Equal(one.FoldersSearched, many.FoldersSearched);
        Assert.Equal(30, many.SkippedBackups);
        Assert.Equal(30, many.SkippedFolders);
    }

    [Fact]
    public void Scan_FindsMatchingFilesInAllSubfolders_WithExclusions()
    {
        Touch(@"A\Model.rvt", 100);
        Touch(@"A\Model.0001.rvt");
        Touch(@"A\Model.0002.rvt");
        Touch(@"A\Central_backup\Central.rvt");
        Touch(@"B\Revit_temp\Temp.rvt");
        Touch(@"B\Door.rfa");
        Touch(@"B\Notes.txt");
        Touch(@"C\D\E\Deep.RVT");
        Touch(@"Top.rvt");

        var filter = FileFilter.FromSettings(new AppSettings());
        var result = FileScanner.Scan(_root, filter);

        string[] relative = result.Files.Select(f => Path.GetRelativePath(_root, f.FullPath).Replace('\\', '/')).ToArray();
        Assert.Equal(["A/Model.rvt", "B/Door.rfa", "C/D/E/Deep.RVT", "Top.rvt"], relative);
        Assert.Equal(2, result.SkippedBackups);
        Assert.Equal(2, result.SkippedFolders);
        Assert.Equal(100, result.Files[0].Length);
        Assert.Equal("A", result.Files[0].RelativeFolder);
        Assert.Equal("", result.Files[3].RelativeFolder);
    }

    [Fact]
    public void Scan_FiltersByCloudState()
    {
        Touch(@"A\Local.rvt");
        Touch(@"A\Pinned.rvt");
        Touch(@"A\Partial.rvt");
        Touch(@"A\Cloud.rvt");
        CloudState Classify(ScannedFile f) => Path.GetFileNameWithoutExtension(f.Name) switch
        {
            "Pinned" => CloudState.AlwaysOnDevice,
            "Partial" => CloudState.PartlyOnDevice,
            "Cloud" => CloudState.OnlineOnly,
            _ => CloudState.OnDevice,
        };

        var defaults = FileScanner.Scan(_root, FileFilter.FromSettings(new AppSettings()), classify: Classify);
        Assert.Equal(["Local.rvt", "Partial.rvt", "Pinned.rvt"], defaults.Files.Select(f => f.Name));
        Assert.Equal(1, defaults.SkippedByCloudState);
        Assert.Equal(CloudState.PartlyOnDevice, defaults.Files[1].State);

        var onlineOnly = FileScanner.Scan(_root, FileFilter.FromSettings(new AppSettings
        {
            IncludeOnDevice = false, IncludeAlwaysOnDevice = false, IncludePartlyOnDevice = false, IncludeOnlineOnly = true,
        }), classify: Classify);
        Assert.Equal(["Cloud.rvt"], onlineOnly.Files.Select(f => f.Name));
        Assert.Equal(3, onlineOnly.SkippedByCloudState);
    }

    [Fact]
    public void Scan_WithoutClassifier_UsesAttributes()
    {
        Touch(@"A\Local.rvt");
        var result = FileScanner.Scan(_root, FileFilter.FromSettings(new AppSettings()));
        Assert.Equal(CloudState.OnDevice, Assert.Single(result.Files).State);
    }

    [Theory]
    [InlineData(FileAttributes.Archive, CloudState.OnDevice)]
    [InlineData(FileAttributes.Archive | CloudAttributes.Pinned, CloudState.AlwaysOnDevice)]
    [InlineData(FileAttributes.Archive | CloudAttributes.Unpinned | CloudAttributes.RecallOnDataAccess, CloudState.OnlineOnly)]
    [InlineData(FileAttributes.Offline, CloudState.OnlineOnly)]
    public void ClassifiesStateFromAttributes(FileAttributes attributes, CloudState expected) =>
        Assert.Equal(expected, CloudAttributes.Classify(attributes));

    [Fact]
    public void Settings_DefaultCloudStatesAreLocalFilesOnly()
    {
        var states = new AppSettings().IncludedCloudStates();
        Assert.Equal(
            new HashSet<CloudState> { CloudState.OnDevice, CloudState.AlwaysOnDevice, CloudState.PartlyOnDevice },
            states);
    }

    [Fact]
    public void Scan_MissingFolder_Throws() =>
        Assert.Throws<DirectoryNotFoundException>(() =>
            FileScanner.Scan(Path.Combine(_root, "nope"), FileFilter.FromSettings(new AppSettings())));

    [Fact]
    public void Scan_CanBeCanceled()
    {
        Touch(@"A\Model.rvt");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            FileScanner.Scan(_root, FileFilter.FromSettings(new AppSettings()), cancellationToken: cts.Token));
    }

    [Fact]
    public void Settings_RoundTrip()
    {
        var store = new SettingsStore(Path.Combine(_root, "sub", "settings.json"));
        var saved = new AppSettings
        {
            RootFolder = _root,
            FileTypes = ".rvt; .rfa",
            NameFilter = "Tower",
            ExcludeRevitBackups = false,
            ExcludeFolders = "Archive",
            ExcludeNames = "_old",
            Mode = ProcessingMode.FreeUpSpaceOnly,
            FreeUpParallel = 10,
            DownloadParallel = 6,
            WaitForDownload = false,
            ForceIfProviderStalls = false,
            ProviderGraceSeconds = 45,
            TimeoutMinutes = 12,
            IncludeOnDevice = false,
            IncludeOnlineOnly = true,
        };

        store.Save(saved);
        var loaded = store.Load();

        Assert.Equal(_root, loaded.RootFolder);
        Assert.Equal(".rvt; .rfa", loaded.FileTypes);
        Assert.Equal("Tower", loaded.NameFilter);
        Assert.False(loaded.ExcludeRevitBackups);
        Assert.Equal("Archive", loaded.ExcludeFolders);
        Assert.Equal("_old", loaded.ExcludeNames);
        Assert.Equal(ProcessingMode.FreeUpSpaceOnly, loaded.Mode);
        Assert.Equal(10, loaded.FreeUpParallel);
        Assert.Equal(6, loaded.DownloadParallel);
        Assert.DoesNotContain("MaxParallel", File.ReadAllText(store.FilePath));
        Assert.False(loaded.WaitForDownload);
        Assert.False(loaded.ForceIfProviderStalls);
        Assert.Equal(45, loaded.ProviderGraceSeconds);
        Assert.Equal(12, loaded.TimeoutMinutes);
        Assert.False(loaded.IncludeOnDevice);
        Assert.True(loaded.IncludeAlwaysOnDevice);
        Assert.True(loaded.IncludeOnlineOnly);
        Assert.Contains("\"FreeUpSpaceOnly\"", File.ReadAllText(store.FilePath)); // enums saved readably
    }

    [Fact]
    public void Settings_CorruptFile_FallsBackToDefaults()
    {
        string path = Path.Combine(_root, "settings.json");
        File.WriteAllText(path, "{ not json");

        var loaded = new SettingsStore(path).Load();

        Assert.Equal(".rvt; .rfa", loaded.FileTypes);
        Assert.True(loaded.ExcludeRevitBackups);
    }

    [Fact]
    public void Settings_DefaultsIncludeProjectsAndFamilies()
    {
        var filter = FileFilter.FromSettings(new AppSettings());
        Assert.Equal([".rvt", ".rfa"], filter.Extensions);
    }

    [Theory]
    [InlineData(".rvt", ".rvt; .rfa")]          // untouched old default: families added
    [InlineData(" .RVT ", ".rvt; .rfa")]
    [InlineData(".rvt; .rte", ".rvt; .rte")]    // user's own choice is kept
    [InlineData("*", "*")]
    public void Settings_FromVersion1_AddFamiliesToOldDefault(string savedTypes, string expected)
    {
        string path = Path.Combine(_root, "v1.json");
        File.WriteAllText(path, $$"""{ "RootFolder": "", "FileTypes": "{{savedTypes}}", "MaxParallel": 3 }""");

        var loaded = new SettingsStore(path).Load();

        Assert.Equal(expected, loaded.FileTypes);
        Assert.Equal(3, loaded.FreeUpParallel);
        Assert.Equal(3, loaded.DownloadParallel);
        Assert.Equal(AppSettings.CurrentSettingsVersion, loaded.SettingsVersion);
    }

    [Theory]
    [InlineData(4, 8, 4)]   // old default: free-up gets the new, higher default
    [InlineData(2, 2, 2)]   // user's own value is kept for both steps
    [InlineData(12, 12, 12)]
    public void Settings_FromVersion2_SplitFilesAtATime(int old, int expectedFreeUp, int expectedDownload)
    {
        string path = Path.Combine(_root, "v2-parallel.json");
        File.WriteAllText(path, $$"""{ "SettingsVersion": 2, "RootFolder": "", "MaxParallel": {{old}} }""");

        var loaded = new SettingsStore(path).Load();

        Assert.Equal(expectedFreeUp, loaded.FreeUpParallel);
        Assert.Equal(expectedDownload, loaded.DownloadParallel);
        Assert.Null(loaded.LegacyMaxParallel);
    }

    [Fact]
    public void Settings_DefaultLimits()
    {
        var s = new AppSettings();
        Assert.Equal(8, s.FreeUpParallel);
        Assert.Equal(4, s.DownloadParallel);
    }

    [Fact]
    public void Settings_ChoosingOnlyRvtNowIsRemembered()
    {
        var store = new SettingsStore(Path.Combine(_root, "v2.json"));
        store.Save(new AppSettings { FileTypes = ".rvt" });

        Assert.Equal(".rvt", store.Load().FileTypes);
    }

    [Fact]
    public void Settings_AreClampedToSafeRanges()
    {
        var s = new AppSettings { FreeUpParallel = 500, DownloadParallel = 0, ProviderGraceSeconds = 0, TimeoutMinutes = -3 }.Normalize();

        Assert.Equal(AppSettings.MaxParallelLimit, s.FreeUpParallel);
        Assert.Equal(1, s.DownloadParallel);
        Assert.Equal(5, s.ProviderGraceSeconds);
        Assert.Equal(1, s.TimeoutMinutes);
    }

    [Fact]
    public void RunLog_WritesLines()
    {
        string path;
        using (var log = RunLog.Create(Path.Combine(_root, "logs")))
        {
            log.Write("hello");
            path = log.FilePath;
        }
        Assert.Contains("hello", File.ReadAllText(path));
    }
}
