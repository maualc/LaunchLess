using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

internal sealed class CommandPaletteRow : INotifyPropertyChanged
{
    private Bitmap? _coverBitmap;

    public CommandPaletteRow(CommandPaletteResult result, Geometry? iconGeometry)
    {
        Result = result;
        IconGeometry = iconGeometry;
    }

    public CommandPaletteResult Result { get; }
    public string Title => Result.Title;
    public string Subtitle => Result.Subtitle;
    public bool IsGame => Result.Kind == CommandPaletteEntryKind.Game;
    public Geometry? IconGeometry { get; }

    public Bitmap? CoverBitmap
    {
        get => _coverBitmap;
        set
        {
            if (ReferenceEquals(_coverBitmap, value)) return;
            _coverBitmap = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CoverBitmap)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasNoCover)));
        }
    }

    public bool HasNoCover => _coverBitmap is null;

    public event PropertyChangedEventHandler? PropertyChanged;
}

internal sealed partial class CommandPaletteWindow : Window
{
    private readonly IReadOnlyList<Game> _games;
    private readonly IReadOnlyDictionary<long, Game> _gamesById;
    private readonly IReadOnlyList<CommandPaletteAction> _actions;
    private readonly Func<Game, bool> _isInstalled;
    private readonly TextBox _query;
    private readonly ListBox _results;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _searchLoadCts;
    private string? _displayedQuery;

