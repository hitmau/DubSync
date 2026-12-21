using System.Runtime.InteropServices;

namespace DubSync.Desktop.Services;

internal static class WindowMonitorHelper
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int EffectiveDpi = 0;

    internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Math.Max(0, Right - Left);
        public int Height => Math.Max(0, Bottom - Top);
    }

    internal sealed record Monitor(string DeviceName, PixelRect Bounds, PixelRect WorkArea, uint Dpi, bool IsPrimary);

    internal static IReadOnlyList<Monitor> GetMonitors()
    {
        var monitors = new List<Monitor>();
        MonitorEnumProc callback = (handle, _, _, _) =>
        {
            var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>(), DeviceName = string.Empty };
            if (GetMonitorInfo(handle, ref info))
            {
                var dpi = GetMonitorDpi(handle);
                monitors.Add(new Monitor(
                    info.DeviceName,
                    ToPixelRect(info.Monitor),
                    ToPixelRect(info.Work),
                    dpi,
                    (info.Flags & 1) != 0));
            }
            return true;
        };

        try { EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return monitors;
    }

    internal static Monitor? GetMonitorForWindow(IntPtr windowHandle)
    {
        if (windowHandle == IntPtr.Zero) return null;
        var handle = MonitorFromWindow(windowHandle, MonitorDefaultToNearest);
        return handle == IntPtr.Zero ? null : GetMonitors().FirstOrDefault(monitor =>
            GetMonitorHandleForDevice(monitor.DeviceName) == handle);
    }

    internal static bool TryGetWindowBounds(IntPtr windowHandle, out PixelRect bounds)
    {
        if (windowHandle != IntPtr.Zero && GetWindowRect(windowHandle, out var rect))
        {
            bounds = ToPixelRect(rect);
            return bounds.Width > 0 && bounds.Height > 0;
        }
        bounds = default;
        return false;
    }

    internal static bool TryPlaceWindow(IntPtr windowHandle, int left, int top, int width, int height)
    {
        if (windowHandle == IntPtr.Zero || width <= 0 || height <= 0) return false;
        return SetWindowPos(windowHandle, IntPtr.Zero, left, top, width, height, SwpNoZOrder | SwpNoActivate);
    }

    internal static PixelRect ClampToWorkArea(PixelRect requested, PixelRect workArea, int minimumVisible = 64)
    {
        if (workArea.Width <= 0 || workArea.Height <= 0) return requested;

        var width = Math.Min(requested.Width, workArea.Width);
        var height = Math.Min(requested.Height, workArea.Height);
        var visibleX = Math.Min(minimumVisible, Math.Min(width, workArea.Width));
        var visibleY = Math.Min(minimumVisible, Math.Min(height, workArea.Height));
        var minLeft = workArea.Left - width + visibleX;
        var maxLeft = workArea.Right - visibleX;
        var minTop = workArea.Top - height + visibleY;
        var maxTop = workArea.Bottom - visibleY;
        var left = Math.Clamp(requested.Left, minLeft, maxLeft);
        var top = Math.Clamp(requested.Top, minTop, maxTop);
        return new PixelRect(left, top, left + width, top + height);
    }

    private static uint GetMonitorDpi(IntPtr handle)
    {
        try
        {
            if (GetDpiForMonitor(handle, EffectiveDpi, out var dpiX, out _) == 0 && dpiX > 0)
                return dpiX;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
        return 96;
    }

    private static IntPtr GetMonitorHandleForDevice(string deviceName)
    {
        var result = IntPtr.Zero;
        MonitorEnumProc callback = (handle, _, _, _) =>
        {
            var info = new MonitorInfoEx { Size = (uint)Marshal.SizeOf<MonitorInfoEx>(), DeviceName = string.Empty };
            if (GetMonitorInfo(handle, ref info) && string.Equals(info.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                result = handle;
                return false;
            }
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        return result;
    }

    private static PixelRect ToPixelRect(NativeRect rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr deviceContext, IntPtr monitorRect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr deviceContext, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfoEx info);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);
}
