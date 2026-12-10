using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

/// <summary>
/// Controller-navigable QuickMusic overlay inside ConsoleShellWindow.
/// Supports Play/Pause, Next/Previous, Shuffle, Repeat, Volume/Mute, and switching between
/// Ambient Music tracks, Local Music Library tracks, and Per-Game Soundtrack tracks with
/// D-Pad / A / B / LB / RB navigation.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class ConsoleQuickMusicOverlay : Border
{
    private enum MusicSourceTab
    {
        Ambient = 0,
        Local = 1,
        GameSoundtrack = 2
    }

    private enum FocusRegion
    {
        Transport = 0,
        Volume = 1,
        Queue = 2
    }

    private readonly LocalMusicPlayerService _localPlayer;
    private readonly Action<AmbientMusicOption> _selectAmbientTrack;
    private readonly Action<bool> _setAmbientEnabled;
    private readonly Action<double, bool> _setSharedVolume;
    private readonly Func<(bool Enabled, AmbientMusicOption Track, double Volume, bool Muted)> _getAmbientState;

    private readonly StackPanel _sourceTabBar;
    private readonly Image _coverImage;
    private readonly TextBlock _coverFallback;
    private readonly TextBlock _nowPlayingTitle;
    private readonly TextBlock _nowPlayingSub;
    private readonly Button _prevBtn;
    private readonly Button _playPauseBtn;
    private readonly Button _nextBtn;
    private readonly Button _shuffleBtn;
    private readonly Button _repeatBtn;
    private readonly Button _muteBtn;
    private readonly Slider _volumeSlider;
    private readonly TextBlock _volumeText;
    private readonly ListBox _trackList;
    private readonly TextBlock _emptyText;
    private readonly StackPanel _hintsHost;

    private MusicSourceTab _activeTab = MusicSourceTab.Ambient;
    private FocusRegion _focusRegion = FocusRegion.Queue;
    private int _transportIndex = 1; // Play/Pause
    private Game? _contextGame;
    private IReadOnlyList<CoreMusicTrack> _gameSoundtrackTracks = [];
    private GamepadGlyphFamily _glyphFamily = GamepadGlyphFamily.Xbox;
    private Bitmap? _coverBitmap;
    private string? _loadedCoverPath;
    private bool _updatingUi;

    public event Action? Closed;
    public event Action? NavigateSoundRequested;
    public event Action? ConfirmSoundRequested;

    public ConsoleQuickMusicOverlay(
        LocalMusicPlayerService localPlayer,
        Func<(bool Enabled, AmbientMusicOption Track, double Volume, bool Muted)> getAmbientState,
        Action<AmbientMusicOption> selectAmbientTrack,
        Action<bool> setAmbientEnabled,
        Action<double, bool> setSharedVolume)
    {
        _localPlayer = localPlayer ?? throw new ArgumentNullException(nameof(localPlayer));
        _getAmbientState = getAmbientState ?? throw new ArgumentNullException(nameof(getAmbientState));
        _selectAmbientTrack = selectAmbientTrack ?? throw new ArgumentNullException(nameof(selectAmbientTrack));
        _setAmbientEnabled = setAmbientEnabled ?? throw new ArgumentNullException(nameof(setAmbientEnabled));
        _setSharedVolume = setSharedVolume ?? throw new ArgumentNullException(nameof(setSharedVolume));

        IsVisible = false;
        Background = new SolidColorBrush(Color.FromArgb(228, 10, 12, 18));
        Padding = new Thickness(48, 36);

        _sourceTabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };

        // Cover / vinyl emblem
        _coverImage = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        _coverFallback = new TextBlock
        {
            Text = "🎵",
            FontSize = 36,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var coverBox = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(48),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#192030")),
            BorderBrush = new SolidColorBrush(Color.Parse("#4B608A")),
            BorderThickness = new Thickness(2),
            Child = new Grid { Children = { _coverFallback, _coverImage } }
        };

        _nowPlayingTitle = new TextBlock
        {
            Text = "QuickMusic",
            FontSize = 18,
            FontWeight = FontWeight.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _nowPlayingSub = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.78,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        _prevBtn = new Button { Content = "⏮ Prev", Padding = new Thickness(12, 8) };
        _prevBtn.Click += (_, _) => HandlePrevAction();
        _playPauseBtn = new Button { Content = "▶ Play", Classes = { "accent" }, Padding = new Thickness(16, 8), FontWeight = FontWeight.SemiBold };
        _playPauseBtn.Click += (_, _) => HandlePlayPauseAction();
        _nextBtn = new Button { Content = "⏭ Next", Padding = new Thickness(12, 8) };
        _nextBtn.Click += (_, _) => HandleNextAction();
        _shuffleBtn = new Button { Content = "🔀 Shuffle", Padding = new Thickness(12, 8) };
        _shuffleBtn.Click += (_, _) => { _localPlayer.SetShuffle(!_localPlayer.ShuffleEnabled); SyncUi(); };
        _repeatBtn = new Button { Content = "🔁 All", Padding = new Thickness(12, 8) };
        _repeatBtn.Click += (_, _) => { _localPlayer.CycleRepeatMode(); SyncUi(); };

        var transportRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _prevBtn, _playPauseBtn, _nextBtn, _shuffleBtn, _repeatBtn }
        };

        var playerHeader = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 18,
            Children =
            {
                coverBox,
                new StackPanel
                {
                    [Grid.ColumnProperty] = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 8,
                    Children = { _nowPlayingTitle, _nowPlayingSub, transportRow }
                }
            }
        };

        // Volume row
        _muteBtn = new Button { Content = "🔊", Padding = new Thickness(12, 6) };
        _muteBtn.Click += (_, _) => ToggleMute();
        var volDownBtn = new Button { Content = "−", Padding = new Thickness(10, 6) };
        volDownBtn.Click += (_, _) => AdjustVolume(-5);
        var volUpBtn = new Button { Content = "+", Padding = new Thickness(10, 6) };
        volUpBtn.Click += (_, _) => AdjustVolume(5);
        _volumeSlider = new Slider { Minimum = 0, Maximum = 100, Value = 50, VerticalAlignment = VerticalAlignment.Center };
        _volumeSlider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !_updatingUi)
                ApplyVolume(_volumeSlider.Value, _localPlayer.IsMuted);
        };
        _volumeText = new TextBlock { Text = "50%", FontSize = 13, FontWeight = FontWeight.SemiBold, MinWidth = 42, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

        var volumeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                _muteBtn,
                new Border { [Grid.ColumnProperty] = 1, Child = volDownBtn },
                new Border { [Grid.ColumnProperty] = 2, Child = _volumeSlider },
                new Border { [Grid.ColumnProperty] = 3, Child = volUpBtn },
                new Border { [Grid.ColumnProperty] = 4, Child = _volumeText }
            }
        };

        // Track list
        _trackList = new ListBox
        {
            MinHeight = 220,
            MaxHeight = 340,
            Background = new SolidColorBrush(Color.FromArgb(185, 18, 22, 32)),
            BorderBrush = new SolidColorBrush(Color.Parse("#2F384D")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10)
        };
        _trackList.DoubleTapped += (_, _) => ActivateSelectedTrack();

        _emptyText = new TextBlock
        {
            Text = "No tracks in this source yet. Add music folders from Desktop Music Player.",
            FontSize = 13,
            Opacity = 0.72,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16),
            IsVisible = false,
            IsHitTestVisible = false
        };

        var closeBtn = new Button { Content = Loc.T("UiClose", "Close"), Padding = new Thickness(14, 7) };
        closeBtn.Click += (_, _) => Close();

        _hintsHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
        RebuildHints();

        var card = new Border
        {
            MaxWidth = 820,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(24),
            Background = new SolidColorBrush(Color.FromArgb(245, 20, 24, 34)),
            BorderBrush = new SolidColorBrush(Color.Parse("#4B608A")),
            BorderThickness = new Thickness(1.5),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        Children =
                        {
                            new TextBlock { Text = "🎵 QuickMusic", FontSize = 24, FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center },
                            new Border { [Grid.ColumnProperty] = 1, Child = closeBtn }
                        }
                    },
                    _sourceTabBar,
                    playerHeader,
                    volumeRow,
                    new Grid { Children = { _trackList, _emptyText } },
                    _hintsHost
                }
            }
        };

        Child = card;

        _localPlayer.TrackChanged += _ => Dispatcher.UIThread.Post(SyncUi);
        _localPlayer.StateChanged += () => Dispatcher.UIThread.Post(SyncUi);
        _localPlayer.QueueChanged += () => Dispatcher.UIThread.Post(RebuildTrackList);
    }

    public void UpdateGlyphFamily(GamepadGlyphFamily family)
    {
        _glyphFamily = family;
        RebuildHints();
    }

    public async void Open(Game? selectedGame = null)
    {
        _contextGame = selectedGame;
        _focusRegion = FocusRegion.Queue;
        _gameSoundtrackTracks = [];
        if (selectedGame is not null)
        {
            try
            {
                _gameSoundtrackTracks = await _localPlayer.Library.GetGameSoundtrackTracksAsync(selectedGame.Id);
            }
            catch { }
        }

        if (_localPlayer.IsPlaying)
            _activeTab = _gameSoundtrackTracks.Count > 0 && _localPlayer.CurrentTrack?.GameId == selectedGame?.Id
                ? MusicSourceTab.GameSoundtrack
                : MusicSourceTab.Local;
        else
            _activeTab = MusicSourceTab.Ambient;

        IsVisible = true;
        RebuildTabs();
        RebuildTrackList();
        SyncUi();
    }

    public void Close()
    {
        if (!IsVisible) return;
        IsVisible = false;
        Closed?.Invoke();
    }

    public void HandleGamepad(GamepadNavigationAction action)
    {
        if (!IsVisible) return;

        switch (action)
        {
            case GamepadNavigationAction.Back:
                Close();
                break;
            case GamepadNavigationAction.PrevTab:
                SwitchSourceTab(-1);
                break;
            case GamepadNavigationAction.NextTab:
                SwitchSourceTab(1);
                break;
            case GamepadNavigationAction.Up:
                if (_focusRegion == FocusRegion.Queue && _trackList.SelectedIndex > 0)
                {
                    _trackList.SelectedIndex--;
                    _trackList.ScrollIntoView(_trackList.SelectedIndex);
                    NavigateSoundRequested?.Invoke();
                }
                else if (_focusRegion == FocusRegion.Queue)
                {
                    _focusRegion = FocusRegion.Volume;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                else if (_focusRegion == FocusRegion.Volume)
                {
                    _focusRegion = FocusRegion.Transport;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                break;
            case GamepadNavigationAction.Down:
                if (_focusRegion == FocusRegion.Transport)
                {
                    _focusRegion = FocusRegion.Volume;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                else if (_focusRegion == FocusRegion.Volume)
                {
                    _focusRegion = FocusRegion.Queue;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                else if (_focusRegion == FocusRegion.Queue && _trackList.ItemCount > 0)
                {
                    _trackList.SelectedIndex = Math.Min(_trackList.ItemCount - 1, _trackList.SelectedIndex + 1);
                    _trackList.ScrollIntoView(_trackList.SelectedIndex);
                    NavigateSoundRequested?.Invoke();
                }
                break;
            case GamepadNavigationAction.Left:
                if (_focusRegion == FocusRegion.Volume)
                {
                    AdjustVolume(-5);
                    NavigateSoundRequested?.Invoke();
                }
                else if (_focusRegion == FocusRegion.Transport)
                {
                    _transportIndex = (_transportIndex + 4) % 5;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                else
                {
                    SwitchSourceTab(-1);
                }
                break;
            case GamepadNavigationAction.Right:
                if (_focusRegion == FocusRegion.Volume)
                {
                    AdjustVolume(5);
                    NavigateSoundRequested?.Invoke();
                }
                else if (_focusRegion == FocusRegion.Transport)
                {
                    _transportIndex = (_transportIndex + 1) % 5;
                    NavigateSoundRequested?.Invoke();
                    HighlightFocusRegion();
                }
                else
                {
                    SwitchSourceTab(1);
                }
                break;
            case GamepadNavigationAction.Play:
                ConfirmSoundRequested?.Invoke();
                if (_focusRegion == FocusRegion.Transport)
                    ActivateTransportButton(_transportIndex);
                else if (_focusRegion == FocusRegion.Volume)
                    ToggleMute();
                else
                    ActivateSelectedTrack();
                break;
        }
    }

    public bool HandleKeyDown(KeyEventArgs e)
    {
        if (!IsVisible) return false;
        switch (e.Key)
        {
            case Key.Escape: Close(); return true;
            case Key.Up: HandleGamepad(GamepadNavigationAction.Up); return true;
            case Key.Down: HandleGamepad(GamepadNavigationAction.Down); return true;
            case Key.Left: HandleGamepad(GamepadNavigationAction.Left); return true;
            case Key.Right: HandleGamepad(GamepadNavigationAction.Right); return true;
            case Key.Enter: HandleGamepad(GamepadNavigationAction.Play); return true;
            case Key.Space: HandlePlayPauseAction(); return true;
            case Key.Tab:
                SwitchSourceTab(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                return true;
            default: return false;
        }
    }

    private void SwitchSourceTab(int delta)
    {
        var available = GetAvailableTabs();
        var idx = Array.IndexOf(available, _activeTab);
        if (idx < 0) idx = 0;
        _activeTab = available[(idx + delta + available.Length) % available.Length];
        NavigateSoundRequested?.Invoke();
        RebuildTabs();
        RebuildTrackList();
        SyncUi();
    }

    private MusicSourceTab[] GetAvailableTabs() => _gameSoundtrackTracks.Count > 0
        ? [MusicSourceTab.Ambient, MusicSourceTab.Local, MusicSourceTab.GameSoundtrack]
        : [MusicSourceTab.Ambient, MusicSourceTab.Local];

    private void RebuildTabs()
    {
        _sourceTabBar.Children.Clear();
        foreach (var tab in GetAvailableTabs())
        {
            var captured = tab;
            var label = tab switch
            {
                MusicSourceTab.Ambient => "Ambient Music",
                MusicSourceTab.Local => $"Local Music ({_localPlayer.Library.LibraryTracks.Count})",
                MusicSourceTab.GameSoundtrack => $"🎮 {_contextGame?.Title ?? "Game"} OST ({_gameSoundtrackTracks.Count})",
                _ => tab.ToString()
            };
            var btn = new Button { Content = label, Padding = new Thickness(12, 6), FontSize = 13 };
            btn.Classes.Set("accent", tab == _activeTab);
            btn.Click += (_, _) =>
            {
                _activeTab = captured;
                RebuildTabs();
                RebuildTrackList();
                SyncUi();
            };
            _sourceTabBar.Children.Add(btn);
        }
    }

    private void RebuildTrackList()
    {
        if (!IsVisible) return;

        var rows = new List<Control>();
        if (_activeTab == MusicSourceTab.Ambient)
        {
            var ambient = _getAmbientState();
            foreach (var opt in AmbientMusicCatalog.Options)
            {
                var isCurrent = !_localPlayer.IsPlaying && ambient.Enabled && ambient.Track.Id == opt.Id;
                rows.Add(BuildTrackRow(isCurrent ? $"▶ {opt.Title}" : opt.Title, "Built-in Console Ambient", isCurrent));
            }
        }
        else
        {
            var list = _activeTab == MusicSourceTab.GameSoundtrack
                ? _gameSoundtrackTracks
                : _localPlayer.Library.LibraryTracks;
            foreach (var t in list)
            {
                var isCurrent = _localPlayer.IsPlaying && _localPlayer.CurrentTrack is { } cur
                    && string.Equals(cur.Path, t.Path, StringComparison.OrdinalIgnoreCase);
                rows.Add(BuildTrackRow(
                    isCurrent ? $"▶ {t.Title}" : t.Title,
                    string.IsNullOrWhiteSpace(t.Artist) ? "Local Track" : t.Artist,
                    isCurrent));
            }
        }

        _trackList.ItemsSource = rows;
        _emptyText.IsVisible = rows.Count == 0;
        if (rows.Count > 0) _trackList.SelectedIndex = 0;
    }

    private static Control BuildTrackRow(string title, string subtitle, bool highlighted) =>
        new StackPanel
        {
            Margin = new Thickness(6, 4),
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = title,
                    FontSize = 14,
                    FontWeight = highlighted ? FontWeight.Bold : FontWeight.Normal,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock
                {
                    Text = subtitle,
                    FontSize = 11,
                    Opacity = 0.72,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };

    private void SyncUi()
    {
        if (!IsVisible) return;
        _updatingUi = true;
        try
        {
            var ambient = _getAmbientState();
            if (_localPlayer.IsPlaying || _localPlayer.IsPaused)
            {
                var t = _localPlayer.CurrentTrack;
                _nowPlayingTitle.Text = t?.Title ?? "Local Music";
                _nowPlayingSub.Text = string.IsNullOrWhiteSpace(t?.Artist)
                    ? (_localPlayer.IsPlaying ? "Playing Local Music" : "Paused")
                    : $"{t.Artist} · {(_localPlayer.IsPlaying ? "Playing" : "Paused")}";
                _playPauseBtn.Content = _localPlayer.IsPlaying ? "⏸ Pause" : "▶ Play";
                UpdateCover(t?.ArtworkPath);
            }
            else
            {
                _nowPlayingTitle.Text = ambient.Track.Title;
                _nowPlayingSub.Text = ambient.Enabled ? "Ambient Music · Playing" : "Ambient Music · Paused";
                _playPauseBtn.Content = ambient.Enabled ? "⏸ Pause" : "▶ Play";
                UpdateCover(null);
            }

            _shuffleBtn.Classes.Set("accent", _localPlayer.ShuffleEnabled);
            _repeatBtn.Content = _localPlayer.RepeatMode switch
            {
                MusicRepeatMode.One => "🔂 One",
                MusicRepeatMode.All => "🔁 All",
                _ => "🔁 Off"
            };
            _repeatBtn.Classes.Set("accent", _localPlayer.RepeatMode != MusicRepeatMode.Off);

            var vol = _localPlayer.IsPlaying || _localPlayer.IsPaused ? _localPlayer.Volume : ambient.Volume;
            var muted = _localPlayer.IsPlaying || _localPlayer.IsPaused ? _localPlayer.IsMuted : ambient.Muted;
            _muteBtn.Content = muted ? "🔇" : "🔊";
            if (Math.Abs(_volumeSlider.Value - vol) >= 0.1)
                _volumeSlider.Value = vol;
            _volumeText.Text = $"{Math.Round(vol):0}%";
            HighlightFocusRegion();
        }
        finally { _updatingUi = false; }
    }

    private void HighlightFocusRegion()
    {
        var transportButtons = new[] { _prevBtn, _playPauseBtn, _nextBtn, _shuffleBtn, _repeatBtn };
        for (var i = 0; i < transportButtons.Length; i++)
            transportButtons[i].BorderThickness = _focusRegion == FocusRegion.Transport && i == _transportIndex
                ? new Thickness(2)
                : new Thickness(1);
        _muteBtn.BorderThickness = _focusRegion == FocusRegion.Volume ? new Thickness(2) : new Thickness(1);
    }

    private void ActivateTransportButton(int idx)
    {
        switch (idx)
        {
            case 0: HandlePrevAction(); break;
            case 1: HandlePlayPauseAction(); break;
            case 2: HandleNextAction(); break;
            case 3: _localPlayer.SetShuffle(!_localPlayer.ShuffleEnabled); SyncUi(); break;
            case 4: _localPlayer.CycleRepeatMode(); SyncUi(); break;
        }
    }

    private void HandlePlayPauseAction()
    {
        if (_localPlayer.IsPlaying || _localPlayer.IsPaused)
        {
            _localPlayer.TogglePlayPause();
        }
        else if (_activeTab == MusicSourceTab.Ambient)
        {
            var ambient = _getAmbientState();
            _setAmbientEnabled(!ambient.Enabled);
        }
        else
        {
            ActivateSelectedTrack();
        }
        SyncUi();
    }

    private void HandleNextAction()
    {
        if (_localPlayer.IsPlaying || _localPlayer.IsPaused)
        {
            _localPlayer.Next(userInitiated: true);
        }
        else
        {
            var options = AmbientMusicCatalog.Options;
            var cur = _getAmbientState().Track;
            var idx = options.ToList().FindIndex(o => o.Id == cur.Id);
            var next = options[(Math.Max(0, idx) + 1) % options.Count];
            _selectAmbientTrack(next);
        }
        RebuildTrackList();
        SyncUi();
    }

    private void HandlePrevAction()
    {
        if (_localPlayer.IsPlaying || _localPlayer.IsPaused)
        {
            _localPlayer.Previous();
        }
        else
        {
            var options = AmbientMusicCatalog.Options;
            var cur = _getAmbientState().Track;
            var idx = options.ToList().FindIndex(o => o.Id == cur.Id);
            var prev = options[(Math.Max(0, idx) - 1 + options.Count) % options.Count];
            _selectAmbientTrack(prev);
        }
        RebuildTrackList();
        SyncUi();
    }

    private void ActivateSelectedTrack()
    {
        var idx = _trackList.SelectedIndex;
        if (idx < 0) return;

        if (_activeTab == MusicSourceTab.Ambient)
        {
            if (idx >= AmbientMusicCatalog.Options.Count) return;
            _localPlayer.Stop();
            _setAmbientEnabled(true);
            _selectAmbientTrack(AmbientMusicCatalog.Options[idx]);
        }
        else if (_activeTab == MusicSourceTab.GameSoundtrack)
        {
            if (idx >= _gameSoundtrackTracks.Count) return;
            _localPlayer.SetQueue(_gameSoundtrackTracks, autoPlay: true, startAtPath: _gameSoundtrackTracks[idx].Path);
        }
        else
        {
            var list = _localPlayer.Library.LibraryTracks;
            if (idx >= list.Count) return;
            _localPlayer.SetQueue(list, autoPlay: true, startAtPath: list[idx].Path);
        }

        RebuildTrackList();
        SyncUi();
    }

    private void AdjustVolume(double delta)
    {
        var ambient = _getAmbientState();
        var current = _localPlayer.IsPlaying || _localPlayer.IsPaused ? _localPlayer.Volume : ambient.Volume;
        var next = Math.Clamp(current + delta, 0, 100);
        ApplyVolume(next, muted: false);
    }

    private void ToggleMute()
    {
        var ambient = _getAmbientState();
        var currentMuted = _localPlayer.IsPlaying || _localPlayer.IsPaused ? _localPlayer.IsMuted : ambient.Muted;
        var currentVol = _localPlayer.IsPlaying || _localPlayer.IsPaused ? _localPlayer.Volume : ambient.Volume;
        ApplyVolume(currentVol, !currentMuted);
    }

    private void ApplyVolume(double volume, bool muted)
    {
        _localPlayer.Volume = volume;
        _localPlayer.IsMuted = muted;
        _setSharedVolume(volume, muted);
        SyncUi();
    }

    private void UpdateCover(string? path)
    {
        if (string.Equals(_loadedCoverPath, path, StringComparison.Ordinal)) return;
        _loadedCoverPath = path;
        _coverImage.Source = null;
        _coverBitmap?.Dispose();
        _coverBitmap = null;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                using var stream = File.OpenRead(path);
                _coverBitmap = Bitmap.DecodeToWidth(stream, 180);
                _coverImage.Source = _coverBitmap;
                _coverImage.IsVisible = true;
                _coverFallback.IsVisible = false;
                return;
            }
            catch { }
        }

        _coverImage.IsVisible = false;
        _coverFallback.IsVisible = true;
    }

    private void RebuildHints()
    {
        _hintsHost.Children.Clear();
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Confirm, "Play / Select"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintItem(_glyphFamily, ConsoleGlyphButton.Back, "Close"));
        _hintsHost.Children.Add(ConsoleGamepadGlyphs.CreateHintPair(_glyphFamily, ConsoleGlyphButton.PrevTab, ConsoleGlyphButton.NextTab, "Ambient / Local"));
    }
}
