using System.Globalization;

namespace LauncherLess.Desktop.Presentation;

// Tells when Console has been left alone long enough for its idle screen. Every real input (a key, a pad button or stick,
// a click, a wheel turn, a mouse that actually moved) starts the count again.
internal sealed class ConsoleIdleMonitor(TimeProvider? clock = null)
{
    public const string PreferenceKey = "controller.idleScreenMinutes";
    public const int DefaultMinutes = 5;
    private static readonly int[] Choices = [0, 5, 10, 20];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _lastInput = (clock ?? TimeProvider.System).GetTimestamp();

    // The minutes of quiet the setting offers; 0 is "never".
    public static IReadOnlyList<int> MinuteChoices => Choices;

    public static int NormalizeMinutes(string? saved) =>
        int.TryParse(saved, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && Choices.Contains(minutes)
            ? minutes : DefaultMinutes;

    public int Minutes { get; set; } = DefaultMinutes;

    public void Touch() => _lastInput = _clock.GetTimestamp();

    public bool IsIdle => Minutes > 0 && _clock.GetElapsedTime(_lastInput) >= TimeSpan.FromMinutes(Minutes);
}
