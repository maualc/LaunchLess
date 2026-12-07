using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Lightweight, borderless, click-through, non-activating floating performance HUD anchored to a screen corner.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class PerformanceHudWindow : Window
{
    private const double CornerMarginDip = 16;

    private readonly DispatcherTimer _sampleTimer;
    private readonly TextBlock _primaryLine;
    private readonly TextBlock _secondaryLine;
    private LinuxPerformanceTelemetry _telemetry = new();
    private PerformanceHudSettings _settings;
    private string? _gameTitle;
    private DateTimeOffset _sessionStartedUtc;
    private Func<int?>? _readControllerBattery;
    private bool _closed;

    public bool IsAttached { get; private set; }

    public PerformanceHudWindow(PerformanceHudSettings settings)
    {
        _settings = settings ?? PerformanceHudSettings.Default;

        Title = Loc.T("PerformanceHudSectionTitle", "Performance HUD");
        WindowDecorations = global::Avalonia.Controls.WindowDecorations.None;
        CanResize = false;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _primaryLine = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(242, 242, 242)),
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            IsHitTestVisible = false
        };

        _secondaryLine = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(185, 185, 185)),
            FontSize = 11,
            IsVisible = _settings.Detail == PerformanceHudDetail.Full,
            IsHitTestVisible = false
        };

        var stack = new StackPanel
        {
            Spacing = 2,
            IsHitTestVisible = false,
            Children = { _primaryLine, _secondaryLine }
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#CC101218")),
            BorderBrush = new SolidColorBrush(Color.Parse("#55FFFFFF")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 7),
            IsHitTestVisible = false,
            Child = stack
        };

        _sampleTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _sampleTimer.Tick += (_, _) => SampleAndPosition();

        Opened += (_, _) =>
        {
            ApplyNativeWindowHints(enabled: true);
            PositionInCorner();
        };

        PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty || e.Property == ClientSizeProperty)
                PositionInCorner();
        };

        Closed += (_, _) =>
        {
            _closed = true;
            IsAttached = false;
            _sampleTimer.Stop();
            ApplyNativeWindowHints(enabled: false);
        };
    }

    public void ApplySettings(PerformanceHudSettings settings)
    {
        if (_closed) return;
        _settings = settings ?? PerformanceHudSettings.Default;
        _secondaryLine.IsVisible = _settings.Detail == PerformanceHudDetail.Full;

        if (!_settings.Enabled)
        {
            _sampleTimer.Stop();
            if (IsVisible) Hide();
            return;
        }

        if (IsAttached)
        {
            if (!IsVisible)
            {
                _telemetry = new LinuxPerformanceTelemetry();
                Show();
                _sampleTimer.Start();
            }
            SampleAndPosition();
        }
        else if (IsVisible)
        {
            PositionInCorner();
        }
    }

    public void Attach(string? gameTitle, DateTimeOffset sessionStartedUtc, Func<int?>? readControllerBattery = null)
    {
        if (_closed) return;
        _gameTitle = string.IsNullOrWhiteSpace(gameTitle) ? null : gameTitle.Trim();
        _sessionStartedUtc = sessionStartedUtc;
        _readControllerBattery = readControllerBattery;
        IsAttached = true;
        _telemetry = new LinuxPerformanceTelemetry();

        if (!_settings.Enabled)
        {
            _sampleTimer.Stop();
            if (IsVisible) Hide();
            return;
        }

        if (!IsVisible)
            Show();
        if (!_sampleTimer.IsEnabled)
            _sampleTimer.Start();
        SampleAndPosition();
    }

    public void Detach()
    {
        IsAttached = false;
        _gameTitle = null;
        _readControllerBattery = null;
        _sampleTimer.Stop();
        if (!_closed && IsVisible)
            Hide();
    }

    private void SampleAndPosition()
    {
        if (_closed || !IsAttached || !_settings.Enabled) return;

        var data = _telemetry.Read();
        var elapsed = DateTimeOffset.UtcNow - _sessionStartedUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
        var battery = ReadBatterySafe();

        _primaryLine.Text = data.FormatCompactHudLine(elapsed, battery);
        if (_settings.Detail == PerformanceHudDetail.Full)
        {
            var secondary = data.FormatFullHudSecondaryLine(battery);
            if (string.IsNullOrWhiteSpace(secondary) && !string.IsNullOrWhiteSpace(_gameTitle))
                secondary = _gameTitle;
            _secondaryLine.IsVisible = !string.IsNullOrWhiteSpace(secondary);
            _secondaryLine.Text = secondary;
        }
        else
        {
            _secondaryLine.IsVisible = false;
        }

        PositionInCorner();
    }

    private int? ReadBatterySafe()
    {
        try
        {
            var value = _readControllerBattery?.Invoke();
            return value is >= 0 and <= 100 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    private void PositionInCorner()
    {
        if (_closed || !IsVisible) return;

        var screen = Screens?.Primary ?? Screens?.All.FirstOrDefault();
        if (screen is null) return;

        var area = screen.WorkingArea;
        if (area.Width <= 0 || area.Height <= 0) return;

        var scaling = screen.Scaling > 0 ? screen.Scaling : (RenderScaling > 0 ? RenderScaling : 1.0);
        var marginPx = (int)Math.Round(CornerMarginDip * scaling);
        var logicalW = Bounds.Width > 0 ? Bounds.Width : (ClientSize.Width > 0 ? ClientSize.Width : 260);
        var logicalH = Bounds.Height > 0
            ? Bounds.Height
            : (ClientSize.Height > 0 ? ClientSize.Height : (_settings.Detail == PerformanceHudDetail.Full ? 50 : 32));
        var hudW = (int)Math.Round(logicalW * scaling);
        var hudH = (int)Math.Round(logicalH * scaling);

        var x = _settings.Position is PerformanceHudPosition.TopRight or PerformanceHudPosition.BottomRight
            ? Math.Max(area.X + marginPx, area.Right - hudW - marginPx)
            : area.X + marginPx;

        var y = _settings.Position is PerformanceHudPosition.BottomLeft or PerformanceHudPosition.BottomRight
            ? Math.Max(area.Y + marginPx, area.Bottom - hudH - marginPx)
            : area.Y + marginPx;

        var target = new PixelPoint(x, y);
        if (Position != target)
            Position = target;
    }

    private void ApplyNativeWindowHints(bool enabled)
    {
        try
        {
            if (TryGetPlatformHandle()?.Handle is not { } handle || handle == 0)
                return;
            _ = LinuxGameOverlayHost.TryApplyX11TopmostHint(handle, enabled);
            if (enabled)
                _ = LinuxGameOverlayHost.TryApplyX11ClickThrough(handle);
            _ = LinuxGameOverlayHost.TryApplyGamescopeOverlayHint(handle, enabled);
        }
        catch
        {
            // Ignore when running headless or under compositors without X11 handles.
        }
    }
}
