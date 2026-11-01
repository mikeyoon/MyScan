using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace MyScan.Scanner;

/// <summary>
/// Raw bulk-pipe access to a scanner bound to Microsoft's usbscan.sys driver.
/// WriteFile goes to the bulk OUT pipe, ReadFile comes from the bulk IN pipe.
/// </summary>
internal sealed class UsbScanDevice : IDisposable
{
    // {6bdd1fc6-810f-11d0-bec7-08002be2092f} = Image (still image) device class
    private const string ImageClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{6bdd1fc6-810f-11d0-bec7-08002be2092f}";

    // usbscan.h: CTL_CODE(FILE_DEVICE_USB_SCAN, IOCTL_INDEX + 11, METHOD_BUFFERED, FILE_ANY_ACCESS)
    private const uint IOCTL_SET_TIMEOUT = 0x8000202C;

    private readonly SafeFileHandle _handle;
    private readonly byte[] _readBuffer = new byte[0x10000];

    public string Path { get; }

    private UsbScanDevice(SafeFileHandle handle, string path)
    {
        _handle = handle;
        Path = path;
    }

    /// <summary>Finds the \\.\UsbscanN name registered for a device whose friendly name contains <paramref name="friendlyName"/>.</summary>
    public static string? FindDevicePath(string friendlyName)
    {
        using var classKey = Registry.LocalMachine.OpenSubKey(ImageClassKey);
        if (classKey == null) return null;

        foreach (var sub in classKey.GetSubKeyNames())
        {
            using var dev = classKey.OpenSubKey(sub);
            if (dev?.GetValue("FriendlyName") is string name
                && name.Contains(friendlyName, StringComparison.OrdinalIgnoreCase)
                && dev.GetValue("CreateFileName") is string createFileName
                && !string.IsNullOrWhiteSpace(createFileName))
            {
                return createFileName;
            }
        }
        return null;
    }

    public static UsbScanDevice Open(string path, int timeoutSeconds = 10)
    {
        var h = CreateFile(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
            throw new IOException($"Could not open scanner at {path}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

        // Without a timeout a stuck read would hang forever; ignore failure (driver default is used then).
        var timeouts = new uint[] { (uint)timeoutSeconds, (uint)timeoutSeconds, (uint)timeoutSeconds };
        DeviceIoControl(h, IOCTL_SET_TIMEOUT, timeouts, 12, IntPtr.Zero, 0, out _, IntPtr.Zero);

        return new UsbScanDevice(h, path);
    }

    public void Write(byte[] data)
    {
        if (data.Length == 0) return;
        if (!WriteFile(_handle, data, data.Length, out int written, IntPtr.Zero))
            throw new IOException($"USB write failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        if (written != data.Length)
            throw new IOException($"USB short write {written}/{data.Length}");
    }

    /// <summary>Reads up to <paramref name="count"/> bytes (max 64K). Short reads are normal.</summary>
    public int Read(byte[] dest, int offset, int count)
    {
        count = Math.Min(count, _readBuffer.Length);
        if (!ReadFile(_handle, _readBuffer, count, out int read, IntPtr.Zero))
            throw new IOException($"USB read failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        Buffer.BlockCopy(_readBuffer, 0, dest, offset, read);
        return read;
    }

    public void Dispose() => _handle.Dispose();

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 1;
    private const uint FILE_SHARE_WRITE = 2;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle h, byte[] buffer, int count, out int written, IntPtr overlapped);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle h, byte[] buffer, int count, out int read, IntPtr overlapped);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint code, uint[] inBuf, int inSize,
        IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);
}
