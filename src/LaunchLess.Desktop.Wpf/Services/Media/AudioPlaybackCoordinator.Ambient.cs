using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Services.Media;

public sealed partial class AudioPlaybackCoordinator
{
    /// <summary>Console is open: the ambient music may play, and starts unless the user silenced the music.</summary>
    public void StartAmbientWhenReady()
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(StartAmbientWhenReady));
            return;
        }
        if (!_consoleActive) EnterConsole();
        if (_userSilencedMusic) return;
        _ambientAutoStartPending = true;
        TryAutoStartAmbient();
    }

    private void TryAutoStartAmbient()
    {
        if (!_ambientAutoStartPending || _disposed) return;
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(TryAutoStartAmbient));
            return;
        }
        if (!_hasLoadedProfile || _stateMachine.IsInterrupted || IsFocusBlocked()) return;
        _ambientAutoStartPending = false;
        if (IsPlaying || _userSilencedMusic || !_ambientEnabled) return;
        if (GetActiveQueue() is not [{ IsAmbient: true } ambient]) return;
        StopIntroFade();
        _introFactor = AmbientIntro.Factor;
        OpenTrack(ambient, TimeSpan.Zero, play: true);
    }

    /// <summary>Console closed: the ambient music belongs to Console only, so it stops; the desktop keeps the user's own playlist.</summary>
    public void LeaveConsole()
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(LeaveConsole));
            return;
        }
        _consoleActive = false;
        NotifyQueueChanged();
        foreach (var player in _uiPlayers.Values)
        {
            try { player.Stop(); } catch (InvalidOperationException) { }
        }
        SettleAmbientVolume(immediate: true);
        StopAmbientPlayback();
        UpdateFocusInterruption();
    }

    /// <summary>Lowers the louder start-up level of the ambient music to the user's volume.</summary>
    public void SettleAmbientVolume(bool immediate = false)
    {
        if (!_dispatcher.CheckAccess())
        {
            if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(() => SettleAmbientVolume(immediate)));
            return;
        }
        if (_disposed || _introFactor <= 1) return;
        if (immediate)
        {
            StopIntroFade();
            _introFactor = 1;
            ApplyPlayerVolume();
            return;
        }
        if (_introTimer is not null) return;
        _introClock.Restart();
        _introTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(40), DispatcherPriority.Normal, (_, _) =>
        {
            var progress = _introClock.Elapsed.TotalMilliseconds / AmbientIntro.Duration.TotalMilliseconds;
            _introFactor = AmbientIntro.FactorAt(progress);
            ApplyPlayerVolume();
            if (progress >= 1) StopIntroFade();
        }, _dispatcher);
    }

    private void StopIntroFade()
    {
        _introTimer?.Stop();
        _introTimer = null;
        _introClock.Reset();
    }

    private void ApplyAmbientSelection()
    {
        if (CurrentTrack?.IsAmbient != true) return;
        if (_stateMachine.IsInterrupted)
        {
            UpdatePendingResumeTrack();
            return;
        }
        if (GetActiveQueue() is not [{ IsAmbient: true } ambient]) return;
        if (IsPlaying) OpenTrack(ambient, TimeSpan.Zero, play: true);
        else SetCurrentTrack(ambient);
    }

    private void StopAmbientPlayback()
    {
        _ambientAutoStartPending = false;
        if (CurrentTrack?.IsAmbient != true) return;
        CancelLoop();
        _stateMachine.CancelAutomaticResume();
        _playWhenOpened = false;
        _suppressPlayerEvents = true;
        try { _player?.Stop(); } catch (InvalidOperationException) { }
        _suppressPlayerEvents = false;
        _resumeTrackPath = null;
        _resumePosition = TimeSpan.Zero;
        IsPlaying = false;
        SetCurrentTrack(null);
        SetStatus("AudioMusicStopped");
    }

    private void StartLoopWatch()
    {
        if (_disposed) return;
        if (_loopTimer is null)
            _loopTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Normal, (_, _) => LoopTick(), _dispatcher);
        else _loopTimer.Start();
    }

    private void LoopTick()
    {
        if (_disposed || _player is null || !IsPlaying || _stateMachine.IsInterrupted || CurrentTrack?.IsAmbient != true)
        {
            CancelLoop();
            return;
        }
        if (_loopFading)
        {
            AdvanceCrossfade();
            return;
        }
        TimeSpan length;
        TimeSpan position;
        try
        {
            var duration = _player.NaturalDuration;
            if (!duration.HasTimeSpan) return;
            length = AmbientMusicCatalog.LoopLength(CurrentTrack!.Path, duration.TimeSpan);
            position = _player.Position;
        }
        catch (InvalidOperationException) { return; }
        var fade = AmbientLoop.CrossfadeLength(length);
        if (fade <= TimeSpan.Zero) return;
        var remaining = length - position;
        if (_loopNext is null && !_loopPrepareFailed && AmbientLoop.ShouldPrepare(remaining, fade)) PrepareLoopPlayer();
        if (_loopNextReady && AmbientLoop.ShouldStart(remaining, fade)) BeginCrossfade(fade);
    }

    private void PrepareLoopPlayer()
    {
        if (CurrentTrack is not { } track) return;
        var generation = Volatile.Read(ref _playbackGeneration);
        var player = new MediaPlayer { Volume = 0 };
        player.MediaOpened += (sender, _) =>
        {
            if (ReferenceEquals(sender, _loopNext)) _loopNextReady = true;
        };
        player.MediaEnded += (sender, args) => Player_MediaEnded(sender, args, generation);
        player.MediaFailed += (sender, args) =>
        {
            if (ReferenceEquals(sender, _loopNext))
            {
                var failed = _loopNext;
                _loopNext = null;
                _loopNextReady = false;
                _loopPrepareFailed = true;
                CloseLoopPlayer(failed);
            }
            else Player_MediaFailed(sender, args, generation);
        };
        _loopNext = player;
        _loopNextReady = false;
        try { player.Open(new Uri(track.Path, UriKind.Absolute)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or UriFormatException or InvalidOperationException or NotSupportedException)
        {
            _loopNext = null;
            _loopPrepareFailed = true;
            CloseLoopPlayer(player);
        }
    }

    private void BeginCrossfade(TimeSpan fade)
    {
        if (_loopNext is not { } incoming || _player is null || IsFocusBlocked()) return;
        _loopOutgoing = _player;
        _player = incoming;
        _loopNext = null;
        _loopNextReady = false;
        _loopFadeLength = fade;
        _loopProgress = 0;
        _loopFading = true;
        _loopFadeClock.Restart();
        ApplyPlayerVolume();
        try { incoming.Play(); }
        catch (InvalidOperationException) { CancelLoop(); }
    }

    private void AdvanceCrossfade()
    {
        var progress = _loopFadeLength > TimeSpan.Zero ? _loopFadeClock.Elapsed.TotalMilliseconds / _loopFadeLength.TotalMilliseconds : 1;
        _loopProgress = Math.Clamp(progress, 0, 1);
        ApplyPlayerVolume();
        if (progress < 1) return;
        var outgoing = _loopOutgoing;
        _loopOutgoing = null;
        _loopFading = false;
        _loopProgress = 0;
        _loopPrepareFailed = false;
        _loopFadeClock.Reset();
        CloseLoopPlayer(outgoing);
        ApplyPlayerVolume();
    }

    private void CancelLoop()
    {
        _loopTimer?.Stop();
        var next = _loopNext;
        var outgoing = _loopOutgoing;
        var wasFading = _loopFading;
        _loopNext = null;
        _loopOutgoing = null;
        _loopNextReady = false;
        _loopPrepareFailed = false;
        _loopFading = false;
        _loopProgress = 0;
        _loopFadeClock.Reset();
        CloseLoopPlayer(next);
        CloseLoopPlayer(outgoing);
        if (wasFading) ApplyPlayerVolume();
    }

    private static void CloseLoopPlayer(MediaPlayer? player)
    {
        if (player is null) return;
        try
        {
            player.Stop();
            player.Close();
        }
        catch (InvalidOperationException) { }
    }

    private async Task SaveTracksAsync(CancellationToken cancellationToken)
    {
        var tracks = MusicTracks.Select(track => track.Path).ToArray();
        await SaveAudioPreferenceAsync(TracksPreference, JsonSerializer.Serialize(tracks), cancellationToken);
    }

    private async Task SaveTrackDisplayNamesAsync(CancellationToken cancellationToken)
    {
        var payload = _trackDisplayNames.ToDictionary(
            pair => pair.Key,
            pair => new StoredTrackDisplayName(FormatDisplayNameMode(pair.Value.Mode), pair.Value.CustomTitle));
        await SaveAudioPreferenceAsync(TrackDisplayNamesPreference, JsonSerializer.Serialize(payload), cancellationToken);
    }

    private async Task SaveGameTracksAsync(CancellationToken cancellationToken)
    {
        var tracks = _gameTrackPaths.ToDictionary(pair => pair.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), pair => pair.Value);
        await SaveAudioPreferenceAsync(GameTracksPreference, JsonSerializer.Serialize(tracks), cancellationToken);
    }

    private async Task SavePreferenceAsync(string key, string value)
    {
        try { await SaveAudioPreferenceAsync(key, value); }
        catch (OperationCanceledException) { }
        catch { SetStatus("AudioSettingsSaveFailed"); }
    }

    private void ScheduleVolumeSave(string key, string value, bool uiSound)
    {
        if (_disposed) return;
        var cancellation = new CancellationTokenSource();
        var previous = uiSound ? _uiVolumeSave : _musicVolumeSave;
        if (uiSound) _uiVolumeSave = cancellation;
        else _musicVolumeSave = cancellation;
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
        _ = SaveVolumeAfterDelayAsync(key, value, uiSound, cancellation);
    }

    private async Task SaveVolumeAfterDelayAsync(string key, string value, bool uiSound, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(250, cancellation.Token);
            var profileId = _profileId ?? await _store.GetActiveLocalProfileIdAsync(cancellation.Token);
            await _store.SetProfilePreferenceAsync(profileId, key, value, cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch { if (!_disposed) SetStatus("AudioSettingsSaveFailed"); }
        finally
        {
            if (uiSound && ReferenceEquals(_uiVolumeSave, cancellation)) _uiVolumeSave = null;
            else if (!uiSound && ReferenceEquals(_musicVolumeSave, cancellation)) _musicVolumeSave = null;
            cancellation.Dispose();
        }
    }

    private async Task SaveAudioPreferenceAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        var profileId = _profileId ?? await _store.GetActiveLocalProfileIdAsync(cancellationToken);
        await _store.SetProfilePreferenceAsync(profileId, key, value, cancellationToken);
    }

    private static IReadOnlyList<LocalMusicTrack> ReadTracks(string? value, IReadOnlyDictionary<string, TrackDisplayNamePreference> displayNames)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            var paths = JsonSerializer.Deserialize<string[]>(value) ?? [];
            return paths.Select(path => NormalizeTrackPath(path, requireExists: false)).Where(path => path is not null).Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumMusicTracks)
                .Select(path => CreateTrack(path, displayNames.TryGetValue(path, out var pref) ? pref : null))
                .ToArray();
        }
        catch (JsonException) { return []; }
    }

    private static Dictionary<string, TrackDisplayNamePreference> ReadTrackDisplayNames(string? value)
    {
        var result = new Dictionary<string, TrackDisplayNamePreference>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value)) return result;
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, StoredTrackDisplayName>>(value);
            if (raw is null) return result;
            foreach (var (rawPath, stored) in raw)
            {
                if (stored is null) continue;
                var path = NormalizeTrackPath(rawPath, requireExists: false);
                if (path is null) continue;
                var mode = ParseDisplayNameMode(stored.Mode);
                var customTitle = MusicTrackTitleCleaner.NormalizeCustomTitle(stored.CustomTitle);
                if (mode == MusicTrackDisplayNameMode.Custom && customTitle is null)
                    mode = MusicTrackDisplayNameMode.Clean;
                if (mode == MusicTrackDisplayNameMode.Clean && customTitle is null) continue;
                result[path] = new TrackDisplayNamePreference(mode, customTitle);
            }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException) { }
        return result;
    }

    private static Dictionary<long, string> ReadGameTracks(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(value) ?? [];
            return raw.Where(pair => long.TryParse(pair.Key, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 && NormalizeTrackPath(pair.Value, requireExists: false) is not null)
                .ToDictionary(pair => long.Parse(pair.Key, System.Globalization.CultureInfo.InvariantCulture), pair => Path.GetFullPath(pair.Value));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NotSupportedException) { return []; }
    }

    private static string? NormalizeTrackPath(string? path, bool requireExists = true)
    {
        if (!IsSupportedMusicPath(path)) return null;
        try
        {
            var fullPath = Path.GetFullPath(path!);
            if (requireExists && !File.Exists(fullPath)) return null;
            return fullPath;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        { return null; }
    }

    private static LocalMusicTrack CreateTrack(string path, TrackDisplayNamePreference? preference)
    {
        var fileNameTitle = MusicTrackTitleCleaner.GetFileNameTitle(path);
        var cleanTitle = MusicTrackTitleCleaner.ResolveCleanTitle(path);
        var mode = preference?.Mode ?? MusicTrackDisplayNameMode.Clean;
        var customTitle = MusicTrackTitleCleaner.NormalizeCustomTitle(preference?.CustomTitle);
        if (mode == MusicTrackDisplayNameMode.Custom && customTitle is null)
            mode = MusicTrackDisplayNameMode.Clean;
        var displayTitle = MusicTrackTitleCleaner.ResolveDisplayTitle(mode, cleanTitle, fileNameTitle, customTitle);
        return new LocalMusicTrack(path, displayTitle, IsAmbient: false, DisplayNameMode: mode,
            CustomTitle: customTitle, CleanTitle: cleanTitle, FileNameTitle: fileNameTitle);
    }

    private static LocalMusicTrack ApplyDisplayNamePreference(LocalMusicTrack track, MusicTrackDisplayNameMode mode, string? customTitle)
    {
        var normalizedCustom = MusicTrackTitleCleaner.NormalizeCustomTitle(customTitle);
        var effectiveMode = mode == MusicTrackDisplayNameMode.Custom && normalizedCustom is null
            ? MusicTrackDisplayNameMode.Clean
            : mode;
        var cleanTitle = track.ResolvedCleanTitle;
        var fileNameTitle = track.ResolvedFileNameTitle;
        var displayTitle = MusicTrackTitleCleaner.ResolveDisplayTitle(effectiveMode, cleanTitle, fileNameTitle, normalizedCustom);
        return track with
        {
            Title = displayTitle,
            DisplayNameMode = effectiveMode,
            CustomTitle = normalizedCustom,
            CleanTitle = cleanTitle,
            FileNameTitle = fileNameTitle
        };
    }

    private static string FormatDisplayNameMode(MusicTrackDisplayNameMode mode) => mode switch
    {
        MusicTrackDisplayNameMode.FileName => "fileName",
        MusicTrackDisplayNameMode.Custom => "custom",
        _ => "clean"
    };

    private static MusicTrackDisplayNameMode ParseDisplayNameMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "filename" or "file" => MusicTrackDisplayNameMode.FileName,
        "custom" => MusicTrackDisplayNameMode.Custom,
        _ => MusicTrackDisplayNameMode.Clean
    };

    private static bool PathsEqual(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static double ParseVolume(string? value, double fallback) =>
        double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed)
            ? NormalizeVolume(parsed) : fallback;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private sealed record TrackDisplayNamePreference(MusicTrackDisplayNameMode Mode, string? CustomTitle);
    private sealed record StoredTrackDisplayName(string? Mode, string? CustomTitle);

    private sealed class InterruptionLease(AudioPlaybackCoordinator owner, AudioInterruptionReason reason) : IDisposable
    {
        private AudioPlaybackCoordinator? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndInterruption(reason);
    }

}
