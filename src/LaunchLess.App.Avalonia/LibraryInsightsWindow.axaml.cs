using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record InsightRow(string Title, string Detail, Uri? Link = null);
internal sealed record InsightSection(string Title, IReadOnlyList<InsightRow> Rows, ProfileHeatmapData? Heatmap = null);

internal sealed partial class LibraryInsightsWindow : Window
{
    private static readonly IBrush[] DarkHeatmapLevels = new[] { "#252C36", "#325166", "#3C7393", "#58A3CA", "#8AD2F2" }
        .Select(hex => new SolidColorBrush(Color.Parse(hex))).ToArray();
    private static readonly IBrush[] LightHeatmapLevels = new[] { "#E2E8F0", "#BAE6FD", "#7DD3FC", "#0284C7", "#0369A1" }
        .Select(hex => new SolidColorBrush(Color.Parse(hex))).ToArray();
    private static IBrush[] HeatmapLevels => AvaloniaAppearanceService.Current.IsLight ? LightHeatmapLevels : DarkHeatmapLevels;
    private readonly TabControl _sections;
    private readonly ListBox[] _lists;

    public LibraryInsightsWindow() : this("Activity", "Activity", "", []) { }

    internal LibraryInsightsWindow(string title, string heading, string summary, IReadOnlyList<InsightSection> sections)
    {
        AvaloniaXamlLoader.Load(this);
        Title = title;
        this.FindControl<TextBlock>("Heading")!.Text = heading;
        var summaryText = this.FindControl<TextBlock>("Summary")!;
        summaryText.Text = summary;
        summaryText.IsVisible = summary.Length > 0;
        _sections = this.FindControl<TabControl>("Sections")!;
        _lists = sections.Select(section => CreateRows(section.Rows)).ToArray();
        foreach (var list in _lists)
            list.SelectionChanged += (_, _) => UpdateLinkButton();
        _sections.ItemsSource = sections.Select((section, index) => new TabItem
        {
            Header = section.Title,
            Content = SectionContent(section, _lists[index])
        }).ToArray();
        _sections.SelectedIndex = sections.Count == 0 ? -1 : 0;
        UpdateLinkButton();
        Opened += (_, _) => FocusSection();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        if (_sections.SelectedIndex < 0) return;
        if (action == GamepadNavigationAction.Play) { OpenLinkClicked(null, new()); return; }
        if (action is GamepadNavigationAction.Left or GamepadNavigationAction.Right)
        {
            _sections.SelectedIndex = Math.Clamp(_sections.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1),
                0, _lists.Length - 1);
            FocusSection();
        }
        else if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down)
        {
            var list = _lists[_sections.SelectedIndex];
            if (list.ItemCount == 0) return;
            list.SelectedIndex = Math.Clamp(list.SelectedIndex + (action == GamepadNavigationAction.Up ? -1 : 1),
                0, list.ItemCount - 1);
            list.ScrollIntoView(list.SelectedIndex);
            list.Focus();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter && SelectedLink is not null && _lists[_sections.SelectedIndex].IsKeyboardFocusWithin)
        {
            e.Handled = true;
            OpenLinkClicked(null, new());
        }
        base.OnKeyDown(e);
    }

    private static Control SectionContent(InsightSection section, ListBox list)
    {
        if (section.Heatmap is null) return list;
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), RowSpacing = 12 };
        grid.Children.Add(BuildHeatmap(section.Heatmap));
        Grid.SetRow(list, 1);
        grid.Children.Add(list);
        return grid;
    }

    private static Control BuildHeatmap(ProfileHeatmapData heatmap)
    {
        var weeks = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var week in heatmap.Weeks)
        {
            var days = new StackPanel { Spacing = 2 };
            foreach (var day in week.Days)
            {
                var cell = new Border
                {
                    Width = 11, Height = 11, CornerRadius = new CornerRadius(2),
                    Background = day.IsFuture ? Brushes.Transparent : HeatmapLevels[Math.Clamp(day.Level, 0, HeatmapLevels.Length - 1)]
                };
                if (!day.IsFuture) ToolTip.SetTip(cell, day.TooltipText);
                days.Children.Add(cell);
            }
            weeks.Children.Add(days);
        }
        return new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = heatmap.SummaryLabel, TextWrapping = TextWrapping.Wrap },
                new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Content = weeks }
            }
        };
    }

    private static ListBox CreateRows(IReadOnlyList<InsightRow> rows) => new()
    {
        ItemsSource = rows,
        SelectedIndex = rows.Count == 0 ? -1 : 0,
        ItemTemplate = new FuncDataTemplate<InsightRow>((row, _) => new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = row!.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = row.Detail, Opacity = 0.75, TextWrapping = TextWrapping.Wrap, IsVisible = row.Detail.Length > 0 }
            }
        })
    };

    private void FocusSection()
    {
        if (_sections.SelectedIndex >= 0) _lists[_sections.SelectedIndex].Focus();
        else this.FindControl<Button>("CloseButton")!.Focus();
    }

    private void SectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (IsVisible && ReferenceEquals(e.Source, _sections))
        {
            FocusSection();
            UpdateLinkButton();
        }
    }

    private Uri? SelectedLink => _sections.SelectedIndex >= 0
        ? (_lists[_sections.SelectedIndex].SelectedItem as InsightRow)?.Link : null;

    private void UpdateLinkButton() => this.FindControl<Button>("OpenLinkButton")!.IsVisible = SelectedLink is not null;

    private async void OpenLinkClicked(object? sender, RoutedEventArgs e)
    {
        if (SelectedLink is not { } link) return;
        var status = this.FindControl<TextBlock>("LinkStatus")!;
        status.Text = "";
        try
        {
            if (!await Launcher.LaunchUriAsync(link) && IsVisible) status.Text = "Could not open the system browser.";
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or NotSupportedException)
        {
            if (IsVisible) status.Text = "Could not open the system browser.";
        }
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
