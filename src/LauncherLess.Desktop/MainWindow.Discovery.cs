using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private void SurpriseInstalled_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.Installed);
    private void SurpriseNoLocalSession_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.NoLocalSession);
    private void SurpriseLibrary_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.Library);

    private void SurpriseFromCurrentLibrary(SurpriseGameScope scope)
    {
        var game = _viewModel.ChooseSurprise(scope, _viewModel.Games);
        if (game is null)
        {
            _viewModel.SetStatusMessage(LocalizationService.TranslateKey("SurpriseEmpty"));
            return;
        }
        _viewModel.SelectLibraryGameCommand.Execute(game);
    }

    private void ProfileActivityGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Game game })
            _viewModel.SelectLibraryGameCommand.Execute(_viewModel.FindLibraryGame(game.Id) ?? game);
    }

    private void SimilarGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: Game game })
            _viewModel.SelectLibraryGameCommand.Execute(_viewModel.FindLibraryGame(game.Id) ?? game);
    }

    private async void SaveNewsFeeds_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.SaveNewsConfigurationAsync(_exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }

    private async void RefreshNews_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.RefreshNewsAsync(_exitCancellation.Token); }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
    }

    private void OpenNewsArticle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string rawUrl }
            || !NewsFeedService.TryValidateArticleUrl(rawUrl, out var uri)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { _viewModel.SetStatusMessage(LocalizationService.Translate(error.Message)); }
    }

    private void OpenLinkedOfferGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long gameId } || _viewModel.FindLibraryGame(gameId) is not { } game)
        {
            _viewModel.SetStatusMessage(LocalizationService.TranslateKey("LinkedOfferGameMissing"));
            return;
        }
        _viewModel.SelectLibraryGameCommand.Execute(game);
    }
}
