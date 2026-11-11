namespace LauncherLess.Desktop.Services.Media;

public enum AudioInterruptionReason
{
    Video,
    GameLaunch,
    FocusLoss
}

public sealed class AudioPlaybackStateMachine
{
    private readonly Dictionary<AudioInterruptionReason, int> _active = [];
    private bool _resumeWhenClear;

    public bool IsInterrupted => _active.Count > 0;

    public void Begin(AudioInterruptionReason reason, bool musicWasPlaying)
    {
        if (_active.Count == 0) _resumeWhenClear = musicWasPlaying;
        if (reason != AudioInterruptionReason.Video && _active.ContainsKey(reason)) return;
        _active[reason] = _active.GetValueOrDefault(reason) + 1;
    }

    public bool End(AudioInterruptionReason reason)
    {
        if (!_active.TryGetValue(reason, out var count)) return false;
        if (count > 1) _active[reason] = count - 1;
        else _active.Remove(reason);
        if (_active.Count > 0) return false;
        var resume = _resumeWhenClear;
        _resumeWhenClear = false;
        return resume;
    }

    public void CancelAutomaticResume() => _resumeWhenClear = false;

    public void Reset()
    {
        _active.Clear();
        _resumeWhenClear = false;
    }
}
