namespace CloudFileRefresher.Core.Processing;

/// <summary>A plain-text log per run in %LOCALAPPDATA%\CloudFileRefresher\Logs. Safe to call from many threads.</summary>
public sealed class RunLog : IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter _writer;

    private RunLog(string filePath)
    {
        FilePath = filePath;
        _writer = new StreamWriter(new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read))
        {
            AutoFlush = true,
        };
    }

    public static string DefaultFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudFileRefresher", "Logs");

    public string FilePath { get; }

    public static RunLog Create(string? folder = null)
    {
        folder ??= DefaultFolder;
        Directory.CreateDirectory(folder);
        DeleteOldLogs(folder, TimeSpan.FromDays(30));
        return new RunLog(Path.Combine(folder, $"run-{DateTime.Now:yyyyMMdd-HHmmss-fff}.log"));
    }

    public void Write(string message)
    {
        lock (_gate)
        {
            _writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer.Dispose();
        }
    }

    private static void DeleteOldLogs(string folder, TimeSpan maxAge)
    {
        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("run-*.log"))
            {
                if (DateTime.Now - file.LastWriteTime > maxAge) file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Old logs are only clutter; never fail a run over them.
        }
    }
}
