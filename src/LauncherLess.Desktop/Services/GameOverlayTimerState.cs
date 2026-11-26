namespace LauncherLess.Desktop.Services;

internal enum GameOverlayTimerMode
{
    Countdown,
    Stopwatch
}

internal sealed class GameOverlayTimerState
{
    internal static readonly TimeSpan DefaultCountdownDuration = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan MaxCountdownDuration = new(99, 59, 59);

    private TimeSpan _countdownDuration = DefaultCountdownDuration;
    private TimeSpan _countdownRemaining = DefaultCountdownDuration;
    private DateTimeOffset? _countdownEndsAtUtc;
    private TimeSpan _stopwatchElapsed = TimeSpan.Zero;
    private DateTimeOffset? _stopwatchStartedAtUtc;

    internal GameOverlayTimerMode Mode { get; set; } = GameOverlayTimerMode.Countdown;
    internal TimeSpan CountdownDuration => _countdownDuration;
    internal bool IsCountdownRunning => _countdownEndsAtUtc.HasValue;
    internal bool IsCountdownCompleted { get; private set; }
    internal bool IsStopwatchRunning => _stopwatchStartedAtUtc.HasValue;

    internal void SetCountdownDuration(TimeSpan duration)
    {
        var clamped = ClampDuration(duration);
        _countdownDuration = clamped;
        _countdownRemaining = clamped;
        _countdownEndsAtUtc = null;
        IsCountdownCompleted = false;
    }

    internal void ToggleCountdown(DateTimeOffset now)
    {
        if (_countdownEndsAtUtc is { } endsAt)
        {
            var left = endsAt - now;
            _countdownRemaining = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            _countdownEndsAtUtc = null;
            if (_countdownRemaining == TimeSpan.Zero) IsCountdownCompleted = true;
            return;
        }

        var remaining = _countdownRemaining > TimeSpan.Zero ? _countdownRemaining : _countdownDuration;
        if (remaining <= TimeSpan.Zero) return;
        _countdownRemaining = remaining;
        _countdownEndsAtUtc = now + remaining;
        IsCountdownCompleted = false;
    }

    internal void ResetCountdown()
    {
        _countdownEndsAtUtc = null;
        _countdownRemaining = _countdownDuration;
        IsCountdownCompleted = false;
    }

    internal TimeSpan GetCountdownRemaining(DateTimeOffset now)
    {
        if (_countdownEndsAtUtc is not { } endsAt) return _countdownRemaining;
        var left = endsAt - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    internal bool Advance(DateTimeOffset now)
    {
        if (_countdownEndsAtUtc is not { } endsAt || now < endsAt) return false;
        _countdownEndsAtUtc = null;
        _countdownRemaining = TimeSpan.Zero;
        IsCountdownCompleted = true;
        return true;
    }

    internal void ToggleStopwatch(DateTimeOffset now)
    {
        if (_stopwatchStartedAtUtc is { } startedAt)
        {
            var elapsed = _stopwatchElapsed + (now - startedAt);
            _stopwatchElapsed = elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
            _stopwatchStartedAtUtc = null;
            return;
        }

        _stopwatchStartedAtUtc = now;
    }

    internal void ResetStopwatch()
    {
        _stopwatchStartedAtUtc = null;
        _stopwatchElapsed = TimeSpan.Zero;
    }

    internal TimeSpan GetStopwatchElapsed(DateTimeOffset now)
    {
        if (_stopwatchStartedAtUtc is not { } startedAt) return _stopwatchElapsed;
        var elapsed = _stopwatchElapsed + (now - startedAt);
        return elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero;
    }

    internal static TimeSpan ClampDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return TimeSpan.Zero;
        if (duration >= MaxCountdownDuration) return MaxCountdownDuration;
        return TimeSpan.FromSeconds(Math.Floor(duration.TotalSeconds));
    }

    internal static string FormatCountdown(TimeSpan remaining)
    {
        if (remaining <= TimeSpan.Zero) return "00:00:00";
        var wholeSeconds = (long)Math.Ceiling(remaining.TotalSeconds);
        return FormatWholeSeconds(wholeSeconds);
    }

    internal static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero) return "00:00:00";
        var wholeSeconds = (long)Math.Floor(elapsed.TotalSeconds);
        return FormatWholeSeconds(wholeSeconds);
    }

    private static string FormatWholeSeconds(long totalSeconds)
    {
        var hours = totalSeconds / 3600;
        var minutes = (totalSeconds % 3600) / 60;
        var seconds = totalSeconds % 60;
        return FormattableString.Invariant($"{hours:00}:{minutes:00}:{seconds:00}");
    }
}
