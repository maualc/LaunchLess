using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private StackPanel? _consoleSimilarGamesPanel;
    private long? _consoleSimilarGamesGameId;
    private StackPanel? _consoleNewsPanel;

    private void SurpriseConsoleGame(SurpriseGameScope scope)
    {
        Dismiss();
        var game = _vm.ChooseSurprise(scope, _games);
        if (game is null)
        {
            _notice.Text = LocalizationService.TranslateKey("SurpriseEmpty");
            return;
        }
        _detail = game;
        _vm.SelectLibraryGameCommand.Execute(game);
        Render();
    }

    private void AddConsoleDiscoveryBand(Panel information, Game game)
    {
        var activity = new StackPanel();
        activity.Children.Add(RawText(LocalizationService.Translate("Actividad de este perfil"), 20));
        activity.Children.Add(RawText(_vm.LocalGameActivityById.TryGetValue(game.Id, out var local)
            ? LocalizationService.FormatKey("SelectedGameLocalActivity", local.SessionCount, Game.FormatDuration(local.TrackedSeconds))
            : LocalizationService.TranslateKey("ActivityNoLocalSessions"), 16));
        var storeSeconds = game.Copies.Where(copy => copy.PlaytimeState is "Available" or "Stale")
            .Sum(copy => copy.PlaytimeSeconds);
        activity.Children.Add(RawText(LocalizationService.TranslateKey("ActivityStoreTime") + ": " + Game.FormatDuration(storeSeconds), 15));
        information.Children.Add(activity);

        var recommendations = new StackPanel { Margin = new System.Windows.Thickness(0, 16, 0, 0) };
        recommendations.Children.Add(RawText(LocalizationService.TranslateKey("SimilarGamesHeading"), 20));
        recommendations.Children.Add(RawText(LocalizationService.TranslateKey("SimilarGamesDescription"), 14));
        _consoleSimilarGamesGameId = game.Id;
        _consoleSimilarGamesPanel = new StackPanel();
        recommendations.Children.Add(_consoleSimilarGamesPanel);
        information.Children.Add(recommendations);
        PopulateConsoleSimilarGames();
    }

    private void AddConsoleNewsBand()
    {
        if (!_vm.HasNewsFeeds) return;
        var content = new StackPanel();
        content.Children.Add(RawText(LocalizationService.TranslateKey("NewsHomeHeading"), 25));
        content.Children.Add(RawText(_vm.NewsStatus, 14));
        _consoleNewsPanel = new StackPanel { Margin = new System.Windows.Thickness(0, 8, 0, 0) };
        content.Children.Add(_consoleNewsPanel);
        var surface = new Border
        {
            Child = content,
            Padding = new System.Windows.Thickness(18),
            Margin = new System.Windows.Thickness(12, 22, 12, 16),
            CornerRadius = new System.Windows.CornerRadius(8)
        };
        surface.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _body.Children.Add(surface);
        PopulateConsoleNews();
    }

    private void NewsArticles_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed || !Dispatcher.CheckAccess())
        {
            if (!_closed) Dispatcher.BeginInvoke(new Action(PopulateConsoleNews));
            return;
        }
        PopulateConsoleNews();
    }

    private void PopulateConsoleNews()
    {
        if (_closed || _consoleNewsPanel is null || _screen != "Inicio" || _detail is not null) return;
        _consoleNewsPanel.Children.Clear();
        if (_vm.NewsArticles.Count == 0)
        {
            _consoleNewsPanel.Children.Add(RawText(_vm.NewsStatus, 14));
            return;
        }
        foreach (var article in _vm.NewsArticles.Take(6))
        {
            var button = RawButton(article.Title, () => OpenConsoleNewsArticle(article.ArticleUrl));
            button.Tag = "news:" + article.ArticleUrl;
            button.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
            button.Margin = new System.Windows.Thickness(0, 0, 0, 6);
            button.MinHeight = 72;
            var details = new StackPanel();
            details.Children.Add(RawText(article.Title, 17));
            details.Children.Add(RawText(article.FeedTitle + " · " + article.PublishedLabel, 12));
            if (!string.IsNullOrWhiteSpace(article.Summary))
                details.Children.Add(RawText(article.Summary, 13));
            button.Content = details;
            System.Windows.Automation.AutomationProperties.SetName(button,
                LocalizationService.Format("{0}, {1}", article.Title, article.FeedTitle));
            _consoleNewsPanel.Children.Add(button);
        }
    }

    private void OpenConsoleNewsArticle(string articleUrl)
    {
        if (!NewsFeedService.TryValidateArticleUrl(articleUrl, out var uri)) return;
        try { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) { Fail(error); }
    }

    private void SimilarGames_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_closed || !Dispatcher.CheckAccess())
        {
            if (!_closed) Dispatcher.BeginInvoke(new Action(PopulateConsoleSimilarGames));
            return;
        }
        PopulateConsoleSimilarGames();
    }

    private void PopulateConsoleSimilarGames()
    {
        if (_closed || _consoleSimilarGamesPanel is null || _consoleSimilarGamesGameId is not { } gameId
            || _detail?.Id != gameId || _vm.SelectedGame?.Id != gameId) return;
        _consoleSimilarGamesPanel.Children.Clear();
        if (_vm.SimilarGames.Count == 0)
        {
            _consoleSimilarGamesPanel.Children.Add(RawText(LocalizationService.TranslateKey("SimilarGamesEmpty"), 14));
            return;
        }
        foreach (var recommendation in _vm.SimilarGames.ToArray())
        {
            var button = RawButton(recommendation.Game.Title, () =>
            {
                _detail = recommendation.Game;
                _vm.SelectLibraryGameCommand.Execute(recommendation.Game);
                Render();
            });
            button.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch;
            button.MinHeight = 64;
            button.Margin = new System.Windows.Thickness(0, 0, 0, 6);
            var content = new StackPanel();
            content.Children.Add(RawText(recommendation.Game.Title, 17));
            content.Children.Add(RawText(recommendation.Reason, 13));
            button.Content = content;
            _consoleSimilarGamesPanel.Children.Add(button);
        }
    }
}
