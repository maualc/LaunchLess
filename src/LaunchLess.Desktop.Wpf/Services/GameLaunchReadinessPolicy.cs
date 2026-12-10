namespace LaunchLess.Desktop.Services;

// Track the main-window presentation independently of titles. A usable main window that stays put for 8 s (full screen) or 12 s
// (windowed) is the game. Sound from that same window's process is stronger evidence that the game itself is running (an intro,
// a menu), so it shortens the wait to AudibleWait; silent games keep the full wait, and sound never releases a window that is not
// usable or that has just changed.
internal sealed class GameLaunchReadinessPolicy
{
    public static readonly TimeSpan AudibleWait = TimeSpan.FromSeconds(2);
    private (nint Window, int Process, bool Fullscreen)? _candidate;
    private TimeSpan _since;
    private bool _heard;
    public bool HasHeard => _heard;

    public bool Observe(nint window, int process, bool usable, bool fullscreen, TimeSpan now, bool audible = false)
    {
        if (!usable) { _candidate = null; _heard = false; return false; }
        var candidate = (window, process, fullscreen);
        if (_candidate != candidate) { _candidate = candidate; _since = now; _heard = false; }
        _heard |= audible;
        var wait = _heard ? AudibleWait : TimeSpan.FromSeconds(fullscreen ? 8 : 12);
        return now - _since >= wait;
    }
}
