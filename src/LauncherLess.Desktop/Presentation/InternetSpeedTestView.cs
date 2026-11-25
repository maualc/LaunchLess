using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using LauncherLess.Desktop.Services;
using Path = System.Windows.Shapes.Path;

namespace LauncherLess.Desktop.Presentation;

public sealed class InternetSpeedTestView : Grid, IDisposable
{
    private const double LogicalWidth = 360;
    private const double LogicalHeight = 310;
    private const double CenterX = 180;
    private const double CenterY = 160;
    private const double ArcRadius = 132;
    private const double ArcThickness = 14;
    private const double GlowInnerRadius = 72;
    private const double GlowOuterRadius = 124;
    private const double TickLabelRadius = 104;
    private const double StartAngleDeg = 135;
    private const double SweepAngleDeg = 270;

    private static readonly Color FallbackAccentColor = Color.FromRgb(0xE6, 0xE6, 0xE6);
    private static readonly Color FallbackTextColor = Color.FromRgb(0xF2, 0xF2, 0xF2);
    private static readonly Color FallbackMutedColor = Color.FromRgb(0xB3, 0xB3, 0xB3);

    private readonly bool _consoleMode;
    private readonly bool _reducedMotion;
    private readonly Func<InternetSpeedTestService> _serviceFactory;

    private readonly Path _downloadArrow;
    private readonly TextBlock _downloadTitleText;
    private readonly TextBlock _downloadValueText;
    private readonly Path _uploadArrow;
    private readonly TextBlock _uploadTitleText;
    private readonly TextBlock _uploadValueText;

    private readonly TextBlock _pingLabelText;
    private readonly Border _idlePingItem;
    private readonly Path _idlePingIcon;
    private readonly TextBlock _idlePingText;
    private readonly Border _downloadPingItem;
    private readonly Path _downloadPingIcon;
    private readonly TextBlock _downloadPingText;
    private readonly Border _uploadPingItem;
    private readonly Path _uploadPingIcon;
    private readonly TextBlock _uploadPingText;

    private readonly Path _trackArcPath;
    private readonly Path _activeArcPath;
    private readonly Path _glowArcPath;
    private readonly Path _needlePath;
    private readonly RotateTransform _needleRotate = new(StartAngleDeg, CenterX, CenterY);
    private readonly TextBlock _gaugeReadoutText;
    private readonly Path _gaugeUnitArrow;
    private readonly TextBlock _gaugeUnitText;

    private readonly TextBlock _statusText;
    private readonly Border _phaseProgressTrack;
    private readonly Border _phaseProgressFill;
    private readonly Button _actionButton;

    private readonly DispatcherTimer _animationTimer;
    private CancellationTokenSource? _runCts;
    private InternetSpeedTestService? _activeService;
    private InternetSpeedTestSnapshot _snapshot;
    private double _displayedFraction;
    private double _targetFraction;
    private double _displayedMbps;
    private double _targetMbps;
    private bool _disposed;

    public InternetSpeedTestView() : this(consoleMode: false) { }

