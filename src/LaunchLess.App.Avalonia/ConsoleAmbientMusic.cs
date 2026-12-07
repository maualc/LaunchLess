using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.App.Avalonia;

internal sealed record ConsoleMusicSettings(bool Enabled, AmbientMusicOption Track, double Volume, bool Muted)
{
    private const string EnabledKey = "audio.ambient.enabled";
    private const string TrackKey = "audio.ambient.track";
    private const string VolumeKey = "audio.music.volume";
    private const string MutedKey = "audio.music.muted";

    public static ConsoleMusicSettings FromPreferences(IReadOnlyDictionary<string, string> preferences)
    {
        var volume = double.TryParse(preferences.GetValueOrDefault(VolumeKey), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 50;
        return new ConsoleMusicSettings(
            !string.Equals(preferences.GetValueOrDefault(EnabledKey), "false", StringComparison.OrdinalIgnoreCase),
            AmbientMusicCatalog.Resolve(preferences.GetValueOrDefault(TrackKey)), volume,
            string.Equals(preferences.GetValueOrDefault(MutedKey), "true", StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyDictionary<string, string> ToPreferences() => new Dictionary<string, string>
    {
        [EnabledKey] = Enabled ? "true" : "false",
        [TrackKey] = Track.Id,
        [VolumeKey] = Volume.ToString(CultureInfo.InvariantCulture),
        [MutedKey] = Muted ? "true" : "false"
    };
}

internal sealed class ConsoleAmbientMusic : IDisposable
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Stopwatch _intro = new();
    private LibMpvPlayer? _current;
    private LibMpvPlayer? _next;
    private string? _failedTrack;
    private bool _paused;
    private bool _overlapping;
    private double _volume;
    private double _appliedVolume = -1;
    private AmbientMusicOption? _track;

    public ConsoleAmbientMusic() => _timer.Tick += (_, _) => Run(Update);

    public void Apply(ConsoleMusicSettings? settings, bool inConsole, bool paused, bool allowInDesktop = false)
    {
        var track = settings is { Enabled: true } && (inConsole || allowInDesktop) ? settings.Track : null;
        if (_track != track)
        {
            Stop();
            _track = track;
            _failedTrack = null;
        }
        if (track is null || settings is null || _failedTrack == track.Id) return;
        _volume = settings.Muted ? 0 : settings.Volume;
        Run(() =>
        {
            if (_paused != paused)
            {
                _paused = paused;
                _current?.SetPaused(paused);
                if (_overlapping) _next?.SetPaused(paused);
            }
            if (paused)
            {
                _timer.Stop();
                _intro.Stop();
                return;
            }
            if (_current is null)
            {
                if (!track.IsAvailable) throw new FileNotFoundException("The selected ambient track was not found.");
                _intro.Restart();
                _current = CreatePlayer(track, Volume, paused: false);
            }
            _intro.Start();
            Update();
            _timer.Start();
        });
    }

    private double Volume => AmbientIntro.Level(_volume, AmbientIntro.FactorAt(_intro.Elapsed / AmbientIntro.Duration));

    private void Update()
    {
        if (_current is not { } current || _track is not { } track) return;
        var error = current.ReadPlaybackError() ?? _next?.ReadPlaybackError();
        if (error is not null) throw new InvalidOperationException(error);
        var volume = Volume;
        if (current.EndReached)
        {
            _next ??= CreatePlayer(track, 0, paused: true);
            MoveToNext(current, volume);
            return;
        }
        if (current.Duration is > 0 and < 86400 and var duration && current.Position is { } position)
        {
            var length = AmbientMusicCatalog.LoopLength(track.Path, TimeSpan.FromSeconds(duration));
            var fade = AmbientLoop.CrossfadeLength(length);
            var remaining = length - TimeSpan.FromSeconds(Math.Clamp(position, 0, duration));
            if (AmbientLoop.ShouldPrepare(remaining, fade))
                _next ??= CreatePlayer(track, 0, paused: true);
            if (_next is { Duration: > 0 } next && AmbientLoop.ShouldStart(remaining, fade))
            {
                if (!_overlapping)
                {
                    next.SetPaused(false);
                    _overlapping = true;
                }
                if (remaining <= TimeSpan.Zero)
                {
                    MoveToNext(current, volume);
                    return;
                }
                var (incoming, outgoing) = AmbientLoop.Gains(1 - remaining / fade);
                next.SetVolume(volume * incoming);
                volume *= outgoing;
            }
        }
        if (Math.Abs(volume - _appliedVolume) < 0.01) return;
        current.SetVolume(volume);
        _appliedVolume = volume;
    }

    private void MoveToNext(LibMpvPlayer current, double volume)
    {
        var next = _next!;
        next.SetVolume(volume);
        if (!_overlapping) next.SetPaused(false);
        _current = next;
        _next = null;
        _overlapping = false;
        _appliedVolume = volume;
        current.Dispose();
    }

    private static LibMpvPlayer CreatePlayer(AmbientMusicOption track, double volume, bool paused) =>
        new(track.Path, volume, paused, track.LoopEnd?.TotalSeconds);

    private void Run(Action operation)
    {
        try { operation(); }
        catch (Exception error) when (error is InvalidOperationException or FileNotFoundException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _failedTrack = _track?.Id;
            Stop();
            AppDiagnosticsLog.Warning("Console music", "Could not play the ambient track.", error);
        }
    }

    private void Stop()
    {
        _timer.Stop();
        _intro.Reset();
        _current?.Dispose();
        _next?.Dispose();
        _current = _next = null;
        _overlapping = _paused = false;
        _appliedVolume = -1;
    }

    public void Dispose() => Stop();
}
