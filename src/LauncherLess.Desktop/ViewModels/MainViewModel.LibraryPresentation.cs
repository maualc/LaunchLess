using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Infrastructure;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private IReadOnlyList<SidebarCollection> _sidebarCollections = [];
    private HashSet<string> _collapsedGroups = [];
    private bool _collapsedGroupsLoaded;
    private Task _groupSave = Task.CompletedTask;
    private List<string> _desktopSidebarOrder = [];
    private bool _sidebarOrderLoaded;
    private bool _savingSidebarOrder;
    private Dictionary<string, string> _sidebarGroupNames = new(StringComparer.Ordinal);
    private HashSet<string> _hiddenSidebarGroups = new(StringComparer.Ordinal);
    private bool _sidebarGroupCustomizationLoaded;
    private static readonly string[] BuiltInSidebarGroupKeys = ["favorites", "all"];

    public IReadOnlyList<(string Key, string Name)> HiddenDefaultSidebarCategories => BuiltInSidebarGroupKeys
        .Where(_hiddenSidebarGroups.Contains)
        .Select(key => (Key: key, Name: SidebarGroupDisplayName(key)))
        .ToArray();

    private void LoadSidebarGroupCustomization(string? namesJson, string? hiddenJson)
    {
        if (_sidebarGroupCustomizationLoaded) return;
        _sidebarGroupCustomizationLoaded = true;
        try
        {
            var names = JsonSerializer.Deserialize<Dictionary<string, string>>(namesJson ?? "{}") ?? [];
            foreach (var key in BuiltInSidebarGroupKeys)
                if (names.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name))
                {
                    var normalized = name.Trim();
                    if (normalized.Length <= 80) _sidebarGroupNames[key] = normalized;
                }
        }
        catch (JsonException) { _sidebarGroupNames.Clear(); }
        try
        {
            var hidden = JsonSerializer.Deserialize<HashSet<string>>(hiddenJson ?? "[]");
            if (hidden is not null)
                foreach (var key in BuiltInSidebarGroupKeys)
                    if (hidden.Contains(key)) _hiddenSidebarGroups.Add(key);
        }
        catch (JsonException) { _hiddenSidebarGroups.Clear(); }
    }

    private string SidebarGroupDisplayName(string key) => _sidebarGroupNames.TryGetValue(key, out var name)
        ? name
        : LocalizationService.Translate(key == "favorites" ? "Favoritos" : "Todos");

    public async Task RenameSidebarGroupAsync(string key, string name)
    {
        if (!BuiltInSidebarGroupKeys.Contains(key, StringComparer.Ordinal)) throw new ArgumentOutOfRangeException(nameof(key));
        var normalized = name.Trim();
        if (normalized.Length is < 1 or > 80) throw new ArgumentException("Enter a category name between 1 and 80 characters.", nameof(name));
        var updated = new Dictionary<string, string>(_sidebarGroupNames, StringComparer.Ordinal) { [key] = normalized };
        await _store.SetPreferenceAsync("library.sidebarGroupNames", JsonSerializer.Serialize(updated));
        _sidebarGroupNames = updated;
        RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
    }

    public async Task HideSidebarGroupAsync(string key)
    {
        if (!BuiltInSidebarGroupKeys.Contains(key, StringComparer.Ordinal)) throw new ArgumentOutOfRangeException(nameof(key));
        var updated = new HashSet<string>(_hiddenSidebarGroups, StringComparer.Ordinal) { key };
        await _store.SetPreferenceAsync("library.hiddenSidebarGroups", JsonSerializer.Serialize(updated));
        _hiddenSidebarGroups = updated;
        RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
    }

    public async Task RestoreSidebarGroupAsync(string key)
    {
        if (!BuiltInSidebarGroupKeys.Contains(key, StringComparer.Ordinal)) throw new ArgumentOutOfRangeException(nameof(key));
        var updated = new HashSet<string>(_hiddenSidebarGroups, StringComparer.Ordinal);
        updated.Remove(key);
        await _store.SetPreferenceAsync("library.hiddenSidebarGroups", JsonSerializer.Serialize(updated));
        _hiddenSidebarGroups = updated;
        RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
    }

    private void LoadSidebarOrder(string? value)
    {
        if (_sidebarOrderLoaded) return;
        _sidebarOrderLoaded = true;
        try { _desktopSidebarOrder = JsonSerializer.Deserialize<List<string>>(value ?? "[]") ?? []; }
        catch (JsonException) { _desktopSidebarOrder = []; }
    }

    public async Task MoveSidebarCategoryAsync(string source, string target, bool after)
    {
        if (_savingSidebarOrder || source == target) return;
        var keys = DesktopSidebarEntries.OfType<SidebarCategory>().Select(category => category.Key).ToList();
        if (!keys.Contains(source) || !keys.Contains(target)) return;
        keys.Remove(source);
        keys.Insert(keys.IndexOf(target) + (after ? 1 : 0), source);
        _savingSidebarOrder = true;
        try
        {
            await _store.SetPreferenceAsync("library.sidebarOrder", JsonSerializer.Serialize(keys));
            _desktopSidebarOrder = keys;
            RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
        }
        finally { _savingSidebarOrder = false; }
    }
    private ActivityPeriod _activityPeriod = ActivityPeriod.Year;
    private int _activityGeneration;
    private int _selectedGameTabIndex;
    public int SelectedGameTabIndex { get => _selectedGameTabIndex; set { if (_selectedGameTabIndex == value) return; _selectedGameTabIndex = value; OnPropertyChanged(); } }
    public ObservableCollection<SidebarCategory> SidebarCategories { get; } = new ResettableObservableCollection<SidebarCategory>();
    public ObservableCollection<object> SidebarEntries { get; } = new ResettableObservableCollection<object>();
    public IReadOnlyList<LocalizedOption> ActivityPeriodOptions { get; } = Enum.GetValues<ActivityPeriod>()
        .Select(period => new LocalizedOption(period.ToString(), ActivityPeriodLabel(period))).ToArray();
    public string SelectedActivityPeriod
    {
        get => ActivityPeriodLabel(_activityPeriod);
        set => SetActivityPeriod(value);
    }
    public string SelectedActivityPeriodId { get => _activityPeriod.ToString(); set => SetActivityPeriod(value); }
    private static string ActivityPeriodLabel(ActivityPeriod period) => LocalizationService.Translate(period switch
    {
        ActivityPeriod.Fortnight => "Últimas 2 semanas",
        ActivityPeriod.Week => "Últimos 7 días",
        _ => "Últimas 52 semanas"
    });
    private void LoadActivityPeriod(string? value)
    {
        if (Enum.TryParse<ActivityPeriod>(value, out var parsed) && Enum.IsDefined(parsed)) _activityPeriod = parsed;
        OnPropertyChanged(nameof(SelectedActivityPeriod));
        OnPropertyChanged(nameof(SelectedActivityPeriodId));
    }
    private void SetActivityPeriod(string? value)
    {
        if (!TryResolveActivityPeriod(value, out var period) || _activityPeriod == period) return;
        _activityPeriod = period;
        OnPropertyChanged(nameof(SelectedActivityPeriod));
        OnPropertyChanged(nameof(SelectedActivityPeriodId));
        _ = SaveSettingAsync("profile.activityPeriod", _activityPeriod.ToString());
        _ = RefreshActivitySafelyAsync();
    }
    private static bool TryResolveActivityPeriod(string? value, out ActivityPeriod period)
    {
        if (Enum.TryParse(value, true, out period) && Enum.IsDefined(period)) return true;
        foreach (var candidate in Enum.GetValues<ActivityPeriod>())
        {
            var source = candidate switch
            {
                ActivityPeriod.Fortnight => "Últimas 2 semanas",
                ActivityPeriod.Week => "Últimos 7 días",
                _ => "Últimas 52 semanas"
            };
            if (string.Equals(value, source, StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, ActivityPeriodLabel(candidate), StringComparison.OrdinalIgnoreCase))
            {
                period = candidate;
                return true;
            }
        }
        period = default;
        return false;
    }
    private async Task RefreshActivitySafelyAsync()
    {
        try { await RefreshActivityAsync(); }
        catch { if (!_disposed) StatusMessage = "No se pudo actualizar la actividad."; }
    }
    private async Task RefreshActivityAsync(CancellationToken ct = default)
    {
        var generation = ++_activityGeneration;
        var period = _activityPeriod;
        var activity = await Task.Run(() => _store.GetActivityAsync(period, ct), ct);
        if (!_disposed && generation == _activityGeneration) Replace(ActivityWeeks, activity);
    }
    private void LoadCollapsedGroups(string? value)
    {
        if (_collapsedGroupsLoaded) return;
        _collapsedGroupsLoaded = true;
        try { _collapsedGroups = JsonSerializer.Deserialize<HashSet<string>>(value ?? "[]") ?? []; }
        catch (JsonException) { _collapsedGroups = []; }
    }
    private void RebuildSidebarGroups(IReadOnlyList<Game> filtered)
    {
        var groups = new List<SidebarCategory>();
        void Add(string key, string name, IReadOnlyList<Game> games) => groups.Add(new(key, name, games, !_collapsedGroups.Contains(key), GroupExpandedChanged));
        Add("favorites", LocalizationService.Translate("Favoritos"), filtered.Where(game => game.IsFavorite).ToArray());
        Add("all", LocalizationService.Translate("Todos"), filtered);
        foreach (var collection in _sidebarCollections)
            Add("collection:" + collection.Id, collection.Name, filtered.Where(game => collection.GameIds.Contains(game.Id)).ToArray());
        Replace(SidebarCategories, groups);
        RefreshSidebarEntries();
    }
    private void RebuildDesktopSidebarGroups(IReadOnlyList<Game> games)
    {
        var groups = new List<SidebarCategory>();
        if (!_hiddenSidebarGroups.Contains("favorites"))
            groups.Add(new("favorites", SidebarGroupDisplayName("favorites"), games.Where(game => game.IsFavorite).ToArray(), !_collapsedGroups.Contains("favorites"), DesktopGroupExpandedChanged));
        if (!_hiddenSidebarGroups.Contains("all"))
            groups.Add(new("all", SidebarGroupDisplayName("all"), games, !_collapsedGroups.Contains("all"), DesktopGroupExpandedChanged));
        foreach (var collection in _sidebarCollections)
        {
            var key = "collection:" + collection.Id;
            groups.Add(new(key, collection.Name, games.Where(game => collection.GameIds.Contains(game.Id)).ToArray(),
                !_collapsedGroups.Contains(key), DesktopGroupExpandedChanged));
        }
        var ordered = groups.OrderBy(group => _desktopSidebarOrder.IndexOf(group.Key) is var index && index >= 0 ? index : int.MaxValue);
        Replace(DesktopSidebarEntries, ordered.SelectMany(group => new object[] { group }.Concat(group.IsExpanded ? group.Games.Cast<object>() : [])));
    }
    private void DesktopGroupExpandedChanged(string key, bool expanded)
    {
        if (expanded) _collapsedGroups.Remove(key); else _collapsedGroups.Add(key);
        RebuildDesktopSidebarGroups(DesktopSidebarGames.ToArray());
        PersistCollapsedGroups();
    }
    private void RefreshSidebarEntries() => Replace(SidebarEntries, SidebarCategories.SelectMany(group => new object[] { group }.Concat(group.IsExpanded ? group.Games.Cast<object>() : [])));
    private void GroupExpandedChanged(string key, bool expanded)
    {
        if (expanded) _collapsedGroups.Remove(key); else _collapsedGroups.Add(key);
        RefreshSidebarEntries();
        PersistCollapsedGroups();
    }
    private void PersistCollapsedGroups()
    {
        var json = JsonSerializer.Serialize(_collapsedGroups);
        _groupSave = SaveGroupsAfterAsync(_groupSave, json);
    }
    private async Task SaveGroupsAfterAsync(Task previous, string json)
    {
        try { await previous; await _store.SetPreferenceAsync("library.collapsedGroups", json); }
        catch { if (!_disposed) StatusMessage = "No se pudo guardar el estado de las categorías."; }
    }
}
