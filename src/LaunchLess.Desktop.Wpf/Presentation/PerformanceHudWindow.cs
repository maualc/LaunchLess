using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Lightweight, click-through, non-activating floating performance HUD anchored to a corner of the running game window.
/// </summary>
internal sealed class PerformanceHudWindow : Window
{
    private readonly PerformanceTelemetryService _telemetry = new();
    private readonly Func<GamepadPowerInfo> _readGamepadPower;
    private readonly Func<TimeSpan> _readSessionElapsed;
    private readonly DispatcherTimer _sampleTimer;
    private readonly TextBlock _primaryLine;
    private readonly TextBlock _secondaryLine;
    private PerformanceHudSettings _settings;
    private nint _targetHwnd;
    private bool _closed;

    public PerformanceHudWindow(
        PerformanceHudSettings settings,
        Func<GamepadPowerInfo> readGamepadPower,
        Func<TimeSpan> readSessionElapsed)
    {
        _settings = settings;
        _readGamepadPower = readGamepadPower;
        _readSessionElapsed = readSessionElapsed;

        Title = LocalizationService.TranslateKey("PerformanceHudSectionTitle");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        IsHitTestVisible = false;
        Focusable = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI");
        UseLayoutRounding = true;

        var surface = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(196, 16, 16, 18)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(11, 6, 11, 6),
            IsHitTestVisible = false
        };

        var stack = new StackPanel { IsHitTestVisible = false };
        _primaryLine = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(242, 242, 242)),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            IsHitTestVisible = false
        };
        _secondaryLine = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(185, 185, 185)),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            Visibility = settings.Detail == PerformanceHudDetail.Full ? Visibility.Visible : Visibility.Collapsed,
            IsHitTestVisible = false
        };

        stack.Children.Add(_primaryLine);
        stack.Children.Add(_secondaryLine);
        surface.Child = stack;
        Content = surface;

        _sampleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _sampleTimer.Tick += (_, _) => SampleAndPosition();

        SourceInitialized += (_, _) => ApplyClickThroughStyles();
        SizeChanged += (_, _) => PositionOnTargetWindow();
        Closed += (_, _) =>
        {
            _closed = true;
            _sampleTimer.Stop();
        };
    }

    internal void ApplySettings(PerformanceHudSettings settings)
    {
        if (_settings == settings) return;
        _settings = settings;
        _secondaryLine.Visibility = settings.Detail == PerformanceHudDetail.Full ? Visibility.Visible : Visibility.Collapsed;
        if (IsVisible) SampleAndPosition();
    }

    internal void AttachToGame(nint targetHwnd)
    {
        if (_closed) return;
        var changedTarget = _targetHwnd != targetHwnd;
        _targetHwnd = targetHwnd;
        if (!IsVisible)
        {
            _telemetry.Reset();
            Show();
            _sampleTimer.Start();
            SampleAndPosition();
            EnsureTopmostWithoutFocus();
            return;
        }
        if (changedTarget)
        {
            PositionOnTargetWindow();
            EnsureTopmostWithoutFocus();
        }
    }

    internal void Detach()
    {
        _targetHwnd = 0;
        _sampleTimer.Stop();
        if (!_closed && IsVisible) Hide();
    }

    private void SampleAndPosition()
    {
        if (_closed || _targetHwnd == 0) return;
        var snap = _telemetry.Sample(_readSessionElapsed(), _readGamepadPower());
        _primaryLine.Text = snap.FormatCompactLine();
        if (_settings.Detail == PerformanceHudDetail.Full)
            _secondaryLine.Text = snap.FormatFullSecondaryLine();
        PositionOnTargetWindow();
    }

    private void PositionOnTargetWindow()
    {
        if (_closed || _targetHwnd == 0 || !GetWindowRect(_targetHwnd, out var rect)) return;
        var w = rect.Right - rect.Left;
        var h = rect.Bottom - rect.Top;
        if (w < 120 || h < 80) return;

        var source = PresentationSource.FromVisual(this);
        var fromDevice = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var topLeft = fromDevice.Transform(new Point(rect.Left, rect.Top));
        var bottomRight = fromDevice.Transform(new Point(rect.Right, rect.Bottom));

        const double margin = 14;
        var hudW = ActualWidth > 0 ? ActualWidth : 260;
        var hudH = ActualHeight > 0 ? ActualHeight : 32;

        Left = _settings.Position is PerformanceHudPosition.TopRight or PerformanceHudPosition.BottomRight
            ? Math.Max(topLeft.X + margin, bottomRight.X - hudW - margin)
            : topLeft.X + margin;

        Top = _settings.Position is PerformanceHudPosition.BottomLeft or PerformanceHudPosition.BottomRight
            ? Math.Max(topLeft.Y + margin, bottomRight.Y - hudH - margin)
            : topLeft.Y + margin;
        EnsureTopmostWithoutFocus();
    }

    private void EnsureTopmostWithoutFocus()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        const uint swpNoSize = 0x0001;
        const uint swpNoMove = 0x0002;
        const uint swpNoActivate = 0x0010;
        _ = SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, swpNoMove | swpNoSize | swpNoActivate);
    }

    private void ApplyClickThroughStyles()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == 0) return;
        const int gwlExStyle = -20;
        const nint wsExTransparent = 0x00000020;
        const nint wsExToolWindow = 0x00000080;
        const nint wsExNoActivate = 0x08000000;
        var exStyle = GetWindowLongPtr(hwnd, gwlExStyle);
        _ = SetWindowLongPtr(hwnd, gwlExStyle, exStyle | wsExTransparent | wsExToolWindow | wsExNoActivate);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