    public CommandPaletteWindow(IReadOnlyList<Game> games, IReadOnlyList<CommandPaletteAction> actions, Func<Game, bool> isInstalled)
    {
        (_games, _actions, _isInstalled) = (games, actions, isInstalled);
        _gamesById = games.GroupBy(g => g.Id).ToDictionary(g => g.Key, g => g.First());
        AvaloniaXamlLoader.Load(this);
        _query = this.FindControl<TextBox>("QueryBox")!;
        _results = this.FindControl<ListBox>("ResultsList")!;
        UpdateResults();
        Opened += (_, _) => _query.Focus();
        Closed += (_, _) =>
        {
            _searchLoadCts?.Cancel();
            _searchLoadCts?.Dispose();
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
        AddHandler(KeyDownEvent, HandleKeys, RoutingStrategies.Tunnel);
    }

    private void HandleKeys(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Enter: Accept(); break;
            case Key.Up or Key.Down when _results.ItemCount > 0:
                _results.SelectedIndex = Math.Clamp(_results.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, _results.ItemCount - 1);
                _results.ScrollIntoView(_results.SelectedIndex);
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void QueryChanged(object? sender, TextChangedEventArgs e)
    {
        // Avalonia can deliver TextChanged after Enter has already closed the palette.
        if (_results is not null && !_lifetime.IsCancellationRequested) UpdateResults();
    }

    private void UpdateResults()
    {
        _searchLoadCts?.Cancel();
        _searchLoadCts?.Dispose();
        _searchLoadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _searchLoadCts.Token;

        _displayedQuery = _query.Text;
        var raw = CommandPaletteService.Search(_displayedQuery, _games, _actions, installedOnPlatform: _isInstalled);
        var rows = new List<CommandPaletteRow>(raw.Count);
        foreach (var item in raw)
        {
            var row = new CommandPaletteRow(item, item.Kind == CommandPaletteEntryKind.Action ? ResolveActionIcon(item.Action?.Id ?? item.Id) : null);
            if (item.Kind == CommandPaletteEntryKind.Game && item.Game is { } game)
            {
                var candidates = AvaloniaArtworkCache.GetCoverCandidates(game, game.MediaSteamAppId);
                if (candidates.Count > 0)
                {
                    if (AvaloniaArtworkCache.TryGetCachedBitmap(candidates, 72, out var cached) && cached is not null)
                    {
                        row.CoverBitmap = cached;
                    }
                    else
                    {
                        _ = LoadRowCoverAsync(row, candidates, ct);
                    }
                }
            }
            rows.Add(row);
        }

        _results.ItemsSource = rows;
        if (_results.ItemCount > 0) _results.SelectedIndex = 0;
    }

    private static async Task LoadRowCoverAsync(CommandPaletteRow row, IReadOnlyList<string> candidates, CancellationToken ct)
    {
        try
        {
            var bmp = await AvaloniaArtworkCache.LoadBitmapAsync(candidates, 72, ct).ConfigureAwait(false);
            if (bmp is null || ct.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ct.IsCancellationRequested)
                    row.CoverBitmap = bmp;
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static Geometry ResolveActionIcon(string? actionId)
    {
        var key = (actionId ?? "").ToLowerInvariant();
        var path = key switch
        {
            var s when s.Contains("sync") || s.Contains("refresh") => "M18,7 A8,8 0 1 0 19,14 M18,2 L18,7 L13,7",
            var s when s.Contains("browser") => "M12,2 A10,10 0 1 0 12,22 A10,10 0 1 0 12,2 M2,12 H22 M12,2 C15,5 15,19 12,22 C9,19 9,5 12,2",
            var s when s.Contains("store") => "M3,9 V22 H21 V9 M1,9 L4,2 H20 L23,9 Z M8,22 V14 H16 V22",
            var s when s.Contains("chat") || s.Contains("friend") => "M9,11 A4,4 0 1 1 9,3 A4,4 0 1 1 9,11 Z M1,21 C1,16 4.5,13.5 9,13.5 C13.5,13.5 17,16 17,21",
            var s when s.Contains("download") || s.Contains("update") => "M12,3 V15 M7,10 L12,15 L17,10 M4,19 H20",
            var s when s.Contains("filter") => "M3,5 H21 L14,13 V19 L10,21 V13 Z",
            var s when s.Contains("offer") => "M2,3 H12 L22,13 L13,22 L2,11 Z M6,7 H6.1",
            var s when s.Contains("emulat") => "M5,3 H19 L22,6 V21 H2 V6 Z M6,6 H18 V15 H6 Z M6,18 H18",
            var s when s.Contains("connect") || s.Contains("epic") || s.Contains("gog") || s.Contains("amazon") => "M5,3 A3,3 0 1 1 5,9 A3,3 0 1 1 5,3 Z M19,3 A3,3 0 1 1 19,9 A3,3 0 1 1 19,3 Z M12,15 A3,3 0 1 1 12,21 A3,3 0 1 1 12,15 Z",
            var s when s.Contains("profile") || s.Contains("activity") => "M12,12 A4.5,4.5 0 1 1 12,3 A4.5,4.5 0 1 1 12,12 Z M4,21 C4,16.5 7.5,14 12,14 C16.5,14 20,16.5 20,21",
            var s when s.Contains("news") => "M4,4 H18 V20 H4 Z M8,8 H14 M8,12 H14 M8,16 H12",
            var s when s.Contains("capture") => "M3,5 H21 V19 H3 Z M7,15 L11,11 L14,14 L17,10 L21,15 M8,8.5 H8.1",
            var s when s.Contains("theme") => "M12,3 A9,9 0 1 0 21,12 C21,9 18,9 16.5,9 C15,9 14,8 14,6.5 C14,4.5 13.5,3 12,3 Z",
            var s when s.Contains("surprise") => "M12,2 L14.8,8.5 L22,9.3 L16.5,14 L18.2,21 L12,17.3 L5.8,21 L7.5,14 L2,9.3 L9.2,8.5 Z",
            var s when s.Contains("plugin") || s.Contains("metadata") || s.Contains("group") => "M4,4 H10 V10 H4 Z M14,4 H20 V10 H14 Z M4,14 H10 V20 H4 Z M14,14 H20 V20 H14 Z",
            var s when s.Contains("setting") || s.Contains("quickmenu") => "M12,8.5 A3.5,3.5 0 1 0 12,15.5 A3.5,3.5 0 1 0 12,8.5 Z M12,2 V5 M12,19 V22 M2,12 H5 M19,12 H22",
            var s when s.Contains("console") || s.Contains("mode") => "M5,7 H19 C22,7 23,10 23,14 C23,19 20,20 17,16 H7 C4,20 1,19 1,14 C1,10 2,7 5,7 Z",
            var s when s.Contains("add") || s.Contains("import") => "M12,3 V21 M3,12 H21",
            _ => "M4,12 H20 M14,6 L20,12 L14,18"
        };
        return Geometry.Parse(path);
    }

    private void ResultTapped(object? sender, TappedEventArgs e) => Accept();

    private void Accept()
    {
        if (_query.Text != _displayedQuery) UpdateResults();
        if (_results.SelectedItem is CommandPaletteRow row) Close(row.Result);
    }
}
