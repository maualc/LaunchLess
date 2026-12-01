using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private readonly object _preparedAchievementGate = new();
    private readonly Dictionary<(long Copy, string Locale), AchievementCopyView> _preparedAchievementViews = new();
    private readonly LinkedList<(long Copy, string Locale)> _preparedAchievementOrder = new();
    private long? _displayedAchievementCopyId;
    private string _displayedAchievementLocale = "";

    // Console schedules preparation after its real transition-completed callback.
    private bool _deferAchievementPreparation;
    private CancellationTokenSource? _standaloneAchievementPreparation;
    public bool DeferAchievementPreparation
    {
        get => _deferAchievementPreparation;
        set { _deferAchievementPreparation = value; if (value) _standaloneAchievementPreparation?.Cancel(); }
    }

    private void RememberAchievementView(GameCopy copy, string locale, AchievementCopyView view)
    {
        lock (_preparedAchievementGate)
        {
            var key = (copy.Id, locale);
            _preparedAchievementOrder.Remove(key);
            _preparedAchievementOrder.AddLast(key);
            _preparedAchievementViews[key] = view;
            // Evict older games individually, retaining every copy on the current page.
            while (_preparedAchievementViews.Count > 32 && _preparedAchievementOrder.First is { } oldest)
            {
                _preparedAchievementViews.Remove(oldest.Value);
                _preparedAchievementOrder.RemoveFirst();
            }
        }
    }

    private bool TryGetPreparedAchievementView(GameCopy copy, string locale, out AchievementCopyView? view)
    {
        lock (_preparedAchievementGate)
            return _preparedAchievementViews.TryGetValue((copy.Id, locale), out view);
    }

    private void ClearPreparedAchievementViews()
    {
        lock (_preparedAchievementGate)
        {
            _preparedAchievementViews.Clear();
            _preparedAchievementOrder.Clear();
        }
    }

    public async Task PrepareAchievementViewsAsync(IEnumerable<GameCopy> copies, CancellationToken ct)
    {
        var locale = LocalizationService.CurrentCode;
        var page = copies.Where(copy => Services.Achievements.AchievementProviderRegistry.SupportsStoreAchievements(copy.Store) || copy.Store == "Emulador").DistinctBy(copy => copy.Id).Take(12).ToArray();
        // Finish all local reads first, so one slow provider cannot delay the rest of the page.
        foreach (var copy in page)
        {
            ct.ThrowIfCancellationRequested();
            var mode = copy.Store == "Emulador" ? RetroAchievementsMode : AchievementMode.Default;
            var view = await Task.Run(() => _achievementRead.GetCopyViewAsync(copy.Id, mode, ct), ct);
            ct.ThrowIfCancellationRequested();
            RememberAchievementView(copy, locale, view);
        }
        foreach (var copy in page)
        {
            ct.ThrowIfCancellationRequested();
            if (locale != LocalizationService.CurrentCode || _disposed) return;
            if (!TryGetPreparedAchievementView(copy, locale, out var cached) || cached is null) continue;
            var refreshed = await Task.Run(() => _achievementSync.RefreshCatalogLanguageAsync(copy, cached, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (locale != LocalizationService.CurrentCode || _disposed) return;
            RememberAchievementView(copy, locale, refreshed);
            if (SelectedGameCopy?.Id == copy.Id && !ReferenceEquals(cached, refreshed))
            {
                ApplySelectedAchievementView(copy, locale, refreshed);
                NotifyAchievementSummary();
                ApplyAchievementFilters();
            }
        }
    }

    private async Task PrepareSelectedAchievementsAfterIdleAsync(GameCopy copy, CancellationToken ct)
    {
        _standaloneAchievementPreparation?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _standaloneAchievementPreparation = cancellation;
        ct = cancellation.Token;
        try
        {
            await Task.Delay(500, ct);
            if (!DeferAchievementPreparation && !_disposed && SelectedGameCopy?.Id == copy.Id)
                await PrepareAchievementViewsAsync([copy], ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Debug.WriteLine("Achievement preparation: " + error.GetType().Name); }
        finally { if (ReferenceEquals(_standaloneAchievementPreparation, cancellation)) _standaloneAchievementPreparation = null; }
    }

    private void ApplySelectedAchievementView(GameCopy copy, string locale, AchievementCopyView view)
    {
        _displayedAchievementCopyId = copy.Id;
        _displayedAchievementLocale = locale;
        Replace(SelectedAchievements, view.Achievements.Select(WithCachedAchievementIcon));
        _selectedAchievementCatalogComplete = view.CatalogComplete;
        _selectedAchievementProgressComplete = view.ProgressComplete;
        _selectedAchievementAwards = view.Awards ?? [];
        _selectedAchievementAccountLabel = view.AccountName;
        OnPropertyChanged(nameof(SelectedAchievementAccountLabel));
        SelectedAchievementStatus = view.Status;
    }

    internal async Task<AchievementCopyView> ReadOverlayAchievementsAsync(long copyId, CancellationToken cancellationToken)
    {
        var view = await _achievementRead.GetCopyViewAsync(copyId, ct: cancellationToken);
        return view with { Achievements = view.Achievements.Select(WithCachedAchievementIcon).ToArray() };
    }

    private GameAchievement WithCachedAchievementIcon(GameAchievement achievement) =>
        achievement with { IconUrl = _achievementIcons.GetCachedPath(achievement.IconUrl) };
}
