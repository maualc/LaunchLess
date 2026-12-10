using System.ComponentModel;
using System.Runtime.CompilerServices;
using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.ViewModels;

/// <summary>
/// Unified O(1) multi-selection state shared across Desktop Grid, List, and Table library views.
/// Supports Ctrl+Click toggles, Shift+Click / Shift+Up/Down range selection over the visible order,
/// Ctrl+A over the active filtered list, and Esc clear.
/// </summary>
public sealed class LibrarySelectionState : INotifyPropertyChanged
{
    private readonly HashSet<long> _selectedIds = [];
    private long? _anchorGameId;
    private long _version;
    private bool _isSelectionModeActive;

    public IReadOnlySet<long> SelectedIds => _selectedIds;
    public long? AnchorGameId => _anchorGameId;
    public int Count => _selectedIds.Count;
    public long Version => _version;
    public bool HasSelection => _selectedIds.Count > 0;
    public bool ShowBulkBar => _selectedIds.Count >= 2 || _isSelectionModeActive;

    public bool IsSelectionModeActive
    {
        get => _isSelectionModeActive;
        set
        {
            if (_isSelectionModeActive == value) return;
            _isSelectionModeActive = value;
            if (!value && _selectedIds.Count > 0)
            {
                _selectedIds.Clear();
                _anchorGameId = null;
            }
            NotifyChanged();
        }
    }

    public string SelectionSummaryLabel =>
        Services.LocalizationService.FormatKey(
            _selectedIds.Count == 1 ? "BulkSelectionOneCount" : "BulkSelectionCount",
            _selectedIds.Count);

    public event EventHandler? Changed;
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Contains(long gameId) => _selectedIds.Contains(gameId);

    public void Toggle(long gameId)
    {
        if (!_selectedIds.Add(gameId)) _selectedIds.Remove(gameId);
        _anchorGameId = gameId;
        NotifyChanged();
    }

    public void SelectSingle(long gameId)
    {
        if (_selectedIds.Count == 1 && _selectedIds.Contains(gameId))
        {
            _anchorGameId = gameId;
            return;
        }
        _selectedIds.Clear();
        _selectedIds.Add(gameId);
        _anchorGameId = gameId;
        NotifyChanged();
    }

    public void ReplaceWith(IEnumerable<long> gameIds, long? anchorGameId = null)
    {
        _selectedIds.Clear();
        foreach (var id in gameIds) _selectedIds.Add(id);
        _anchorGameId = anchorGameId ?? (_selectedIds.Count > 0 ? _selectedIds.First() : null);
        NotifyChanged();
    }

    public void ExtendRange(long targetGameId, IReadOnlyList<Game> visibleGames)
    {
        if (visibleGames.Count == 0) return;
        var targetIndex = -1;
        var anchorIndex = -1;
        for (var i = 0; i < visibleGames.Count; i++)
        {
            var id = visibleGames[i].Id;
            if (id == targetGameId) targetIndex = i;
            if (_anchorGameId is { } anchor && id == anchor) anchorIndex = i;
        }
        if (targetIndex < 0) return;
        if (anchorIndex < 0)
        {
            _selectedIds.Add(targetGameId);
            _anchorGameId = targetGameId;
            NotifyChanged();
            return;
        }

        var start = Math.Min(anchorIndex, targetIndex);
        var end = Math.Max(anchorIndex, targetIndex);
        for (var i = start; i <= end; i++)
            _selectedIds.Add(visibleGames[i].Id);
        NotifyChanged();
    }

    public void SelectAllVisible(IReadOnlyList<Game> visibleGames)
    {
        _selectedIds.Clear();
        foreach (var game in visibleGames) _selectedIds.Add(game.Id);
        _anchorGameId = visibleGames.Count > 0 ? visibleGames[0].Id : null;
        if (_selectedIds.Count > 0) _isSelectionModeActive = true;
        NotifyChanged();
    }

    public void PruneToVisible(IReadOnlyList<Game> visibleGames)
    {
        if (_selectedIds.Count == 0) return;
        var visible = new HashSet<long>(visibleGames.Count);
        foreach (var game in visibleGames) visible.Add(game.Id);
        var before = _selectedIds.Count;
        _selectedIds.RemoveWhere(id => !visible.Contains(id));
        if (_anchorGameId is { } anchor && !visible.Contains(anchor))
            _anchorGameId = _selectedIds.Count > 0 ? _selectedIds.First() : null;
        if (_selectedIds.Count != before) NotifyChanged();
    }

    public void Clear()
    {
        if (_selectedIds.Count == 0 && !_isSelectionModeActive) return;
        _selectedIds.Clear();
        _anchorGameId = null;
        _isSelectionModeActive = false;
        NotifyChanged();
    }

    public long[] SnapshotIds() => [.. _selectedIds];

    private void NotifyChanged()
    {
        _version++;
        OnPropertyChanged(nameof(Count));
        OnPropertyChanged(nameof(Version));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(ShowBulkBar));
        OnPropertyChanged(nameof(IsSelectionModeActive));
        OnPropertyChanged(nameof(SelectionSummaryLabel));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
