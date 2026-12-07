using System.Windows;
using System.Windows.Automation;

namespace LaunchLess.Desktop.Presentation;

internal enum QuickResumeAttempt
{
    Completed,
    NeedsConfirmation,
    Unavailable
}

internal partial class GameOverlayWindow
{
    private async void QuickResumeOverlay_Click(object sender, RoutedEventArgs e)
    {
        if (_quickResumeAction is null || _quickPauseInProgress) return;
        _quickPauseInProgress = true;
        QuickResumeOverlayButton.IsEnabled = false;
        try
        {
            var result = await _quickResumeAction(_confirmQuickPause);
            if (result == QuickResumeAttempt.Completed || !IsVisible) return;
            _confirmQuickPause = result == QuickResumeAttempt.NeedsConfirmation;
            var key = _confirmQuickPause ? "QuickResumeConfirmAction" : "QuickResumePauseAction";
            var label = LocalizationService.TranslateKey(key);
            QuickResumeOverlayButton.Content = label;
            QuickResumeOverlayStatus.Text = LocalizationService.TranslateKey(_confirmQuickPause
                ? "QuickResumeConfirmHelp" : "QuickResumeFailed");
            if (_railEntries.FirstOrDefault(entry => entry.Key == "QuickResume") is { } entry)
            {
                entry.Label.Text = label;
                AutomationProperties.SetName(entry.Root, label);
                AutomationProperties.SetHelpText(entry.Root, QuickResumeOverlayStatus.Text);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("QuickResume", "Could not change the game state", error);
            QuickResumeOverlayStatus.Text = LocalizationService.TranslateKey("QuickResumeFailed");
        }
        finally
        {
            _quickPauseInProgress = false;
            QuickResumeOverlayButton.IsEnabled = true;
        }
    }
}
