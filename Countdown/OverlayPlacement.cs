using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Countdown;

internal sealed class OverlayPlacement
{
    private const int ExtendedStyle = -20;
    private const int NoActivateStyle = 0x08000000;
    private const int MouseActivate = 0x0021;
    private const int NoMouseActivation = 3;
    private const int DisplayChange = 0x007e;
    private const int DpiChange = 0x02e0;
    private const uint MonitorDefaultToPrimary = 1;
    private const uint NoSize = 0x0001;
    private const uint NoMove = 0x0002;
    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;
    private const uint PreviousWindow = 3;
    private static readonly IntPtr Topmost = new(-1);

    private readonly HwndSource source;
    private readonly Action<double> onScreenWidthChanged;
    private double lastReportedWidth;

    public OverlayPlacement(HwndSource source, Action<double> onScreenWidthChanged)
    {
        this.source = source;
        this.onScreenWidthChanged = onScreenWidthChanged;
        var handle = source.Handle;
        SetWindowLong(handle, ExtendedStyle, GetWindowLong(handle, ExtendedStyle) | NoActivateStyle);
        source.AddHook(WindowMessage);
    }

    public void Refresh()
    {
        if (source.IsDisposed)
            return;

        var handle = source.Handle;
        var monitor = MonitorFromPoint(default, MonitorDefaultToPrimary);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var widget))
        {
            return;
        }

        var screen = info.Monitor;
        var screenWidth = screen.Right - screen.Left;
        var width = widget.Right - widget.Left;
        var left = screen.Left + (screenWidth - width) / 2;
        if (widget.Left != left || widget.Top != screen.Top)
        {
            SetWindowPos(handle, IntPtr.Zero, left, screen.Top, 0, 0, NoSize | NoZOrder | NoActivate);
        }

        ReportScreenWidth(handle, screenWidth);

        var foreground = GetForegroundWindow();
        if (foreground != handle && GetWindowRect(foreground, out var bounds) &&
            bounds.Left <= screen.Left && bounds.Top <= screen.Top &&
            bounds.Right >= screen.Right && bounds.Bottom >= screen.Bottom &&
            IsBelow(handle, foreground))
        {
            SetWindowPos(handle, Topmost, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
        }
    }

    private void ReportScreenWidth(IntPtr handle, int screenWidthPixels)
    {
        // After placement on the primary monitor, the HWND DPI represents that monitor's scaling.
        var dpi = GetDpiForWindow(handle);
        var widthDip = dpi == 0 ? double.NaN : screenWidthPixels * 96.0 / dpi;
        if (!widthDip.Equals(lastReportedWidth))
        {
            lastReportedWidth = widthDip;
            onScreenWidthChanged(widthDip);
        }
    }

    private static bool IsBelow(IntPtr handle, IntPtr other)
    {
        for (var above = GetWindow(handle, PreviousWindow); above != IntPtr.Zero;
             above = GetWindow(above, PreviousWindow))
        {
            if (above == other)
            {
                return true;
            }
        }

        return false;
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == MouseActivate)
        {
            handled = true;
            return new IntPtr(NoMouseActivation);
        }

        if (message is DisplayChange or DpiChange)
        {
            source.Dispatcher.InvokeAsync(Refresh, DispatcherPriority.Loaded);
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
}
