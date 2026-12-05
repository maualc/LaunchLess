namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly ConsoleAmbientMusic _ambientMusic = new();
    private ConsoleMusicSettings? _musicSettings;
    private bool _launchingGame;

    private async Task LoadConsoleMusicAsync()
    {
        if (_session is not { } session) return;
        var preferences = await session.Store.GetAllPreferencesAsync(_closing.Token);
        if (!_closed) SetConsoleMusic(ConsoleMusicSettings.FromPreferences(preferences));
    }

    private void SetConsoleMusic(ConsoleMusicSettings settings)
    {
        _musicSettings = settings;
        UpdateConsoleMusic();
    }

    private void UpdateConsoleMusic()
    {
        if (_closed) return;
        _ambientMusic.Apply(_musicSettings, Classes.Contains("console"), _launchingGame || _gameSession is not null
            || _videoDialog is not null || _capturesDialog is not null);
    }
}
