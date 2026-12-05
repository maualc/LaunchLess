using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record LibraryFilterSelection(LibraryFilterPreset? Preset, bool SaveNew);

internal sealed partial class LibraryFiltersWindow : Window
{
    private sealed record Choice(LibraryFilterPreset? Preset)
    {
        public override string ToString() => Preset?.Name ?? "All games";
    }

    private readonly ListBox _filters;
    private readonly string _search;

    public LibraryFiltersWindow(IEnumerable<LibraryFilterPreset> filters, LibraryFilterPreset? current, string search)
    {
        AvaloniaXamlLoader.Load(this);
        _search = search;
        _filters = this.FindControl<ListBox>("PresetsList")!;
        var choices = filters.Select(filter => new Choice(filter)).Prepend(new(null)).ToArray();
        _filters.ItemsSource = choices;
        _filters.SelectedItem = choices.FirstOrDefault(choice => choice.Preset?.Id == current?.Id) ?? choices[0];
        Opened += (_, _) => _filters.Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Up or GamepadNavigationAction.Down:
                _filters.SelectedIndex = Math.Clamp(_filters.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1), 0, _filters.ItemCount - 1);
                _filters.ScrollIntoView(_filters.SelectedIndex);
                break;
            case GamepadNavigationAction.Play: ApplyClicked(null, new()); break;
            case GamepadNavigationAction.Back: Close(); break;
        }
    }

    private void ApplyClicked(object? sender, RoutedEventArgs e) =>
        Close(new LibraryFilterSelection((_filters.SelectedItem as Choice)?.Preset, SaveNew: false));

    private void SaveClicked(object? sender, RoutedEventArgs e)
    {
        var nameBox = this.FindControl<TextBox>("NameBox")!;
        var name = nameBox.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            this.FindControl<TextBlock>("StatusText")!.Text = "Enter a name for the filter.";
            nameBox.Focus();
            return;
        }
        var basis = (_filters.SelectedItem as Choice)?.Preset ?? new LibraryFilterPreset("", "");
        var preset = basis with
        {
            Id = Guid.NewGuid().ToString("N"), Name = name, Search = _search.Length > 0 ? _search : basis.Search,
            IsBuiltIn = false, IsPinned = true
        };
        Close(new LibraryFilterSelection(preset, SaveNew: true));
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
