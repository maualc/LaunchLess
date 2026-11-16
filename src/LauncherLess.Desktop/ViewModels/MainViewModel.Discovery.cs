using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using System.Collections.ObjectModel;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private const string ActivityResumeAfterDaysKey = "profile.activity.resumeAfterDays";
    private int _activityResumeAfterDays = 90;
    private int _similarGamesGeneration;
    private CancellationTokenSource? _similarGamesCancellation;
    private int _profileDiscoveryGeneration;
    private const string NewsFeedsPreferenceKey = "news.rss.feedUrls";
    private readonly NewsFeedService _newsFeedService = new();
    private CancellationTokenSource? _newsRefreshCancellation;
    private int _newsRefreshGeneration;
    private bool _newsConfigurationLoaded;
    // true while the profile has never chosen its feeds: it follows the defaults of the language in use, and follows the language
    private bool _newsFeedsAreDefault;
    public const int NewsHeadlineLimit = 40;
    private bool _isRefreshingNews;
    private string _newsFeedUrlsText = string.Empty;
    private string _newsStatusKey = "NewsAddFeeds";

    public IReadOnlyList<LocalizedOption> ActivityResumeAfterDaysOptions { get; } =
        new[] { 30, 60, 90, 180 }.Select(days => new LocalizedOption(days.ToString(System.Globalization.CultureInfo.InvariantCulture),
            LocalizationService.FormatKey("ActivityResumeDays", days))).ToArray();
    public string ActivityResumeAfterDaysId
    {
        get => ActivityResumeAfterDays.ToString(System.Globalization.CultureInfo.InvariantCulture);
        set { if (int.TryParse(value, out var days)) ActivityResumeAfterDays = days; }
    }
    public int ActivityResumeAfterDays
    {
        get => _activityResumeAfterDays;
        set
        {
            var normalized = ActivityResumeAfterDaysOptions.Any(option => option.Id == value.ToString(System.Globalization.CultureInfo.InvariantCulture)) ? value : 90;
            if (_activityResumeAfterDays == normalized) return;
            _activityResumeAfterDays = normalized;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ActivityResumeAfterDaysId));
            _ = SaveActivityResumeAfterDaysAsync(normalized);
        }
    }

    public IReadOnlyDictionary<long, LocalGameActivity> LocalGameActivityById { get; private set; }
        = new Dictionary<long, LocalGameActivity>();
    public ObservableCollection<SimilarGameRecommendation> SimilarGames { get; } = new ResettableObservableCollection<SimilarGameRecommendation>();
    // every article read, per feed (Console groups them by site)
    public ObservableCollection<NewsArticle> NewsArticles { get; } = new ResettableObservableCollection<NewsArticle>();
    // the newest ones of all the feeds (the news band of the desktop Home)
    public ObservableCollection<NewsArticle> NewsHeadlines { get; } = new ResettableObservableCollection<NewsArticle>();
    public bool HasNewsFeeds
    {
        get
        {
            try { return NewsFeedService.ParseFeedUrls(NewsFeedUrlsText).Count > 0; }
            catch { return false; }
        }
    }
    public bool IsRefreshingNews
    {
        get => _isRefreshingNews;
        private set
        {
            if (_isRefreshingNews == value) return;
            _isRefreshingNews = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRefreshNews));
        }
    }
    public bool CanRefreshNews => !IsRefreshingNews;
    public string NewsFeedUrlsText
    {
        get => _newsFeedUrlsText;
        set
        {
            if (_newsFeedUrlsText == value) return;
            _newsFeedUrlsText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNewsFeeds));
        }
    }
    public string NewsStatus => LocalizationService.TranslateKey(_newsStatusKey);
    public LocalGameActivity? SelectedGameLocalActivity => SelectedGame is { } selected
        && LocalGameActivityById.TryGetValue(selected.Id, out var activity) ? activity : null;
    public string SelectedGameLocalActivityLabel => SelectedGameLocalActivity is { } activity
        ? LocalizationService.FormatKey("SelectedGameLocalActivity", activity.SessionCount, Game.FormatDuration(activity.TrackedSeconds))
        : LocalizationService.TranslateKey("ActivityNoLocalSessions");
    public string SelectedGameStorePlaytimeLabel => SelectedGame is { } selected
        ? Game.FormatDuration(selected.Copies.Where(copy => copy.PlaytimeState is "Available" or "Stale")
            .Sum(copy => copy.PlaytimeSeconds))
        : Game.FormatDuration(0);

    public Game? ChooseSurprise(SurpriseGameScope scope, IEnumerable<Game>? candidates = null) =>
        GameDiscoveryService.ChooseSurprise(candidates ?? Games, scope, LocalGameActivityById);

    public async Task LoadNewsConfigurationAsync(CancellationToken cancellationToken = default)
    {
        if (_newsConfigurationLoaded) return;
        var saved = await _store.GetPreferenceAsync(NewsFeedsPreferenceKey, cancellationToken);
        _newsConfigurationLoaded = true;
        LocalizationService.LanguageChanged += NewsLanguageChanged;
        if (saved is null)
        {
            // nothing chosen yet: the feeds of the factory, in the language of the application
            _newsFeedsAreDefault = true;
            NewsFeedUrlsText = string.Join(Environment.NewLine, NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode));
            return;
        }
        try { NewsFeedUrlsText = string.Join(Environment.NewLine, NewsFeedService.ParseFeedUrls(saved)); }
        catch
        {
            NewsFeedUrlsText = saved ?? string.Empty;
            SetNewsStatus("NewsFeedInvalid");
        }
    }

    public async Task SaveNewsConfigurationAsync(CancellationToken cancellationToken = default)
    {
        var feeds = NewsFeedService.ParseFeedUrls(NewsFeedUrlsText);
        var normalized = string.Join(Environment.NewLine, feeds);
        await _store.SetPreferenceAsync(NewsFeedsPreferenceKey, normalized, cancellationToken);
        _newsFeedsAreDefault = false;
        NewsFeedUrlsText = normalized;
        SetNewsStatus(feeds.Count == 0 ? "NewsAddFeeds" : "NewsFeedsSaved");
        await RefreshNewsAsync(cancellationToken);
    }

    // Console follows and unfollows feeds one at a time: the list is saved at once and the articles are read in the background.
    public async Task SetNewsFeedsAsync(IEnumerable<string> urls, CancellationToken cancellationToken = default)
    {
        await LoadNewsConfigurationAsync(cancellationToken);
        var feeds = NewsFeedService.ParseFeedUrls(string.Join(Environment.NewLine, urls));
        var normalized = string.Join(Environment.NewLine, feeds);
        await _store.SetPreferenceAsync(NewsFeedsPreferenceKey, normalized, cancellationToken);
        _newsFeedsAreDefault = false;
        NewsFeedUrlsText = normalized;
        SetNewsStatus(feeds.Count == 0 ? "NewsAddFeeds" : "NewsLoading");
        _ = RefreshNewsAsync();
    }

    public async Task RefreshNewsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> feeds;
        try { feeds = NewsFeedService.ParseFeedUrls(NewsFeedUrlsText); }
        catch
        {
            SetNewsStatus("NewsFeedInvalid");
            return;
        }
        // the previous read is cancelled once: a second refresh found its source already disposed and failed
        var previousRefresh = _newsRefreshCancellation;
        _newsRefreshCancellation = null;
        try { previousRefresh?.Cancel(); }
        catch (ObjectDisposedException) { }
        previousRefresh?.Dispose();
        var generation = ++_newsRefreshGeneration;
        if (feeds.Count == 0)
        {
            Replace(NewsArticles, Array.Empty<NewsArticle>());
            Replace(NewsHeadlines, Array.Empty<NewsArticle>());
            IsRefreshingNews = false;
            SetNewsStatus("NewsAddFeeds");
            return;
        }
        var refreshCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _newsRefreshCancellation = refreshCancellation;
        IsRefreshingNews = true;
        SetNewsStatus("NewsLoading");
        try
        {
            var articles = await _newsFeedService.RefreshAsync(feeds, refreshCancellation.Token);
            if (_disposed || refreshCancellation.IsCancellationRequested || generation != _newsRefreshGeneration) return;
            Replace(NewsHeadlines, articles.Take(NewsHeadlineLimit).ToArray());
            Replace(NewsArticles, articles);
            SetNewsStatus(articles.Count == 0 ? "NewsNoArticles" : "NewsArticlesLoaded");
        }
        catch (OperationCanceledException) when (refreshCancellation.IsCancellationRequested) { }
        catch
        {
            if (!_disposed && generation == _newsRefreshGeneration) SetNewsStatus("NewsRefreshFailed");
        }
        finally
        {
            if (!_disposed && generation == _newsRefreshGeneration) IsRefreshingNews = false;
        }
    }

    // A profile that follows the defaults follows the language too: the feeds of the new language replace those of the old one.
    private void NewsLanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed || !_newsFeedsAreDefault) return;
        NewsFeedUrlsText = string.Join(Environment.NewLine, NewsFeedCatalog.DefaultUrls(LocalizationService.CurrentCode));
        _ = RefreshNewsAsync();
    }

    private void SetNewsStatus(string key)
    {
        _newsStatusKey = key;
        OnPropertyChanged(nameof(NewsStatus));
    }

    internal static int ParseActivityResumeAfterDays(string? value) =>
        int.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var days)
        && days is 30 or 60 or 90 or 180 ? days : 90;

    private void ApplyActivityResumeAfterDays(int value)
    {
        var normalized = ActivityResumeAfterDaysOptions.Any(option => option.Id == value.ToString(System.Globalization.CultureInfo.InvariantCulture)) ? value : 90;
        if (_activityResumeAfterDays == normalized) return;
        _activityResumeAfterDays = normalized;
        OnPropertyChanged(nameof(ActivityResumeAfterDays));
        OnPropertyChanged(nameof(ActivityResumeAfterDaysId));
    }

    private async Task SaveActivityResumeAfterDaysAsync(int value)
    {
        try
        {
            await _store.SetPreferenceAsync(ActivityResumeAfterDaysKey, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var generation = ++_profileDiscoveryGeneration;
            var profile = await _store.GetProfileAsync(resumeAfterDays: value);
            if (!_disposed && generation == _profileDiscoveryGeneration) Profile = profile;
        }
        catch { if (!_disposed) StatusMessage = LocalizationService.TranslateKey("ActivityUpdateFailed"); }
    }

    private void RefreshSimilarGames(long? selectedGameId)
    {
        _similarGamesCancellation?.Cancel();
        _similarGamesCancellation?.Dispose();
        _similarGamesCancellation = null;
        Replace(SimilarGames, Array.Empty<SimilarGameRecommendation>());
        var generation = ++_similarGamesGeneration;
        if (selectedGameId is null || _disposed) return;
        var cancellation = _similarGamesCancellation = new CancellationTokenSource();
        _ = LoadSimilarGamesAsync(selectedGameId.Value, generation, cancellation.Token);
    }

    private async Task LoadSimilarGamesAsync(long gameId, int generation, CancellationToken cancellationToken)
    {
        try
        {
            var service = new GameDiscoveryService(_store);
            var recommendations = await service.GetSimilarGamesAsync(gameId, _libraryGames, cancellationToken);
            if (_disposed || cancellationToken.IsCancellationRequested || generation != _similarGamesGeneration
                || SelectedGame?.Id != gameId) return;
            Replace(SimilarGames, recommendations);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { if (!_disposed && generation == _similarGamesGeneration) Replace(SimilarGames, Array.Empty<SimilarGameRecommendation>()); }
    }

    private async Task RefreshProfileForDiscoveryAsync(CancellationToken cancellationToken = default)
    {
        var generation = ++_profileDiscoveryGeneration;
        try
        {
            var profile = await _store.GetProfileAsync(cancellationToken, ActivityResumeAfterDays);
            if (!_disposed && generation == _profileDiscoveryGeneration) Profile = profile;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch { if (!_disposed) StatusMessage = LocalizationService.TranslateKey("ActivityUpdateFailed"); }
    }

    private void DisposeDiscovery()
    {
        LocalizationService.LanguageChanged -= NewsLanguageChanged;
        _similarGamesCancellation?.Cancel();
        _similarGamesCancellation?.Dispose();
        _similarGamesCancellation = null;
        ++_similarGamesGeneration;
        ++_profileDiscoveryGeneration;
        _newsRefreshCancellation?.Cancel();
        _newsRefreshCancellation?.Dispose();
        _newsRefreshCancellation = null;
        ++_newsRefreshGeneration;
        _newsFeedService.Dispose();
    }
}
