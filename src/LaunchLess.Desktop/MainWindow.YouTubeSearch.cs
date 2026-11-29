using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using System.Windows;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private YouTubeApiKeyStore YouTubeKeys => new(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
    internal void YouTubeBrand_Click(object sender, RoutedEventArgs e) => Presentation.YouTubeBranding.OpenHome();

    internal async void YouTubeKeyPanel_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateYouTubeKeyStatus();
        try { await UpdateYouTubeConsentStatusAsync(); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { YouTubeConsentStatus.Text = LocalizationService.TranslateKey("YouTubeConsentSaveFailed"); }
    }

    private void UpdateYouTubeKeyStatus() => YouTubeKeyStatus.Text = LocalizationService.TranslateKey(
        YouTubeKeys.IsConfigured ? "YouTubeKeyConfigured" : "YouTubeKeyMissing");

    private async Task UpdateYouTubeConsentStatusAsync()
    {
        var accepted = await _store.GetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, _exitCancellation.Token);
        YouTubeConsentStatus.Text = LocalizationService.TranslateKey(accepted == "true" ? "YouTubeConsentEnabled" : "YouTubeConsentDisabled");
    }

    internal async void YouTubeReviewConsent_Click(object sender, RoutedEventArgs e)
    {
        if (new YouTubePrivacyWindow(this).ShowDialog() != true) return;
        try
        {
            await _store.SetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, "true", _exitCancellation.Token);
            await UpdateYouTubeConsentStatusAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { YouTubeConsentStatus.Text = LocalizationService.TranslateKey("YouTubeConsentSaveFailed"); }
    }

    internal async void YouTubeRevokeConsent_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _store.SetPreferenceAsync(YouTubeTrailerSearch.ConsentPreference, "false", _exitCancellation.Token);
            await UpdateYouTubeConsentStatusAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { YouTubeConsentStatus.Text = LocalizationService.TranslateKey("YouTubeConsentSaveFailed"); }
    }

    internal async void YouTubeSaveKey_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await YouTubeKeys.SaveAsync(YouTubeApiKeyInput.Password, _exitCancellation.Token);
            UpdateYouTubeKeyStatus();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { YouTubeKeyStatus.Text = LocalizationService.TranslateKey("YouTubeKeySaveFailed"); }
        finally { YouTubeApiKeyInput.Clear(); }
    }

    internal void YouTubeRemoveKey_Click(object sender, RoutedEventArgs e)
    {
        try { YouTubeKeys.Remove(); UpdateYouTubeKeyStatus(); }
        catch { YouTubeKeyStatus.Text = LocalizationService.TranslateKey("YouTubeKeySaveFailed"); }
        finally { YouTubeApiKeyInput.Clear(); }
    }

    private async void YouTubeSearch_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedGame is not { } game) return;
        var selectionVersion = _viewModel.YouTubeTrailers.SelectionVersion;
        try
        {
            var key = await YouTubeKeys.GetAsync(_exitCancellation.Token);
            if (key is null)
            {
                if (DialogService.Show(this, LocalizationService.TranslateKey("YouTubeKeyMissingPrompt"),
                        LocalizationService.TranslateKey("YouTubeSearchTitle"), AppDialogButtons.YesNo, AppDialogKind.Question) == AppDialogResult.Yes)
                    OpenMediaSettings();
                return;
            }
            var results = await new YouTubeTrailerSearch(_store, _viewModel.MediaPolicy).SearchAsync(game.Title, key, _exitCancellation.Token);
            if (_exitCancellation.IsCancellationRequested || !_viewModel.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
            if (results.Count == 0)
            {
                DialogService.Show(this, LocalizationService.TranslateKey("YouTubeSearchEmpty"), LocalizationService.TranslateKey("YouTubeSearchTitle"));
                return;
            }
            var dialog = new YouTubeSearchResultsWindow(this, results);
            if (dialog.ShowDialog() != true || dialog.SelectedCandidate is not { } candidate
                || !_viewModel.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
            await _viewModel.YouTubeTrailers.OpenSearchCandidateAsync(game.Id, selectionVersion,
                candidate.VideoId, _exitCancellation.Token);
        }
        catch (YouTubeConsentRequiredException)
        {
            if (_viewModel.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion))
            {
                DialogService.Show(this, LocalizationService.TranslateKey("YouTubeConsentRequired"), LocalizationService.TranslateKey("YouTubeSearchTitle"));
                OpenMediaSettings();
            }
        }
        catch (MediaPolicyDeniedException)
        {
            if (!_viewModel.YouTubeTrailers.IsCurrentSelection(game.Id, selectionVersion)) return;
            if (DialogService.Show(this, LocalizationService.TranslateKey("MediaTrailerPolicyPrompt"),
                    LocalizationService.TranslateKey("YouTubeSearchTitle"), AppDialogButtons.YesNo, AppDialogKind.Question) == AppDialogResult.Yes)
                OpenMediaSettings();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch { DialogService.Show(this, LocalizationService.TranslateKey("YouTubeSearchFailed"), LocalizationService.TranslateKey("YouTubeSearchTitle")); }
    }
}
