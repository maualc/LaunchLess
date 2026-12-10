using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public LibrarySelectionState LibrarySelection { get; } = new();
    public LibraryBulkEditService BulkEditor { get; }

    public string ActiveSortKey => _selectedSort;
    public bool SortDescending => _sortDescending;

    public bool CanUndoBulkEdit => BulkEditor.CanUndo;
    public bool CanRedoBulkEdit => BulkEditor.CanRedo;
    public string BulkUndoSummary => BulkEditor.NextUndoSummary ?? string.Empty;
    public string BulkRedoSummary => BulkEditor.NextRedoSummary ?? string.Empty;

    public IReadOnlyList<string> AvailableCollectionNames =>
        _sidebarCollections.Select(c => c.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).ToArray();

    public void ToggleSortByColumn(string sortKey)
    {
        if (string.IsNullOrWhiteSpace(sortKey)) return;
        if (string.Equals(_selectedSort, sortKey, StringComparison.OrdinalIgnoreCase))
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _selectedSort = sortKey;
            _sortDescending = sortKey is "recent" or "playtime" or "installed";
        }
        OnPropertyChanged(nameof(SelectedSort));
        OnPropertyChanged(nameof(ActiveSortKey));
        OnPropertyChanged(nameof(SortDescending));
        if (_selectedSort is "alphabetical" or "recent" or "playtime")
            _ = SaveSettingAsync("library.defaultSort", _selectedSort);
        ApplyLibraryFilters();
    }

    private IEnumerable<Game> ApplyLibrarySort(IEnumerable<Game> games)
    {
        if (SelectedFilter == RecentFilterId && _selectedSort is "alphabetical" or "recent" && !_sortDescending)
            return games.OrderByDescending(game => game.LastPlayedAtUtc).ThenBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase);

        return (_selectedSort, _sortDescending) switch
        {
            ("recent", true) => games.OrderByDescending(g => g.LastPlayedAtUtc ?? DateTimeOffset.MinValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("recent", false) => games.OrderBy(g => g.LastPlayedAtUtc ?? DateTimeOffset.MaxValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("playtime", true) => games.OrderByDescending(g => g.PlaytimeSeconds).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("playtime", false) => games.OrderBy(g => g.PlaytimeSeconds).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("stores", true) => games.OrderByDescending(g => g.PrimaryStoreLabel, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("stores", false) => games.OrderBy(g => g.PrimaryStoreLabel, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("installed", true) => games.OrderByDescending(g => g.IsInstalled).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("installed", false) => games.OrderBy(g => g.IsInstalled).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("status", true) => games.OrderByDescending(g => g.CompletionStatusLabel, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("status", false) => games.OrderBy(g => g.CompletionStatusLabel, StringComparer.CurrentCultureIgnoreCase).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("hltb", true) => games.OrderByDescending(g => g.HltbMainMinutes ?? -1).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            ("hltb", false) => games.OrderBy(g => g.HltbMainMinutes ?? int.MaxValue).ThenBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            (_, true) => games.OrderByDescending(g => g.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => games.OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
        };
    }

    public async Task<IReadOnlyList<LibraryTableColumnLayout>> GetLibraryTableColumnsAsync(CancellationToken cancellationToken = default)
    {
        var raw = await Task.Run(() => _store.GetPreferenceAsync(LibraryTableColumns.PreferenceKey, cancellationToken), cancellationToken);
        return LibraryTableColumns.Load(raw);
    }

    public Task SaveLibraryTableColumnsAsync(IReadOnlyList<LibraryTableColumnLayout> layouts, CancellationToken cancellationToken = default)
    {
        var serialized = LibraryTableColumns.Serialize(layouts);
        return SaveSettingAsync(LibraryTableColumns.PreferenceKey, serialized);
    }

    public async Task<BulkEditResult> ApplyBulkEditAsync(BulkEditCommand command, CancellationToken cancellationToken = default)
    {
        var result = await BulkEditor.ApplyAsync(command, cancellationToken);
        if (result.AffectedCount == 0) return result;

        ApplyBulkSnapshotsInMemory(result.AppliedSnapshots);
        StatusMessage = result.Summary;
        Notifications.Enqueue(new InAppNotification(
            "bulk-edit-result",
            InAppNotificationKind.Notice,
            LocalizationService.FormatKey("BulkToastTitle", result.AffectedCount),
            result.Summary)
        {
            ActionHint = LocalizationService.TranslateKey("BulkUndoActionHint"),
            OnClick = () => _ = UndoBulkEditAsync(),
            Hold = TimeSpan.FromSeconds(7)
        }, DateTimeOffset.UtcNow);
        return result;
    }

    public async Task<BulkEditResult?> UndoBulkEditAsync(CancellationToken cancellationToken = default)
    {
        var result = await BulkEditor.UndoAsync(cancellationToken);
        if (result is null) return null;

        ApplyBulkSnapshotsInMemory(result.AppliedSnapshots);
        StatusMessage = LocalizationService.FormatKey("BulkUndoneStatus", result.AffectedCount);
        Notifications.Enqueue(new InAppNotification(
            "bulk-edit-undo",
            InAppNotificationKind.Notice,
            LocalizationService.TranslateKey("BulkUndoneTitle"),
            StatusMessage)
        {
            Hold = TimeSpan.FromSeconds(4)
        }, DateTimeOffset.UtcNow);
        return result;
    }

    public async Task<BulkEditResult?> RedoBulkEditAsync(CancellationToken cancellationToken = default)
    {
        var result = await BulkEditor.RedoAsync(cancellationToken);
        if (result is null) return null;

        ApplyBulkSnapshotsInMemory(result.AppliedSnapshots);
        StatusMessage = LocalizationService.FormatKey("BulkRedoneStatus", result.AffectedCount);
        Notifications.Enqueue(new InAppNotification(
            "bulk-edit-redo",
            InAppNotificationKind.Notice,
            LocalizationService.TranslateKey("BulkRedoneTitle"),
            StatusMessage)
        {
            Hold = TimeSpan.FromSeconds(4)
        }, DateTimeOffset.UtcNow);
        return result;
    }

    private void ApplyBulkSnapshotsInMemory(IReadOnlyList<BulkEditGameSnapshot> snapshots)
    {
        if (snapshots.Count == 0) return;

        var transforms = new Dictionary<long, Func<Game, Game>>(snapshots.Count);
        var byGameId = new Dictionary<long, BulkEditGameSnapshot>(snapshots.Count);
        foreach (var snap in snapshots)
        {
            byGameId[snap.GameId] = snap;
            var colString = string.Join(", ", snap.Collections);
            transforms[snap.GameId] = game => game with
            {
                Tags = snap.Tags,
                IsFavorite = snap.IsFavorite,
                IsHidden = snap.IsHidden,
                CompletionStatus = snap.CompletionStatus,
                Collections = colString
            };
        }

        // Update collection memberships & sidebar collections in memory without a full DB reload.
        var nextMemberships = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, ids) in _collectionMemberships)
            nextMemberships[name] = new HashSet<long>(ids);

        foreach (var (gameId, snap) in byGameId)
        {
            foreach (var set in nextMemberships.Values)
                set.Remove(gameId);
            foreach (var col in snap.Collections)
            {
                if (string.IsNullOrWhiteSpace(col)) continue;
                var trimmed = col.Trim();
                if (!nextMemberships.TryGetValue(trimmed, out var set))
                    nextMemberships[trimmed] = set = [];
                set.Add(gameId);
            }
        }

        var existingIdByName = _sidebarCollections.ToDictionary(c => c.Name, c => c.Id, StringComparer.OrdinalIgnoreCase);
        long syntheticId = existingIdByName.Count > 0 ? existingIdByName.Values.Max() + 1 : 1;
        var nextSidebarCols = nextMemberships
            .OrderBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(kv => new SidebarCollection(
                existingIdByName.TryGetValue(kv.Key, out var existingId) ? existingId : syntheticId++,
                kv.Key,
                kv.Value))
            .ToArray();

        PatchGamesInMemory(
            transforms,
            mayAffectActiveFilter: true,
            refreshProfileCounts: true,
            updatedCollectionMemberships: nextMemberships,
            updatedSidebarCollections: nextSidebarCols);
    }

    private void NotifyBulkHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndoBulkEdit));
        OnPropertyChanged(nameof(CanRedoBulkEdit));
        OnPropertyChanged(nameof(BulkUndoSummary));
        OnPropertyChanged(nameof(BulkRedoSummary));
    }
}
