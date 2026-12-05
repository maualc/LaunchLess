using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

internal sealed partial class CommandPaletteWindow : Window
{
    private readonly IReadOnlyList<Game> _games;
    private readonly IReadOnlyList<CommandPaletteAction> _actions;
    private readonly Func<Game, bool> _isInstalled;
    private readonly TextBox _query;
    private readonly ListBox _results;
    private string? _displayedQuery;

    public CommandPaletteWindow(IReadOnlyList<Game> games, IReadOnlyList<CommandPaletteAction> actions, Func<Game, bool> isInstalled)
    {
        (_games, _actions, _isInstalled) = (games, actions, isInstalled);
        AvaloniaXamlLoader.Load(this);
        _query = this.FindControl<TextBox>("QueryBox")!;
        _results = this.FindControl<ListBox>("ResultsList")!;
        UpdateResults();
        Opened += (_, _) => _query.Focus();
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
        if (_results is not null) UpdateResults();
    }

    private void UpdateResults()
    {
        _displayedQuery = _query.Text;
        _results.ItemsSource = CommandPaletteService.Search(_displayedQuery, _games, _actions, installedOnPlatform: _isInstalled);
        if (_results.ItemCount > 0) _results.SelectedIndex = 0;
    }

    private void ResultTapped(object? sender, TappedEventArgs e) => Accept();

    private void Accept()
    {
        if (_query.Text != _displayedQuery) UpdateResults();
        if (_results.SelectedItem is CommandPaletteResult result) Close(result);
    }
}
