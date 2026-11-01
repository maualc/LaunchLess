using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private HwndSource? _desktopWindowSource;
    private void InitializeDesktopWindowBounds()
    {
        SourceInitialized += (_, _) =>
        {
            _desktopWindowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _desktopWindowSource?.AddHook(DesktopBoundsHook);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitDesktopWindow));
        };
        Loaded += (_, _) => FitDesktopWindow();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DesktopDisplaysChanged;
        Closed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DesktopDisplaysChanged;
            _desktopWindowSource?.RemoveHook(DesktopBoundsHook);
        };
    }

    private void DesktopDisplaysChanged(object? sender, EventArgs e)
        => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitDesktopWindow));

    private IntPtr DesktopBoundsHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0024) // WM_GETMINMAXINFO: custom chrome must respect this monitor's work area.
        {
            var screen = Forms.Screen.FromHandle(hwnd);
            var work = screen.WorkingArea;
            var bounds = screen.Bounds;
            var info = Marshal.PtrToStructure<DesktopMinMaxInfo>(lParam);
            info.MaxPosition = new DesktopPoint { X = work.Left - bounds.Left, Y = work.Top - bounds.Top };
            info.MaxSize = new DesktopPoint { X = work.Width, Y = work.Height };
            var scale = _desktopWindowSource?.CompositionTarget?.TransformToDevice;
            info.MinTrackSize = new DesktopPoint
            {
                X = Math.Min(work.Width, (int)(1080 * (scale?.M11 ?? 1))),
                Y = Math.Min(work.Height, (int)(700 * (scale?.M22 ?? 1)))
            };
            Marshal.StructureToPtr(info, lParam, false);
            handled = true;
        }
        else if (message is 0x02E0 or 0x0232) // DPI change or end of a move/resize.
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitDesktopWindow));
        return IntPtr.Zero;
    }

    private void FitDesktopWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || WindowState == WindowState.Minimized) return;
        var work = Forms.Screen.FromHandle(hwnd).WorkingArea;
        var scale = _desktopWindowSource?.CompositionTarget?.TransformToDevice;
        MinWidth = Math.Min(1080, work.Width / (scale?.M11 ?? 1));
        MinHeight = Math.Min(700, work.Height / (scale?.M22 ?? 1));
        if (WindowState != WindowState.Normal || !GetWindowRect(hwnd, out var rect)) return;
        var width = Math.Min(rect.Right - rect.Left, work.Width);
        var height = Math.Min(rect.Bottom - rect.Top, work.Height);
        var left = Math.Clamp(rect.Left, work.Left, work.Right - width);
        var top = Math.Clamp(rect.Top, work.Top, work.Bottom - height);
        if (left != rect.Left || top != rect.Top || width != rect.Right - rect.Left || height != rect.Bottom - rect.Top)
            SetWindowPos(hwnd, IntPtr.Zero, left, top, width, height, 0x0014); // No activation or Z-order change.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DesktopPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct DesktopMinMaxInfo
    {
        public DesktopPoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct DesktopRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out DesktopRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
