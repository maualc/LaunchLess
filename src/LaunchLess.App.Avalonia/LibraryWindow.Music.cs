using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly ConsoleAmbientMusic _ambientMusic = new();
    private ConsoleMusicSettings? _musicSettings;
    private bool _launchingGame;
    private bool _desktopMusicEnabled;
    private bool _gameHasActiveAudio;

    // Local music player (Windows-parity Music Popover: spinning vinyl, transport, seek, volume, track list & title cleaner)
    private CoreLocalMusicLibraryService? _desktopMusicLibrary;
    private LocalMusicPlayerService? _desktopLocalMusicPlayer;
    private bool _musicPopoverBuilt;
    private bool _musicPopoverUpdatingUi;
    private RotateTransform? _vinylRotate;
    private Ellipse? _vinylArtCircle;
    private TextBlock? _vinylFallbackGlyph;
    private TextBlock? _popoverTrackTitle;
    private TextBlock? _popoverErrorText;
    private Button? _popoverPlayPauseBtn;
    private Button? _popoverShuffleBtn;
    private Button? _popoverVolumeBtn;
    private Border? _popoverVolumePanel;
    private Slider? _popoverVolumeSlider;
    private Slider? _popoverSeekSlider;
    private TextBlock? _popoverElapsedText;
    private TextBlock? _popoverDurationText;
    private StackPanel? _popoverTracksHost;
    private Border? _popoverRenamePanel;
    private TextBox? _popoverRenameBox;
    private CoreMusicTrack? _popoverEditingTrack;
    private Bitmap? _popoverArtworkBitmap;
    private string? _popoverArtworkPath;
    private DispatcherTimer? _vinylSpinTimer;

    private async Task LoadConsoleMusicAsync()
    {
        if (_session is not { } session) return;
        var preferences = await session.Store.GetAllPreferencesAsync(_closing.Token);
        if (!_closed)
        {
            _desktopMusicEnabled = string.Equals(preferences.GetValueOrDefault("audio.desktop.enabled"), "true", StringComparison.OrdinalIgnoreCase);
            SetConsoleMusic(ConsoleMusicSettings.FromPreferences(preferences));
            UpdateDesktopMusicBarUi();
            _ = InitializeDesktopLocalMusicAsync(session);
        }
    }

    private async Task InitializeDesktopLocalMusicAsync(LinuxLibrarySession session)
    {
        if (_closed || _desktopLocalMusicPlayer is not null) return;
        try
        {
            var cacheDir = XdgPlatformPaths.Resolve().CacheDirectory;
            var library = new CoreLocalMusicLibraryService(session.Store, new CoreMusicArtworkService(cacheDir));
            await library.LoadAsync(_closing.Token).ConfigureAwait(false);
            library.EnsureDefaultMusicFolder();
            var tracks = await library.ScanLibraryAsync(_closing.Token).ConfigureAwait(false);
            if (_closed) return;

            var player = new LocalMusicPlayerService(library);
            if (tracks.Count > 0)
                player.SetQueue(tracks, autoPlay: false);

            _desktopMusicLibrary = library;
            _desktopLocalMusicPlayer = player;

            player.TrackChanged += _ => Dispatcher.UIThread.Post(SyncDesktopMusicPopover);
            player.StateChanged += () => Dispatcher.UIThread.Post(SyncDesktopMusicPopover);
            player.QueueChanged += () => Dispatcher.UIThread.Post(RebuildDesktopMusicTrackList);

            Dispatcher.UIThread.Post(() =>
            {
                if (_closed) return;
                EnsureDesktopMusicPopoverBuilt();
                RebuildDesktopMusicTrackList();
                SyncDesktopMusicPopover();
            });
        }
        catch { }
    }

    private void EnsureDesktopMusicPopoverBuilt()
    {
        if (_musicPopoverBuilt) return;
        var host = this.FindControl<ContentControl>("DesktopMusicPopoverHost");
        if (host is null) return;
        _musicPopoverBuilt = true;

        var palette = AvaloniaAppearanceService.Current;
        var canvasBrush = AvaloniaAppearanceService.Brush(palette, "CanvasBrush", "#101010");
        var surfaceBrush = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush", "#1D1D1D");
        var raisedBrush = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#3B82F6");

        // 1. Spinning vinyl disc (104x104) with concentric grooves, specular sheen, circular center album art & spindle
        _vinylRotate = new RotateTransform(0);
        _vinylFallbackGlyph = new TextBlock
        {
            Text = "♪",
            FontSize = 22,
            Foreground = mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _vinylArtCircle = new Ellipse
        {
            Width = 54,
            Height = 54,
            Stroke = accentBrush,
            StrokeThickness = 2,
            Fill = raisedBrush
        };
        var vinylDisc = new Grid
        {
            Width = 104,
            Height = 104,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = _vinylRotate,
            Children =
            {
                new Ellipse
                {
                    Width = 104,
                    Height = 104,
                    Fill = new RadialGradientBrush
                    {
                        GradientStops =
                        {
                            new GradientStop(Color.Parse("#222228"), 0.0),
                            new GradientStop(Color.Parse("#141418"), 0.55),
                            new GradientStop(Color.Parse("#0E0E12"), 1.0)
                        }
                    },
                    Stroke = lineBrush,
                    StrokeThickness = 1.5
                },
                new Ellipse { Width = 92, Height = 92, Stroke = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), StrokeThickness = 1, IsHitTestVisible = false },
                new Ellipse { Width = 80, Height = 80, Stroke = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)), StrokeThickness = 1, IsHitTestVisible = false },
                new Ellipse { Width = 68, Height = 68, Stroke = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), StrokeThickness = 1, IsHitTestVisible = false },
                _vinylArtCircle,
                _vinylFallbackGlyph,
                new Ellipse { Width = 6, Height = 6, Fill = canvasBrush, Stroke = lineBrush, StrokeThickness = 1, IsHitTestVisible = false }
            }
        };

        // 2. Title + 5 Transport Buttons (Prev, Play/Pause, Next, Stop, Shuffle)
        _popoverTrackTitle = new TextBlock
        {
            Text = Loc.T("AudioNoTracks", "No track selected"),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        Button TransportBtn(string pathData, string tooltip, Action onClick, bool filled = false, bool accent = false)
        {
            var path = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(pathData),
                Width = filled ? 14 : 13,
                Height = filled ? 14 : 13,
                Margin = new Thickness(filled ? 0.5 : 1.5),
                ClipToBounds = false,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            if (filled) path[!global::Avalonia.Controls.Shapes.Shape.FillProperty] = new global::Avalonia.Data.Binding("Foreground") { RelativeSource = new global::Avalonia.Data.RelativeSource(global::Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) } };
            else
            {
                path[!global::Avalonia.Controls.Shapes.Shape.StrokeProperty] = new global::Avalonia.Data.Binding("Foreground") { RelativeSource = new global::Avalonia.Data.RelativeSource(global::Avalonia.Data.RelativeSourceMode.FindAncestor) { AncestorType = typeof(Button) } };
                path.StrokeThickness = 1.8;
                path.StrokeLineCap = PenLineCap.Round;
                path.StrokeJoin = PenLineJoin.Round;
            }
            var btn = new Button
            {
                Height = 36,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = path
            };
            if (accent) btn.Classes.Add("accent");
            ToolTip.SetTip(btn, tooltip);
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var prevBtn = TransportBtn("M6,5 V19 M18,5 L9,12 L18,19 Z", "Previous", () => _desktopLocalMusicPlayer?.Previous());
        _popoverPlayPauseBtn = TransportBtn("M6,4 L20,12 L6,20 Z", "Play / Pause", () =>
        {
            if (_desktopLocalMusicPlayer is { } p)
            {
                if (p.Queue.Count == 0 && _desktopMusicLibrary is { LibraryTracks.Count: > 0 } lib)
                    p.SetQueue(lib.LibraryTracks, autoPlay: true);
                else
                    p.TogglePlayPause();
            }
        }, filled: true, accent: true);
        var nextBtn = TransportBtn("M6,5 L15,12 L6,19 Z M18,5 V19", "Next", () => _desktopLocalMusicPlayer?.Next());
        var stopBtn = TransportBtn("M6,6 H18 V18 H6 Z", "Stop", () => _desktopLocalMusicPlayer?.Stop());
        _popoverShuffleBtn = TransportBtn("M3,7 H7 L15,17 H21 M17,14 L21,17 L17,20 M3,17 H7 L10,13.5 M13,10.5 L15,7 H21 M17,4 L21,7 L17,10",
            "Shuffle", () => { if (_desktopLocalMusicPlayer is { } p) p.SetShuffle(!p.ShuffleEnabled); });

        var transportGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,6,*,6,*,6,*,6,*")
        };
        Grid.SetColumn(prevBtn, 0);
        Grid.SetColumn(_popoverPlayPauseBtn, 2);
        Grid.SetColumn(nextBtn, 4);
        Grid.SetColumn(stopBtn, 6);
        Grid.SetColumn(_popoverShuffleBtn, 8);
        transportGrid.Children.Add(prevBtn);
        transportGrid.Children.Add(_popoverPlayPauseBtn);
        transportGrid.Children.Add(nextBtn);
        transportGrid.Children.Add(stopBtn);
        transportGrid.Children.Add(_popoverShuffleBtn);

        // 3. Seek bar + Volume button
        _popoverElapsedText = new TextBlock { Text = "0:00", FontSize = 11.5, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center };
        _popoverDurationText = new TextBlock { Text = "--:--", FontSize = 11.5, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center };
        _popoverSeekSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        _popoverSeekSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_musicPopoverUpdatingUi && _popoverSeekSlider.IsEnabled && _popoverSeekSlider.IsPointerOver)
                _desktopLocalMusicPlayer?.Seek(TimeSpan.FromSeconds(_popoverSeekSlider.Value));
        };

        _popoverVolumeSlider = new Slider { Minimum = 0, Maximum = 100, Value = 60, VerticalAlignment = VerticalAlignment.Center };
        _popoverVolumeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_musicPopoverUpdatingUi && _desktopLocalMusicPlayer is { } p)
                p.Volume = _popoverVolumeSlider.Value;
        };
        _popoverVolumePanel = new Border
        {
            IsVisible = false,
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8,
                Children =
                {
                    new TextBlock { Text = "Volume", FontSize = 11.5, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center },
                    new ContentControl { [Grid.ColumnProperty] = 1, Content = _popoverVolumeSlider }
                }
            }
        };

        _popoverVolumeBtn = TransportBtn("M3,9 H7 L12,5 V19 L7,15 H3 Z M16,8 A5,5 0 0 1 16,16 M18.5,5.5 A8.5,8.5 0 0 1 18.5,18.5",
            "Volume", () => { if (_popoverVolumePanel is not null) _popoverVolumePanel.IsVisible = !_popoverVolumePanel.IsVisible; });
        _popoverVolumeBtn.Width = 34;
        _popoverVolumeBtn.Height = 32;

        var seekGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8
        };
        Grid.SetColumn(_popoverElapsedText, 0);
        Grid.SetColumn(_popoverSeekSlider, 1);
        Grid.SetColumn(_popoverDurationText, 2);
        Grid.SetColumn(_popoverVolumeBtn, 3);
        seekGrid.Children.Add(_popoverElapsedText);
        seekGrid.Children.Add(_popoverSeekSlider);
        seekGrid.Children.Add(_popoverDurationText);
        seekGrid.Children.Add(_popoverVolumeBtn);

        var rightHeader = new StackPanel
        {
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _popoverTrackTitle,
                transportGrid,
                new Border { Height = 1, Background = lineBrush, Opacity = 0.6 },
                seekGrid
            }
        };

        var topRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("114,*"),
            ColumnSpacing = 14
        };
        Grid.SetColumn(vinylDisc, 0);
        Grid.SetColumn(rightHeader, 1);
        topRow.Children.Add(vinylDisc);
        topRow.Children.Add(rightHeader);

        // 4. Inline Title Cleaner / Rename panel
        _popoverRenameBox = new TextBox { PlaceholderText = "Custom display title…" };
        var saveTitleBtn = new Button { Content = "Save", Classes = { "accent" }, Padding = new Thickness(10, 4), FontSize = 12 };
        saveTitleBtn.Click += async (_, _) => await SavePopoverCustomTitleAsync();
        var cleanTitleBtn = new Button { Content = "Clean title", Padding = new Thickness(10, 4), FontSize = 12 };
        cleanTitleBtn.Click += async (_, _) => await ApplyPopoverTitleModeAsync(MusicTrackDisplayNameMode.Clean);
        var fileTitleBtn = new Button { Content = "Filename", Padding = new Thickness(10, 4), FontSize = 12 };
        fileTitleBtn.Click += async (_, _) => await ApplyPopoverTitleModeAsync(MusicTrackDisplayNameMode.FileName);
        var cancelTitleBtn = new Button { Content = "Cancel", Padding = new Thickness(10, 4), FontSize = 12 };
        cancelTitleBtn.Click += (_, _) => { if (_popoverRenamePanel is not null) _popoverRenamePanel.IsVisible = false; };
        _popoverRenamePanel = new Border
        {
            IsVisible = false,
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    new TextBlock { Text = "Edit / Clean Track Title", FontSize = 12, FontWeight = FontWeight.SemiBold },
                    _popoverRenameBox,
                    new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Children = { saveTitleBtn, cleanTitleBtn, fileTitleBtn, cancelTitleBtn } }
                }
            }
        };

        // 5. Scrollable track list (exact Windows dark inset container)
        _popoverTracksHost = new StackPanel { Spacing = 0 };
        var trackListBox = new Border
        {
            Background = canvasBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            MaxHeight = 196,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = _popoverTracksHost
            }
        };

        // 6. Subtle footer row for folder management & title editing
        var manageFoldersBtn = new Button
        {
            Content = "Manage music folders…",
            Padding = new Thickness(10, 4),
            FontSize = 11.5
        };
        manageFoldersBtn.Click += async (_, _) =>
        {
            if (this.FindControl<Grid>("AudioPopupOverlay") is { } audio) audio.IsVisible = false;
            await OpenSettingsAsync(selectAudioSection: true);
        };
        var editCurrentTitleBtn = new Button
        {
            Content = "✎ Clean / Rename",
            Padding = new Thickness(10, 4),
            FontSize = 11.5
        };
        editCurrentTitleBtn.Click += (_, _) => OpenPopoverRename(_desktopLocalMusicPlayer?.CurrentTrack ?? _desktopLocalMusicPlayer?.Queue.FirstOrDefault());

        var footerBar = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(editCurrentTitleBtn, Dock.Left);
        DockPanel.SetDock(manageFoldersBtn, Dock.Right);
        footerBar.Children.Add(editCurrentTitleBtn);
        footerBar.Children.Add(manageFoldersBtn);

        _popoverErrorText = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.Parse("#F59E0B")),
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        host.Content = new StackPanel
        {
            Spacing = 12,
            Children = { topRow, _popoverErrorText, _popoverVolumePanel, _popoverRenamePanel, trackListBox, footerBar }
        };

        var vinylSpeed = 0.0;
        var tickCount = 0;
        _vinylSpinTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _vinylSpinTimer.Tick += (_, _) =>
        {
            var targetSpeed = _desktopLocalMusicPlayer is { IsPlaying: true } ? 1.9 : 0.0;
            vinylSpeed += (targetSpeed - vinylSpeed) * 0.14;
            if (vinylSpeed > 0.02 && _vinylRotate is not null)
                _vinylRotate.Angle = (_vinylRotate.Angle + vinylSpeed) % 360.0;
            if (++tickCount % 15 == 0 && _desktopLocalMusicPlayer is { IsPlaying: true })
                SyncDesktopMusicPopoverProgress();
        };
        _vinylSpinTimer.Start();
    }

    private void OnDesktopMusicPopoverOpened()
    {
        EnsureDesktopMusicPopoverBuilt();
        RebuildDesktopMusicTrackList();
        SyncDesktopMusicPopover();
    }

    private async Task ReloadDesktopMusicFromSettingsAsync()
    {
        if (_desktopLocalMusicPlayer is not { } player || _closed) return;
        try
        {
            await player.Library.LoadAsync(_closing.Token);
            var tracks = await player.Library.ScanLibraryAsync(_closing.Token);
            player.SetQueue(tracks, autoPlay: false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closed) return;
                RebuildDesktopMusicTrackList();
                SyncDesktopMusicPopover();
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void RebuildDesktopMusicTrackList()
    {
        if (_popoverTracksHost is null) return;
        _popoverTracksHost.Children.Clear();

        var tracks = _desktopLocalMusicPlayer?.Queue.Count > 0
            ? _desktopLocalMusicPlayer.Queue
            : (_desktopMusicLibrary?.LibraryTracks ?? []);
        var palette = AvaloniaAppearanceService.Current;
        var accentBrush = AvaloniaAppearanceService.Brush(palette, "AccentBrush", "#3B82F6");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3");
        var lineBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#303030");

        if (tracks.Count == 0)
        {
            var defaultDir = CoreLocalMusicLibraryService.ResolveDefaultMusicFolder() ?? "~/Music";
            _popoverTracksHost.Children.Add(new TextBlock
            {
                Text = $"No music files found in {defaultDir}.",
                FontSize = 12,
                Foreground = mutedBrush,
                Margin = new Thickness(12, 14),
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var currentPath = _desktopLocalMusicPlayer?.CurrentTrack?.Path;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            var isCurrent = !string.IsNullOrWhiteSpace(currentPath)
                && string.Equals(track.Path, currentPath, StringComparison.OrdinalIgnoreCase);

            var label = new TextBlock
            {
                Text = track.Title,
                FontSize = 13,
                FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                Foreground = isCurrent ? accentBrush : textBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            var row = new Border
            {
                Padding = new Thickness(12, 8),
                Background = Brushes.Transparent,
                BorderBrush = lineBrush,
                BorderThickness = i < tracks.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = label
            };
            var captured = track;
            row.PointerEntered += (_, _) => row[!Border.BackgroundProperty] = this.GetResourceObservable("HoverBrush").ToBinding();
            row.PointerExited += (_, _) => row.Background = Brushes.Transparent;
            row.PointerPressed += (_, e) =>
            {
                var props = e.GetCurrentPoint(row).Properties;
                if (props.IsRightButtonPressed)
                {
                    OpenPopoverRename(captured);
                    e.Handled = true;
                }
                else if (props.IsLeftButtonPressed)
                {
                    _desktopLocalMusicPlayer?.Play(captured);
                    e.Handled = true;
                }
            };
            _popoverTracksHost.Children.Add(row);
        }
    }

    private void SyncDesktopMusicPopover()
    {
        if (_desktopLocalMusicPlayer is not { } player) return;
        _musicPopoverUpdatingUi = true;
        try
        {
            var current = player.CurrentTrack ?? player.Queue.FirstOrDefault();
            if (_popoverTrackTitle is not null)
                _popoverTrackTitle.Text = current?.Title ?? Loc.T("AudioNoTracks", "No track selected");

            if (_popoverPlayPauseBtn is not null)
            {
                var playPath = player.IsPlaying ? "M6,5 H10 V19 H6 Z M14,5 H18 V19 H14 Z" : "M6,4 L20,12 L6,20 Z";
                if (_popoverPlayPauseBtn.Content is global::Avalonia.Controls.Shapes.Path p)
                    p.Data = Geometry.Parse(playPath);
            }

            if (_popoverShuffleBtn is not null)
            {
                if (player.ShuffleEnabled && !_popoverShuffleBtn.Classes.Contains("accent"))
                    _popoverShuffleBtn.Classes.Add("accent");
                else if (!player.ShuffleEnabled)
                    _popoverShuffleBtn.Classes.Remove("accent");
            }

            if (_popoverVolumeSlider is not null)
                _popoverVolumeSlider.Value = Math.Clamp(player.Volume, 0, 100);

            if (_popoverErrorText is not null)
            {
                _popoverErrorText.Text = player.LastError ?? "";
                _popoverErrorText.IsVisible = !string.IsNullOrWhiteSpace(player.LastError);
            }

            if (this.FindControl<Button>("MusicToggleButton") is { } topMusicBtn)
            {
                if (player.IsPlaying)
                    topMusicBtn[!Button.ForegroundProperty] = this.GetResourceObservable("AccentBrush").ToBinding();
                else
                    topMusicBtn[!Button.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();
            }

            // Update vinyl center album art
            var artPath = current?.ArtworkPath;
            if (!string.Equals(_popoverArtworkPath, artPath, StringComparison.Ordinal))
            {
                _popoverArtworkPath = artPath;
                _popoverArtworkBitmap?.Dispose();
                _popoverArtworkBitmap = null;
                if (!string.IsNullOrWhiteSpace(artPath) && File.Exists(artPath))
                    _popoverArtworkBitmap = AvaloniaAvatarHelper.LoadFileBitmap(artPath, 128);

                if (_vinylArtCircle is not null && _vinylFallbackGlyph is not null)
                {
                    if (_popoverArtworkBitmap is not null)
                    {
                        _vinylArtCircle.Fill = new ImageBrush(_popoverArtworkBitmap) { Stretch = Stretch.UniformToFill };
                        _vinylFallbackGlyph.IsVisible = false;
                    }
                    else
                    {
                        _vinylArtCircle.Fill = AvaloniaAppearanceService.Brush(AvaloniaAppearanceService.Current, "RaisedBrush", "#282828");
                        _vinylFallbackGlyph.IsVisible = true;
                    }
                }
            }

            RebuildDesktopMusicTrackList();
            SyncDesktopMusicPopoverProgress();
        }
        finally
        {
            _musicPopoverUpdatingUi = false;
        }
    }

    private void SyncDesktopMusicPopoverProgress()
    {
        if (_desktopLocalMusicPlayer is not { } player || _popoverSeekSlider is null) return;
        _musicPopoverUpdatingUi = true;
        try
        {
            var (pos, dur) = player.GetPlaybackProgress();
            if (_popoverElapsedText is not null)
                _popoverElapsedText.Text = FormatMusicTime(pos);
            if (_popoverDurationText is not null)
                _popoverDurationText.Text = dur > TimeSpan.Zero ? FormatMusicTime(dur) : "--:--";
            _popoverSeekSlider.Maximum = Math.Max(1.0, dur.TotalSeconds);
            _popoverSeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, _popoverSeekSlider.Maximum);
            _popoverSeekSlider.IsEnabled = dur > TimeSpan.Zero;
        }
        finally
        {
            _musicPopoverUpdatingUi = false;
        }
    }

    private void OpenPopoverRename(CoreMusicTrack? track)
    {
        if (track is null || _popoverRenamePanel is null || _popoverRenameBox is null) return;
        _popoverEditingTrack = track;
        _popoverRenameBox.Text = track.Title;
        _popoverRenamePanel.IsVisible = true;
        _popoverRenameBox.Focus();
    }

    private async Task SavePopoverCustomTitleAsync()
    {
        if (_popoverEditingTrack is not { } track || _desktopMusicLibrary is null || _popoverRenameBox is null) return;
        var updated = await _desktopMusicLibrary.SetCustomTitleAsync(track.Path, _popoverRenameBox.Text, MusicTrackDisplayNameMode.Custom);
        _desktopLocalMusicPlayer?.NotifyTrackMetadataUpdated(updated);
        if (_popoverRenamePanel is not null) _popoverRenamePanel.IsVisible = false;
        RebuildDesktopMusicTrackList();
        SyncDesktopMusicPopover();
    }

    private async Task ApplyPopoverTitleModeAsync(MusicTrackDisplayNameMode mode)
    {
        if (_popoverEditingTrack is not { } track || _desktopMusicLibrary is null) return;
        var updated = await _desktopMusicLibrary.SetCustomTitleAsync(track.Path, customTitle: null, mode);
        _desktopLocalMusicPlayer?.NotifyTrackMetadataUpdated(updated);
        if (_popoverRenamePanel is not null) _popoverRenamePanel.IsVisible = false;
        RebuildDesktopMusicTrackList();
        SyncDesktopMusicPopover();
    }

    private static string FormatMusicTime(TimeSpan ts) =>
        ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes}:{ts.Seconds:D2}";

    private void DisposeDesktopLocalMusic()
    {
        _vinylSpinTimer?.Stop();
        _vinylSpinTimer = null;
        _desktopLocalMusicPlayer?.Dispose();
        _desktopLocalMusicPlayer = null;
        _popoverArtworkBitmap?.Dispose();
        _popoverArtworkBitmap = null;
    }

    private void SetConsoleMusic(ConsoleMusicSettings settings)
    {
        _musicSettings = settings;
        UpdateConsoleMusic();
        UpdateDesktopMusicBarUi();
    }

    private void UpdateConsoleMusic()
    {
        if (_closed) return;
        var paused = _launchingGame || _gameHasActiveAudio || _videoDialog is not null || _capturesDialog is not null
            || (_gameSession is not null && !_desktopMusicEnabled);
        _ambientMusic.Apply(_musicSettings, Classes.Contains("console"), paused, allowInDesktop: _desktopMusicEnabled);
    }

    internal async Task RefreshGameAudioFocusAsync()
    {
        if (_closed || _gameSession is not { } session || _quickControls is not { } controls)
        {
            if (_gameHasActiveAudio)
            {
                _gameHasActiveAudio = false;
                UpdateConsoleMusic();
            }
            return;
        }

        try
        {
            var pids = session.GetTrackedProcessIds();
            var hasAudio = pids.Count > 0 && await controls.HasActiveProcessAudioAsync(pids, _closing.Token);
            if (_gameHasActiveAudio != hasAudio)
            {
                _gameHasActiveAudio = hasAudio;
                UpdateConsoleMusic();
            }
        }
        catch { }
    }
}
