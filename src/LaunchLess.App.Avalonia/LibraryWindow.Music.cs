using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private readonly ConsoleAmbientMusic _ambientMusic = new();
    private ConsoleMusicSettings? _musicSettings;
    private bool _launchingGame;
    private bool _desktopMusicEnabled;
    private bool _gameHasActiveAudio;

    private async Task LoadConsoleMusicAsync()
    {
        if (_session is not { } session) return;
        var preferences = await session.Store.GetAllPreferencesAsync(_closing.Token);
        if (!_closed)
        {
            _desktopMusicEnabled = string.Equals(preferences.GetValueOrDefault("audio.desktop.enabled"), "true", StringComparison.OrdinalIgnoreCase);
            SetConsoleMusic(ConsoleMusicSettings.FromPreferences(preferences));
            UpdateDesktopMusicBarUi();
        }
    }

    private void SetConsoleMusic(ConsoleMusicSettings settings)
    {
        _musicSettings = settings;
        UpdateConsoleMusic();
        UpdateDesktopMusicBarUi();
    }

    private void UpdateConsoleMusic()
    {
        if (_closed) return;
        var paused = _launchingGame || _gameHasActiveAudio || _videoDialog is not null || _capturesDialog is not null
            || (_gameSession is not null && !_desktopMusicEnabled);
        _ambientMusic.Apply(_musicSettings, Classes.Contains("console"), paused, allowInDesktop: _desktopMusicEnabled);
    }

    internal async Task RefreshGameAudioFocusAsync()
    {
        if (_closed || _gameSession is not { } session || _quickControls is not { } controls)
        {
            if (_gameHasActiveAudio)
            {
                _gameHasActiveAudio = false;
                UpdateConsoleMusic();
            }
            return;
        }

        try
        {
            var pids = session.GetTrackedProcessIds();
            var hasAudio = pids.Count > 0 && await controls.HasActiveProcessAudioAsync(pids, _closing.Token);
            if (_gameHasActiveAudio != hasAudio)
            {
                _gameHasActiveAudio = hasAudio;
                UpdateConsoleMusic();
            }
        }
        catch { }
    }
}
