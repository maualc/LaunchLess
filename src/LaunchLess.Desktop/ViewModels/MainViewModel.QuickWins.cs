using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using System.Collections.ObjectModel;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public const string CompletionStatusFilterPrefix = "status:";

    private GameHowLongToBeat? _selectedGameHltb;
    private bool _isLoadingSelectedHltb;
    private string _selectedGameHltbStatus = string.Empty;
    private CancellationTokenSource? _hltbCancellation;
    private readonly HashSet<long> _hltbMissesInSession = [];
    private GameNote? _selectedGameNote;
    private bool _suppressCompletionStatusWrite;

    public ExternalClientAutoCloseService ClientAutoClose { get; private set; } = null!;
    public HowLongToBeatService HowLongToBeat { get; private set; } = null!;
    public HowLongToBeatLibraryIndex HltbIndex { get; private set; } = null!;
    public AppUpdateService AppUpdater { get; private set; } = null!;

    public ObservableCollection<LocalizedOption> CompletionStatusOptions { get; } = new(
        GameCompletionStatus.AllIds.Select(id => new LocalizedOption(id, GameCompletionStatus.TranslateLabel(id))));

    public string SelectedGameCompletionStatus
    {
        get => SelectedGame?.CompletionStatus ?? GameCompletionStatus.None;
        set
        {
            var game = SelectedGame;
            if (game is null || _suppressCompletionStatusWrite) return;
            var normalized = GameCompletionStatus.Normalize(value);
            if (string.Equals(game.CompletionStatus, normalized, StringComparison.Ordinal)) return;
            _ = SetGameCompletionStatusAsync(game.Id, normalized);
        }
    }

    public GameHowLongToBeat? SelectedGameHltb
    {
        get => _selectedGameHltb;
        private set
        {
            _selectedGameHltb = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedGameHltb));
            OnPropertyChanged(nameof(SelectedGameHltbMainLabel));
            OnPropertyChanged(nameof(SelectedGameHltbExtraLabel));
            OnPropertyChanged(nameof(SelectedGameHltbCompletionistLabel));
            OnPropertyChanged(nameof(SelectedGameHltbSummary));
        }
    }

    public bool HasSelectedGameHltb => _selectedGameHltb?.HasAnyEstimate == true;
    public string SelectedGameHltbMainLabel => _selectedGameHltb?.MainStoryLabel ?? "—";
    public string SelectedGameHltbExtraLabel => _selectedGameHltb?.MainExtraLabel ?? "—";
    public string SelectedGameHltbCompletionistLabel => _selectedGameHltb?.CompletionistLabel ?? "—";
    public string SelectedGameHltbSummary => _selectedGameHltb?.CompactSummary ?? LocalizationService.TranslateKey("HltbNoData");

    public bool IsLoadingSelectedHltb
    {
        get => _isLoadingSelectedHltb;
        private set
        {
            if (_isLoadingSelectedHltb == value) return;
            _isLoadingSelectedHltb = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanRefreshSelectedHltb));
        }
    }

    public bool CanRefreshSelectedHltb => !_isLoadingSelectedHltb;

    public string SelectedGameHltbStatus
    {
        get => _selectedGameHltbStatus;
        private set { if (_selectedGameHltbStatus == value) return; _selectedGameHltbStatus = value; OnPropertyChanged(); }
    }

    public GameNote? SelectedGameNote
    {
        get => _selectedGameNote;
        private set { _selectedGameNote = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasSelectedGameNote)); }
    }

    public bool HasSelectedGameNote => _selectedGameNote?.HasContent == true;

    private void InitializeQuickWins(string databasePath)
    {
        ClientAutoClose = new ExternalClientAutoCloseService(_store, _launcher);
        ClientAutoClose.Attach();
        HowLongToBeat = new HowLongToBeatService(_store);
        HltbIndex = new HowLongToBeatLibraryIndex(_store);
        AppUpdater = new AppUpdateService(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
    }

    private void DisposeQuickWins()
    {
        _hltbCancellation?.Cancel();
        _hltbCancellation?.Dispose();
        _hltbCancellation = null;
        ClientAutoClose?.Dispose();
        HowLongToBeat?.Dispose();
        AppUpdater?.Dispose();
    }

    private void RefreshQuickWinLocalizedOptions()
    {
        foreach (var option in CompletionStatusOptions)
            option.RefreshLabel(GameCompletionStatus.TranslateLabel(option.Id));
        OnPropertyChanged(nameof(CompletionStatusOptions));
        OnPropertyChanged(nameof(SelectedGameCompletionStatus));
        OnPropertyChanged(nameof(SelectedGameHltbSummary));
    }

    public async Task SetGameCompletionStatusAsync(long gameId, string status)
    {
        var normalized = GameCompletionStatus.Normalize(status);
        await _store.SetGameCompletionStatusAsync(gameId, normalized);
        var mayAffectFilter = SelectedFilter.StartsWith(CompletionStatusFilterPrefix, StringComparison.Ordinal);
        PatchGamesInMemory(
            new Dictionary<long, Func<Game, Game>> { [gameId] = item => item with { CompletionStatus = normalized } },
            mayAffectFilter);
        OnPropertyChanged(nameof(SelectedGameCompletionStatus));
    }

    public async Task LoadSelectedQuickWinDetailsAsync(Game? game)
    {
        _hltbCancellation?.Cancel();
        _hltbCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        _hltbCancellation = cts;
        var ct = cts.Token;

        _suppressCompletionStatusWrite = true;
        try { OnPropertyChanged(nameof(SelectedGameCompletionStatus)); }
        finally { _suppressCompletionStatusWrite = false; }

        if (game is null)
        {
            IsLoadingSelectedHltb = false;
            SelectedGameHltb = null;
            SelectedGameHltbStatus = string.Empty;
            SelectedGameNote = null;
            return;
        }

        try
        {
            var note = await _store.GetGameNoteAsync(game.Id, ct);
            var cached = await HowLongToBeat.GetCachedAsync(game.Id, ct);
            if (ct.IsCancellationRequested || SelectedGame?.Id != game.Id) return;

            SelectedGameNote = note;
            SelectedGameHltb = cached;
            var hasFreshCache = cached is { HasAnyEstimate: true }
                && DateTimeOffset.UtcNow - cached.ObservedAtUtc < TimeSpan.FromDays(30);
            if (hasFreshCache)
            {
                IsLoadingSelectedHltb = false;
                SelectedGameHltbStatus = string.Empty;
                return;
            }

            if (_hltbMissesInSession.Contains(game.Id))
            {
                IsLoadingSelectedHltb = false;
                SelectedGameHltbStatus = LocalizationService.TranslateKey("HltbNotFound");
                return;
            }

            await FetchHltbForGameAsync(game, forceRefresh: false, cts);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (ReferenceEquals(_hltbCancellation, cts))
                IsLoadingSelectedHltb = false;
        }
    }

    public async Task RefreshSelectedHltbAsync(bool forceRefresh = true)
    {
        var game = SelectedGame;
        if (game is null) return;
        _hltbCancellation?.Cancel();
        _hltbCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        _hltbCancellation = cts;
        _hltbMissesInSession.Remove(game.Id);
        await FetchHltbForGameAsync(game, forceRefresh, cts);
    }

    private async Task FetchHltbForGameAsync(Game game, bool forceRefresh, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        IsLoadingSelectedHltb = true;
        SelectedGameHltbStatus = LocalizationService.TranslateKey("HltbSearching");
        try
        {
            var entry = await HowLongToBeat.GetOrFetchAsync(game.Id, game.Title, forceRefresh: forceRefresh, ct: ct);
            if (ct.IsCancellationRequested || SelectedGame?.Id != game.Id) return;
            SelectedGameHltb = entry;
            if (entry is { HasAnyEstimate: true })
            {
                _hltbMissesInSession.Remove(game.Id);
                SelectedGameHltbStatus = string.Empty;
                HltbIndex.Set(entry);
                PatchGamesInMemory(
                    new Dictionary<long, Func<Game, Game>> { [game.Id] = item => HltbIndex.ApplyToGame(item) },
                    mayAffectActiveFilter: _activeQuickPreset?.HltbMaxMinutes.HasValue == true || _activeQuickPreset?.HltbMinMinutes.HasValue == true);
            }
            else
            {
                _hltbMissesInSession.Add(game.Id);
                SelectedGameHltbStatus = LocalizationService.TranslateKey("HltbNotFound");
                var now = DateTimeOffset.UtcNow;
                await _store.RecordHowLongToBeatNotFoundAsync(game.Id, now, ct);
                HltbIndex.Set(new GameHowLongToBeat(game.Id, null, string.Empty, null, null, null, now) { NotFoundObservedAtUtc = now });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && SelectedGame?.Id == game.Id)
                SelectedGameHltbStatus = LocalizationService.TranslateKey("HltbLookupFailed");
        }
        finally
        {
            if (ReferenceEquals(_hltbCancellation, cts))
                IsLoadingSelectedHltb = false;
        }
    }

    public async Task SaveSelectedGameNoteAsync(long gameId, string content)
    {
        var saved = await _store.SaveGameNoteAsync(gameId, content);
        if (SelectedGame?.Id == gameId) SelectedGameNote = saved;
    }

    public Task<GameNote> LoadGameNoteAsync(long gameId, CancellationToken ct = default) =>
        _store.GetGameNoteAsync(gameId, ct);

    public Task<GameNote> SaveGameNoteDirectAsync(long gameId, string content, CancellationToken ct = default) =>
        _store.SaveGameNoteAsync(gameId, content, ct);

    public void ApplyHltbIndexToLibraryGames()
    {
        if (_libraryGames.Count == 0 || HltbIndex.CachedEstimateCount == 0) return;
        var next = new Game[_libraryGames.Count];
        var anyChanged = false;
        for (var i = 0; i < _libraryGames.Count; i++)
        {
            var current = _libraryGames[i];
            var projected = HltbIndex.ApplyToGame(current);
            if (!ReferenceEquals(projected, current)) anyChanged = true;
            next[i] = projected;
        }
        if (!anyChanged) return;
        _libraryGames = next;
        ApplyLibraryFilters();
    }

    public SurpriseSelectionResult ChooseSurpriseExplainable(
        SurpriseSelectionCriteria criteria,
        Random? random = null)
    {
        IReadOnlyList<Game> source = criteria.Pool == SurprisePoolKind.CurrentFilter
            ? Games.ToArray()
            : _libraryGames;
        return SurpriseSelectionService.Choose(source, criteria, HltbIndex, LocalGameActivityById, random);
    }

    public async Task<(int UpdatedCount, int NotFoundCount)> HydrateMissingHltbAsync(
        int maxGames = 30,
        Action<int, int>? progress = null,
        CancellationToken ct = default)
    {
        var result = await HltbIndex.HydrateMissingAsync(_libraryGames, HowLongToBeat, maxGames, progress: progress, cancellationToken: ct);
        if (result.UpdatedCount > 0)
        {
            ApplyHltbIndexToLibraryGames();
            RefreshQuickFilterChips();
        }
        return result;
    }
}
