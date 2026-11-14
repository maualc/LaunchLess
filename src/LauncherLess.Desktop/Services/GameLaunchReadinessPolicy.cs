namespace LauncherLess.Desktop.Services;

// Track the main-window presentation independently of titles or audio.
internal sealed class GameLaunchReadinessPolicy
{
    private (nint Window, int Process, bool Fullscreen)? _candidate;
    private TimeSpan _since;

    public bool Observe(nint window, int process, bool usable, bool fullscreen, TimeSpan now)
    {
        if (!usable) { _candidate = null; return false; }
        var candidate = (window, process, fullscreen);
        if (_candidate != candidate) { _candidate = candidate; _since = now; }
        return now - _since >= TimeSpan.FromSeconds(fullscreen ? 8 : 12);
    }
}
