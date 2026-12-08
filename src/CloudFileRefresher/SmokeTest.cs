using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CloudFileRefresher.ViewModels;

namespace CloudFileRefresher;

/// <summary>
/// For CI only: <c>CloudFileRefresher.exe --smoke-test &lt;screenshot.png&gt; [folder to scan]</c> opens the window,
/// optionally scans a folder, saves a screenshot and exits with code 0 (or 1 and an .error.txt file on failure).
/// </summary>
internal static class SmokeTest
{
    private static string _output = Path.Combine(Path.GetTempPath(), "CloudFileRefresher-smoke.png");

    public static bool IsRunning { get; private set; }

    public static void Run(Application app, string[] args)
    {
        IsRunning = true;
        if (args.Length > 0) _output = Path.GetFullPath(args[0]);
        try
        {
            var window = new MainWindow();
            window.Show();
            if (args.Length > 1 && window.DataContext is MainViewModel vm)
            {
                vm.RootFolder = args[1];
                vm.ScanCommand.Execute(null);
            }

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                try
                {
                    SaveScreenshot(window, _output);
                    app.Shutdown(0);
                }
                catch (Exception ex)
                {
                    Fail(app, ex);
                }
            };
            timer.Start();
        }
        catch (Exception ex)
        {
            Fail(app, ex);
        }
    }

    public static void Fail(Application app, Exception ex)
    {
        try
        {
            File.WriteAllText(Path.ChangeExtension(_output, ".error.txt"), ex.ToString());
        }
        finally
        {
            app.Shutdown(1);
        }
    }

    private static void SaveScreenshot(Window window, string path)
    {
        var size = new Size(window.ActualWidth, window.ActualHeight);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height), 96, 96,
            PixelFormats.Pbgra32);
        var white = new DrawingVisual();
        using (DrawingContext dc = white.RenderOpen()) dc.DrawRectangle(Brushes.White, null, new Rect(size));
        bitmap.Render(white);
        bitmap.Render(window);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
