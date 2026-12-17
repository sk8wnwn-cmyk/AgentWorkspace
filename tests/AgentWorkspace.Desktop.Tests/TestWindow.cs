using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;

namespace AgentWorkspace.Desktop.Tests;

internal static class TestWindow
{
    public static AutomationElement? FindGroupEditor(Window main)
    {
        var panel = main.FindFirstDescendant(c => c.ByAutomationId("GroupEditor"));
        if (panel is not null && (panel.ControlType == FlaUI.Core.Definitions.ControlType.Window ||
            main.Automation.GetDesktop().FindFirstChild(c => c.ByProcessId(main.Properties.ProcessId.Value)
                .And(c.ByAutomationId("GroupEditor"))) is not null))
            throw new InvalidOperationException("建群必须在主窗口中完成。");
        return panel;
    }

    public static Point VisiblePoint(UIA3Automation automation, AutomationElement target, int processId)
    {
        var rect = target.BoundingRectangle;
        foreach (int y in new[] { 50, 85, 15 })
        foreach (int x in new[] { 50, 25, 75 })
        {
            var point = new Point(rect.Left + rect.Width * x / 100, rect.Top + rect.Height * y / 100);
            if (automation.FromPoint(point)?.Properties.ProcessId.ValueOrDefault == processId) return point;
        }
        throw new InvalidOperationException("测试控件被其他窗口遮挡：" + target.Name);
    }

    public static void CaptureWindow(this Window window, string path, Rectangle? screenRegion = null)
    {
        var handle = window.Properties.NativeWindowHandle.Value;
        if (!GetWindowRect(handle, out var rect)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var bitmap = new Bitmap(rect.Right - rect.Left, rect.Bottom - rect.Top);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var dc = graphics.GetHdc();
            try
            {
                if (!PrintWindow(handle, dc, 2)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { graphics.ReleaseHdc(dc); }
        }
        if (screenRegion is not { } region)
        {
            bitmap.Save(path, ImageFormat.Png);
            return;
        }

        region.Offset(-rect.Left, -rect.Top);
        using var crop = bitmap.Clone(region, bitmap.PixelFormat);
        crop.Save(path, ImageFormat.Png);
    }

    public static void CaptureVisibleRegion(Rectangle region, string path)
    {
        using var bitmap = new Bitmap(region.Width, region.Height);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(region.Location, Point.Empty, region.Size);
        bitmap.Save(path, ImageFormat.Png);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PrintWindow(IntPtr handle, IntPtr dc, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr handle, out Bounds rect);

    // Pixel captures and physical wheel events need our isolated test window above floating overlays.
    public static Window BringAboveOverlays(Window window)
    {
        if (!SetWindowPos(window.Properties.NativeWindowHandle.Value, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return window;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
}
