using System.ComponentModel;

namespace LauncherLess.Desktop.Models;

public sealed record SidebarCollection(long Id, string Name, IReadOnlySet<long> GameIds);

public sealed class SidebarCategory(string key, string name, IReadOnlyList<Game> games, bool expanded, Action<string, bool> changed) : INotifyPropertyChanged
{
    private bool _isExpanded = expanded;
    public string Key => key;
    public string Name => name;
    public IReadOnlyList<Game> Games => games;
    public int Count => games.Count;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded == value) return; _isExpanded = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded))); changed(key, value); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
