using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Media;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Services.Media;

public sealed partial class AudioPlaybackCoordinator : INotifyPropertyChanged, IDisposable
{
    public const int MaximumMusicTracks = 250;
    public const double DefaultMusicVolume = 50;
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".aac", ".flac", ".m4a", ".mid", ".midi", ".mp3", ".wav", ".wma" };
    private const string TracksPreference = "audio.music.tracks";
    private const string TrackDisplayNamesPreference = "audio.music.trackNames";
    private const string GameTracksPreference = "audio.music.gameTracks";
    private const string MusicVolumePreference = "audio.music.volume";
    private const string ShufflePreference = "audio.music.shuffle";
    private const string OnlineArtworkPreference = "audio.music.onlineArtwork";
    private const string MusicMutedPreference = "audio.music.muted";
    private const string DesktopPauseOnFocusPreference = "audio.music.desktop.pauseOnFocusLoss";
    private const string ConsolePauseOnFocusPreference = "audio.music.pauseOnFocusLoss";
    private const string UiSoundsEnabledPreference = "audio.ui.enabled";
    private const string UiSoundsVolumePreference = "audio.ui.volume";
    private const string AmbientEnabledPreference = "audio.ambient.enabled";
    private const string AmbientTrackPreference = "audio.ambient.track";
    private readonly LibraryStore _store;
    private readonly Dispatcher _dispatcher;
    private readonly AudioPlaybackStateMachine _stateMachine = new();
    private readonly Dictionary<long, string> _gameTrackPaths = [];
    private readonly Dictionary<string, TrackDisplayNamePreference> _trackDisplayNames = new(LaunchLess.Core.Platform.FileSystemPaths.Comparer);
    private MediaPlayer? _player;
    private string? _pendingTrackPath;
    private string? _resumeTrackPath;
    private TimeSpan _resumePosition;
    private TimeSpan _pendingPosition;
    private string? _pausedTrackPath;
    private TimeSpan _pausedPosition;
    private long _playbackGeneration;
    private int _profileLoadGeneration;
    private long? _selectedGameId;
    private LocalMusicTrack? _currentTrack;
    private LocalMusicTrack? _selectedTrack;
    private double _musicVolume = DefaultMusicVolume;
    private double _introFactor = 1;
    private DispatcherTimer? _introTimer;
    private readonly System.Diagnostics.Stopwatch _introClock = new();
    public const double DefaultUiSoundVolume = 40;
    private double _uiSoundVolume = DefaultUiSoundVolume;
    private bool _isMuted;
    private bool _shuffleEnabled;
    private bool _onlineArtworkEnabled;
    private readonly MusicShuffleQueue _shuffle = new();
    private bool _isPlaying;
    private bool _desktopPauseOnFocusLoss;
    private bool _consolePauseOnFocusLoss = true;
    private bool _applicationFocused = true;
    private bool _uiSoundsEnabled = true;
    private bool _playWhenOpened;
    private bool _disposed;
    private bool _suppressPlayerEvents;
    private readonly Dictionary<UiSound, MediaPlayer> _uiPlayers = [];
    private readonly Dictionary<UiSound, long> _uiLastPlayed = [];
    private bool _uiSoundsPreparing;
    private CancellationTokenSource? _musicVolumeSave;
    private CancellationTokenSource? _uiVolumeSave;
    private string _statusKey = "AudioMusicStopped";
    private string? _profileId;
    private bool _hasLoadedProfile;
    private bool _ambientEnabled = true;
    private AmbientMusicOption _ambientOption = AmbientMusicCatalog.Options[0];
    private bool _ambientAutoStartPending;
    private bool _userSilencedMusic;
    private bool _consoleActive;
    private DispatcherTimer? _loopTimer;
    private MediaPlayer? _loopNext;
    private MediaPlayer? _loopOutgoing;
    private bool _loopNextReady;
    private bool _loopFading;
    private bool _loopPrepareFailed;
    private TimeSpan _loopFadeLength;
    private double _loopProgress;
    private readonly System.Diagnostics.Stopwatch _loopFadeClock = new();
    private Func<bool>? _applicationFocusProbe;
    private DispatcherTimer? _focusWatchTimer;

    public AudioPlaybackCoordinator(LibraryStore store, Dispatcher? dispatcher = null)
    {
        _store = store;
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    internal void SetApplicationFocusProbe(Func<bool>? probe)
    {
        _applicationFocusProbe = probe;
        UpdateFocusWatchTimer();
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<LocalMusicTrack> MusicTracks { get; } = [];
    public LocalMusicTrack? CurrentTrack => _currentTrack;
    public LocalMusicTrack? SelectedTrack
    {
        get => _selectedTrack;
        set
        {
            if (Equals(_selectedTrack, value)) return;
            _selectedTrack = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedTrack));
            OnPropertyChanged(nameof(CanPlaySelectedTrack));
        }
    }
    public string CurrentTrackLabel => CurrentTrack?.Title ?? LocalizationService.TranslateKey("AudioNoTrack");
    public string MusicStatus => LocalizationService.TranslateKey(_statusKey);
    public string PlayPauseLabel => LocalizationService.TranslateKey(IsPlaying ? "AudioPause" : "AudioPlay");
    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (_isPlaying == value) return;
            _isPlaying = value;
            UpdateFocusWatchTimer();
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlayPauseLabel));
            OnPropertyChanged(nameof(MusicStatus));
        }
    }
    public bool HasSelectedTrack => SelectedTrack is not null && !SelectedTrack.IsAmbient;
    public bool CanPlaySelectedTrack => SelectedTrack?.IsAvailable == true;
    public bool HasMusicTracks => MusicTracks.Count > 0;
    public IReadOnlyList<LocalMusicTrack> ActiveQueue => GetActiveQueue();
    public bool CanShuffle => ActiveQueue.Count > 1;

    public bool ShuffleEnabled
    {
        get => _shuffleEnabled;
        set
        {
            if (_shuffleEnabled == value) return;
            _shuffleEnabled = value;
            _shuffle.Reset();
            OnPropertyChanged();
            _ = SavePreferenceAsync(ShufflePreference, value ? "true" : "false");
        }
    }

    public bool OnlineArtworkEnabled
    {
        get => _onlineArtworkEnabled;
        set
        {
            if (_onlineArtworkEnabled == value) return;
            _onlineArtworkEnabled = value;
            OnPropertyChanged();
            _ = SavePreferenceAsync(OnlineArtworkPreference, value ? "true" : "false");
        }
    }

    private void NotifyQueueChanged()
    {
        OnPropertyChanged(nameof(ActiveQueue));
        OnPropertyChanged(nameof(CanShuffle));
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            if (_isMuted == value) return;
            _isMuted = value;
            ApplyPlayerVolume();
            OnPropertyChanged();
            _ = SavePreferenceAsync(MusicMutedPreference, value ? "true" : "false");
        }
    }
    public double MusicVolume
    {
        get => _musicVolume;
        set
        {
            var normalized = NormalizeVolume(value);
            if (Math.Abs(_musicVolume - normalized) < .01) return;
            _musicVolume = normalized;
            ApplyPlayerVolume();
            OnPropertyChanged();
            ScheduleVolumeSave(MusicVolumePreference, normalized.ToString("0", System.Globalization.CultureInfo.InvariantCulture), uiSound: false);
        }
    }
    public double UiSoundVolume
    {
        get => _uiSoundVolume;
        set
        {
            var normalized = double.IsFinite(value) ? NormalizeVolume(value) : DefaultUiSoundVolume;
            if (Math.Abs(_uiSoundVolume - normalized) < .01) return;
            _uiSoundVolume = normalized;
            OnPropertyChanged();
            ScheduleVolumeSave(UiSoundsVolumePreference, normalized.ToString("0", System.Globalization.CultureInfo.InvariantCulture), uiSound: true);
        }
    }
    public bool DesktopPauseOnFocusLoss
    {
        get => _desktopPauseOnFocusLoss;
        set
        {
            if (_desktopPauseOnFocusLoss == value) return;
            _desktopPauseOnFocusLoss = value;
            OnPropertyChanged();
            _ = SavePreferenceAsync(DesktopPauseOnFocusPreference, value ? "true" : "false");
            if (!_consoleActive) UpdateFocusInterruption();
        }
    }

    public bool ConsolePauseOnFocusLoss
    {
        get => _consolePauseOnFocusLoss;
        set
        {
            if (_consolePauseOnFocusLoss == value) return;
            _consolePauseOnFocusLoss = value;
            OnPropertyChanged();
            _ = SavePreferenceAsync(ConsolePauseOnFocusPreference, value ? "true" : "false");
            if (_consoleActive) UpdateFocusInterruption();
        }
    }

    private bool PauseOnFocusLoss => _consoleActive ? ConsolePauseOnFocusLoss : DesktopPauseOnFocusLoss;

    private void UpdateFocusInterruption()
    {
        if (_disposed) return;
        if (_applicationFocusProbe is { } probe) _applicationFocused = probe();
        if (PauseOnFocusLoss && !_applicationFocused)
            BeginInterruption(AudioInterruptionReason.FocusLoss, stop: false);
        else
            EndInterruption(AudioInterruptionReason.FocusLoss);
        UpdateFocusWatchTimer();
    }
    public bool UiSoundsEnabled
    {
        get => _uiSoundsEnabled;
        set
        {
            if (_uiSoundsEnabled == value) return;
            _uiSoundsEnabled = value;
            OnPropertyChanged();
            _ = SavePreferenceAsync(UiSoundsEnabledPreference, value ? "true" : "false");
        }
    }
    public string SelectedGameMusicLabel
    {
        get
        {
            if (_selectedGameId is not { } gameId || !_gameTrackPaths.TryGetValue(gameId, out var path))
                return LocalizationService.TranslateKey("AudioGameUsesPlaylist");
            var track = MusicTracks.FirstOrDefault(item => PathsEqual(item.Path, path));
            return track?.IsAvailable == true ? track.Title : LocalizationService.TranslateKey("AudioGameTrackMissing");
        }
    }
    public IReadOnlyList<AmbientMusicOption> AmbientMusicOptions => AmbientMusicCatalog.Options;
    public bool AmbientMusicEnabled
    {
        get => _ambientEnabled;
        set
        {
            if (_ambientEnabled == value) return;
            _ambientEnabled = value;
            NotifyQueueChanged();
            OnPropertyChanged();
            _ = SavePreferenceAsync(AmbientEnabledPreference, value ? "true" : "false");
            if (value)
            {
                _userSilencedMusic = false;
                _ambientAutoStartPending = true;
                TryAutoStartAmbient();
            }
            else StopAmbientPlayback();
        }
    }
    public AmbientMusicOption SelectedAmbientOption
    {
        get => _ambientOption;
        set
        {
            var option = value ?? AmbientMusicCatalog.Options[0];
            if (Equals(_ambientOption, option)) return;
            _ambientOption = option;
            NotifyQueueChanged();
            OnPropertyChanged();
            _ = SavePreferenceAsync(AmbientTrackPreference, option.Id);
            ApplyAmbientSelection();
        }
    }
    public bool HasSelectedGameTrack => _selectedGameId is { } gameId && _gameTrackPaths.ContainsKey(gameId);

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var loadGeneration = Interlocked.Increment(ref _profileLoadGeneration);
        var profileId = await _store.GetActiveLocalProfileIdAsync(cancellationToken);
        var preferences = await _store.GetProfilePreferencesAsync(profileId,
            [TracksPreference, TrackDisplayNamesPreference, GameTracksPreference, MusicVolumePreference, MusicMutedPreference,
                DesktopPauseOnFocusPreference, ConsolePauseOnFocusPreference, UiSoundsEnabledPreference, UiSoundsVolumePreference,
                AmbientEnabledPreference, AmbientTrackPreference, ShufflePreference, OnlineArtworkPreference], cancellationToken);
        string? Read(string key) => preferences.TryGetValue(key, out var value) ? value : null;
        if (loadGeneration != Volatile.Read(ref _profileLoadGeneration)) return;
        if (!string.Equals(profileId, await _store.GetActiveLocalProfileIdAsync(cancellationToken), StringComparison.Ordinal)) return;

        var rawTracks = Read(TracksPreference);
        var trackNames = ReadTrackDisplayNames(Read(TrackDisplayNamesPreference));
        var tracks = await Task.Run(() => ReadTracks(rawTracks, trackNames), cancellationToken);
        var gameTracks = ReadGameTracks(Read(GameTracksPreference));
        await _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || loadGeneration != Volatile.Read(ref _profileLoadGeneration)) return;
            if (_hasLoadedProfile && string.Equals(_profileId, profileId, StringComparison.Ordinal)) return;
            var profileChanged = _profileId is not null && !string.Equals(_profileId, profileId, StringComparison.Ordinal);
            var keepPlaying = profileChanged && IsPlaying;
            if (profileChanged)
            {
                Interlocked.Increment(ref _playbackGeneration);
                _playWhenOpened = false;
                ClosePlayer();
                IsPlaying = false;
                SetCurrentTrack(null);
                _pausedTrackPath = null;
                _resumeTrackPath = null;
                _resumePosition = TimeSpan.Zero;
            }
            _profileId = profileId;
            _hasLoadedProfile = true;
            _shuffle.Reset();
            _shuffleEnabled = string.Equals(Read(ShufflePreference), "true", StringComparison.OrdinalIgnoreCase);
            _onlineArtworkEnabled = string.Equals(Read(OnlineArtworkPreference), "true", StringComparison.OrdinalIgnoreCase);
            OnPropertyChanged(nameof(ShuffleEnabled));
            OnPropertyChanged(nameof(OnlineArtworkEnabled));
            _trackDisplayNames.Clear();
            foreach (var (path, preference) in trackNames) _trackDisplayNames[path] = preference;
            MusicTracks.Clear();
            foreach (var track in tracks) MusicTracks.Add(track);
            _gameTrackPaths.Clear();
            foreach (var (gameId, path) in gameTracks) _gameTrackPaths[gameId] = path;
            MusicVolume = ParseVolume(Read(MusicVolumePreference), DefaultMusicVolume);
            UiSoundVolume = ParseVolume(Read(UiSoundsVolumePreference), DefaultUiSoundVolume);
            _isMuted = string.Equals(Read(MusicMutedPreference), "true", StringComparison.OrdinalIgnoreCase);
            _desktopPauseOnFocusLoss = string.Equals(Read(DesktopPauseOnFocusPreference), "true", StringComparison.OrdinalIgnoreCase);
            _consolePauseOnFocusLoss = !string.Equals(Read(ConsolePauseOnFocusPreference), "false", StringComparison.OrdinalIgnoreCase);
            _uiSoundsEnabled = !string.Equals(Read(UiSoundsEnabledPreference), "false", StringComparison.OrdinalIgnoreCase);
            _ambientEnabled = !string.Equals(Read(AmbientEnabledPreference), "false", StringComparison.OrdinalIgnoreCase);
            _ambientOption = AmbientMusicCatalog.Resolve(Read(AmbientTrackPreference));
            OnPropertyChanged(nameof(AmbientMusicEnabled));
            OnPropertyChanged(nameof(SelectedAmbientOption));
            OnPropertyChanged(nameof(IsMuted));
            OnPropertyChanged(nameof(DesktopPauseOnFocusLoss));
            OnPropertyChanged(nameof(ConsolePauseOnFocusLoss));
            OnPropertyChanged(nameof(UiSoundsEnabled));
            OnPropertyChanged(nameof(HasMusicTracks));
            OnPropertyChanged(nameof(SelectedGameMusicLabel));
            OnPropertyChanged(nameof(HasSelectedGameTrack));
            SelectedTrack = MusicTracks.FirstOrDefault();
            UpdateFocusInterruption();
            if (profileChanged && keepPlaying) PlaySelectedGameOrPlaylist(continuePlaying: true);
            TryAutoStartAmbient();
            NotifyQueueChanged();
        }, DispatcherPriority.DataBind, cancellationToken);
    }

    public async Task AddMusicFilesAsync(IEnumerable<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var incoming = paths.Select(path => NormalizeTrackPath(path)).Where(path => path is not null).Cast<string>().Distinct(LaunchLess.Core.Platform.FileSystemPaths.Comparer).ToArray();
        if (incoming.Length == 0) return;

        var prepared = await Task.Run(() =>
            incoming.Select(path => CreateTrack(path, null)).ToArray(), cancellationToken);

        await _dispatcher.InvokeAsync(() =>
        {
            foreach (var track in prepared)
            {
                if (MusicTracks.Any(existing => PathsEqual(existing.Path, track.Path))) continue;
                if (MusicTracks.Count >= MaximumMusicTracks) break;
                var effectiveTrack = _trackDisplayNames.TryGetValue(track.Path, out var saved)
                    ? ApplyDisplayNamePreference(track, saved.Mode, saved.CustomTitle)
                    : track;
                MusicTracks.Add(effectiveTrack);
                SelectedTrack ??= effectiveTrack;
            }
            OnPropertyChanged(nameof(HasMusicTracks));
            if (CurrentTrack is null) SetCurrentTrack(SelectedTrack);
            NotifyQueueChanged();
        }, DispatcherPriority.DataBind, cancellationToken);
        await SaveTracksAsync(cancellationToken);
    }

    public async Task<LocalMusicTrack?> UpdateTrackDisplayNameAsync(
        LocalMusicTrack? track,
        MusicTrackDisplayNameMode mode,
        string? customTitle = null,
        CancellationToken cancellationToken = default)
    {
        if (track is null || track.IsAmbient) return null;
        var normalizedCustom = MusicTrackTitleCleaner.NormalizeCustomTitle(customTitle);
        if (mode == MusicTrackDisplayNameMode.Custom && normalizedCustom is null) return null;

        LocalMusicTrack? updated = null;
        await _dispatcher.InvokeAsync(() =>
        {
            var index = -1;
            for (var i = 0; i < MusicTracks.Count; i++)
            {
                if (PathsEqual(MusicTracks[i].Path, track.Path)) { index = i; break; }
            }
            if (index < 0) return;

            var existing = MusicTracks[index];
            var nextCustom = mode == MusicTrackDisplayNameMode.Custom ? normalizedCustom : existing.CustomTitle;
            updated = ApplyDisplayNamePreference(existing, mode, nextCustom);
            if (mode == MusicTrackDisplayNameMode.Clean && nextCustom is null)
                _trackDisplayNames.Remove(existing.Path);
            else
                _trackDisplayNames[existing.Path] = new TrackDisplayNamePreference(mode, nextCustom);

            var wasSelected = SelectedTrack is not null && PathsEqual(SelectedTrack.Path, existing.Path);
            var wasCurrent = CurrentTrack is not null && PathsEqual(CurrentTrack.Path, existing.Path);
            MusicTracks[index] = updated;
            if (wasSelected) SelectedTrack = updated;
            if (wasCurrent) SetCurrentTrack(updated);
            else OnPropertyChanged(nameof(SelectedGameMusicLabel));
            NotifyQueueChanged();
        }, DispatcherPriority.DataBind, cancellationToken);

        if (updated is not null)
            await SaveTrackDisplayNamesAsync(cancellationToken);
        return updated;
    }

    public async Task RemoveMusicTrackAsync(LocalMusicTrack? track, CancellationToken cancellationToken = default)
    {
        if (track is null) return;
        var removedDisplayName = false;
        await _dispatcher.InvokeAsync(() =>
        {
            var wasCurrent = CurrentTrack is not null && PathsEqual(CurrentTrack.Path, track.Path);
            var wasSelected = SelectedTrack is not null && PathsEqual(SelectedTrack.Path, track.Path);
            MusicTracks.Remove(track);
            removedDisplayName = _trackDisplayNames.Remove(track.Path);
            foreach (var key in _gameTrackPaths.Where(pair => PathsEqual(pair.Value, track.Path)).Select(pair => pair.Key).ToArray())
                _gameTrackPaths.Remove(key);
            if (wasSelected) SelectedTrack = MusicTracks.FirstOrDefault();
            if (wasCurrent)
            {
                var wasPlaying = IsPlaying;
                _stateMachine.CancelAutomaticResume();
                _player?.Stop();
                IsPlaying = false;
                SetCurrentTrack(null);
                if (wasPlaying) PlaySelectedGameOrPlaylist(continuePlaying: true);
            }
            OnPropertyChanged(nameof(HasMusicTracks));
            OnPropertyChanged(nameof(SelectedGameMusicLabel));
            OnPropertyChanged(nameof(HasSelectedGameTrack));
            NotifyQueueChanged();
        }, DispatcherPriority.DataBind, cancellationToken);
        await SaveTracksAsync(cancellationToken);
        if (removedDisplayName) await SaveTrackDisplayNamesAsync(cancellationToken);
        await SaveGameTracksAsync(cancellationToken);
    }

    public void PlayPause()
    {
        if (IsPlaying) PauseByUser();
        else PlayByUser();
    }

    public void PlayByUser(bool resumePaused = true)
    {
        _userSilencedMusic = false;
        _stateMachine.CancelAutomaticResume();
        if (IsFocusBlocked() || _stateMachine.IsInterrupted)
        {
            SetStatus("AudioPausedUntilReturn");
            return;
        }
        if (resumePaused && _pausedTrackPath is { } path
            && GetActiveQueue().FirstOrDefault(track => PathsEqual(track.Path, path)) is { } pausedTrack)
        {
            if (_player is { Source: { IsFile: true } source } player && PathsEqual(source.LocalPath, path)
                && GetPlaybackProgress().Duration > TimeSpan.Zero)
            {
                try
                {
                    player.Play();
                    _pausedTrackPath = null;
                    IsPlaying = true;
                    SetStatus("AudioMusicPlaying");
                    if (pausedTrack.IsAmbient) StartLoopWatch();
                    return;
                }
                catch (InvalidOperationException) { }
            }

            OpenTrack(pausedTrack, _pausedPosition, play: true);
            return;
        }
        if (SelectedTrack?.IsAvailable == true && (_selectedGameId is null || !_gameTrackPaths.ContainsKey(_selectedGameId.Value)))
            OpenTrack(SelectedTrack, TimeSpan.Zero, play: true);
        else PlaySelectedGameOrPlaylist(continuePlaying: true);
    }

    public void PauseByUser()
    {
        _userSilencedMusic = true;
        _ambientAutoStartPending = false;
        _stateMachine.CancelAutomaticResume();
        if (_player is not null && CurrentTrack is { } track)
        {
            _pausedTrackPath = track.Path;
            var position = CurrentPosition;
            _pausedPosition = position > TimeSpan.Zero ? position : _pendingPosition;
        }
        _playWhenOpened = false;
        CancelLoop();
        if (_player is not null)
        {
            try { _player.Pause(); }
            catch (InvalidOperationException) { }
        }
        IsPlaying = false;
        SetStatus("AudioMusicPaused");
    }

    public void StopByUser()
    {
        _userSilencedMusic = true;
        _ambientAutoStartPending = false;
        _stateMachine.CancelAutomaticResume();
        _playWhenOpened = false;
        CancelLoop();
        try { _player?.Stop(); }
        catch (InvalidOperationException) { }
        _pausedTrackPath = null;
        _pendingPosition = TimeSpan.Zero;
        _resumeTrackPath = null;
        _resumePosition = TimeSpan.Zero;
        IsPlaying = false;
        SetStatus("AudioMusicStopped");
    }

    public void Next() => Skip(1);
    public void Previous() => Skip(-1);

    public void SetApplicationFocused(bool focused)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(() => SetApplicationFocused(focused)));
            return;
        }
        if (_disposed) return;
        if (focused && PauseOnFocusLoss && _applicationFocusProbe is { } probe && !probe()) focused = false;
        if (!focused)
        {
            var wasFocused = _applicationFocused;
            _applicationFocused = false;
            if (PauseOnFocusLoss && (wasFocused || !_stateMachine.IsInterrupted || IsPlaying || _player is not null || _playWhenOpened))
                BeginInterruption(AudioInterruptionReason.FocusLoss, stop: false);
            return;
        }
        var changed = !_applicationFocused;
        _applicationFocused = true;
        if (PauseOnFocusLoss && (changed || _stateMachine.IsInterrupted))
            EndInterruption(AudioInterruptionReason.FocusLoss);
    }

    public void SelectGame(long? gameId)
    {
        if (_selectedGameId == gameId) return;
        _selectedGameId = gameId;
        NotifyQueueChanged();
        OnPropertyChanged(nameof(SelectedGameMusicLabel));
        OnPropertyChanged(nameof(HasSelectedGameTrack));
        if (_stateMachine.IsInterrupted)
        {
            UpdatePendingResumeTrack();
            return;
        }
        PlaySelectedGameOrPlaylist(continuePlaying: IsPlaying);
    }

    public async Task AssignCurrentTrackToGameAsync(long gameId, CancellationToken cancellationToken = default)
    {
        var track = CurrentTrack ?? SelectedTrack;
        if (track is null || !MusicTracks.Any(item => PathsEqual(item.Path, track.Path))) return;
        _gameTrackPaths[gameId] = track.Path;
        NotifyQueueChanged();
        OnPropertyChanged(nameof(SelectedGameMusicLabel));
        OnPropertyChanged(nameof(HasSelectedGameTrack));
        await SaveGameTracksAsync(cancellationToken);
        if (_stateMachine.IsInterrupted)
        {
            if (_selectedGameId == gameId) UpdatePendingResumeTrack();
            return;
        }
        if (_selectedGameId == gameId) PlaySelectedGameOrPlaylist(continuePlaying: IsPlaying);
    }

    public async Task ClearGameTrackForSelectedGameAsync(CancellationToken cancellationToken = default)
    {
        if (_selectedGameId is not { } gameId || !_gameTrackPaths.Remove(gameId)) return;
        NotifyQueueChanged();
        OnPropertyChanged(nameof(SelectedGameMusicLabel));
        OnPropertyChanged(nameof(HasSelectedGameTrack));
        await SaveGameTracksAsync(cancellationToken);
        if (_stateMachine.IsInterrupted)
        {
            UpdatePendingResumeTrack();
            return;
        }
        PlaySelectedGameOrPlaylist(continuePlaying: IsPlaying);
    }

    public IDisposable SuspendForVideo()
    {
        BeginInterruption(AudioInterruptionReason.Video, stop: false);
        return new InterruptionLease(this, AudioInterruptionReason.Video);
    }

    public void BeginGameLaunch()
    {
        PlayUiSound(UiSound.Launch);
        BeginInterruption(AudioInterruptionReason.GameLaunch, stop: true);
    }

    public void HandleGameLaunchChanged(GameLaunchSnapshot snapshot)
    {
        if (snapshot.State == GameLaunchState.Running) PlayUiSound(UiSound.Ready);
        if (snapshot.State is GameLaunchState.Ended or GameLaunchState.Interrupted or GameLaunchState.Failed or GameLaunchState.TimedOut)
            EndInterruption(AudioInterruptionReason.GameLaunch);
    }

    /// <summary>Console opened: desktop music stops cleanly, and Console's own music and interface sounds may play from now on.</summary>
    public void EnterConsole()
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(EnterConsole));
            return;
        }
        var enteringFromDesktop = !_consoleActive;
        if (enteringFromDesktop) StopDesktopMusicOnConsoleEntry();
        _consoleActive = true;
        NotifyQueueChanged();
        UpdateFocusInterruption();
        _ = PrepareUiSoundsAsync();
    }

    private void StopDesktopMusicOnConsoleEntry()
    {
        if (!IsPlaying && _player is null && !_playWhenOpened && _pausedTrackPath is null && _resumeTrackPath is null)
            return;
        Interlocked.Increment(ref _playbackGeneration);
        _playWhenOpened = false;
        _ambientAutoStartPending = false;
        _stateMachine.CancelAutomaticResume();
        ClosePlayer();
        _pausedTrackPath = null;
        _pendingTrackPath = null;
        _pendingPosition = TimeSpan.Zero;
        _resumeTrackPath = null;
        _resumePosition = TimeSpan.Zero;
        IsPlaying = false;
        SetStatus("AudioMusicStopped");
    }

    /// <summary>
    /// Plays one of Console's interface sounds. They belong to Console only, stay silent while another application is in front
    /// (except the launch and ready cues, which accompany the game), and a cue repeated within a few milliseconds plays once.
    /// </summary>
    public void PlayUiSound(UiSound sound)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(() => PlayUiSound(sound)));
            return;
        }
        if (_disposed || !_consoleActive || !UiSoundsEnabled || UiSoundVolume <= 0) return;
        if (sound is not (UiSound.Launch or UiSound.Ready) && (!_applicationFocused || (_applicationFocusProbe is { } probe && !probe()))) return;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_uiLastPlayed.TryGetValue(sound, out var last)
            && System.Diagnostics.Stopwatch.GetElapsedTime(last, now) < UiSoundTiming.MinimumGap(sound)) return;
        if (!_uiPlayers.TryGetValue(sound, out var player))
        {
            _ = PrepareUiSoundsAsync();
            return;
        }
        _uiLastPlayed[sound] = now;
        try
        {
            player.Volume = Math.Clamp(UiSoundVolume / 100d * UiSoundTiming.Gain(sound), 0, 1);
            player.Stop();
            player.Position = TimeSpan.Zero;
            player.Play();
        }
        catch (InvalidOperationException) { }
    }

    private async Task PrepareUiSoundsAsync()
    {
        if (_uiSoundsPreparing || _disposed || _uiPlayers.Count == Enum.GetValues<UiSound>().Length) return;
        _uiSoundsPreparing = true;
        try
        {
            var files = await Task.Run(UiSoundFiles.Write);
            if (_disposed) return;
            foreach (var (sound, path) in files)
            {
                if (_uiPlayers.ContainsKey(sound)) continue;
                var player = new MediaPlayer { Volume = 0 };
                player.Open(new Uri(path, UriKind.Absolute));
                _uiPlayers[sound] = player;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally { _uiSoundsPreparing = false; }
    }

    public static bool IsSupportedMusicPath(string? path) => !string.IsNullOrWhiteSpace(path)
        && SupportedExtensions.Contains(System.IO.Path.GetExtension(path));

    public static double NormalizeVolume(double value) => double.IsFinite(value) ? Math.Clamp(value, 0, 100) : DefaultMusicVolume;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _playbackGeneration);
        Interlocked.Increment(ref _profileLoadGeneration);
        void CloseOnDispatcher()
        {
            ClosePlayer();
            _loopTimer = null;
            _focusWatchTimer?.Stop();
            _focusWatchTimer = null;
            StopIntroFade();
            foreach (var player in _uiPlayers.Values)
            {
                try { player.Stop(); player.Close(); } catch (InvalidOperationException) { }
            }
            _uiPlayers.Clear();
        }
        if (_dispatcher.CheckAccess()) CloseOnDispatcher();
        else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished
            && (_player is not null || _loopNext is not null || _loopOutgoing is not null
                || _loopTimer is not null || _focusWatchTimer is not null || _introTimer is not null
                || _uiPlayers.Count > 0))
        {
            if (ReferenceEquals(Application.Current?.Dispatcher, _dispatcher)) _dispatcher.Invoke(CloseOnDispatcher);
            else _ = _dispatcher.BeginInvoke(CloseOnDispatcher);
        }
        _stateMachine.Reset();
        try { _musicVolumeSave?.Cancel(); } catch (ObjectDisposedException) { }
        try { _uiVolumeSave?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private bool IsFocusBlocked()
    {
        if (!PauseOnFocusLoss) return false;
        if (_applicationFocusProbe is { } probe && !probe())
        {
            SetApplicationFocused(false);
            return true;
        }
        if (!_applicationFocused)
        {
            if (!_stateMachine.IsInterrupted || IsPlaying || _player is not null || _playWhenOpened)
                BeginInterruption(AudioInterruptionReason.FocusLoss, stop: false);
            return true;
        }
        return false;
    }

    private void UpdateFocusWatchTimer()
    {
        if (_disposed || !_dispatcher.CheckAccess()) return;
        var shouldWatch = IsPlaying && PauseOnFocusLoss && _applicationFocusProbe is not null;
        if (!shouldWatch)
        {
            _focusWatchTimer?.Stop();
            return;
        }
        if (_focusWatchTimer is null)
        {
            _focusWatchTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(500), DispatcherPriority.Background, (_, _) =>
            {
                if (_disposed || !IsPlaying || !PauseOnFocusLoss || _applicationFocusProbe is null)
                {
                    _focusWatchTimer?.Stop();
                    return;
                }
                IsFocusBlocked();
            }, _dispatcher);
        }
        else if (!_focusWatchTimer.IsEnabled) _focusWatchTimer.Start();
    }

    private void BeginInterruption(AudioInterruptionReason reason, bool stop)
    {
        if (!_dispatcher.CheckAccess()) { _dispatcher.Invoke(() => BeginInterruption(reason, stop)); return; }
        if (_disposed) return;
        if (!_stateMachine.IsInterrupted)
        {
            _resumeTrackPath = CurrentTrack?.Path;
            var currentPosition = CurrentPosition;
            _resumePosition = currentPosition > TimeSpan.Zero ? currentPosition : _pendingPosition;
        }
        _stateMachine.Begin(reason, IsPlaying);
        _playWhenOpened = false;
        CancelLoop();
        StopIntroFade();
        if (stop || reason == AudioInterruptionReason.FocusLoss)
        {
            Interlocked.Increment(ref _playbackGeneration);
            ClosePlayer();
        }
        else
        {
            try { _player?.Pause(); } catch (InvalidOperationException) { }
        }
        IsPlaying = false;
        SetStatus(stop ? "AudioMusicStopped" : "AudioMusicPaused");
    }

    private void EndInterruption(AudioInterruptionReason reason)
    {
        if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(new Action(() => EndInterruption(reason))); return; }
        if (_disposed) return;
        if (reason != AudioInterruptionReason.FocusLoss && PauseOnFocusLoss && _applicationFocusProbe is { } probe && !probe())
            SetApplicationFocused(false);
        var shouldResume = _stateMachine.End(reason);
        if (!shouldResume)
        {
            TryAutoStartAmbient();
            return;
        }
        if (IsFocusBlocked()) return;
        var resumePath = _resumeTrackPath;
        var track = resumePath is null ? null
            : MusicTracks.FirstOrDefault(item => PathsEqual(item.Path, resumePath))
                ?? GetActiveQueue().FirstOrDefault(item => item.IsAmbient && PathsEqual(item.Path, resumePath));
        _resumeTrackPath = null;
        var position = _resumePosition;
        _resumePosition = TimeSpan.Zero;
        if (track?.IsAvailable == true) OpenTrack(track, position, play: true);
        else if (_selectedGameId is not null || MusicTracks.Count > 0) PlaySelectedGameOrPlaylist(continuePlaying: true);
    }

    public void PlayQueueTrack(LocalMusicTrack track)
    {
        if (_stateMachine.IsInterrupted || IsFocusBlocked()) return;
        var queue = GetActiveQueue();
        var match = queue.FirstOrDefault(item => PathsEqual(item.Path, track.Path));
        if (match is null) { NotifyQueueChanged(); return; }
        _userSilencedMusic = false;
        _stateMachine.CancelAutomaticResume();
        SelectedTrack = match;
        OpenTrack(match, TimeSpan.Zero, play: true);
    }

    private void Skip(int direction, bool automatic = false)
    {
        if (_stateMachine.IsInterrupted || IsFocusBlocked()) return;
        var queue = GetActiveQueue();
        if (queue.Length == 0)
        {
            if (automatic) IsPlaying = false;
            SetStatus(automatic ? "AudioMusicStopped" : "AudioNoAvailableTracks");
            NotifyQueueChanged();
            return;
        }

        LocalMusicTrack next;
        if (ShuffleEnabled && queue.Length > 1)
        {
            var path = _shuffle.Move(queue, CurrentTrack?.Path, direction);
            if (path is null) return;
            next = queue.First(item => PathsEqual(item.Path, path));
        }
        else
        {
            var index = CurrentTrack is null ? -1 : Array.FindIndex(queue, item => PathsEqual(item.Path, CurrentTrack.Path));
            next = queue[index < 0 ? 0 : (index + direction + queue.Length) % queue.Length];
        }

        if (!automatic) _stateMachine.CancelAutomaticResume();
        SelectedTrack = next;
        OpenTrack(next, TimeSpan.Zero, play: true);
    }

    private void PlaySelectedGameOrPlaylist(bool continuePlaying = false)
    {
        if (_stateMachine.IsInterrupted || (continuePlaying && IsFocusBlocked())) return;
        var queue = GetActiveQueue();
        var previousTrack = CurrentTrack;
        var previousPosition = CurrentPosition;
        var track = previousTrack is null ? null : queue.FirstOrDefault(item => PathsEqual(item.Path, previousTrack.Path));
        track ??= queue.FirstOrDefault();
        if (track is null)
        {
            CancelLoop();
            try { _player?.Stop(); } catch (InvalidOperationException) { }
            SetCurrentTrack(null);
            IsPlaying = false;
            SetStatus(MusicTracks.Count == 0 ? "AudioNoTracks" : "AudioNoAvailableTracks");
            return;
        }
        var sameTrack = previousTrack is not null && PathsEqual(track.Path, previousTrack.Path);
        if (continuePlaying && IsPlaying && sameTrack && _player is not null)
        {
            SetCurrentTrack(track);
            return;
        }
        if (continuePlaying) OpenTrack(track, sameTrack ? previousPosition : TimeSpan.Zero, play: true);
        else SetCurrentTrack(track);
    }


    private void UpdatePendingResumeTrack()
    {
        if (!_stateMachine.IsInterrupted) return;
        var previousTrack = CurrentTrack;
        var candidate = GetActiveQueue().FirstOrDefault();
        if (candidate is null) return;
        _resumeTrackPath = candidate.Path;
        if (previousTrack is null || !PathsEqual(previousTrack.Path, candidate.Path)) _resumePosition = TimeSpan.Zero;
        SetCurrentTrack(candidate);
    }

    private LocalMusicTrack[] GetActiveQueue()
    {
        if (_selectedGameId is { } gameId && _gameTrackPaths.TryGetValue(gameId, out var path)
            && MusicTracks.FirstOrDefault(track => PathsEqual(track.Path, path) && track.IsAvailable) is { } assigned)
            return [assigned];
        var own = MusicTracks.Where(track => track.IsAvailable).ToArray();
        if (own.Length > 0 || !_consoleActive || !_ambientEnabled || !_ambientOption.IsAvailable) return own;
        return [_ambientOption.ToTrack()];
    }

    private void OpenTrack(LocalMusicTrack track, TimeSpan position, bool play)
    {
        if (_stateMachine.IsInterrupted || (play && IsFocusBlocked())) return;
        if (!track.IsAvailable)
        {
            IsPlaying = false;
            SetStatus("AudioTrackUnavailable");
            return;
        }
        var queue = GetActiveQueue();
        if (!queue.Any(item => PathsEqual(item.Path, track.Path)) && _selectedGameId is null)
            queue = MusicTracks.Where(item => item.IsAvailable).ToArray();
        _pausedTrackPath = null;
        var generation = Interlocked.Increment(ref _playbackGeneration);
        EnsurePlayer(generation);
        _playWhenOpened = play;
        _pendingTrackPath = track.Path;
        _pendingPosition = position;
        if (ShuffleEnabled && queue.Length > 1) _shuffle.Record(queue, CurrentTrack?.Path, track.Path);
        SetCurrentTrack(track);
        _player!.Volume = EffectiveVolume;
        _suppressPlayerEvents = true;
        try
        {
            _player.Stop();
            _player.Close();
            _player.Open(new Uri(track.Path, UriKind.Absolute));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UriFormatException or InvalidOperationException or NotSupportedException)
        {
            _suppressPlayerEvents = false;
            _playWhenOpened = false;
            IsPlaying = false;
            SetStatus("AudioTrackUnavailable");
            return;
        }
        finally { _suppressPlayerEvents = false; }
        if (play)
        {
            IsPlaying = true;
            SetStatus("AudioMusicPlaying");
        }
    }

    private void EnsurePlayer(long generation)
    {
        ClosePlayer();
        var player = new MediaPlayer();
        _player = player;
        player.MediaOpened += (sender, args) => Player_MediaOpened(sender, args, generation);
        player.MediaEnded += (sender, args) => Player_MediaEnded(sender, args, generation);
        player.MediaFailed += (sender, args) => Player_MediaFailed(sender, args, generation);
    }

    private void Player_MediaOpened(object? sender, EventArgs e, long generation)
    {
        if (_disposed || generation != Volatile.Read(ref _playbackGeneration) || _suppressPlayerEvents
            || !ReferenceEquals(sender, _player) || _player?.Source is not { IsFile: true } source
            || _pendingTrackPath is null || !PathsEqual(source.LocalPath, _pendingTrackPath)) return;
        try
        {
            if (_pendingPosition > TimeSpan.Zero) _player.Position = _pendingPosition;
            if (_playWhenOpened && !_stateMachine.IsInterrupted && !IsFocusBlocked())
            {
                _player.Volume = EffectiveVolume;
                _player.Play();
                IsPlaying = true;
                SetStatus("AudioMusicPlaying");
                if (CurrentTrack?.IsAmbient == true) StartLoopWatch();
            }
            else IsPlaying = false;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            IsPlaying = false;
            SetStatus("AudioTrackPlaybackFailed");
        }
        _pendingPosition = TimeSpan.Zero;
    }

    private void Player_MediaEnded(object? sender, EventArgs e, long generation)
    {
        if (_disposed || generation != Volatile.Read(ref _playbackGeneration) || _suppressPlayerEvents
            || !ReferenceEquals(sender, _player) || _stateMachine.IsInterrupted) return;
        Skip(1, automatic: true);
    }

    private void Player_MediaFailed(object? sender, ExceptionEventArgs e, long generation)
    {
        if (_disposed || generation != Volatile.Read(ref _playbackGeneration) || _suppressPlayerEvents
            || !ReferenceEquals(sender, _player)) return;
        _playWhenOpened = false;
        IsPlaying = false;
        SetStatus("AudioTrackPlaybackFailed");
    }

    public (TimeSpan Position, TimeSpan Duration) GetPlaybackProgress()
    {
        try
        {
            if (_player?.NaturalDuration is { HasTimeSpan: true } duration)
                return (CurrentPosition, duration.TimeSpan);
        }
        catch (InvalidOperationException) { }
        return (TimeSpan.Zero, TimeSpan.Zero);
    }

    public void Seek(TimeSpan position)
    {
        var (_, duration) = GetPlaybackProgress();
        if (_stateMachine.IsInterrupted || _player is null || duration <= TimeSpan.Zero) return;
        var target = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, duration.Ticks));
        try
        {
            CancelLoop();
            _player.Position = target;
            if (_pausedTrackPath is not null) _pausedPosition = target;
            if (IsPlaying && CurrentTrack?.IsAmbient == true) StartLoopWatch();
        }
        catch (InvalidOperationException) { }
    }

    private TimeSpan CurrentPosition
    {
        get
        {
            try { return _player?.Position ?? TimeSpan.Zero; }
            catch (InvalidOperationException) { return TimeSpan.Zero; }
        }
    }

    private void SetCurrentTrack(LocalMusicTrack? track)
    {
        if (Equals(_currentTrack, track)) return;
        if (_pausedTrackPath is { } pausedPath && (track is null || !PathsEqual(pausedPath, track.Path)))
            _pausedTrackPath = null;
        _currentTrack = track;
        OnPropertyChanged(nameof(CurrentTrack));
        OnPropertyChanged(nameof(CurrentTrackLabel));
        OnPropertyChanged(nameof(SelectedGameMusicLabel));
    }

    private void ApplyPlayerVolume()
    {
        var volume = EffectiveVolume;
        try
        {
            if (_loopFading)
            {
                var (incoming, outgoing) = AmbientLoop.Gains(_loopProgress);
                if (_player is not null) _player.Volume = volume * incoming;
                if (_loopOutgoing is not null) _loopOutgoing.Volume = volume * outgoing;
            }
            else if (_player is not null) _player.Volume = volume;
        }
        catch (InvalidOperationException) { }
    }

    private double EffectiveVolume => IsMuted ? 0 : AmbientIntro.Level(MusicVolume, _introFactor) / 100d;

    private void SetStatus(string key)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(() => SetStatus(key)));
            return;
        }
        _statusKey = key;
        OnPropertyChanged(nameof(MusicStatus));
    }

    private void ClosePlayer()
    {
        CancelLoop();
        if (_player is null) return;
        var player = _player;
        _suppressPlayerEvents = true;
        try
        {
            player.Stop();
            player.Close();
        }
        catch (InvalidOperationException) { }
        _player = null;
        _suppressPlayerEvents = false;
    }

}
