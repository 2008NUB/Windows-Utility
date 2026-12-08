using System.Runtime.InteropServices;

namespace CloudFileRefresher;

/// <summary>
/// Keeps Windows from going to sleep while a run is going (the screen may still turn off). The request belongs to
/// the thread that made it, so create and dispose it on the same thread (the UI thread).
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private bool _active;

    private KeepAwake(bool active) => _active = active;

    public static KeepAwake Start()
    {
        try
        {
            return new KeepAwake(SetThreadExecutionState(EsContinuous | EsSystemRequired) != 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new KeepAwake(false);
        }
    }

    public void Dispose()
    {
        if (!_active) return;
        _active = false;
        SetThreadExecutionState(EsContinuous);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetThreadExecutionState(uint flags);
}
