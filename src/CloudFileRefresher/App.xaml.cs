using System.Windows;
using System.Windows.Threading;
using CloudFileRefresher.ViewModels;

namespace CloudFileRefresher;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        int smoke = Array.IndexOf(e.Args, "--smoke-test");
        if (smoke >= 0)
        {
            SmokeTest.Run(this, e.Args[(smoke + 1)..]);
            return;
        }

        new MainWindow().Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        if (SmokeTest.IsRunning)
        {
            SmokeTest.Fail(this, e.Exception);
            return;
        }
        Dialogs.ShowError($"Something went wrong:\n\n{e.Exception.Message}");
    }
}
