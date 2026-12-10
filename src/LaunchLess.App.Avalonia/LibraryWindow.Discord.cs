using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private LinuxDiscordPresence? _discordPresence;
    private bool _discordEnabled;
    private string? _activePresenceTitle;
    private string? _activePresenceStore;
    private long _activePresenceStartedUnix;

    private async Task OpenDiscordPresenceAsync()
    {
        if (_session is not { } session) return;
        _discordEnabled = string.Equals(
            await session.Store.GetPreferenceAsync(DiscordIpcProtocol.EnabledPreference, _closing.Token),
            "true",
            StringComparison.OrdinalIgnoreCase);
        if (_closed) return;
        _discordPresence = new LinuxDiscordPresence(ReadCurrentDiscordActivity);
        _discordPresence.Configure(_discordEnabled);
    }

    private DiscordPresenceActivity? ReadCurrentDiscordActivity()
    {
        var session = _gameSession;
        var title = Volatile.Read(ref _activePresenceTitle);
        if (session is null || session.IsPaused || string.IsNullOrWhiteSpace(title)) return null;
        return new DiscordPresenceActivity(
            title,
            Volatile.Read(ref _activePresenceStartedUnix),
            Volatile.Read(ref _activePresenceStore),
            LocalizationService.TranslateKey("DiscordPresenceVia"));
    }

    private void BeginDiscordActivity(LibraryEntry entry)
    {
        Volatile.Write(ref _activePresenceStartedUnix, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Volatile.Write(ref _activePresenceStore, entry.LocalCopy?.Store ?? entry.Source);
        Volatile.Write(ref _activePresenceTitle, entry.Title);
    }

    private void ClearDiscordActivity()
    {
        Volatile.Write(ref _activePresenceTitle, null);
        Volatile.Write(ref _activePresenceStore, null);
    }

    private void SetDiscordPresenceEnabled(bool enabled)
    {
        _discordEnabled = enabled;
        _discordPresence?.Configure(enabled);
    }

    private async Task CloseDiscordPresenceAsync()
    {
        ClearDiscordActivity();
        var presence = _discordPresence;
        _discordPresence = null;
        if (presence is null) return;
        try { await presence.DisposeAsync(); }
        catch (Exception error) { AppDiagnosticsLog.Warning("DiscordPresence", "Could not close Linux Discord presence.", error); }
    }
}
