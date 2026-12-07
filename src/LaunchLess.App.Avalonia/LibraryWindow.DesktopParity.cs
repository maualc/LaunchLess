using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

public sealed partial class LibraryWindow
{
    private enum LibraryViewMode { List, Grid, Table }
    private LibraryViewMode _viewMode = LibraryViewMode.List;
    private LinuxStatusNotifierTray? _tray;

    private void ToggleSidebarClicked(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Border>("DesktopSidebar") is { } sidebar)
            sidebar.IsVisible = !sidebar.IsVisible;
    }

    private void SidebarCategoryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        Control<TextBox>("SearchBox").Text = tag switch
        {
            "favorites" => "",
            "emulated" => "",
            _ => ""
        };
        _status.Text = $"Sidebar filter: {tag}.";
        _ = RefreshLibraryAsync();
    }

    private void CycleViewModeClicked(object? sender, RoutedEventArgs e)
    {
        _viewMode = _viewMode switch
        {
            LibraryViewMode.List => LibraryViewMode.Grid,
            LibraryViewMode.Grid => LibraryViewMode.Table,
            _ => LibraryViewMode.List
        };
        ApplyViewMode();
    }

    private void ApplyViewMode()
    {
        var modeBtn = this.FindControl<Button>("ViewModeButton");
        var gridScroll = this.FindControl<ScrollViewer>("CoverGridScroll");
        var tableList = this.FindControl<ListBox>("TableViewList");

        if (modeBtn is not null)
            modeBtn.Content = _viewMode switch { LibraryViewMode.Grid => "View: Grid", LibraryViewMode.Table => "View: Table", _ => "View: List" };

        _gamesView.IsVisible = _viewMode == LibraryViewMode.List;
        if (gridScroll is not null) gridScroll.IsVisible = _viewMode == LibraryViewMode.Grid;
        if (tableList is not null) tableList.IsVisible = _viewMode == LibraryViewMode.Table;

        if (_viewMode == LibraryViewMode.Grid) RebuildCoverGrid();
        else if (_viewMode == LibraryViewMode.Table) RebuildTableView();
    }

    private void RebuildCoverGrid()
    {
        if (this.FindControl<ContentControl>("CoverGridHost") is not { } host) return;
        var panel = new JustifiedCoverPanel { TargetRowHeight = 210, ItemWidth = 148, ItemSpacing = 12 };
        foreach (var entry in _entries)
        {
            var card = new Border
            {
                Classes = { "card" },
                Padding = new Thickness(10),
                Cursor = new global::Avalonia.Input.Cursor(global::Avalonia.Input.StandardCursorType.Hand)
            };
            var stack = new StackPanel { Spacing = 6 };
            var coverPath = entry.Game?.CoverPath;
            if (!string.IsNullOrWhiteSpace(coverPath) && File.Exists(coverPath))
            {
                try
                {
                    using var stream = File.OpenRead(coverPath);
                    stack.Children.Add(new Image { Source = Bitmap.DecodeToWidth(stream, 240), Height = 138, Stretch = Stretch.UniformToFill });
                }
                catch { }
            }
            stack.Children.Add(new TextBlock { Text = entry.Title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new TextBlock { Text = entry.Source, Classes = { "caption" }, TextTrimming = TextTrimming.CharacterEllipsis });
            card.Child = stack;
            var captured = entry;
            card.PointerPressed += (_, _) =>
            {
                _gamesView.SelectedItem = captured;
                UpdateSelection();
            };
            panel.Children.Add(card);
        }
        host.Content = panel;
    }

    private void RebuildTableView()
    {
        if (this.FindControl<ListBox>("TableViewList") is not { } table) return;
        table.ItemsSource = _entries.Select(entry =>
        {
            var hours = (entry.Game?.PlaytimeSeconds ?? 0) / 3600d;
            var status = entry.Game?.CompletionStatus ?? "—";
            var fav = entry.Game?.IsFavorite == true ? "★" : "";
            return $"{entry.Title}  |  {entry.Source}  |  {hours:0.1} h  |  {status}  {fav}".Trim();
        }).ToArray();
    }

    private void TableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox lb && lb.SelectedIndex >= 0 && lb.SelectedIndex < _entries.Length)
        {
            _gamesView.SelectedIndex = lb.SelectedIndex;
            UpdateSelection();
        }
    }

    private async void AddGameDialogClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _closed) return;
        var dialog = new AddGameWindow(session.Store, paths);
        await dialog.ShowDialog(this);
        if (dialog.Added && !_closed) await RefreshLibraryAsync();
    }

    private async void BulkEditClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var games = await session.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var dialog = new BulkEditWindow(session.Store, games);
        await dialog.ShowDialog(this);
        if (dialog.AppliedChanges && !_closed) await RefreshLibraryAsync();
    }

    private async void SettingsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _paths is not { } paths || _compatibility is not { } compat || _closed) return;
        var dialog = new SettingsWindow(session.Store, paths, compat, _downloads, _secrets);
        dialog.SettingsChanged += () => _ = RefreshLibraryAsync();
        await dialog.ShowDialog(this);
    }

    private async void FriendsClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _closed) return;
        var dialog = new FriendsAndAchievementsWindow(session.Store);
        await dialog.ShowDialog(this);
    }

    private void EmulationManagerClicked(object? sender, RoutedEventArgs e) => _ = ShowEmulationManagementAsync();
    private void MetadataSourcesClicked(object? sender, RoutedEventArgs e) => _ = ShowMetadataSourcesAsync();

    private async void YouTubeClicked(object? sender, RoutedEventArgs e)
    {
        if (_closed) return;
        var dialog = new YouTubeSearchWindow();
        await dialog.ShowDialog(this);
    }

    private async void UninstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _downloads is not { } downloads || _paths is not { } paths) return;
        if (_gamesView.SelectedItem is not LibraryEntry { LocalCopy: { } copy } entry) return;
        var installs = await session.Store.GetLinuxInstallationsAsync();
        if (!installs.TryGetValue(copy.Id, out var installed))
        {
            _status.Text = "Only LaunchLess-managed store downloads can be uninstalled here.";
            return;
        }
        var dialog = new UninstallConfirmationWindow(entry.Title, installed.InstallPath, downloads, copy, paths);
        await dialog.ShowDialog(this);
        if (dialog.Uninstalled && !_closed) await RefreshLibraryAsync();
    }

    private async void MinimizeToTrayClicked(object? sender, RoutedEventArgs e)
    {
        _tray ??= new LinuxStatusNotifierTray();
        _ = await _tray.TryRegisterAsync();
        _tray.SetMinimizedToTray(true);
        WindowState = WindowState.Minimized;
        _status.Text = "Minimized (working set trimmed via malloc_trim).";
    }

    private void DesktopMusicToggleClicked(object? sender, RoutedEventArgs e)
    {
        var current = _musicSettings ?? ConsoleMusicSettings.FromPreferences(new Dictionary<string, string>());
        SetConsoleMusic(current with { Muted = !current.Muted });
        if (this.FindControl<Button>("MusicToggleButton") is { } btn)
            btn.Content = _musicSettings?.Muted == true ? "♪ Muted" : "♪ Music";
    }
}
