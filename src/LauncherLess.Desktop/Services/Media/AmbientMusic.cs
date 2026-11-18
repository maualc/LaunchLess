using LauncherLess.Desktop.Models;
using System.IO;

namespace LauncherLess.Desktop.Services.Media;

/// <param name="LoopEnd">Where the music itself ends when the file closes with a long silent tail; the loop closes there.</param>
public sealed record AmbientMusicOption(string Id, string Title, string FileName, TimeSpan? LoopEnd = null)
{
    public string Path => System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Audio", "Ambient", FileName);
    public bool IsAvailable => File.Exists(Path);
    public LocalMusicTrack ToTrack() => new(Path, Title, IsAmbient: true);
    public override string ToString() => Title;
}

public static class AmbientMusicCatalog
{
    public const string DefaultId = "calm-ambient";

    public static IReadOnlyList<AmbientMusicOption> Options { get; } =
    [
        // the last 19 s of the file fade into silence (-40 dB at 188 s, digital silence from 202 s)
        new(DefaultId, "Calm Ambient · The Cynic Project", "calm-ambient.mp3", TimeSpan.FromSeconds(189)),
        new("contemplation", "Contemplation · Joth", "contemplation.mp3")
    ];

    public static AmbientMusicOption Resolve(string? id) =>
        Options.FirstOrDefault(option => string.Equals(option.Id, id, StringComparison.Ordinal)) ?? Options[0];

    /// <summary>The part of an ambient file that is looped: up to its musical end, never past the file itself.</summary>
    public static TimeSpan LoopLength(string path, TimeSpan duration)
    {
        var option = Options.FirstOrDefault(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
        return option?.LoopEnd is { } end && end > TimeSpan.Zero && end < duration ? end : duration;
    }
}

/// <summary>
/// The ambient music starts a little louder while Console opens and settles to the user's volume once a profile is entered.
/// </summary>
public static class AmbientIntro
{
    public const double Factor = 50d / 40d;
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);

    /// <summary>The volume (0-100) heard for a configured volume and a boost factor, never above the maximum.</summary>
    public static double Level(double volume, double factor) => Math.Clamp(volume * Math.Max(1, factor), 0, 100);

    public static double FactorAt(double progress)
    {
        var clamped = double.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 1;
        var eased = clamped * clamped * (3 - 2 * clamped);
        return Factor + (1 - Factor) * eased;
    }
}

/// <summary>
/// Timing and gain rules for looping an ambient track by overlapping its end with its start.
/// </summary>
public static class AmbientLoop
{
    public static readonly TimeSpan MaximumCrossfade = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan PrepareLead = TimeSpan.FromSeconds(4);

    public static TimeSpan CrossfadeLength(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return TimeSpan.Zero;
        var quarter = TimeSpan.FromTicks(duration.Ticks / 4);
        return quarter < MaximumCrossfade ? quarter : MaximumCrossfade;
    }

    public static bool ShouldPrepare(TimeSpan remaining, TimeSpan crossfade) => remaining <= crossfade + PrepareLead;

    public static bool ShouldStart(TimeSpan remaining, TimeSpan crossfade) => remaining <= crossfade;

    /// <summary>Equal-power gains: the combined loudness stays level while the two copies overlap.</summary>
    public static (double Incoming, double Outgoing) Gains(double progress)
    {
        var clamped = double.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 0;
        var angle = clamped * Math.PI / 2;
        return (Math.Sin(angle), Math.Cos(angle));
    }
}
