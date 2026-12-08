namespace CloudFileRefresher.Core.CloudFiles;

/// <summary>
/// The Cloud Files operations the app needs. <see cref="WindowsCloudFileApi"/> is the real implementation;
/// tests use a fake.
/// </summary>
public interface ICloudFileApi
{
    /// <summary>Reads the file's current cloud state. Never downloads anything.</summary>
    CloudFileInfo GetInfo(string path);

    /// <summary>
    /// Sets the pin state, exactly like Explorer's "Free up space" (<see cref="CloudPinState.Unpinned"/>) and
    /// "Always keep on this device" (<see cref="CloudPinState.Pinned"/>). The sync app then does the work in the background.
    /// </summary>
    void SetPinState(string path, CloudPinState state);

    /// <summary>Removes the local copy directly (used only if the sync app doesn't respond). Refused by Windows if the file has unsynced changes.</summary>
    void Dehydrate(string path);

    /// <summary>Downloads the file directly and blocks until done (used only if the sync app doesn't respond).</summary>
    void Hydrate(string path);

    /// <summary>True if another program has the file open for writing (e.g. Revit).</summary>
    bool IsInUse(string path);

    /// <summary>The sync app that manages <paramref name="path"/>, or null if the folder isn't under a cloud sync root.</summary>
    SyncRootInfo? GetSyncRootInfo(string path);
}

/// <summary>A failed Cloud Files / Win32 call, with Windows' own explanation in the message.</summary>
public sealed class CloudFileException : IOException
{
    public CloudFileException(string action, int errorOrHResult)
        : base($"{action}: {DescribeError(errorOrHResult)}", errorOrHResult)
    {
        NativeErrorCode = WindowsErrors.ToWin32(errorOrHResult);
    }

    /// <summary>The Win32 error code (HRESULTs from FACILITY_WIN32 are unwrapped).</summary>
    public int NativeErrorCode { get; }

    private static string DescribeError(int code)
    {
        int win32 = WindowsErrors.ToWin32(code);
        string text = win32 != code || code > 0
            ? System.Runtime.InteropServices.Marshal.GetPInvokeErrorMessage(win32)
            : System.Runtime.InteropServices.Marshal.GetExceptionForHR(code)?.Message ?? $"0x{code:X8}";
        text = text.Trim();
        return $"{text} (0x{code:X})";
    }
}

internal static class WindowsErrors
{
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_SHARING_VIOLATION = 32;
    public const int ERROR_LOCK_VIOLATION = 33;
    public const int ERROR_MORE_DATA = 234;
    public const int ERROR_NOT_A_CLOUD_FILE = 376;
    public const int ERROR_CLOUD_FILE_NOT_IN_SYNC = 377;
    public const int ERROR_CLOUD_FILE_NOT_UNDER_SYNC_ROOT = 390;
    public const int ERROR_NOT_A_CLOUD_SYNC_ROOT = 405;

    /// <summary>Unwraps HRESULT_FROM_WIN32 values; returns other codes unchanged.</summary>
    public static int ToWin32(int code) =>
        ((uint)code & 0xFFFF0000u) == 0x80070000u ? code & 0xFFFF : code;

    public static bool MeansNotCloud(int code) =>
        ToWin32(code) is ERROR_NOT_A_CLOUD_FILE or ERROR_CLOUD_FILE_NOT_UNDER_SYNC_ROOT or ERROR_NOT_A_CLOUD_SYNC_ROOT;
}
