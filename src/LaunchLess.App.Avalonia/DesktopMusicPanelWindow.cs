using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Visually integrated floating Avalonia music player panel for Desktop Mode.
/// Displays album/track artwork, cleaned title and artist, transport controls, shuffle/repeat toggles,
/// volume slider, interactive queue list, music folder / per-game soundtrack assignment, and inline title editing.
/// </summary>
public sealed class DesktopMusicPanelWindow : Window
{
    private readonly LocalMusicPlayerService _player;
    private readonly LibraryStore? _store;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    private readonly Image _coverImage;
    private readonly TextBlock _coverFallbackIcon;
    private readonly TextBlock _titleText;
    private readonly TextBlock _artistText;
    private readonly TextBlock _albumText;
    private readonly TextBlock _elapsedText;
    private readonly TextBlock _durationText;
    private readonly Slider _seekSlider;
    private readonly Button _playPauseBtn;
    private readonly Button _shuffleBtn;
    private readonly Button _repeatBtn;
    private readonly Button _muteBtn;
    private readonly Slider _volumeSlider;
    private readonly TextBlock _volumePercentText;
    private readonly ListBox _queueList;
    private readonly TextBlock _statusText;

    // Inline Clean / Rename Title panel
    private readonly Border _renamePanel;
    private readonly TextBox _renameBox;

    // Inline Per-Game Soundtrack assignment panel
    private readonly Border _soundtrackPanel;
    private readonly ComboBox _gamePicker;
    private IReadOnlyList<Game> _games = [];

    private Bitmap? _coverBitmap;
    private string? _loadedCoverPath;
    private bool _updatingUi;
    private bool _closed;

