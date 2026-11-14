namespace LauncherLess.Desktop.Services.Media;

// Decides that a trailer playing as Console's background is over even when the player page never reports "ended": either its
// position has reached the end of the video and stays there, or it has stopped moving within the last seconds of the video.
// A video that stalls far from its end is not the end, and a position that keeps moving never is.
internal sealed class PreviewEndDetector
{
    public static readonly TimeSpan AtEndWait = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan StalledWait = TimeSpan.FromSeconds(2.5);
    public const double EndMargin = 0.4;      // seconds from the end that count as "at the end"
    public const double StallWindow = 3;      // seconds from the end inside which a stopped position counts as the end
    private double _position = double.NaN;
    private TimeSpan _movedAt;
    private TimeSpan? _atEndSince;

    public bool Observe(double position, double duration, TimeSpan now)
    {
        if (!double.IsFinite(position) || !double.IsFinite(duration) || duration <= 0 || position < 0)
        {
            _position = double.NaN;
            _movedAt = now;
            _atEndSince = null;
            return false;
        }
        if (double.IsNaN(_position) || Math.Abs(position - _position) >= 0.05)
        {
            _position = position;
            _movedAt = now;
        }
        var remaining = duration - position;
        if (remaining <= EndMargin)
        {
            _atEndSince ??= now;
            return now - _atEndSince.Value >= AtEndWait;
        }
        _atEndSince = null;
        return remaining <= StallWindow && now - _movedAt >= StalledWait;
    }
}
