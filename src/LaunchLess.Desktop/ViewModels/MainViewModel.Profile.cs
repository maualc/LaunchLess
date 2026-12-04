using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Globalization;
using System.Windows.Input;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private LocalProfileInfo? _activeLocalProfile;
    private string _mostPlayedMode = "overall";
    private string _recentlyPlayedMode = "overall";
    private string _achievementGamesMode = "most";
    private IReadOnlyList<ProfileSessionRecord> _cachedAnalyticsSessions = [];
    private ProfileStreakSummary _profileStreaks = ProfileStreakSummary.Empty;
    private ProfileHeatmapData _profileHeatmap = ProfileHeatmapData.Empty;
    private YearInReviewSummary _yearInReview = ProfileAnalyticsService.BuildYearInReview([]);
    private int _selectedYearInReviewYear = DateTime.Now.Year;
    private string _yearInReviewCopyStatus = "";
    private int _analyticsGeneration;

    public ProfileStreakSummary ProfileStreaks => _profileStreaks;
    public ProfileHeatmapData ProfileHeatmap => _profileHeatmap;
    public YearInReviewSummary YearInReview => _yearInReview;

    public int SelectedYearInReviewYear
    {
        get => _selectedYearInReviewYear;
        set
        {
            if (_selectedYearInReviewYear == value) return;
            _selectedYearInReviewYear = value;
            _yearInReview = ProfileAnalyticsService.BuildYearInReview(_cachedAnalyticsSessions, value, TimeZoneInfo.Local);
            _yearInReviewCopyStatus = "";
            OnPropertyChanged();
            OnPropertyChanged(nameof(YearInReview));
            OnPropertyChanged(nameof(YearInReviewCopyStatus));
        }
    }

    public string YearInReviewCopyStatus => _yearInReviewCopyStatus;

    public ICommand CopyYearInReviewCommand => _copyYearInReviewCommand ??= new RelayCommand(() =>
    {
        try
        {
            var text = _yearInReview.FormatShareableSummary(ActiveProfileName);
            System.Windows.Clipboard.SetText(text);
            _yearInReviewCopyStatus = LocalizationService.TranslateKey("YearInReviewCopied");
            OnPropertyChanged(nameof(YearInReviewCopyStatus));
        }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("MainViewModel.Profile", "Failed to copy Year in Review summary.", error);
        }
    });
    private ICommand? _copyYearInReviewCommand;

    public async Task RefreshProfileAnalyticsAsync(CancellationToken cancellationToken = default)
    {
        var generation = Interlocked.Increment(ref _analyticsGeneration);
        try
        {
            var sessions = await Task.Run(() => _store.GetAllProfileSessionsAsync(cancellationToken), cancellationToken);
            if (_disposed || generation != _analyticsGeneration) return;
            var today = DateOnly.FromDateTime(DateTime.Now);
            var streaks = ProfileAnalyticsService.ComputeStreaks(sessions, today, TimeZoneInfo.Local);
            var heatmap = ProfileAnalyticsService.BuildHeatmap(sessions, today, TimeZoneInfo.Local, weekCount: 52);
            var yearSummary = ProfileAnalyticsService.BuildYearInReview(sessions, _selectedYearInReviewYear, TimeZoneInfo.Local);

            _cachedAnalyticsSessions = sessions;
            _profileStreaks = streaks;
            _profileHeatmap = heatmap;
            _yearInReview = yearSummary;
            _selectedYearInReviewYear = yearSummary.Year;
            OnPropertyChanged(nameof(ProfileStreaks));
            OnPropertyChanged(nameof(ProfileHeatmap));
            OnPropertyChanged(nameof(YearInReview));
            OnPropertyChanged(nameof(SelectedYearInReviewYear));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Warning("MainViewModel.Profile", "Failed to refresh profile analytics.", error);
        }
    }

    public ICommand SetMostPlayedModeCommand => _setMostPlayedModeCommand ??= new RelayCommand<string>(mode =>
    {
        if (mode is "overall" or "local" && _mostPlayedMode != mode)
        {
            _mostPlayedMode = mode;
            OnPropertyChanged(nameof(MostPlayedMode));
            OnPropertyChanged(nameof(IsMostPlayedOverall));
            OnPropertyChanged(nameof(IsMostPlayedLocal));
        }
    });
    private ICommand? _setMostPlayedModeCommand;

    public ICommand SetRecentlyPlayedModeCommand => _setRecentlyPlayedModeCommand ??= new RelayCommand<string>(mode =>
    {
        if (mode is "overall" or "local" && _recentlyPlayedMode != mode)
        {
            _recentlyPlayedMode = mode;
            OnPropertyChanged(nameof(RecentlyPlayedMode));
            OnPropertyChanged(nameof(IsRecentlyPlayedOverall));
            OnPropertyChanged(nameof(IsRecentlyPlayedLocal));
        }
    });
    private ICommand? _setRecentlyPlayedModeCommand;

    public ICommand SetAchievementGamesModeCommand => _setAchievementGamesModeCommand ??= new RelayCommand<string>(mode =>
    {
        if (mode is "most" or "closest" or "completed" && _achievementGamesMode != mode)
        {
            _achievementGamesMode = mode;
            OnPropertyChanged(nameof(AchievementGamesMode));
            OnPropertyChanged(nameof(IsAchievementModeMost));
            OnPropertyChanged(nameof(IsAchievementModeClosest));
            OnPropertyChanged(nameof(IsAchievementModeCompleted));
            OnPropertyChanged(nameof(VisibleAchievementGames));
            OnPropertyChanged(nameof(HasVisibleAchievementGames));
            OnPropertyChanged(nameof(AchievementGamesEmptyText));
        }
    });
    private ICommand? _setAchievementGamesModeCommand;

    public string MostPlayedMode => _mostPlayedMode;
    public bool IsMostPlayedOverall => _mostPlayedMode == "overall";
    public bool IsMostPlayedLocal => _mostPlayedMode == "local";

    public string RecentlyPlayedMode => _recentlyPlayedMode;
    public bool IsRecentlyPlayedOverall => _recentlyPlayedMode == "overall";
    public bool IsRecentlyPlayedLocal => _recentlyPlayedMode == "local";

    public string AchievementGamesMode => _achievementGamesMode;
    public bool IsAchievementModeMost => _achievementGamesMode == "most";
    public bool IsAchievementModeClosest => _achievementGamesMode == "closest";
    public bool IsAchievementModeCompleted => _achievementGamesMode == "completed";

    public string ActiveProfileName => string.IsNullOrWhiteSpace(_activeLocalProfile?.Name)
        ? LocalizationService.Translate("Jugador")
        : _activeLocalProfile!.Name.Trim();

    public string ActiveProfileCreatedLabel => _activeLocalProfile is { } profile
        ? LocalizationService.FormatKey("ProfileMemberSince",
            profile.CreatedAtUtc.ToLocalTime().ToString("MMM yyyy", CultureInfo.CurrentCulture))
        : "";

    public bool HasActiveProfileCreatedLabel => !string.IsNullOrWhiteSpace(ActiveProfileCreatedLabel);

    public bool HasHeroBackdrop => !string.IsNullOrWhiteSpace(Profile.HeroBackdropSource);
    public bool HasStoreBreakdown => Profile.StoreBreakdown.Count > 0;
    public bool HasTopGenres => Profile.TopGenres.Count > 0;
    public bool HasRecentAchievements => Profile.RecentAchievements.Count > 0;
    public bool HasRarestAchievements => Profile.RarestAchievements.Count > 0;
    public bool HasEpicXp => Profile.EpicAchievementXp > 0;
    public bool HasOverallMostPlayed => Profile.MostPlayedOverall.Count > 0;
    public bool HasOverallRecentlyPlayed => Profile.RecentlyPlayedOverall.Count > 0;

    public IReadOnlyList<ProfileAchievementGameSummary> VisibleAchievementGames => _achievementGamesMode switch
    {
        "closest" => Profile.ClosestToCompletionGames,
        "completed" => Profile.CompletedAchievementGames,
        _ => Profile.TopAchievementGames
    };

    public bool HasVisibleAchievementGames => VisibleAchievementGames.Count > 0;

    public string AchievementGamesEmptyText => _achievementGamesMode switch
    {
        "closest" => LocalizationService.TranslateKey("ProfileAchievementsEmptyClosest"),
        "completed" => LocalizationService.TranslateKey("ProfileAchievementsEmptyCompleted"),
        _ => LocalizationService.TranslateKey("ProfileAchievementsEmptyMost")
    };

    public string ProfileHeroStatsLine
    {
        get
        {
            var parts = new List<string>(4)
            {
                LocalizationService.FormatKey("ProfileStoreGamesCount", Profile.GamesTotal),
                LocalizationService.FormatKey("ProfileStoreInstalledCount", Profile.InstalledGamesCount)
            };
            if (Profile.FavoriteGamesCount > 0)
                parts.Add(LocalizationService.FormatKey("ProfileFavoritesCount", Profile.FavoriteGamesCount));
            if (Profile.CollectionsCount > 0)
                parts.Add(LocalizationService.FormatKey("ProfileCollectionsCount", Profile.CollectionsCount));
            return string.Join(" · ", parts);
        }
    }

    public string ProfilePlaytimeBreakdownLabel =>
        LocalizationService.FormatKey("ProfilePlaytimeBreakdown", Profile.RemoteProviderTimeLabel, Profile.LocalSessionTimeLabel);

    public string ProfileLibrarySubLabel =>
        LocalizationService.FormatKey("ProfileLibrarySub", Profile.InstalledGamesCount, Profile.PlayedGamesCount, Profile.PlayedGamesPercent);

    public string ProfileAchievementSubLabel => Profile.AchievementsTotal > 0
        ? LocalizationService.FormatKey("ProfileAchievementSub", Profile.AverageAchievementCompletionPercent, Profile.AchievementsHundredPercentGames)
        : LocalizationService.TranslateKey("ProfileAchievementSubEmpty");

    public string ProfileSessionsSubLabel => Profile.AverageSessionSeconds > 0
        ? LocalizationService.FormatKey("ProfileSessionsSubWithAvg", Profile.SessionsLastYear, Profile.AverageSessionLabel)
        : LocalizationService.FormatKey("ProfileSessionsSubYearOnly", Profile.SessionsLastYear);

    public string ProfileBacklogSummaryLabel =>
        LocalizationService.FormatKey("ProfileBacklogSummary", Profile.PlayedGamesCount, Profile.PlayedGamesPercent, Profile.UnplayedGamesCount);

    public string ProfileGenresHeading => Profile.TopGenresFromTags
        ? LocalizationService.TranslateKey("ProfileTopTagsHeading")
        : LocalizationService.TranslateKey("ProfileTopGenresHeading");

    public string ProfileAchievementSummaryStrip => Profile.GamesWithAchievementsCount > 0
        ? LocalizationService.FormatKey("ProfileAchievementGamesTracked",
            Profile.GamesWithAchievementsCount,
            Profile.AchievementsHundredPercentGames,
            Profile.AverageAchievementCompletionPercent)
        : Profile.AchievementPendingLabel;

    public string ProfileActivityPeriodSummary
    {
        get
        {
            var totalSeconds = ActivityWeeks.Sum(bar => Math.Max(0L, bar.DurationSeconds));
            var activeBuckets = ActivityWeeks.Count(bar => bar.DurationSeconds > 0);
            if (totalSeconds <= 0)
                return LocalizationService.TranslateKey("ProfileActivityPeriodEmpty");
            return LocalizationService.FormatKey("ProfileActivityPeriodTotals",
                Game.FormatDuration(totalSeconds),
                activeBuckets);
        }
    }

    public async Task RefreshActiveProfileIdentityAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var profile = await Task.Run(() => _store.GetActiveLocalProfileAsync(cancellationToken), cancellationToken);
            if (_disposed) return;
            _activeLocalProfile = profile;
            NotifyProfileIdentityChanged();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainViewModel.Profile", "MainViewModel.Profile suppressed exception", diagnosticError); }
    }

    private void NotifyProfileIdentityChanged()
    {
        OnPropertyChanged(nameof(ActiveProfileName));
        OnPropertyChanged(nameof(ActiveProfileCreatedLabel));
        OnPropertyChanged(nameof(HasActiveProfileCreatedLabel));
    }

    private void NotifyProfileInsightsChanged()
    {
        NotifyProfileIdentityChanged();
        OnPropertyChanged(nameof(HasHeroBackdrop));
        OnPropertyChanged(nameof(HasStoreBreakdown));
        OnPropertyChanged(nameof(HasTopGenres));
        OnPropertyChanged(nameof(HasRecentAchievements));
        OnPropertyChanged(nameof(HasRarestAchievements));
        OnPropertyChanged(nameof(HasEpicXp));
        OnPropertyChanged(nameof(HasOverallMostPlayed));
        OnPropertyChanged(nameof(HasOverallRecentlyPlayed));
        OnPropertyChanged(nameof(VisibleAchievementGames));
        OnPropertyChanged(nameof(HasVisibleAchievementGames));
        OnPropertyChanged(nameof(AchievementGamesEmptyText));
        OnPropertyChanged(nameof(ProfileHeroStatsLine));
        OnPropertyChanged(nameof(ProfilePlaytimeBreakdownLabel));
        OnPropertyChanged(nameof(ProfileLibrarySubLabel));
        OnPropertyChanged(nameof(ProfileAchievementSubLabel));
        OnPropertyChanged(nameof(ProfileSessionsSubLabel));
        OnPropertyChanged(nameof(ProfileBacklogSummaryLabel));
        OnPropertyChanged(nameof(ProfileGenresHeading));
        OnPropertyChanged(nameof(ProfileAchievementSummaryStrip));
        OnPropertyChanged(nameof(ProfileActivityPeriodSummary));
        _ = RefreshProfileAnalyticsAsync();
    }
}