    public InternetSpeedTestView(
        bool consoleMode = false,
        bool reducedMotion = false,
        Func<InternetSpeedTestService>? serviceFactory = null)
    {
        _consoleMode = consoleMode;
        _reducedMotion = reducedMotion;
        _serviceFactory = serviceFactory ?? (() => new InternetSpeedTestService());
        _snapshot = new InternetSpeedTestSnapshot(
            SpeedTestPhase.Idle, 0, null, null, null, null, null, 0,
            InternetSpeedTestService.DefaultPhaseDuration.TotalSeconds,
            SpeedTestQualityRatings.Empty);

        Background = Brushes.Transparent;
        HorizontalAlignment = consoleMode ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        MinWidth = consoleMode ? 580 : 480;
        Tag = "internet-speed-test";

        var scale = consoleMode ? 1.0 : 1.0;

        // Top Download / Upload summary row integrated with native palette
        var topMetrics = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, consoleMode ? 10 : 16)
        };
        topMetrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(consoleMode ? 240 : 205) });
        topMetrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        topMetrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(consoleMode ? 240 : 205) });

        var downloadHeader = CreateTopMetricColumn(
            isUpload: false, scale,
            out _downloadArrow, out _downloadTitleText, out _downloadValueText);
        Grid.SetColumn(downloadHeader, 0);
        topMetrics.Children.Add(downloadHeader);

        var divider = new Border
        {
            Width = 1,
            Height = 42 * scale,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.35
        };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        Grid.SetColumn(divider, 1);
        topMetrics.Children.Add(divider);

        var uploadHeader = CreateTopMetricColumn(
            isUpload: true, scale,
            out _uploadArrow, out _uploadTitleText, out _uploadValueText);
        Grid.SetColumn(uploadHeader, 2);
        topMetrics.Children.Add(uploadHeader);

        // Minimal latency row: Ping ms  ⇄ --  ↓ --  ↑ --
        var pingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, consoleMode ? 6 : 12)
        };
        _pingLabelText = new TextBlock
        {
            FontSize = 14 * scale,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14 * scale, 0)
        };
        _pingLabelText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        pingRow.Children.Add(_pingLabelText);

        _idlePingItem = CreatePingItem("M4,8 H16 M13,5 L16,8 L13,11 M16,13 H4 M7,10 L4,13 L7,16", scale, out _idlePingIcon, out _idlePingText);
        _downloadPingItem = CreatePingItem("M10,4 V16 M6,12 L10,16 L14,12", scale, out _downloadPingIcon, out _downloadPingText);
        _uploadPingItem = CreatePingItem("M10,16 V4 M6,8 L10,4 L14,8", scale, out _uploadPingIcon, out _uploadPingText);
        pingRow.Children.Add(_idlePingItem);
        pingRow.Children.Add(_downloadPingItem);
        pingRow.Children.Add(_uploadPingItem);

        // Speedometer radial gauge on transparent canvas
        var gaugeCanvas = new Canvas { Width = LogicalWidth, Height = LogicalHeight, ClipToBounds = false };

        _trackArcPath = new Path
        {
            StrokeThickness = ArcThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 0.28,
            Data = BuildArcGeometry(StartAngleDeg, StartAngleDeg + SweepAngleDeg, ArcRadius)
        };
        _trackArcPath.SetResourceReference(Shape.StrokeProperty, "LineBrush");
        gaugeCanvas.Children.Add(_trackArcPath);

        _glowArcPath = new Path
        {
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        gaugeCanvas.Children.Add(_glowArcPath);

        _activeArcPath = new Path
        {
            StrokeThickness = ArcThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed
        };
        gaugeCanvas.Children.Add(_activeArcPath);

        // Scale tick labels: 0, 5, 10, 50, 100, 250, 500, 750, 1000
        var ticks = InternetSpeedTestService.GaugeTicks;
        for (var i = 0; i < ticks.Length; i++)
        {
            var angleDeg = StartAngleDeg + SweepAngleDeg * i / (ticks.Length - 1);
            if (i == 0) angleDeg += 4;
            else if (i == ticks.Length - 1) angleDeg -= 4;
            var pos = PointOnCircle(CenterX, CenterY, TickLabelRadius, angleDeg);
            var label = new TextBlock
            {
                Text = ticks[i].ToString("0", CultureInfo.InvariantCulture),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center,
                Width = 44
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Canvas.SetLeft(label, pos.X - 22);
            Canvas.SetTop(label, pos.Y - 9);
            gaugeCanvas.Children.Add(label);
        }

        _needlePath = new Path
        {
            IsHitTestVisible = false,
            Data = BuildNeedleGeometry(),
            RenderTransform = _needleRotate
        };
        gaugeCanvas.Children.Add(_needlePath);

        _gaugeReadoutText = new TextBlock
        {
            Text = "0.00",
            FontSize = 36,
            FontWeight = FontWeights.Light,
            TextAlignment = TextAlignment.Center,
            Width = LogicalWidth
        };
        _gaugeReadoutText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Canvas.SetLeft(_gaugeReadoutText, 0);
        Canvas.SetTop(_gaugeReadoutText, 220);
        gaugeCanvas.Children.Add(_gaugeReadoutText);

        var unitRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gaugeUnitArrow = CreateMinimalIcon("M10,4 V16 M6,12 L10,16 L14,12", 14);
        _gaugeUnitArrow.Margin = new Thickness(0, 0, 5, 0);
        _gaugeUnitText = new TextBlock
        {
            Text = "Mbps",
            FontSize = 14.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        _gaugeUnitText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        unitRow.Children.Add(_gaugeUnitArrow);
        unitRow.Children.Add(_gaugeUnitText);
        var unitHost = new Border { Width = LogicalWidth, Child = unitRow };
        Canvas.SetLeft(unitHost, 0);
        Canvas.SetTop(unitHost, 270);
        gaugeCanvas.Children.Add(unitHost);

        var gaugeViewbox = new Viewbox
        {
            Width = consoleMode ? 284 : 326,
            Height = consoleMode ? 244 : 282,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = gaugeCanvas
        };

        // Thin phase progress track + status text + native action button
        _phaseProgressFill = new Border
        {
            Height = 3,
            Width = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(1.5)
        };
        _phaseProgressFill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");

        _phaseProgressTrack = new Border
        {
            Height = 3,
            Width = consoleMode ? 340 : 280,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 6),
            Visibility = Visibility.Hidden,
            Child = _phaseProgressFill
        };
        _phaseProgressTrack.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");

        _statusText = new TextBlock
        {
            FontSize = consoleMode ? 16 : 13.5,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = consoleMode ? 520 : 420,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, consoleMode ? 10 : 16)
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        _actionButton = new Button
        {
            Tag = "speedtest-action",
            HorizontalAlignment = HorizontalAlignment.Center,
            MinWidth = consoleMode ? 240 : 180,
            MinHeight = consoleMode ? 46 : 38,
            Padding = consoleMode ? new Thickness(28, 9, 28, 9) : new Thickness(22, 9, 22, 9),
            FontSize = consoleMode ? 18 : 14,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        if (consoleMode)
        {
            ConsoleComponents.StyleButton(_actionButton, true);
            _actionButton.FocusVisualStyle = null;
        }
        else
        {
            _actionButton.SetResourceReference(StyleProperty, "SecondaryButton");
        }
        _actionButton.Click += (_, _) => OnActionClicked();

        var body = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = consoleMode ? new Thickness(0, 4, 0, 4) : new Thickness(0, 8, 0, 8)
        };
        body.Children.Add(topMetrics);
        body.Children.Add(pingRow);
        body.Children.Add(gaugeViewbox);
        body.Children.Add(_phaseProgressTrack);
        body.Children.Add(_statusText);
        body.Children.Add(_actionButton);

        Children.Add(body);

        _animationTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _animationTimer.Tick += (_, _) => StepGaugeAnimation();

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => { if (!IsVisible) CancelActiveTest(); };

        RefreshThemeBrushes();
        RefreshLocalization();
        ApplySnapshot(_snapshot);
    }

    public Button PrimaryActionButton => _actionButton;
    public bool IsRunning => _runCts is not null;
    public InternetSpeedTestSnapshot CurrentSnapshot => _snapshot;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AppearancePaletteService.Changed -= OnPaletteChanged;
        AppearancePaletteService.Changed += OnPaletteChanged;
        RefreshThemeBrushes();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AppearancePaletteService.Changed -= OnPaletteChanged;
        CancelActiveTest();
    }

    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed) RefreshThemeBrushes();
        }));
    }

    public void RefreshThemeBrushes()
    {
        var accent = ResolveBrushColor("AccentBrush", FallbackAccentColor);
        var text = ResolveBrushColor("TextBrush", FallbackTextColor);
        var muted = ResolveBrushColor("MutedBrush", FallbackMutedColor);

        var isUpload = _snapshot.Phase == SpeedTestPhase.MeasuringUpload;
        var arcStart = isUpload ? Blend(accent, muted, 0.50) : Blend(accent, muted, 0.25);
        var arcEnd = isUpload ? Blend(accent, text, 0.15) : Blend(accent, text, 0.35);

        _activeArcPath.Stroke = CreateArcBrush(arcStart, accent, arcEnd);
        _glowArcPath.Fill = CreateGlowBrush(accent);
        _needlePath.Fill = CreateNeedleBrush(text);

        var downloadActive = _snapshot.Phase == SpeedTestPhase.MeasuringDownload || _snapshot.DownloadMbps.HasValue;
        var uploadActive = _snapshot.Phase == SpeedTestPhase.MeasuringUpload || _snapshot.UploadMbps.HasValue;

        _downloadArrow.Stroke = Freeze(downloadActive ? accent : muted);
        _uploadArrow.Stroke = Freeze(uploadActive ? accent : muted);
        _idlePingIcon.Stroke = Freeze(_snapshot.IdlePingMs.HasValue ? accent : muted);
        _downloadPingIcon.Stroke = Freeze(_snapshot.DownloadPingMs.HasValue ? accent : muted);
        _uploadPingIcon.Stroke = Freeze(_snapshot.UploadPingMs.HasValue ? accent : muted);

        var gaugeActive = _snapshot.Phase is SpeedTestPhase.MeasuringDownload or SpeedTestPhase.MeasuringUpload;
        _gaugeUnitArrow.Stroke = Freeze(gaugeActive ? accent : muted);
    }

    public void RefreshLocalization()
    {
        _downloadTitleText.Text = LocalizationService.TranslateKey("SpeedTestDownloadLabel");
        _uploadTitleText.Text = LocalizationService.TranslateKey("SpeedTestUploadLabel");
        _pingLabelText.Text = LocalizationService.TranslateKey("SpeedTestPingLabel");

        var idleTip = LocalizationService.TranslateKey("SpeedTestIdlePingTooltip");
        var downTip = LocalizationService.TranslateKey("SpeedTestDownloadPingTooltip");
        var upTip = LocalizationService.TranslateKey("SpeedTestUploadPingTooltip");
        _idlePingItem.ToolTip = _consoleMode ? null : idleTip;
        _downloadPingItem.ToolTip = _consoleMode ? null : downTip;
        _uploadPingItem.ToolTip = _consoleMode ? null : upTip;
        AutomationProperties.SetName(_idlePingItem, idleTip);
        AutomationProperties.SetName(_downloadPingItem, downTip);
        AutomationProperties.SetName(_uploadPingItem, upTip);

        UpdateStatusAndActionText();
    }

    public async Task StartTestAsync()
    {
        if (_disposed || _runCts is not null) return;

        var cts = new CancellationTokenSource();
        _runCts = cts;
        var service = _serviceFactory();
        _activeService = service;

        ApplySnapshot(new InternetSpeedTestSnapshot(
            SpeedTestPhase.MeasuringPing, 0, null, null, null, null, null, 0,
            service.PhaseDuration.TotalSeconds,
            SpeedTestQualityRatings.Empty));

        var progress = new Progress<InternetSpeedTestSnapshot>(snapshot =>
        {
            if (!_disposed && ReferenceEquals(_runCts, cts))
                ApplySnapshot(snapshot);
        });

        try
        {
            var result = await service.RunAsync(progress, cts.Token);
            if (!_disposed && ReferenceEquals(_runCts, cts))
                ApplySnapshot(result);
        }
        finally
        {
            if (ReferenceEquals(_runCts, cts)) _runCts = null;
            if (ReferenceEquals(_activeService, service)) _activeService = null;
            cts.Dispose();
            service.Dispose();
            if (!_disposed) UpdateStatusAndActionText();
        }
    }

    public void CancelActiveTest()
    {
        var cts = _runCts;
        if (cts is null) return;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void ApplySnapshot(InternetSpeedTestSnapshot snapshot)
    {
        _snapshot = snapshot;

        _downloadValueText.Text = snapshot.DownloadMbps is { } down
            ? FormatSpeed(down)
            : "— —";
        _uploadValueText.Text = snapshot.UploadMbps is { } up
            ? FormatSpeed(up)
            : "— —";

        _idlePingText.Text = FormatPing(snapshot.IdlePingMs);
        _downloadPingText.Text = FormatPing(snapshot.DownloadPingMs);
        _uploadPingText.Text = FormatPing(snapshot.UploadPingMs);

        var isUploadGauge = snapshot.Phase == SpeedTestPhase.MeasuringUpload;
        _gaugeUnitArrow.Data = Geometry.Parse(isUploadGauge
            ? "M10,16 V4 M6,8 L10,4 L14,8"
            : "M10,4 V16 M6,12 L10,16 L14,12");

        RefreshThemeBrushes();

        var gaugeMbps = snapshot.Phase switch
        {
            SpeedTestPhase.MeasuringDownload => snapshot.CurrentMbps,
            SpeedTestPhase.MeasuringUpload => snapshot.CurrentMbps,
            _ => 0
        };
        _targetMbps = Math.Max(0, gaugeMbps);
        _targetFraction = InternetSpeedTestService.SpeedToGaugeFraction(_targetMbps);

        if (snapshot.Phase is SpeedTestPhase.MeasuringDownload or SpeedTestPhase.MeasuringUpload)
        {
            _phaseProgressTrack.Visibility = Visibility.Visible;
            var ratio = snapshot.PhaseDurationSeconds > 0
                ? Math.Clamp(snapshot.PhaseElapsedSeconds / snapshot.PhaseDurationSeconds, 0, 1)
                : 0;
            _phaseProgressFill.Width = _phaseProgressTrack.Width * ratio;
        }
        else
        {
            _phaseProgressTrack.Visibility = Visibility.Hidden;
            _phaseProgressFill.Width = 0;
        }

        UpdateStatusAndActionText();

        if (!MotionEnabled)
        {
            _displayedFraction = _targetFraction;
            _displayedMbps = _targetMbps;
            RenderGaugeVisual(_displayedFraction, _displayedMbps);
            _animationTimer.Stop();
        }
        else if (!_animationTimer.IsEnabled)
        {
            _animationTimer.Start();
        }
    }

    private bool MotionEnabled => !_reducedMotion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;

    private void StepGaugeAnimation()
    {
        const double smoothing = 0.18;
        var fractionDelta = _targetFraction - _displayedFraction;
        var mbpsDelta = _targetMbps - _displayedMbps;

        if (Math.Abs(fractionDelta) < 0.001 && Math.Abs(mbpsDelta) < 0.05)
        {
            _displayedFraction = _targetFraction;
            _displayedMbps = _targetMbps;
            RenderGaugeVisual(_displayedFraction, _displayedMbps);
            if (_snapshot.Phase is not (SpeedTestPhase.MeasuringDownload or SpeedTestPhase.MeasuringUpload))
                _animationTimer.Stop();
            return;
        }

        _displayedFraction += fractionDelta * smoothing;
        _displayedMbps += mbpsDelta * smoothing;
        RenderGaugeVisual(_displayedFraction, _displayedMbps);
    }

    private void RenderGaugeVisual(double fraction, double mbps)
    {
        var clamped = Math.Clamp(fraction, 0, 1);
        var currentAngle = StartAngleDeg + SweepAngleDeg * clamped;
        _needleRotate.Angle = currentAngle;
        var safeMbps = Math.Max(0, mbps);
        _gaugeReadoutText.FontSize = safeMbps >= 1000 ? 30 : 36;
        _gaugeReadoutText.Text = FormatSpeed(safeMbps);

        if (clamped <= 0.002)
        {
            _activeArcPath.Visibility = Visibility.Collapsed;
            _glowArcPath.Visibility = Visibility.Collapsed;
            return;
        }

        _activeArcPath.Visibility = Visibility.Visible;
        _glowArcPath.Visibility = SystemParameters.HighContrast ? Visibility.Collapsed : Visibility.Visible;
        _activeArcPath.Data = BuildArcGeometry(StartAngleDeg, currentAngle, ArcRadius);
        _glowArcPath.Data = BuildGlowSectorGeometry(StartAngleDeg, currentAngle, GlowInnerRadius, GlowOuterRadius);
    }

    private void OnActionClicked()
    {
        if (IsRunning) CancelActiveTest();
        else _ = StartTestAsync();
    }

    private void UpdateStatusAndActionText()
    {
        var totalSeconds = Math.Max(1, (int)Math.Round(_snapshot.PhaseDurationSeconds));
        var elapsedSeconds = Math.Clamp((int)Math.Floor(_snapshot.PhaseElapsedSeconds), 0, totalSeconds);

        _statusText.Text = _snapshot.Phase switch
        {
            SpeedTestPhase.MeasuringPing => LocalizationService.TranslateKey("SpeedTestPhasePing"),
            SpeedTestPhase.MeasuringDownload => LocalizationService.FormatKey("SpeedTestPhaseDownload", elapsedSeconds, totalSeconds),
            SpeedTestPhase.MeasuringUpload => LocalizationService.FormatKey("SpeedTestPhaseUpload", elapsedSeconds, totalSeconds),
            SpeedTestPhase.Completed => LocalizationService.TranslateKey("SpeedTestCompletedStatus"),
            SpeedTestPhase.Canceled => LocalizationService.TranslateKey("SpeedTestCanceledStatus"),
            SpeedTestPhase.Failed => _snapshot.ErrorMessage ?? LocalizationService.TranslateKey("SpeedTestErrorStatus"),
            _ => LocalizationService.TranslateKey("SpeedTestReadyStatus")
        };

        var buttonText = IsRunning
            ? LocalizationService.TranslateKey("SpeedTestStopButton")
            : _snapshot.Phase is SpeedTestPhase.Completed or SpeedTestPhase.Failed or SpeedTestPhase.Canceled
                ? LocalizationService.TranslateKey("SpeedTestRetryButton")
                : LocalizationService.TranslateKey("SpeedTestStartButton");
        _actionButton.Content = buttonText;
        AutomationProperties.SetName(_actionButton, buttonText);
    }

    private Color ResolveBrushColor(string resourceKey, Color fallback)
    {
        if (TryFindResource(resourceKey) is SolidColorBrush localBrush)
            return localBrush.Color;
        if (Application.Current?.Resources[resourceKey] is SolidColorBrush appBrush)
            return appBrush.Color;
        return fallback;
    }

    private static StackPanel CreateTopMetricColumn(
        bool isUpload,
        double scale,
        out Path arrow,
        out TextBlock titleText,
        out TextBlock valueText)
    {
        var column = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var labelRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        arrow = CreateMinimalIcon(
            isUpload ? "M10,16 V4 M6,8 L10,4 L14,8" : "M10,4 V16 M6,12 L10,16 L14,12",
            15 * scale);
        arrow.Margin = new Thickness(0, 0, 6 * scale, 0);

        titleText = new TextBlock
        {
            FontSize = 13.5 * scale,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5 * scale, 0)
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var unit = new TextBlock
        {
            Text = "Mbps",
            FontSize = 13 * scale,
            VerticalAlignment = VerticalAlignment.Center
        };
        unit.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        labelRow.Children.Add(arrow);
        labelRow.Children.Add(titleText);
        labelRow.Children.Add(unit);

        valueText = new TextBlock
        {
            Text = "— —",
            FontSize = 26 * scale,
            FontWeight = FontWeights.Light,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 5 * scale, 0, 0)
        };
        valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        column.Children.Add(labelRow);
        column.Children.Add(valueText);
        return column;
    }

    private static Border CreatePingItem(string arrowData, double scale, out Path icon, out TextBlock valueText)
    {
        icon = CreateMinimalIcon(arrowData, 14 * scale);
        icon.Margin = new Thickness(0, 0, 5 * scale, 0);
        valueText = new TextBlock
        {
            Text = "—",
            FontSize = 14 * scale,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 26 * scale
        };
        valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(icon);
        row.Children.Add(valueText);
        return new Border
        {
            Background = Brushes.Transparent,
            Margin = new Thickness(0, 0, 14 * scale, 0),
            Child = row
        };
    }

    private static Path CreateMinimalIcon(string pathData, double size)
    {
        var path = new Path
        {
            Data = Geometry.Parse(pathData),
            StrokeThickness = 1.75,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.Uniform,
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        path.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        return path;
    }

    private static StreamGeometry BuildArcGeometry(double startAngleDeg, double endAngleDeg, double radius)
    {
        var sweep = Math.Clamp(endAngleDeg - startAngleDeg, 0.1, 359.9);
        var start = PointOnCircle(CenterX, CenterY, radius, startAngleDeg);
        var end = PointOnCircle(CenterX, CenterY, radius, startAngleDeg + sweep);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(start, isFilled: false, isClosed: false);
            ctx.ArcTo(end, new Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static StreamGeometry BuildGlowSectorGeometry(double startAngleDeg, double endAngleDeg, double innerRadius, double outerRadius)
    {
        var sweep = Math.Clamp(endAngleDeg - startAngleDeg, 0.1, 359.9);
        var outerStart = PointOnCircle(CenterX, CenterY, outerRadius, startAngleDeg);
        var outerEnd = PointOnCircle(CenterX, CenterY, outerRadius, startAngleDeg + sweep);
        var innerEnd = PointOnCircle(CenterX, CenterY, innerRadius, startAngleDeg + sweep);
        var innerStart = PointOnCircle(CenterX, CenterY, innerRadius, startAngleDeg);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(outerStart, isFilled: true, isClosed: true);
            ctx.ArcTo(outerEnd, new Size(outerRadius, outerRadius), 0, sweep > 180, SweepDirection.Clockwise, isStroked: false, isSmoothJoin: false);
            ctx.LineTo(innerEnd, isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(innerStart, new Size(innerRadius, innerRadius), 0, sweep > 180, SweepDirection.Counterclockwise, isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static StreamGeometry BuildNeedleGeometry()
    {
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            ctx.BeginFigure(new Point(CenterX - 6, CenterY - 6), isFilled: true, isClosed: true);
            ctx.LineTo(new Point(CenterX + 104, CenterY - 2.6), isStroked: false, isSmoothJoin: false);
            ctx.ArcTo(new Point(CenterX + 104, CenterY + 2.6), new Size(2.6, 2.6), 0, false, SweepDirection.Clockwise, isStroked: false, isSmoothJoin: false);
            ctx.LineTo(new Point(CenterX - 6, CenterY + 6), isStroked: false, isSmoothJoin: false);
        }
        geometry.Freeze();
        return geometry;
    }

    private static Point PointOnCircle(double cx, double cy, double radius, double angleDeg)
    {
        var radians = angleDeg * Math.PI / 180.0;
        return new Point(cx + radius * Math.Cos(radians), cy + radius * Math.Sin(radians));
    }

    private static string FormatSpeed(double mbps) =>
        mbps.ToString("#,##0.00", CultureInfo.CurrentCulture);

    private static string FormatPing(double? pingMs) =>
        pingMs is { } value ? Math.Max(1, Math.Round(value)).ToString("0", CultureInfo.CurrentCulture) : "—";

    private static Color Blend(Color a, Color b, double amount)
    {
        var t = Math.Clamp(amount, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateArcBrush(Color start, Color middle, Color end)
    {
        var halfSpan = ArcRadius + ArcThickness / 2.0;
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(start, 0.0),
            new(middle, 0.55),
            new(end, 1.0)
        })
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(CenterX - halfSpan, CenterY),
            EndPoint = new Point(CenterX + halfSpan, CenterY)
        };
        brush.Freeze();
        return brush;
    }

    private static RadialGradientBrush CreateGlowBrush(Color accent)
    {
        var brush = new RadialGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x00, accent.R, accent.G, accent.B), 0.54),
            new(Color.FromArgb(0x14, accent.R, accent.G, accent.B), 0.82),
            new(Color.FromArgb(0x30, accent.R, accent.G, accent.B), 1.00)
        })
        {
            MappingMode = BrushMappingMode.Absolute,
            Center = new Point(CenterX, CenterY),
            GradientOrigin = new Point(CenterX, CenterY),
            RadiusX = GlowOuterRadius,
            RadiusY = GlowOuterRadius
        };
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush CreateNeedleBrush(Color text)
    {
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(0x00, text.R, text.G, text.B), 0.0),
            new(Color.FromArgb(0x66, text.R, text.G, text.B), 0.45),
            new(Color.FromArgb(0xE8, text.R, text.G, text.B), 1.0)
        }, new Point(0, 0.5), new Point(1, 0.5));
        brush.Freeze();
        return brush;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        AppearancePaletteService.Changed -= OnPaletteChanged;
        _animationTimer.Stop();
        CancelActiveTest();
    }
}
