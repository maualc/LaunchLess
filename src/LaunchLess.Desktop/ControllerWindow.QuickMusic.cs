using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using Path = System.Windows.Shapes.Path;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private const string QuickMusicPlayGeometry = "M5,3 L16,10 L5,17 Z";
    private const string QuickMusicPauseGeometry = "M5,3 H8 V17 H5 Z M12,3 H15 V17 H12 Z";
    private const string QuickMusicSpeakerGeometry = "M2,8 H6 L11,4 V16 L6,12 H2 Z M14,7 C17,8 17,12 14,13 M16,4 C21,6 21,14 16,16";
    private const string QuickMusicMutedGeometry = "M2,8 H6 L11,4 V16 L6,12 H2 Z M14,7 L20,13 M20,7 L14,13";

    private Grid? _quickMusicVinyl;
    private ImageBrush? _quickMusicCoverBrush;
    private Canvas? _quickMusicTitleViewport;
    private TextBlock? _quickMusicTitleText;
    private Button? _quickMusicPreviousButton;
    private Button? _quickMusicPlayPauseButton;
    private Path? _quickMusicPlayPauseIcon;
    private Button? _quickMusicNextButton;
    private Button? _quickMusicStopButton;
    private ToggleButton? _quickMusicShuffleButton;
    private TextBlock? _quickMusicElapsedText;
    private Slider? _quickMusicSeekSlider;
    private Border? _quickMusicSeekFrame;
    private TextBlock? _quickMusicDurationText;
    private ToggleButton? _quickMusicMuteButton;
    private Path? _quickMusicMuteIcon;
    private Slider? _quickMusicVolumeSlider;
    private Border? _quickMusicVolumeFrame;
    private TextBlock? _quickMusicVolumeText;
    private StackPanel? _quickMusicQueuePanel;
    private TextBlock? _quickMusicEmptyText;
    private Border? _quickMusicExternalVideoPanel;
    private Button? _quickMusicExternalVideoButton;
    private readonly List<Button> _quickMusicTrackButtons = [];
    private DispatcherTimer? _quickMusicProgressTimer;
    private CancellationTokenSource? _quickMusicArtworkRequest;
    private bool _quickMusicVinylMoving;
    private bool _quickMusicUpdatingProgress;
    private bool _quickMusicUpdatingState;
    private Slider? _quickMusicEditingSlider;
    private bool _quickMusicSubscribed;

    private Grid BuildQuickMusicPanel()
    {
        DisposeQuickMusicPanel();
        var root = new Grid { Tag = "quick-music-panel" };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var heading = QuickMenuHeading("QuickMusic");
        heading.Margin = new Thickness(0, 0, 0, 10);
        Grid.SetRow(heading, 0);
        root.Children.Add(heading);

        // Top row: spinning vinyl disc on the left, track title + transport buttons + seek bar on the right.
        var playerRow = new Grid();
        playerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        playerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var vinylBox = BuildQuickMusicVinyl();
        vinylBox.Margin = new Thickness(0, 0, 14, 0);
        Grid.SetColumn(vinylBox, 0);
        playerRow.Children.Add(vinylBox);

        var controlsStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _quickMusicTitleViewport = new Canvas
        {
            ClipToBounds = true,
            Height = 22,
            Margin = new Thickness(0, 0, 0, 8)
        };
        _quickMusicTitleText = new TextBlock
        {
            Text = _vm.Audio.CurrentTrackLabel,
            ToolTip = _vm.Audio.CurrentTrackLabel,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            RenderTransform = new TranslateTransform()
        };
        _quickMusicTitleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(_quickMusicTitleText, _vm.Audio.CurrentTrackLabel);
        _quickMusicTitleViewport.Children.Add(_quickMusicTitleText);
        _quickMusicTitleViewport.SizeChanged += (_, _) => UpdateQuickMusicTitle();
        controlsStack.Children.Add(_quickMusicTitleViewport);

        var transportGrid = new UniformGrid { Rows = 1, Margin = new Thickness(0, 0, 0, 10) };

        _quickMusicPreviousButton = CreateQuickMusicTransportButton(
            "quick-music-previous",
            "AudioPrevious",
            "M4,4 V16 M16,4 L6,10 L16,16 Z",
            () => _vm.Audio.Previous());
        transportGrid.Children.Add(_quickMusicPreviousButton);

        _quickMusicPlayPauseButton = CreateQuickMusicPlayPauseButton();
        transportGrid.Children.Add(_quickMusicPlayPauseButton);

        _quickMusicNextButton = CreateQuickMusicTransportButton(
            "quick-music-next",
            "AudioNext",
            "M16,4 V16 M4,4 L14,10 L4,16 Z",
            () => _vm.Audio.Next());
        transportGrid.Children.Add(_quickMusicNextButton);

        _quickMusicStopButton = CreateQuickMusicTransportButton(
            "quick-music-stop",
            "AudioStop",
            "M4,4 H16 V16 H4 Z",
            () => _vm.Audio.StopByUser());
        transportGrid.Children.Add(_quickMusicStopButton);

        _quickMusicShuffleButton = CreateQuickMusicShuffleButton();
        transportGrid.Children.Add(_quickMusicShuffleButton);

        controlsStack.Children.Add(transportGrid);

        // Seek bar
        var seekHost = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 6, 0, 0)
        };
        seekHost.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var seekGrid = new Grid { Height = 34 };
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        seekGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _quickMusicElapsedText = new TextBlock
        {
            Text = "0:00",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        _quickMusicElapsedText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetColumn(_quickMusicElapsedText, 0);
        seekGrid.Children.Add(_quickMusicElapsedText);

        _quickMusicSeekSlider = new Slider
        {
            Tag = "quick-music-seek",
            Minimum = 0,
            Maximum = 1,
            Height = 30,
            IsEnabled = false,
            SmallChange = 5,
            LargeChange = 15,
            IsMoveToPointEnabled = true
        };
        _quickMusicSeekSlider.SetResourceReference(FrameworkElement.StyleProperty, "AudioVolumeSlider");
        AutomationProperties.SetName(_quickMusicSeekSlider, LocalizationService.TranslateKey("AudioPlaybackPosition"));
        _quickMusicSeekSlider.ValueChanged += QuickMusicSeek_ValueChanged;
        _quickMusicSeekSlider.GotKeyboardFocus += (_, _) => UpdateQuickMusicSliderFrame(_quickMusicSeekFrame, _quickMusicSeekSlider);
        _quickMusicSeekSlider.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_quickMusicEditingSlider, _quickMusicSeekSlider))
                SetQuickMusicEditingSlider(null);
            UpdateQuickMusicSliderFrame(_quickMusicSeekFrame, _quickMusicSeekSlider);
        };
        _quickMusicSeekFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(6, 0, 6, 0),
            Child = _quickMusicSeekSlider
        };
        Grid.SetColumn(_quickMusicSeekFrame, 1);
        seekGrid.Children.Add(_quickMusicSeekFrame);

        _quickMusicDurationText = new TextBlock
        {
            Text = "--:--",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        _quickMusicDurationText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetColumn(_quickMusicDurationText, 2);
        seekGrid.Children.Add(_quickMusicDurationText);

        seekHost.Child = seekGrid;
        controlsStack.Children.Add(seekHost);

        Grid.SetColumn(controlsStack, 1);
        playerRow.Children.Add(controlsStack);
        Grid.SetRow(playerRow, 1);
        root.Children.Add(playerRow);

        // Music volume + mute row (controller, keyboard, and mouse accessible).
        var volumeRow = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        volumeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _quickMusicMuteButton = CreateQuickMusicMuteButton();
        Grid.SetColumn(_quickMusicMuteButton, 0);
        volumeRow.Children.Add(_quickMusicMuteButton);

        _quickMusicVolumeSlider = new Slider
        {
            Tag = "quick-music-volume",
            Minimum = 0,
            Maximum = 100,
            Value = _vm.Audio.MusicVolume,
            Height = 32,
            SmallChange = 2,
            LargeChange = 10,
            IsMoveToPointEnabled = true
        };
        _quickMusicVolumeSlider.SetResourceReference(FrameworkElement.StyleProperty, "AudioVolumeSlider");
        AutomationProperties.SetName(_quickMusicVolumeSlider, LocalizationService.TranslateKey("AudioVolume"));
        _quickMusicVolumeSlider.ValueChanged += QuickMusicVolume_ValueChanged;
        _quickMusicVolumeSlider.GotKeyboardFocus += (_, _) => UpdateQuickMusicSliderFrame(_quickMusicVolumeFrame, _quickMusicVolumeSlider);
        _quickMusicVolumeSlider.LostKeyboardFocus += (_, _) =>
        {
            if (ReferenceEquals(_quickMusicEditingSlider, _quickMusicVolumeSlider))
                SetQuickMusicEditingSlider(null);
            UpdateQuickMusicSliderFrame(_quickMusicVolumeFrame, _quickMusicVolumeSlider);
        };
        _quickMusicVolumeFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(10, 0, 10, 0),
            Child = _quickMusicVolumeSlider
        };
        Grid.SetColumn(_quickMusicVolumeFrame, 1);
        volumeRow.Children.Add(_quickMusicVolumeFrame);

        _quickMusicVolumeText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            MinWidth = 38,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_quickMusicVolumeText, 2);
        volumeRow.Children.Add(_quickMusicVolumeText);

        Grid.SetRow(volumeRow, 2);
        root.Children.Add(volumeRow);

        // Queue / track selector list
        var queueHost = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 10, 0, 0),
            MinHeight = 132,
            MaxHeight = 204
        };
        queueHost.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        queueHost.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var queueGrid = new Grid();
        _quickMusicQueuePanel = new StackPanel
        {
            Tag = "quick-music-queue",
            Orientation = Orientation.Vertical
        };
        AutomationProperties.SetName(_quickMusicQueuePanel, LocalizationService.TranslateKey("AudioPlaybackQueue"));
        var queueScroll = new ScrollViewer
        {
            Content = _quickMusicQueuePanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        queueGrid.Children.Add(queueScroll);

        _quickMusicEmptyText = new TextBlock
        {
            Text = LocalizationService.TranslateKey("AudioNoTracks"),
            FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(12),
            IsHitTestVisible = false
        };
        _quickMusicEmptyText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        queueGrid.Children.Add(_quickMusicEmptyText);

        queueHost.Child = queueGrid;
        Grid.SetRow(queueHost, 3);
        root.Children.Add(queueHost);

        // External YouTube trailer finish control (matches Desktop AudioExternalVideoPanel).
        _quickMusicExternalVideoPanel = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 10, 0, 0),
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = _vm.YouTubeTrailers.IsExternalPlaybackActive ? Visibility.Visible : Visibility.Collapsed
        };
        _quickMusicExternalVideoPanel.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _quickMusicExternalVideoButton = CreateQuickMusicTransportButton(
            "quick-music-external-video-finish",
            "YouTubeTrailerFinished",
            "M2,4 H22 V20 H2 Z M7,12 L10,15 L17,8",
            () => _vm.YouTubeTrailers.FinishExternalPlayback());
        _quickMusicExternalVideoButton.HorizontalAlignment = HorizontalAlignment.Center;
        _quickMusicExternalVideoButton.Width = 54;
        _quickMusicExternalVideoButton.Margin = new Thickness(0);
        AutomationProperties.SetHelpText(_quickMusicExternalVideoButton, _vm.YouTubeTrailers.Status);
        _quickMusicExternalVideoPanel.Child = _quickMusicExternalVideoButton;
        Grid.SetRow(_quickMusicExternalVideoPanel, 4);
        root.Children.Add(_quickMusicExternalVideoPanel);

        // Wire live updates and initial UI state.
        _vm.Audio.PropertyChanged += QuickMusicAudio_PropertyChanged;
        _vm.YouTubeTrailers.PropertyChanged += QuickMusicYouTube_PropertyChanged;
        SystemParameters.StaticPropertyChanged += QuickMusicMotion_Changed;
        _quickMusicSubscribed = true;

        SyncQuickMusicControls();
        RebuildQuickMusicQueue();
        StartQuickMusicProgress();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_quickMenuPanel != QuickMenuPanel.Music) return;
            UpdateQuickMusicVinylAnimation();
            UpdateQuickMusicTitle();
            RefreshQuickMusicArtwork();
            ScrollToCurrentQuickMusicTrack();
        }));
        return root;
    }

    private Viewbox BuildQuickMusicVinyl()
    {
        var vinyl = new Grid
        {
            Tag = "quick-music-vinyl",
            Width = 120,
            Height = 120,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform()
        };
        _quickMusicVinyl = vinyl;

        var outer = new Ellipse { StrokeThickness = 2 };
        outer.SetResourceReference(Shape.FillProperty, "CanvasBrush");
        outer.SetResourceReference(Shape.StrokeProperty, "LineBrush");
        vinyl.Children.Add(outer);

        foreach (var inset in new[] { 7d, 13d, 19d })
        {
            var groove = new Ellipse { Margin = new Thickness(inset), StrokeThickness = 1 };
            groove.SetResourceReference(Shape.StrokeProperty, "LineBrush");
            vinyl.Children.Add(groove);
        }

        var highlight = new Path
        {
            Data = Geometry.Parse("M15,63 A45,45 0 0 1 47,17 M105,56 A45,45 0 0 1 73,103"),
            Opacity = 0.55,
            StrokeThickness = 2
        };
        highlight.SetResourceReference(Shape.StrokeProperty, "MutedBrush");
        vinyl.Children.Add(highlight);

        var centerBase = new Ellipse { Width = 54, Height = 54 };
        centerBase.SetResourceReference(Shape.FillProperty, "RaisedBrush");
        vinyl.Children.Add(centerBase);

        var noteIcon = new Path
        {
            Data = Geometry.Parse("M8,17 V5 L20,2 V14 M8,17 C8,19 4,21 2,20 C0,18 5,15 8,17 M20,14 C20,16 16,18 14,17 C12,15 17,12 20,14"),
            Width = 19,
            Height = 19,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7
        };
        noteIcon.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        vinyl.Children.Add(noteIcon);

        _quickMusicCoverBrush = new ImageBrush
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        };
        vinyl.Children.Add(new Ellipse { Width = 53, Height = 53, Fill = _quickMusicCoverBrush });

        var centerRing = new Ellipse { Width = 54, Height = 54, StrokeThickness = 1.2, IsHitTestVisible = false };
        centerRing.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        vinyl.Children.Add(centerRing);

        return new Viewbox { Width = 120, Height = 120, Child = vinyl };
    }

    private Button CreateQuickMusicTransportButton(string tag, string resourceKey, string geometryData, Action action)
    {
        var label = LocalizationService.TranslateKey(resourceKey);
        var button = RawButton(label, action);
        button.Tag = tag;
        button.Height = 38;
        button.MinHeight = 38;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 4, 0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        button.FocusVisualStyle = null;
        AttachQuickMusicFocusHighlight(button);
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);

        var icon = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
            Data = Geometry.Parse(geometryData)
        };
        icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        button.Content = icon;
        return button;
    }

    private Button CreateQuickMusicPlayPauseButton()
    {
        var button = RawButton(_vm.Audio.PlayPauseLabel, () => _vm.Audio.PlayPause());
        button.Tag = "quick-music-play-pause";
        button.Height = 38;
        button.MinHeight = 38;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(0, 0, 4, 0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.SetResourceReference(FrameworkElement.StyleProperty, "PrimaryButton");
        button.FocusVisualStyle = null;
        AttachQuickMusicFocusHighlight(button);

        _quickMusicPlayPauseIcon = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _quickMusicPlayPauseIcon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = button });
        _quickMusicPlayPauseIcon.SetBinding(Shape.FillProperty, new Binding(nameof(Foreground)) { Source = button });
        button.Content = _quickMusicPlayPauseIcon;
        return button;
    }

    private ToggleButton CreateQuickMusicShuffleButton()
    {
        var label = LocalizationService.TranslateKey("AudioShuffle");
        var toggle = new ToggleButton
        {
            Tag = "quick-music-shuffle",
            Height = 38,
            MinHeight = 38,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            ToolTip = label
        };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMusicToggleButton");
        AttachQuickMusicFocusHighlight(toggle);
        AutomationProperties.SetName(toggle, label);
        var icon = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false,
            Data = Geometry.Parse("M2,5 H5 C10,5 10,15 15,15 H19 M16,12 L19,15 L16,18 M2,15 H5 C10,15 10,5 15,5 H19 M16,2 L19,5 L16,8")
        };
        icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = toggle });
        toggle.Content = icon;
        toggle.Click += (_, _) =>
        {
            if (_quickMusicUpdatingState) return;
            _vm.Audio.ShuffleEnabled = toggle.IsChecked == true;
        };
        return toggle;
    }

    private ToggleButton CreateQuickMusicMuteButton()
    {
        var label = LocalizationService.TranslateKey("AudioMuted");
        var toggle = new ToggleButton
        {
            Tag = "quick-music-mute",
            Width = 40,
            Height = 34,
            MinHeight = 34,
            Padding = new Thickness(0),
            ToolTip = label
        };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMusicToggleButton");
        AttachQuickMusicFocusHighlight(toggle);
        AutomationProperties.SetName(toggle, label);
        _quickMusicMuteIcon = new Path
        {
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        _quickMusicMuteIcon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = toggle });
        toggle.Content = _quickMusicMuteIcon;
        toggle.Click += (_, _) =>
        {
            if (_quickMusicUpdatingState) return;
            _vm.Audio.IsMuted = toggle.IsChecked == true;
        };
        return toggle;
    }

    private void SyncQuickMusicControls()
    {
        _quickMusicUpdatingState = true;
        try
        {
            if (_quickMusicTitleText is not null)
            {
                _quickMusicTitleText.Text = _vm.Audio.CurrentTrackLabel;
                _quickMusicTitleText.ToolTip = _vm.Audio.CurrentTrackLabel;
                AutomationProperties.SetName(_quickMusicTitleText, _vm.Audio.CurrentTrackLabel);
            }
            if (_quickMusicPlayPauseButton is not null)
            {
                _quickMusicPlayPauseButton.ToolTip = _vm.Audio.PlayPauseLabel;
                AutomationProperties.SetName(_quickMusicPlayPauseButton, _vm.Audio.PlayPauseLabel);
                AutomationProperties.SetHelpText(_quickMusicPlayPauseButton, _vm.Audio.CurrentTrackLabel);
                AutomationProperties.SetItemStatus(_quickMusicPlayPauseButton, _vm.Audio.MusicStatus);
            }
            if (_quickMusicPlayPauseIcon is not null)
                _quickMusicPlayPauseIcon.Data = Geometry.Parse(_vm.Audio.IsPlaying ? QuickMusicPauseGeometry : QuickMusicPlayGeometry);
            if (_quickMusicShuffleButton is not null)
            {
                _quickMusicShuffleButton.IsChecked = _vm.Audio.ShuffleEnabled;
                _quickMusicShuffleButton.IsEnabled = _vm.Audio.CanShuffle;
            }
            if (_quickMusicMuteButton is not null)
                _quickMusicMuteButton.IsChecked = _vm.Audio.IsMuted;
            if (_quickMusicMuteIcon is not null)
                _quickMusicMuteIcon.Data = Geometry.Parse(_vm.Audio.IsMuted ? QuickMusicMutedGeometry : QuickMusicSpeakerGeometry);
            if (_quickMusicVolumeSlider is not null && Math.Abs(_quickMusicVolumeSlider.Value - _vm.Audio.MusicVolume) >= 0.05)
                _quickMusicVolumeSlider.Value = _vm.Audio.MusicVolume;
            UpdateQuickMusicVolumeLabel(_vm.Audio.MusicVolume);
        }
        finally { _quickMusicUpdatingState = false; }
    }

    private void UpdateQuickMusicVolumeLabel(double value)
    {
        if (_quickMusicVolumeText is null) return;
        _quickMusicVolumeText.Text = $"{Math.Round(value):0}%";
        _quickMusicVolumeText.SetResourceReference(TextBlock.ForegroundProperty, _vm.Audio.IsMuted ? "MutedBrush" : "TextBrush");
    }

    private void RebuildQuickMusicQueue()
    {
        if (_quickMusicQueuePanel is null) return;
        var focusedPath = (System.Windows.Input.Keyboard.FocusedElement as Button)?.DataContext is LocalMusicTrack focusedTrack
            ? focusedTrack.Path
            : null;
        _quickMusicQueuePanel.Children.Clear();
        _quickMusicTrackButtons.Clear();

        var queue = _vm.Audio.ActiveQueue;
        if (_quickMusicEmptyText is not null)
            _quickMusicEmptyText.Visibility = queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        Button? restoreFocus = null;
        foreach (var track in queue)
        {
            var item = track;
            var button = RawButton(item.Title, () => _vm.Audio.PlayQueueTrack(item));
            button.Tag = "quick-music-track";
            button.DataContext = item;
            button.MinHeight = 36;
            button.Margin = new Thickness(0);
            button.Padding = new Thickness(10, 7, 10, 7);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleNavigationButton");
            button.FocusVisualStyle = null;
            AttachQuickMusicFocusHighlight(button);
            button.ToolTip = item.Title;
            AutomationProperties.SetName(button, item.Title);

            var rowBorder = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 0, 0, 5)
            };
            rowBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            var title = new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ApplyQuickMusicTrackHighlight(title, item);
            rowBorder.Child = title;
            button.Content = rowBorder;

            _quickMusicQueuePanel.Children.Add(button);
            _quickMusicTrackButtons.Add(button);

            if (focusedPath is not null && string.Equals(focusedPath, item.Path, StringComparison.OrdinalIgnoreCase))
                restoreFocus = button;
        }
        restoreFocus?.Focus();
        ScrollToCurrentQuickMusicTrack();
    }

    private void UpdateQuickMusicTrackHighlights()
    {
        foreach (var button in _quickMusicTrackButtons)
        {
            if (button.DataContext is LocalMusicTrack track
                && button.Content is Border { Child: TextBlock title })
                ApplyQuickMusicTrackHighlight(title, track);
        }
    }

    private void ApplyQuickMusicTrackHighlight(TextBlock title, LocalMusicTrack track)
    {
        var isCurrent = _vm.Audio.CurrentTrack is { } current
            && string.Equals(current.Path, track.Path, StringComparison.OrdinalIgnoreCase);
        title.SetResourceReference(TextBlock.ForegroundProperty, isCurrent ? "AccentBrush" : "TextBrush");
        title.FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ScrollToCurrentQuickMusicTrack()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_quickMenuPanel != QuickMenuPanel.Music || _vm.Audio.CurrentTrack is not { } current) return;
            var button = _quickMusicTrackButtons.FirstOrDefault(item =>
                item.DataContext is LocalMusicTrack track
                && string.Equals(track.Path, current.Path, StringComparison.OrdinalIgnoreCase));
            button?.BringIntoView();
        }));
    }

    private void StartQuickMusicProgress()
    {
        _quickMusicProgressTimer ??= new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _quickMusicProgressTimer.Tick -= QuickMusicProgress_Tick;
        _quickMusicProgressTimer.Tick += QuickMusicProgress_Tick;
        UpdateQuickMusicProgress();
        _quickMusicProgressTimer.Start();
    }

    private void QuickMusicProgress_Tick(object? sender, EventArgs e) => UpdateQuickMusicProgress();

    private void UpdateQuickMusicProgress()
    {
        if (_quickMusicSeekSlider is null || _quickMusicElapsedText is null || _quickMusicDurationText is null) return;
        if (_quickMusicSeekSlider.IsMouseCaptureWithin) return;
        var (position, duration) = _vm.Audio.GetPlaybackProgress();
        _quickMusicUpdatingProgress = true;
        try
        {
            var canSeek = duration > TimeSpan.Zero;
            _quickMusicSeekSlider.IsEnabled = canSeek;
            if (!canSeek && ReferenceEquals(_quickMusicEditingSlider, _quickMusicSeekSlider))
                SetQuickMusicEditingSlider(null);
            _quickMusicSeekSlider.Maximum = canSeek ? duration.TotalSeconds : 1;
            _quickMusicSeekSlider.Value = canSeek ? Math.Clamp(position.TotalSeconds, 0, duration.TotalSeconds) : 0;
            _quickMusicElapsedText.Text = FormatQuickMusicTime(TimeSpan.FromSeconds(_quickMusicSeekSlider.Value));
            _quickMusicDurationText.Text = canSeek ? FormatQuickMusicTime(duration) : "--:--";
        }
        finally { _quickMusicUpdatingProgress = false; }
    }

    private void QuickMusicSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_quickMusicUpdatingProgress || _quickMusicSeekSlider is not { IsEnabled: true }) return;
        var position = TimeSpan.FromSeconds(e.NewValue);
        _vm.Audio.Seek(position);
        if (_quickMusicElapsedText is not null)
            _quickMusicElapsedText.Text = FormatQuickMusicTime(position);
    }

    private void QuickMusicVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateQuickMusicVolumeLabel(e.NewValue);
        if (_quickMusicUpdatingState) return;
        _vm.Audio.MusicVolume = e.NewValue;
    }

    private static string FormatQuickMusicTime(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{time.Minutes}:{time.Seconds:00}";

    private void QuickMusicAudio_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_quickMenuPanel != QuickMenuPanel.Music) return;
        SyncQuickMusicControls();
        switch (e.PropertyName)
        {
            case nameof(AudioPlaybackCoordinator.IsPlaying):
                UpdateQuickMusicVinylAnimation();
                UpdateQuickMusicProgress();
                break;
            case nameof(AudioPlaybackCoordinator.CurrentTrack):
                UpdateQuickMusicTrackHighlights();
                ScrollToCurrentQuickMusicTrack();
                RefreshQuickMusicArtwork();
                UpdateQuickMusicProgress();
                break;
            case nameof(AudioPlaybackCoordinator.OnlineArtworkEnabled):
                RefreshQuickMusicArtwork();
                break;
            case nameof(AudioPlaybackCoordinator.CurrentTrackLabel):
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(UpdateQuickMusicTitle));
                break;
            case nameof(AudioPlaybackCoordinator.ActiveQueue):
                RebuildQuickMusicQueue();
                break;
        }
    }

    private void QuickMusicYouTube_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_quickMenuPanel != QuickMenuPanel.Music || _quickMusicExternalVideoPanel is null) return;
        if (e.PropertyName is nameof(_vm.YouTubeTrailers.IsExternalPlaybackActive)
            or nameof(_vm.YouTubeTrailers.Status))
        {
            _quickMusicExternalVideoPanel.Visibility = _vm.YouTubeTrailers.IsExternalPlaybackActive
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (_quickMusicExternalVideoButton is not null)
                AutomationProperties.SetHelpText(_quickMusicExternalVideoButton, _vm.YouTubeTrailers.Status);
        }
    }

    private void QuickMusicMotion_Changed(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SystemParameters.ClientAreaAnimation) or nameof(SystemParameters.HighContrast))) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_quickMenuPanel != QuickMenuPanel.Music) return;
            UpdateQuickMusicVinylAnimation();
            UpdateQuickMusicTitle();
        }));
    }

    private void UpdateQuickMusicVinylAnimation()
    {
        if (_quickMusicVinyl?.RenderTransform is not RotateTransform rotation) return;
        var moveVinyl = _quickMenuPanel == QuickMenuPanel.Music && _vm.Audio.IsPlaying && MotionEnabled;
        if (_quickMusicVinylMoving == moveVinyl) return;
        _quickMusicVinylMoving = moveVinyl;
        var angle = rotation.Angle % 360;
        rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        rotation.Angle = MotionEnabled ? angle : 0;
        if (moveVinyl)
        {
            rotation.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(angle, angle + 360, TimeSpan.FromSeconds(6)) { RepeatBehavior = RepeatBehavior.Forever });
        }
    }

    private void UpdateQuickMusicTitle()
    {
        if (_quickMusicTitleText is not { } title || _quickMusicTitleViewport is not { } viewport) return;
        if (title.RenderTransform is not TranslateTransform transform) return;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        var width = viewport.ActualWidth;
        var motion = _quickMenuPanel == QuickMenuPanel.Music && MotionEnabled;
        title.Width = width > 0 ? width : double.NaN;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        if (!motion || width <= 0 || string.IsNullOrEmpty(title.Text)) return;
        var formatted = new FormattedText(title.Text, CultureInfo.CurrentUICulture, title.FlowDirection,
            new Typeface(title.FontFamily, title.FontStyle, title.FontWeight, title.FontStretch),
            title.FontSize, Brushes.Transparent, VisualTreeHelper.GetDpi(title).PixelsPerDip);
        var fullWidth = Math.Ceiling(formatted.Width) + 2;
        var overflow = fullWidth - width;
        if (overflow <= 2) return;

        title.Width = fullWidth;
        title.TextTrimming = TextTrimming.None;
        var start = TimeSpan.FromSeconds(1);
        var end = start + TimeSpan.FromSeconds(overflow / 26);
        var hold = end + TimeSpan.FromSeconds(1);
        var scroll = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, Duration = hold };
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(start)));
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(end)));
        scroll.KeyFrames.Add(new LinearDoubleKeyFrame(-overflow, KeyTime.FromTimeSpan(hold)));
        transform.BeginAnimation(TranslateTransform.XProperty, scroll);
    }

    private void CancelQuickMusicArtwork()
    {
        try { _quickMusicArtworkRequest?.Cancel(); } catch (ObjectDisposedException) { }
        _quickMusicArtworkRequest = null;
        if (_quickMusicCoverBrush is not null) _quickMusicCoverBrush.ImageSource = null;
    }

    private async void RefreshQuickMusicArtwork()
    {
        CancelQuickMusicArtwork();
        if (_quickMenuPanel != QuickMenuPanel.Music || _vm.Audio.CurrentTrack is not { IsAmbient: false } track) return;
        var online = _vm.Audio.OnlineArtworkEnabled;
        using var request = new CancellationTokenSource();
        _quickMusicArtworkRequest = request;
        try
        {
            var image = await Task.Run(() => MusicArtworkService.LoadAsync(track, online, request.Token), request.Token);
            if (ReferenceEquals(request, _quickMusicArtworkRequest)
                && _quickMenuPanel == QuickMenuPanel.Music
                && _quickMusicCoverBrush is not null)
                _quickMusicCoverBrush.ImageSource = image;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("ConsoleAudioArtwork", "Failed to load quick music artwork", error);
        }
        finally
        {
            if (ReferenceEquals(request, _quickMusicArtworkRequest)) _quickMusicArtworkRequest = null;
        }
    }

    private static void AttachQuickMusicFocusHighlight(Control control)
    {
        control.GotKeyboardFocus += (_, _) =>
        {
            control.BorderThickness = new Thickness(2);
            control.SetResourceReference(Control.BorderBrushProperty, "TextBrush");
        };
        control.LostKeyboardFocus += (_, _) =>
        {
            control.ClearValue(Control.BorderThicknessProperty);
            control.ClearValue(Control.BorderBrushProperty);
        };
    }

    private void UpdateQuickMusicSliderFrame(Border? frame, Slider? slider)
    {
        if (frame is null || slider is null) return;
        if (ReferenceEquals(_quickMusicEditingSlider, slider))
        {
            frame.BorderThickness = new Thickness(2);
            frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        }
        else if (slider.IsKeyboardFocused)
        {
            frame.BorderThickness = new Thickness(2);
            frame.SetResourceReference(Border.BorderBrushProperty, "TextBrush");
        }
        else
        {
            frame.BorderThickness = new Thickness(1);
            frame.ClearValue(Border.BorderBrushProperty);
        }
    }

    private void SetQuickMusicEditingSlider(Slider? slider)
    {
        _quickMusicEditingSlider = slider;
        UpdateQuickMusicSliderFrame(_quickMusicSeekFrame, _quickMusicSeekSlider);
        UpdateQuickMusicSliderFrame(_quickMusicVolumeFrame, _quickMusicVolumeSlider);
    }

    private bool HandleQuickMusicDirectionalInput(ControllerAction action, FrameworkElement? focused)
    {
        if (_quickMenuPanel != QuickMenuPanel.Music) return false;

        // If focus is still on the rail (e.g. the Music button) while the Music panel is open,
        // pressing Left/Up/Down moves focus straight into the panel instead of closing it.
        if (_quickMenuPopup is not null && (focused is null || !IsInside(focused, _quickMenuPopup)))
        {
            if (action is ControllerAction.Left or ControllerAction.Up or ControllerAction.Down)
            {
                var rows = GetQuickMusicVerticalRows();
                var target = _quickMusicPlayPauseButton is { IsVisible: true, IsEnabled: true, Focusable: true } play
                    ? (Control)play
                    : rows.FirstOrDefault()?.FirstOrDefault();
                if (target is not null)
                {
                    target.Focus();
                    return true;
                }
            }
            return false;
        }

        // Slider edit mode: Confirm exits edit mode; Left/Right adjusts value; Up/Down exits and navigates.
        if (focused is Slider activeSlider
            && (ReferenceEquals(activeSlider, _quickMusicSeekSlider) || ReferenceEquals(activeSlider, _quickMusicVolumeSlider)))
        {
            if (action == ControllerAction.Confirm)
            {
                SetQuickMusicEditingSlider(ReferenceEquals(_quickMusicEditingSlider, activeSlider) ? null : activeSlider);
                return true;
            }
            if (action is ControllerAction.Left or ControllerAction.Right)
            {
                if (ReferenceEquals(_quickMusicEditingSlider, activeSlider))
                {
                    activeSlider.SetCurrentValue(RangeBase.ValueProperty,
                        Math.Clamp(activeSlider.Value + (action == ControllerAction.Right ? 1 : -1) * activeSlider.SmallChange,
                            activeSlider.Minimum, activeSlider.Maximum));
                    return true;
                }
                if (ReferenceEquals(activeSlider, _quickMusicVolumeSlider) && action == ControllerAction.Left)
                {
                    _quickMusicMuteButton?.Focus();
                    return true;
                }
                if (action == ControllerAction.Right)
                {
                    BackQuickMenu();
                    return true;
                }
                return true;
            }
            if (action is ControllerAction.Up or ControllerAction.Down)
                SetQuickMusicEditingSlider(null);
        }

        // Toggle buttons (Shuffle / Mute): Confirm toggles reliably via gamepad or keyboard Enter/Space.
        if (focused is ToggleButton toggle
            && (ReferenceEquals(toggle, _quickMusicShuffleButton) || ReferenceEquals(toggle, _quickMusicMuteButton)))
        {
            if (action == ControllerAction.Confirm)
            {
                if (toggle.IsEnabled)
                {
                    toggle.IsChecked = !(toggle.IsChecked == true);
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                return true;
            }
        }

        // Transport row horizontal navigation.
        var transport = GetQuickMusicTransportControls();
        var transportIndex = transport.FindIndex(control => ReferenceEquals(control, focused));
        if (transportIndex >= 0 && action is ControllerAction.Left or ControllerAction.Right)
        {
            if (action == ControllerAction.Left)
            {
                if (transportIndex > 0) transport[transportIndex - 1].Focus();
            }
            else if (transportIndex + 1 < transport.Count)
            {
                transport[transportIndex + 1].Focus();
            }
            else
            {
                BackQuickMenu();
            }
            return true;
        }

        // Volume row horizontal navigation (Mute <-> Volume slider).
        if (ReferenceEquals(focused, _quickMusicMuteButton) && action is ControllerAction.Left or ControllerAction.Right)
        {
            if (action == ControllerAction.Right && _quickMusicVolumeSlider is { IsEnabled: true } slider)
                slider.Focus();
            return true;
        }

        // Vertical row navigation across the Music panel.
        if (action is ControllerAction.Up or ControllerAction.Down)
        {
            var rows = GetQuickMusicVerticalRows();
            if (rows.Count == 0) return true;
            var currentRow = rows.FindIndex(row => row.Any(control => ReferenceEquals(control, focused)));
            if (currentRow < 0)
            {
                rows[0][0].Focus();
                return true;
            }
            var nextRow = rows[(currentRow + (action == ControllerAction.Down ? 1 : rows.Count - 1)) % rows.Count];
            var target = nextRow.FirstOrDefault(control => ReferenceEquals(control, _quickMusicPlayPauseButton))
                ?? nextRow.FirstOrDefault(control => ReferenceEquals(control, _quickMusicVolumeSlider))
                ?? nextRow[0];
            if (target.Focus()) target.BringIntoView();
            return true;
        }

        // Track buttons: Right returns to the rail, Left stays put.
        if (focused is Button trackButton && _quickMusicTrackButtons.Contains(trackButton)
            && action is ControllerAction.Left or ControllerAction.Right)
        {
            if (action == ControllerAction.Right) BackQuickMenu();
            return true;
        }

        return false;
    }

    private List<Control> GetQuickMusicTransportControls()
    {
        var list = new List<Control>(5);
        AddIfFocusable(_quickMusicPreviousButton);
        AddIfFocusable(_quickMusicPlayPauseButton);
        AddIfFocusable(_quickMusicNextButton);
        AddIfFocusable(_quickMusicStopButton);
        AddIfFocusable(_quickMusicShuffleButton);
        return list;

        void AddIfFocusable(Control? control)
        {
            if (control is { IsVisible: true, IsEnabled: true, Focusable: true }) list.Add(control);
        }
    }

    private List<List<Control>> GetQuickMusicVerticalRows()
    {
        var rows = new List<List<Control>>();
        var transport = GetQuickMusicTransportControls();
        if (transport.Count > 0) rows.Add(transport);
        if (_quickMusicSeekSlider is { IsVisible: true, IsEnabled: true, Focusable: true })
            rows.Add([_quickMusicSeekSlider]);

        var volumeRow = new List<Control>(2);
        if (_quickMusicMuteButton is { IsVisible: true, IsEnabled: true, Focusable: true }) volumeRow.Add(_quickMusicMuteButton);
        if (_quickMusicVolumeSlider is { IsVisible: true, IsEnabled: true, Focusable: true }) volumeRow.Add(_quickMusicVolumeSlider);
        if (volumeRow.Count > 0) rows.Add(volumeRow);

        foreach (var trackButton in _quickMusicTrackButtons)
        {
            if (trackButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                rows.Add([trackButton]);
        }
        if (_quickMusicExternalVideoPanel is { Visibility: Visibility.Visible }
            && _quickMusicExternalVideoButton is { IsVisible: true, IsEnabled: true, Focusable: true })
            rows.Add([_quickMusicExternalVideoButton]);
        return rows;
    }

    private bool HandleQuickMusicPreviewKeyDown(KeyEventArgs e)
    {
        if (_modal?.Tag is not "console-quick-menu" || _quickMenuPanel != QuickMenuPanel.Music || _quickMenuPopup is null) return false;
        if (System.Windows.Input.Keyboard.FocusedElement is not Control focused) return false;
        var insidePopup = IsInside(focused, _quickMenuPopup);
        if (!insidePopup && !(ReferenceEquals(focused, _quickMenuMusicButton) && e.Key is Key.Left or Key.Up or Key.Down))
            return false;

        var isSlider = focused is Slider;
        var isToggle = focused is ToggleButton;
        if (e.Key is Key.Up or Key.Down or Key.Left or Key.Right
            || (insidePopup && (isSlider || isToggle) && e.Key is Key.Return or Key.Space))
        {
            Input(e.Key switch
            {
                Key.Up => ControllerAction.Up,
                Key.Down => ControllerAction.Down,
                Key.Left => ControllerAction.Left,
                Key.Right => ControllerAction.Right,
                _ => ControllerAction.Confirm
            });
            e.Handled = true;
            return true;
        }
        return false;
    }

    private void DisposeQuickMusicPanel()
    {
        SetQuickMusicEditingSlider(null);
        _quickMusicProgressTimer?.Stop();
        _quickMusicProgressTimer = null;
        CancelQuickMusicArtwork();
        if (_quickMusicVinyl?.RenderTransform is RotateTransform rotation)
            rotation.BeginAnimation(RotateTransform.AngleProperty, null);
        if (_quickMusicTitleText?.RenderTransform is TranslateTransform translation)
            translation.BeginAnimation(TranslateTransform.XProperty, null);
        _quickMusicVinylMoving = false;
        if (_quickMusicSubscribed)
        {
            _vm.Audio.PropertyChanged -= QuickMusicAudio_PropertyChanged;
            _vm.YouTubeTrailers.PropertyChanged -= QuickMusicYouTube_PropertyChanged;
            SystemParameters.StaticPropertyChanged -= QuickMusicMotion_Changed;
            _quickMusicSubscribed = false;
        }
        _quickMusicTrackButtons.Clear();
        _quickMusicVinyl = null;
        _quickMusicCoverBrush = null;
        _quickMusicTitleViewport = null;
        _quickMusicTitleText = null;
        _quickMusicPreviousButton = null;
        _quickMusicPlayPauseButton = null;
        _quickMusicPlayPauseIcon = null;
        _quickMusicNextButton = null;
        _quickMusicStopButton = null;
        _quickMusicShuffleButton = null;
        _quickMusicElapsedText = null;
        _quickMusicSeekSlider = null;
        _quickMusicSeekFrame = null;
        _quickMusicDurationText = null;
        _quickMusicMuteButton = null;
        _quickMusicMuteIcon = null;
        _quickMusicVolumeSlider = null;
        _quickMusicVolumeFrame = null;
        _quickMusicVolumeText = null;
        _quickMusicQueuePanel = null;
        _quickMusicEmptyText = null;
        _quickMusicExternalVideoPanel = null;
        _quickMusicExternalVideoButton = null;
    }
}
