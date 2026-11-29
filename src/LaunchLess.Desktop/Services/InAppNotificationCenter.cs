namespace LaunchLess.Desktop.Services;

public enum InAppNotificationKind
{
    // a game's session ended: the card with its art and logo, this session's time and the profile's total
    Session,
    // a short line: "playing now", a download, a reconnect
    Notice,
    // something that did not happen: a launch that failed or was not confirmed
    Warning
}

public sealed record InAppNotification(
    string Key,
    InAppNotificationKind Kind,
    string Title,
    string? Message = null,
    long? GameId = null,
    long? DurationSeconds = null,
    long? TotalSeconds = null)
{
    public TimeSpan Hold { get; init; } = TimeSpan.FromSeconds(6);
    public Action? OnClick { get; init; }
    public string? ActionHint { get; init; }
}

// Preference keys for the notifications. Each profile has its own values; a value that was never set means "on".
public static class NotificationPreferences
{
    public const string SessionSummary = "notifications.sessionSummary";
    public const string Sound = "notifications.sound";
    public const string Reconnect = "notifications.reconnect";
    public const string PriceAlerts = "notifications.priceAlerts";
    public const string DownloadCompleted = "notifications.downloadCompleted";
    public const string DownloadFailed = "notifications.downloadFailed";

    public static bool IsOn(string? stored) => !string.Equals(stored, "false", StringComparison.OrdinalIgnoreCase);
}

// The notifications LaunchLess shows inside its own windows: one at a time, in arrival order, each for its hold time. A queued
// notification expires, so a card for a game closed long ago is not shown when a window comes back much later. A notification
// that can't be shown when its turn comes (a menu opened over it) goes back to the front of the queue.
// Thread-safe: tracking tasks queue from background threads; the windows show and hide from the UI thread.
public sealed class InAppNotificationCenter
{
    public static readonly TimeSpan QueueLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(350);

    private readonly object _gate = new();
    private readonly List<Queued> _queue = [];
    private InAppNotification? _current;
    private DateTimeOffset _currentExpiresAt;
    private DateTimeOffset _shownUntil;
    private DateTimeOffset _nextAt = DateTimeOffset.MinValue;

    // raised on the thread that changed the queue (not necessarily the UI thread)
    public event Action? Changed;

    public InAppNotification? Current { get { lock (_gate) return _current; } }

    public int Pending { get { lock (_gate) return _queue.Count; } }

    // A notification with the same key replaces the one still waiting, so a repeated notice is not stacked.
    public void Enqueue(InAppNotification notification, DateTimeOffset now)
    {
        lock (_gate)
        {
            _queue.RemoveAll(item => string.Equals(item.Notification.Key, notification.Key, StringComparison.Ordinal));
            _queue.Add(new Queued(notification, now + QueueLifetime));
        }
        Changed?.Invoke();
    }

    // Called by the window that presents them, with whether it can show one right now. Returns what is on screen afterwards.
    public InAppNotification? Pump(DateTimeOffset now, bool canShow)
    {
        var changed = false;
        InAppNotification? shown;
        lock (_gate)
        {
            if (_current is not null && (!canShow || now >= _shownUntil))
            {
                // taken off the screen: its time is over, or the window can't show it now (then it waits at the front)
                if (!canShow && now < _shownUntil && _currentExpiresAt > now)
                    _queue.Insert(0, new Queued(_current, _currentExpiresAt));
                _current = null;
                _currentExpiresAt = default;
                _nextAt = now + Gap;
                changed = true;
            }
            if (_current is null && canShow && now >= _nextAt)
            {
                _queue.RemoveAll(item => item.ExpiresAt <= now);
                if (_queue.Count > 0)
                {
                    _current = _queue[0].Notification;
                    _currentExpiresAt = _queue[0].ExpiresAt;
                    _queue.RemoveAt(0);
                    _shownUntil = now + _current.Hold;
                    changed = true;
                }
            }
            shown = _current;
        }
        if (changed) Changed?.Invoke();
        return shown;
    }

    // Dismisses the currently visible notification immediately (for example, when the user clicks an interactive notice).
    public void DismissCurrent()
    {
        var changed = false;
        lock (_gate)
        {
            if (_current is not null)
            {
                _current = null;
                _currentExpiresAt = default;
                _nextAt = DateTimeOffset.UtcNow + Gap;
                changed = true;
            }
        }
        if (changed) Changed?.Invoke();
    }

    // Takes queued notifications out for a window that can't show them (a balloon in the tray). Expired ones are dropped.
    public IReadOnlyList<InAppNotification> TakeQueued(Func<InAppNotification, bool> match, DateTimeOffset now)
    {
        var taken = new List<InAppNotification>();
        lock (_gate)
        {
            _queue.RemoveAll(item => item.ExpiresAt <= now);
            for (var index = _queue.Count - 1; index >= 0; index--)
            {
                if (!match(_queue[index].Notification)) continue;
                taken.Insert(0, _queue[index].Notification);
                _queue.RemoveAt(index);
            }
        }
        return taken;
    }

    private sealed record Queued(InAppNotification Notification, DateTimeOffset ExpiresAt);
}
