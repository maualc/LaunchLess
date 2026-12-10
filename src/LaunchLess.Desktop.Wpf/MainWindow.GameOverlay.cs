using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using LaunchLess.Desktop.Presentation;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private GameOverlayController? _gameOverlay;
    private GameOverlayShortcut _gameOverlayShortcut = GameOverlayShortcut.Default;
    private GameOverlayShortcut? _capturedOverlayShortcut;
    private bool _gameOverlayEnabled = true;
    private bool _capturingOverlayShortcut;
    private bool _invalidOverlayChord;
    private bool _savingOverlaySettings;

    private void InitializeGameOverlay()
    {
        _gameOverlay = new GameOverlayController(this, _viewModel);
        Closed += (_, _) => _gameOverlay.Dispose();
    }

    private void SetGameOverlaySettings(bool enabled, GameOverlayShortcut shortcut)
    {
        _gameOverlayEnabled = enabled;
        _gameOverlayShortcut = shortcut;
        var previousSaving = _savingOverlaySettings;
        _savingOverlaySettings = true;
        try
        {
            GameOverlayEnabledToggle.IsChecked = enabled;
            UpdateOverlayShortcutButton();
        }
        finally { _savingOverlaySettings = previousSaving; }
        _gameOverlay?.Configure(enabled, shortcut);
    }

    internal async void GameOverlayEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _loadingSettings || _savingOverlaySettings) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveGameOverlaySettingsAsync(GameOverlayEnabledToggle.IsChecked == true, _gameOverlayShortcut), "GameOverlay");
    }

    internal void GameOverlayShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_savingOverlaySettings) return;
        if (_capturingOverlayShortcut)
        {
            StopOverlayShortcutCapture();
            return;
        }
        _capturingOverlayShortcut = true;
        GameOverlayShortcutButton.Focus();
        UpdateOverlayShortcutButton();
        SetOverlayShortcutStatus("GameOverlayCaptureHelp");
    }

    internal void GameOverlayShortcut_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturingOverlayShortcut) return;
        e.Handled = true;
        if (e.IsRepeat) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            StopOverlayShortcutCapture();
            return;
        }
        var modifier = GameOverlayShortcut.IsModifier(key);
        if (key == Key.RightAlt || (!modifier && _capturedOverlayShortcut is { Key: not Key.None }))
            _invalidOverlayChord = true;
        var candidate = new GameOverlayShortcut(Keyboard.Modifiers, modifier ? Key.None : key);
        if (!modifier || _capturedOverlayShortcut is not { Key: not Key.None })
            _capturedOverlayShortcut = candidate;
    }

    internal async void GameOverlayShortcut_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (!_capturingOverlayShortcut) return;
        e.Handled = true;
        if (_capturedOverlayShortcut is not { } shortcut) return;
        _capturedOverlayShortcut = null;
        var valid = shortcut.IsValid && !_invalidOverlayChord;
        _invalidOverlayChord = false;
        if (!valid)
        {
            SetOverlayShortcutStatus("GameOverlayInvalidShortcut");
            return;
        }
        StopOverlayShortcutCapture();
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveGameOverlaySettingsAsync(_gameOverlayEnabled, shortcut), "GameOverlay");
    }

    internal void GameOverlayShortcut_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_capturingOverlayShortcut) StopOverlayShortcutCapture();
    }

    internal async void GameOverlayRestoreShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (_savingOverlaySettings) return;
        StopOverlayShortcutCapture();
        await AppDiagnosticsLog.RunSafelyAsync(() => SaveGameOverlaySettingsAsync(_gameOverlayEnabled, GameOverlayShortcut.Default), "GameOverlay");
    }

    private void StopOverlayShortcutCapture()
    {
        _capturingOverlayShortcut = _invalidOverlayChord = false;
        _capturedOverlayShortcut = null;
        UpdateOverlayShortcutButton();
        SetOverlayShortcutStatus(null);
    }

    private void UpdateOverlayShortcutButton()
    {
        var shortcut = _gameOverlayShortcut.DisplayText;
        GameOverlayShortcutButton.Content = _capturingOverlayShortcut
            ? LocalizationService.TranslateKey("GameOverlayCapturePrompt") : shortcut;
        AutomationProperties.SetName(GameOverlayShortcutButton, _capturingOverlayShortcut
            ? LocalizationService.TranslateKey("GameOverlayCapturePrompt")
            : LocalizationService.FormatKey("GameOverlayEditShortcutName", shortcut));
    }

    private void SetOverlayShortcutStatus(string? key)
    {
        GameOverlayShortcutStatus.Text = key is null ? "" : LocalizationService.TranslateKey(key);
        GameOverlayShortcutStatus.Visibility = key is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task SaveGameOverlaySettingsAsync(bool enabled, GameOverlayShortcut shortcut)
    {
        _savingOverlaySettings = true;
        try
        {
            SetOverlayShortcutStatus(null);
            await _store.SetPreferencesAsync(new Dictionary<string, string>
            {
                [GameOverlayShortcut.EnabledPreference] = enabled ? "true" : "false",
                [GameOverlayShortcut.ShortcutPreference] = shortcut.PreferenceValue
            }, _exitCancellation.Token);
            SetGameOverlaySettings(enabled, shortcut);
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            GameOverlayEnabledToggle.IsChecked = _gameOverlayEnabled;
            SetOverlayShortcutStatus("GameOverlaySaveError");
        }
        finally { _savingOverlaySettings = false; }
    }
}
