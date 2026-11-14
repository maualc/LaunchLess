using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Services;

// Turns a finished session into a card. Only sessions of at least MinimumSeconds get one, and only when the profile that started the
// game has the session summary on: the choice belongs to the launching profile even if another profile is active when it ends.
public sealed class GameSessionNotifications(LibraryStore store, GameLaunchService launcher, InAppNotificationCenter center)
{
    public const int MinimumSeconds = 10;
    private static readonly TimeSpan CardHold = TimeSpan.FromSeconds(8);

    public void Attach() => launcher.SessionCompleted += OnSessionCompleted;

    public void Detach() => launcher.SessionCompleted -= OnSessionCompleted;

    public static bool ShouldConsider(GameSessionSummary summary) => summary.DurationSeconds >= MinimumSeconds;

    public static InAppNotification BuildCard(GameSessionSummary summary) => new(
        Key: "session:" + summary.LaunchId,
        Kind: InAppNotificationKind.Session,
        Title: summary.GameTitle,
        GameId: summary.GameId,
        DurationSeconds: summary.DurationSeconds,
        TotalSeconds: summary.TotalPlaytimeSeconds)
    { Hold = CardHold };

    // raised on the launch's tracking task
    private async void OnSessionCompleted(GameSessionSummary summary)
    {
        if (!ShouldConsider(summary)) return;
        try
        {
            var stored = await store.GetLocalProfilePreferenceAsync(summary.ProfileId, NotificationPreferences.SessionSummary);
            if (!NotificationPreferences.IsOn(stored)) return;
            center.Enqueue(BuildCard(summary), DateTimeOffset.UtcNow);
        }
        catch (Exception)
        {
            // async void: nothing awaits this, so an exception would end the process. A card is a courtesy; a database that can't
            // be read right now must not take the launcher down with it.
        }
    }
}
