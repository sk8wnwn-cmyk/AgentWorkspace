using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentWorkspace.Desktop.Services;

/// <summary>Constrain maximization to the nearest monitor's work area, without fixing window maximum dimensions.</summary>
internal static class NativeWindowSizing
{
    public static void Attach(Window window, Action<bool> resizeChanged)
    {
        const int getMinMaxInfo = 0x0024;
        const int systemCommand = 0x0112;
        const int sizing = 0x0214;
        const int exitSizeMove = 0x0232;
        const int maximize = 0xF030;
        const int restore = 0xF120;
        HwndSource? source = null;
        var settle = new DispatcherTimer(DispatcherPriority.Background, window.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        settle.Tick += (_, _) => { settle.Stop(); resizeChanged(false); };
        HwndSourceHook hook = (IntPtr handle, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == exitSizeMove)
            {
                settle.Stop();
                resizeChanged(false);
            }
            else if (message == sizing || (message == systemCommand &&
                ((wParam.ToInt64() & 0xFFF0) is maximize or restore) && SystemParameters.ClientAreaAnimation))
            {
                // Keep the previous text layout while drag events are still arriving.
                resizeChanged(true);
                settle.Stop();
                settle.Start();
            }
            if (message != getMinMaxInfo) return IntPtr.Zero;
            var monitor = MonitorFromWindow(handle, 2);
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return IntPtr.Zero;
            var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            limits.MaxPosition = new(info.Work.Left - info.Monitor.Left, info.Work.Top - info.Monitor.Top);
            limits.MaxSize = new(info.Work.Right - info.Work.Left, info.Work.Bottom - info.Work.Top);
            var dpi = VisualTreeHelper.GetDpi(window);
            limits.MinTrackSize = new((int)Math.Ceiling(window.MinWidth * dpi.DpiScaleX), (int)Math.Ceiling(window.MinHeight * dpi.DpiScaleY));
            Marshal.StructureToPtr(limits, lParam, false); handled = true;
            return IntPtr.Zero;
        };
        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            source = HwndSource.FromHwnd(handle);
            source?.AddHook(hook);
            ApplyRoundedCorners(handle);
        };
        window.Closed += (_, _) => { settle.Stop(); source?.RemoveHook(hook); };
    }

    public static void EnableRoundedCorners(Window window)
    {
        window.SourceInitialized += (_, _) => ApplyRoundedCorners(new WindowInteropHelper(window).Handle);
    }

    private static void ApplyRoundedCorners(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;
        int preference = 2; // DWMWCP_ROUND (Windows 11 native rounded corners without WPF Clip breaking ClearType)
        _ = DwmSetWindowAttribute(handle, 33, ref preference, sizeof(int));
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point(int x, int y) { public int X = x; public int Y = y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)] private struct MinMaxInfo { public Point Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
