using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static CloudFileRefresher.Core.CloudFiles.WindowsErrors;

namespace CloudFileRefresher.Core.CloudFiles;

/// <summary>
/// Cloud Files API (cldapi.dll) implementation. These are the same operations Explorer performs for
/// "Free up space" / "Always keep on this device" in folders synced by Autodesk Desktop Connector (Forma),
/// OneDrive and other Files On-Demand providers.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsCloudFileApi : ICloudFileApi
{
    public CloudFileInfo GetInfo(string path)
    {
        string native = ToNativePath(path);
        if (!NativeMethods.GetFileAttributesExW(native, 0, out var data))
        {
            int error = Marshal.GetLastPInvokeError();
            if (error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return CloudFileInfo.Missing(path);
            throw new CloudFileException("Couldn't read the file", error);
        }

        var attributes = (FileAttributes)data.FileAttributes;
        long size = ((long)data.FileSizeHigh << 32) | data.FileSizeLow;

        // Attribute-only handle: never triggers a download.
        using SafeFileHandle handle = Open(native, NativeMethods.FILE_READ_ATTRIBUTES, out int openError);
        if (handle.IsInvalid)
        {
            if (openError is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND) return CloudFileInfo.Missing(path);
            throw new CloudFileException("Couldn't open the file", openError);
        }

        var buffer = new byte[NativeMethods.PlaceholderStandardInfoBufferSize];
        int hr = NativeMethods.CfGetPlaceholderInfo(handle, NativeMethods.CF_PLACEHOLDER_INFO_STANDARD,
            buffer, (uint)buffer.Length, out _);

        if (hr < 0 && ToWin32(hr) != ERROR_MORE_DATA)
        {
            if (MeansNotCloud(hr))
            {
                return new CloudFileInfo
                {
                    Path = path, Exists = true, IsPlaceholder = false, FileSize = size, Attributes = attributes,
                    OnDiskBytes = size, InSync = CloudInSyncState.InSync,
                };
            }

            throw new CloudFileException("Couldn't read the file's cloud status", hr);
        }

        var info = MemoryMarshal.Read<NativeMethods.CF_PLACEHOLDER_STANDARD_INFO>(buffer);
        return new CloudFileInfo
        {
            Path = path,
            Exists = true,
            IsPlaceholder = true,
            FileSize = size,
            Attributes = attributes,
            OnDiskBytes = info.OnDiskDataSize,
            PinState = (CloudPinState)info.PinState,
            InSync = info.InSyncState switch
            {
                0 => CloudInSyncState.NotInSync,
                1 => CloudInSyncState.InSync,
                _ => CloudInSyncState.Unknown,
            },
        };
    }

    public void SetPinState(string path, CloudPinState state)
    {
        string native = ToNativePath(path);
        int hr;
        using (SafeFileHandle handle = OpenOrThrow(native,
                   NativeMethods.FILE_READ_ATTRIBUTES | NativeMethods.FILE_WRITE_ATTRIBUTES, "Couldn't open the file"))
        {
            hr = NativeMethods.CfSetPinState(handle, (int)state, NativeMethods.CF_SET_PIN_FLAG_NONE, IntPtr.Zero);
        }

        if (hr >= 0) return;
        if (MeansNotCloud(hr)) throw new CloudFileException("Not a cloud file", hr);

        // Fallback: set the attribute bits directly - what "attrib +U -P" / "attrib +P -U" does.
        if (!TrySetPinAttributes(native, state))
        {
            throw new CloudFileException(state == CloudPinState.Pinned
                ? "Couldn't set \"Always keep on this device\""
                : "Couldn't set \"Free up space\"", hr);
        }
    }

    public void Dehydrate(string path)
    {
        string native = ToNativePath(path);
        SafeFileHandle handle = Open(native, NativeMethods.FILE_WRITE_DATA | NativeMethods.FILE_READ_ATTRIBUTES, out int error);
        if (handle.IsInvalid && error == ERROR_ACCESS_DENIED)
        {
            // Read-only files: WRITE_DAC is the other access right Windows accepts for dehydration.
            handle.Dispose();
            handle = Open(native, NativeMethods.WRITE_DAC | NativeMethods.FILE_READ_ATTRIBUTES, out error);
        }

        using (handle)
        {
            if (handle.IsInvalid) throw new CloudFileException("Couldn't free up space", error);
            int hr = NativeMethods.CfDehydratePlaceholder(handle, 0, NativeMethods.CF_EOF, 0, IntPtr.Zero);
            if (hr < 0) throw new CloudFileException("Couldn't free up space", hr);
        }
    }

    public void Hydrate(string path)
    {
        string native = ToNativePath(path);
        using SafeFileHandle handle = OpenOrThrow(native,
            NativeMethods.FILE_READ_DATA | NativeMethods.FILE_READ_ATTRIBUTES, "Couldn't download the file");
        int hr = NativeMethods.CfHydratePlaceholder(handle, 0, NativeMethods.CF_EOF, 0, IntPtr.Zero);
        if (hr < 0) throw new CloudFileException("Couldn't download the file", hr);
    }

    public bool IsInUse(string path)
    {
        // Ask for read access while refusing to share write access: this fails if another
        // program (e.g. Revit) has the file open for writing. Opening alone never downloads data.
        using SafeFileHandle handle = NativeMethods.CreateFileW(ToNativePath(path),
            NativeMethods.FILE_READ_DATA | NativeMethods.FILE_READ_ATTRIBUTES,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_DELETE,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
        if (!handle.IsInvalid) return false;
        int error = Marshal.GetLastPInvokeError();
        return error is ERROR_SHARING_VIOLATION or ERROR_LOCK_VIOLATION;
    }

    public SyncRootInfo? GetSyncRootInfo(string path)
    {
        var buffer = new byte[NativeMethods.SyncRootProviderInfoSize];
        int hr = NativeMethods.CfGetSyncRootInfoByPath(ToNativePath(path), NativeMethods.CF_SYNC_ROOT_INFO_PROVIDER,
            buffer, (uint)buffer.Length, out _);
        if (hr < 0 && ToWin32(hr) != ERROR_MORE_DATA) return null;

        uint status = BitConverter.ToUInt32(buffer, 0);
        string name = ReadFixedString(buffer, 4, NativeMethods.CF_MAX_PROVIDER_NAME_LENGTH + 1);
        string version = ReadFixedString(buffer, 4 + (NativeMethods.CF_MAX_PROVIDER_NAME_LENGTH + 1) * 2,
            NativeMethods.CF_MAX_PROVIDER_VERSION_LENGTH + 1);
        return new SyncRootInfo(string.IsNullOrWhiteSpace(name) ? "Unknown sync app" : name, version, status);
    }

    private static string ReadFixedString(byte[] buffer, int offset, int maxChars)
    {
        string s = Encoding.Unicode.GetString(buffer, offset, maxChars * 2);
        int nul = s.IndexOf('\0');
        return (nul >= 0 ? s[..nul] : s).Trim();
    }

    private static bool TrySetPinAttributes(string nativePath, CloudPinState state)
    {
        uint current = NativeMethods.GetFileAttributesW(nativePath);
        if (current == NativeMethods.INVALID_FILE_ATTRIBUTES) return false;

        const uint settable = 0x1 | 0x2 | 0x4 | 0x20 | 0x100 | 0x1000 | 0x2000; // R H S A T O I
        uint value = current & settable;
        value |= state switch
        {
            CloudPinState.Pinned => (uint)CloudAttributes.Pinned,
            CloudPinState.Unpinned => (uint)CloudAttributes.Unpinned,
            _ => 0u,
        };
        if (value == 0) value = 0x80; // FILE_ATTRIBUTE_NORMAL
        return NativeMethods.SetFileAttributesW(nativePath, value);
    }

    private static SafeFileHandle Open(string nativePath, uint access, out int error)
    {
        var handle = NativeMethods.CreateFileW(nativePath, access, NativeMethods.FILE_SHARE_ALL, IntPtr.Zero,
            NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
        error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
        return handle;
    }

    private static SafeFileHandle OpenOrThrow(string nativePath, uint access, string action)
    {
        var handle = Open(nativePath, access, out int error);
        if (!handle.IsInvalid) return handle;
        handle.Dispose();
        throw new CloudFileException(action, error);
    }

    /// <summary>Adds the \\?\ prefix to long paths so Win32 calls work beyond 260 characters.</summary>
    internal static string ToNativePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.Length < 240 || full.StartsWith(@"\\?\", StringComparison.Ordinal)) return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    private static class NativeMethods
    {
        public const uint FILE_READ_DATA = 0x0001;
        public const uint FILE_WRITE_DATA = 0x0002;
        public const uint FILE_READ_ATTRIBUTES = 0x0080;
        public const uint FILE_WRITE_ATTRIBUTES = 0x0100;
        public const uint WRITE_DAC = 0x00040000;
        public const uint FILE_SHARE_READ = 0x1;
        public const uint FILE_SHARE_WRITE = 0x2;
        public const uint FILE_SHARE_DELETE = 0x4;
        public const uint FILE_SHARE_ALL = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
        public const uint OPEN_EXISTING = 3;
        public const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;

        public const int CF_PLACEHOLDER_INFO_STANDARD = 1;
        public const int CF_SYNC_ROOT_INFO_PROVIDER = 2;
        public const int CF_SET_PIN_FLAG_NONE = 0;
        public const long CF_EOF = -1;
        public const int CF_MAX_PROVIDER_NAME_LENGTH = 255;
        public const int CF_MAX_PROVIDER_VERSION_LENGTH = 255;
        private const int CF_PLACEHOLDER_MAX_FILE_IDENTITY_LENGTH = 4096;

        public static readonly int PlaceholderStandardInfoBufferSize =
            Marshal.SizeOf<CF_PLACEHOLDER_STANDARD_INFO>() + CF_PLACEHOLDER_MAX_FILE_IDENTITY_LENGTH;

        public const int SyncRootProviderInfoSize =
            4 + (CF_MAX_PROVIDER_NAME_LENGTH + 1) * 2 + (CF_MAX_PROVIDER_VERSION_LENGTH + 1) * 2;

        /// <summary>Fixed part of CF_PLACEHOLDER_STANDARD_INFO (the variable FileIdentity follows it).</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct CF_PLACEHOLDER_STANDARD_INFO
        {
            public long OnDiskDataSize;
            public long ValidatedDataSize;
            public long ModifiedDataSize;
            public long PropertiesSize;
            public int PinState;
            public int InSyncState;
            public long FileId;
            public long SyncRootFileId;
            public uint FileIdentityLength;
        }

        // FILETIME members are 4-byte aligned in the native struct, hence Pack = 4 (36 bytes total).
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public uint FileAttributes;
            public long CreationTime;
            public long LastAccessTime;
            public long LastWriteTime;
            public uint FileSizeHigh;
            public uint FileSizeLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        public static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
            IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetFileAttributesExW(string fileName, int infoLevel, out WIN32_FILE_ATTRIBUTE_DATA data);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        public static extern uint GetFileAttributesW(string fileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetFileAttributesW(string fileName, uint attributes);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        public static extern int CfGetPlaceholderInfo(SafeFileHandle fileHandle, int infoClass,
            [Out] byte[] infoBuffer, uint infoBufferLength, out uint returnedLength);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        public static extern int CfSetPinState(SafeFileHandle fileHandle, int pinState, int pinFlags, IntPtr overlapped);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        public static extern int CfDehydratePlaceholder(SafeFileHandle fileHandle, long startingOffset, long length,
            int dehydrateFlags, IntPtr overlapped);

        [DllImport("cldapi.dll", ExactSpelling = true)]
        public static extern int CfHydratePlaceholder(SafeFileHandle fileHandle, long startingOffset, long length,
            int hydrateFlags, IntPtr overlapped);

        [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int CfGetSyncRootInfoByPath(string filePath, int infoClass,
            [Out] byte[] infoBuffer, uint infoBufferLength, out uint returnedLength);
    }
}