    public DesktopMusicPanelWindow(LocalMusicPlayerService player, LibraryStore? store = null)
    {
        _player = player ?? throw new ArgumentNullException(nameof(player));
        _store = store;

        var active = AvaloniaAppearanceService.Current;
        Title = Loc.T("UiMusicPlayer", "Music Player");
        Width = 460;
        Height = 640;
        MinWidth = 400;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush", "#181C24");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush", "#2D3548");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush", "#9AA5B8");

        // Cover art container
        _coverImage = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        _coverFallbackIcon = new TextBlock
        {
            Text = "🎵",
            FontSize = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.7
        };
        var coverBox = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { _coverFallbackIcon, _coverImage } }
        };

        _titleText = new TextBlock
        {
            Text = Loc.T("AudioNoTracks", "No track selected"),
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _artistText = new TextBlock
        {
            FontSize = 13,
            Foreground = mutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _albumText = new TextBlock
        {
            FontSize = 12,
            Foreground = mutedBrush,
            Opacity = 0.85,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var renameToggleBtn = new Button
        {
            Content = "✎ Clean / Rename Title",
            Padding = new Thickness(10, 4),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        renameToggleBtn.Click += (_, _) => ToggleRenamePanel();

        var nowPlayingGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 14,
            Children =
            {
                coverBox,
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 4,
                    Children = { _titleText, _artistText, _albumText, renameToggleBtn }
                }
            }
        };

        // Inline Clean / Rename Title panel
        _renameBox = new TextBox { PlaceholderText = "Custom display title…" };
        _renameBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await SaveCustomTitleAsync(); }
            else if (e.Key == Key.Escape) { e.Handled = true; if (_renamePanel is not null) _renamePanel.IsVisible = false; }
        };
        var saveRenameBtn = new Button { Content = "Save", Classes = { "accent" }, Padding = new Thickness(10, 5), FontSize = 12 };
        saveRenameBtn.Click += async (_, _) => await SaveCustomTitleAsync();
        var useCleanBtn = new Button { Content = "Use Clean", Padding = new Thickness(10, 5), FontSize = 12 };
        useCleanBtn.Click += async (_, _) => await ApplyTitleModeAsync(MusicTrackDisplayNameMode.Clean);
        var useFileBtn = new Button { Content = "Use Filename", Padding = new Thickness(10, 5), FontSize = 12 };
        useFileBtn.Click += async (_, _) => await ApplyTitleModeAsync(MusicTrackDisplayNameMode.FileName);
        var cancelRenameBtn = new Button { Content = "Cancel", Padding = new Thickness(10, 5), FontSize = 12 };
        cancelRenameBtn.Click += (_, _) => { if (_renamePanel is not null) _renamePanel.IsVisible = false; };

        _renamePanel = new Border
        {
            IsVisible = false,
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Edit Track Title", FontSize = 12, FontWeight = FontWeight.SemiBold },
                    _renameBox,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children = { saveRenameBtn, useCleanBtn, useFileBtn, cancelRenameBtn }
                    }
                }
            }
        };

        // Seek row
        _elapsedText = new TextBlock { Text = "0:00", FontSize = 11, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, MinWidth = 36 };
        _durationText = new TextBlock { Text = "--:--", FontSize = 11, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center, MinWidth = 36, TextAlignment = TextAlignment.Right };
        _seekSlider = new Slider { Minimum = 0, Maximum = 1, Value = 0, IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        _seekSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_updatingUi && _seekSlider.IsEnabled && _seekSlider.IsPointerOver)
                _player.Seek(TimeSpan.FromSeconds(_seekSlider.Value));
        };

        var seekGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                _elapsedText,
                new Border { [Grid.ColumnProperty] = 1, Child = _seekSlider },
                new Border { [Grid.ColumnProperty] = 2, Child = _durationText }
            }
        };

        // Transport controls
        var prevBtn = new Button { Content = "⏮", Padding = new Thickness(12, 8), FontSize = 14 };
        prevBtn.Click += (_, _) => _player.Previous();
        _playPauseBtn = new Button { Content = "▶ Play", Classes = { "accent" }, Padding = new Thickness(16, 8), FontSize = 14, FontWeight = FontWeight.SemiBold };
        _playPauseBtn.Click += (_, _) => _player.TogglePlayPause();
        var nextBtn = new Button { Content = "⏭", Padding = new Thickness(12, 8), FontSize = 14 };
        nextBtn.Click += (_, _) => _player.Next(userInitiated: true);
        var stopBtn = new Button { Content = "⏹", Padding = new Thickness(12, 8), FontSize = 14 };
        stopBtn.Click += (_, _) => _player.Stop();
        _shuffleBtn = new Button { Content = "🔀 Shuffle", Padding = new Thickness(10, 8), FontSize = 12 };
        _shuffleBtn.Click += (_, _) => _player.SetShuffle(!_player.ShuffleEnabled);
        _repeatBtn = new Button { Content = "🔁 All", Padding = new Thickness(10, 8), FontSize = 12 };
        _repeatBtn.Click += (_, _) => _player.CycleRepeatMode();

        var transportRow = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { prevBtn, _playPauseBtn, nextBtn, stopBtn, _shuffleBtn, _repeatBtn }
        };

        // Volume row
        _muteBtn = new Button { Content = "🔊", Padding = new Thickness(10, 6), FontSize = 13 };
        _muteBtn.Click += (_, _) => _player.IsMuted = !_player.IsMuted;
        _volumeSlider = new Slider { Minimum = 0, Maximum = 100, Value = _player.Volume, VerticalAlignment = VerticalAlignment.Center };
        _volumeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_updatingUi)
                _player.Volume = _volumeSlider.Value;
        };
        _volumePercentText = new TextBlock { Text = $"{Math.Round(_player.Volume):0}%", FontSize = 12, MinWidth = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

        var volumeGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                _muteBtn,
                new Border { [Grid.ColumnProperty] = 1, Child = _volumeSlider },
                new Border { [Grid.ColumnProperty] = 2, Child = _volumePercentText }
            }
        };

        // Folder & Per-Game Soundtrack actions
        var addFolderBtn = new Button { Content = "📁 Add Music Folder…", Padding = new Thickness(10, 6), FontSize = 12 };
        addFolderBtn.Click += async (_, _) => await AddMusicFolderAsync();
        var assignSoundtrackBtn = new Button { Content = "🎮 Assign Per-Game Soundtrack…", Padding = new Thickness(10, 6), FontSize = 12 };
        assignSoundtrackBtn.Click += async (_, _) => await ToggleSoundtrackPanelAsync();

        var actionsRow = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { addFolderBtn, assignSoundtrackBtn }
        };

        // Inline per-game soundtrack panel
        _gamePicker = new ComboBox { PlaceholderText = "Select a game…", HorizontalAlignment = HorizontalAlignment.Stretch };
        var pickSoundtrackFolderBtn = new Button { Content = "Choose Folder…", Classes = { "accent" }, Padding = new Thickness(10, 5), FontSize = 12 };
        pickSoundtrackFolderBtn.Click += async (_, _) => await PickSoundtrackFolderForSelectedGameAsync();
        var playGameOstBtn = new Button { Content = "Play OST", Padding = new Thickness(10, 5), FontSize = 12 };
        playGameOstBtn.Click += async (_, _) => await PlaySelectedGameSoundtrackAsync();
        var closeOstPanelBtn = new Button { Content = "Close", Padding = new Thickness(10, 5), FontSize = 12 };
        closeOstPanelBtn.Click += (_, _) => { if (_soundtrackPanel is not null) _soundtrackPanel.IsVisible = false; };

        _soundtrackPanel = new Border
        {
            IsVisible = false,
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Child = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "Per-Game Soundtrack Folder", FontSize = 12, FontWeight = FontWeight.SemiBold },
                    _gamePicker,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        Children = { pickSoundtrackFolderBtn, playGameOstBtn, closeOstPanelBtn }
                    }
                }
            }
        };

        // Queue list
        _queueList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        _queueList.DoubleTapped += (_, _) => PlaySelectedQueueItem();
        _queueList.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { PlaySelectedQueueItem(); e.Handled = true; }
        };

        _statusText = new TextBlock { FontSize = 12, Foreground = mutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };

        var rootGrid = new Grid
        {
            Margin = new Thickness(16),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Children =
            {
                nowPlayingGrid,
                new Border { [Grid.RowProperty] = 1, Child = _renamePanel },
                new Border { [Grid.RowProperty] = 2, Child = seekGrid },
                new Border { [Grid.RowProperty] = 3, Child = transportRow },
                new Border { [Grid.RowProperty] = 4, Child = volumeGrid },
                new Border { [Grid.RowProperty] = 5, Child = actionsRow },
                new Border { [Grid.RowProperty] = 6, Child = _soundtrackPanel },
                new Border { [Grid.RowProperty] = 7, Child = _queueList },
                new Border { [Grid.RowProperty] = 8, Child = _statusText }
            }
        };

        Content = rootGrid;

        _player.TrackChanged += OnPlayerTrackChanged;
        _player.StateChanged += OnPlayerStateChanged;
        _player.QueueChanged += OnPlayerQueueChanged;
        _progressTimer.Tick += (_, _) => RefreshProgress();
        _progressTimer.Start();

        RebuildQueue();
        SyncState();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _progressTimer.Stop();
        _player.TrackChanged -= OnPlayerTrackChanged;
        _player.StateChanged -= OnPlayerStateChanged;
        _player.QueueChanged -= OnPlayerQueueChanged;
        _coverBitmap?.Dispose();
        _coverBitmap = null;
        base.OnClosed(e);
    }

    private void OnPlayerTrackChanged(CoreMusicTrack? _) => Dispatcher.UIThread.Post(SyncState);
    private void OnPlayerStateChanged() => Dispatcher.UIThread.Post(SyncState);
    private void OnPlayerQueueChanged() => Dispatcher.UIThread.Post(RebuildQueue);

    private void SyncState()
    {
        if (_closed) return;
        _updatingUi = true;
        try
        {
            var track = _player.CurrentTrack ?? _player.Library.CurrentTrack;
            _titleText.Text = track?.Title ?? Loc.T("AudioNoTracks", "No track selected");
            _artistText.Text = string.IsNullOrWhiteSpace(track?.Artist) ? "Local Music" : track.Artist;
            _albumText.Text = track?.Album ?? "";
            _albumText.IsVisible = !string.IsNullOrWhiteSpace(track?.Album);

            _playPauseBtn.Content = _player.IsPlaying ? "⏸ Pause" : "▶ Play";
            _shuffleBtn.Classes.Set("accent", _player.ShuffleEnabled);
            _repeatBtn.Content = _player.RepeatMode switch
            {
                MusicRepeatMode.One => "🔂 One",
                MusicRepeatMode.All => "🔁 All",
                _ => "🔁 Off"
            };
            _repeatBtn.Classes.Set("accent", _player.RepeatMode != MusicRepeatMode.Off);

            _muteBtn.Content = _player.IsMuted ? "🔇" : "🔊";
            if (Math.Abs(_volumeSlider.Value - _player.Volume) >= 0.1)
                _volumeSlider.Value = _player.Volume;
            _volumePercentText.Text = $"{Math.Round(_player.Volume):0}%";

            if (!string.IsNullOrWhiteSpace(_player.LastError))
                _statusText.Text = _player.LastError;
            else
                _statusText.Text = $"{_player.Queue.Count} track(s) in queue · {_player.Library.MusicFolders.Count} folder(s)";

            UpdateCoverArtwork(track?.ArtworkPath);
            HighlightCurrentTrackInQueue();
            RefreshProgress();
        }
        finally { _updatingUi = false; }
    }

    private void RefreshProgress()
    {
        if (_closed) return;
        var (pos, dur) = _player.GetPlaybackProgress();
        _updatingUi = true;
        try
        {
            var canSeek = dur > TimeSpan.Zero;
            _seekSlider.IsEnabled = canSeek;
            _seekSlider.Maximum = canSeek ? dur.TotalSeconds : 1;
            _seekSlider.Value = canSeek ? Math.Clamp(pos.TotalSeconds, 0, dur.TotalSeconds) : 0;
            _elapsedText.Text = FormatTime(pos);
            _durationText.Text = canSeek ? FormatTime(dur) : "--:--";
        }
        finally { _updatingUi = false; }
    }

    private void UpdateCoverArtwork(string? artworkPath)
    {
        if (string.Equals(_loadedCoverPath, artworkPath, StringComparison.Ordinal)) return;
        _loadedCoverPath = artworkPath;
        _coverImage.Source = null;
        _coverBitmap?.Dispose();
        _coverBitmap = null;

        if (!string.IsNullOrWhiteSpace(artworkPath) && File.Exists(artworkPath))
        {
            try
            {
                using var stream = File.OpenRead(artworkPath);
                _coverBitmap = Bitmap.DecodeToWidth(stream, 200);
                _coverImage.Source = _coverBitmap;
                _coverImage.IsVisible = true;
                _coverFallbackIcon.IsVisible = false;
                return;
            }
            catch { }
        }

        _coverImage.IsVisible = false;
        _coverFallbackIcon.IsVisible = true;
    }

    private void RebuildQueue()
    {
        if (_closed) return;
        var queue = _player.Queue;
        var items = new Control[queue.Count];
        for (var i = 0; i < queue.Count; i++)
        {
            var t = queue[i];
            var isCurrent = _player.CurrentTrack is { } cur && string.Equals(cur.Path, t.Path, StringComparison.OrdinalIgnoreCase);
            items[i] = new StackPanel
            {
                Margin = new Thickness(4, 3),
                Spacing = 1,
                Tag = t,
                Children =
                {
                    new TextBlock
                    {
                        Text = isCurrent ? $"▶ {t.Title}" : t.Title,
                        FontSize = 13,
                        FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(t.Artist) ? Path.GetFileName(t.Path) : t.Artist,
                        FontSize = 11,
                        Opacity = 0.7,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                }
            };
        }
        _queueList.ItemsSource = items;
        HighlightCurrentTrackInQueue();
    }

    private void HighlightCurrentTrackInQueue()
    {
        if (_player.CurrentTrack is not { } cur) return;
        var queue = _player.Queue;
        for (var i = 0; i < queue.Count; i++)
        {
            if (string.Equals(queue[i].Path, cur.Path, StringComparison.OrdinalIgnoreCase))
            {
                if (_queueList.SelectedIndex != i)
                    _queueList.SelectedIndex = i;
                break;
            }
        }
    }

    private void PlaySelectedQueueItem()
    {
        var idx = _queueList.SelectedIndex;
        if (idx >= 0 && idx < _player.Queue.Count)
            _player.Play(_player.Queue[idx]);
    }

    private void ToggleRenamePanel()
    {
        var track = GetEditableTrack();
        if (track is null)
        {
            _statusText.Text = "Select or play a track first to rename it.";
            return;
        }
        _renameBox.Text = track.CustomTitle ?? track.Title;
        _renamePanel.IsVisible = !_renamePanel.IsVisible;
        if (_renamePanel.IsVisible)
            _renameBox.Focus();
    }

    private CoreMusicTrack? GetEditableTrack()
    {
        var idx = _queueList.SelectedIndex;
        if (idx >= 0 && idx < _player.Queue.Count)
            return _player.Queue[idx];
        return _player.CurrentTrack ?? _player.Library.CurrentTrack;
    }

    private async Task SaveCustomTitleAsync()
    {
        var track = GetEditableTrack();
        if (track is null) return;
        var updated = await _player.Library.SetCustomTitleAsync(track.Path, _renameBox.Text, MusicTrackDisplayNameMode.Custom);
        _renamePanel.IsVisible = false;
        _player.NotifyTrackMetadataUpdated(updated);
        _statusText.Text = $"Saved title: {updated?.Title}";
    }

    private async Task ApplyTitleModeAsync(MusicTrackDisplayNameMode mode)
    {
        var track = GetEditableTrack();
        if (track is null) return;
        var updated = await _player.Library.SetCustomTitleAsync(track.Path, customTitle: null, mode);
        _renamePanel.IsVisible = false;
        _player.NotifyTrackMetadataUpdated(updated);
        _statusText.Text = $"Updated title: {updated?.Title}";
    }

    private async Task AddMusicFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Music Folder",
            AllowMultiple = false
        });
        var chosen = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(chosen)) return;

        await _player.Library.AddMusicFolderAsync(chosen);
        var tracks = await _player.Library.ScanLibraryAsync();
        _player.SetQueue(tracks, autoPlay: !_player.IsPlaying && tracks.Count > 0);
        _statusText.Text = $"Added folder ({tracks.Count} track(s) scanned).";
    }

    private async Task ToggleSoundtrackPanelAsync()
    {
        if (_soundtrackPanel.IsVisible)
        {
            _soundtrackPanel.IsVisible = false;
            return;
        }

        if (_store is not null && _games.Count == 0)
        {
            try
            {
                _games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
                _gamePicker.ItemsSource = _games.Select(g => g.Title).ToArray();
                if (_games.Count > 0) _gamePicker.SelectedIndex = 0;
            }
            catch { }
        }

        _soundtrackPanel.IsVisible = true;
    }

    private async Task PickSoundtrackFolderForSelectedGameAsync()
    {
        var idx = _gamePicker.SelectedIndex;
        if (idx < 0 || idx >= _games.Count)
        {
            _statusText.Text = "Pick a game first.";
            return;
        }

        var game = _games[idx];
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = $"Select Soundtrack Folder for {game.Title}",
            AllowMultiple = false
        });
        var chosen = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(chosen)) return;

        await _player.Library.AssignGameSoundtrackAsync(game.Id, chosen);
        var switched = await _player.SwitchToGameSoundtrackAsync(game.Id, autoPlay: true);
        _statusText.Text = switched
            ? $"Assigned and playing soundtrack for {game.Title}."
            : $"Assigned folder for {game.Title} (no audio files found yet).";
    }

    private async Task PlaySelectedGameSoundtrackAsync()
    {
        var idx = _gamePicker.SelectedIndex;
        if (idx < 0 || idx >= _games.Count) return;
        var game = _games[idx];
        var switched = await _player.SwitchToGameSoundtrackAsync(game.Id, autoPlay: true);
        _statusText.Text = switched
            ? $"Playing soundtrack for {game.Title}."
            : $"No soundtrack folder assigned for {game.Title}.";
    }

    private static string FormatTime(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{time.Minutes}:{time.Seconds:00}";
}
