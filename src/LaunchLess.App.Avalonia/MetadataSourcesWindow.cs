using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-platform Avalonia dialog for per-field metadata source priorities (PC and Emulation presets),
/// persisted in <see cref="LibraryStore.SaveMetadataSourceRulesAsync"/> and showing any pending resumable batch checkpoint.
/// </summary>
internal sealed class MetadataSourcesWindow : Window
{
    private static readonly string[] DefaultPcProviders = ["Steam", "Epic", "IGDB", "ScreenScraper", "TheGamesDB"];
    private static readonly string[] DefaultEmulationProviders = ["ScreenScraper", "TheGamesDB", "IGDB", "Steam", "Epic"];

    private readonly LibraryStore _store;
    private readonly ComboBox _contextCombo;
    private readonly ComboBox _slotCombo;
    private readonly ListBox _orderList;
    private readonly TextBlock _checkpointText;
    private readonly TextBlock _statusText;
    private readonly Button _clearCheckpointBtn;
    private MetadataSourceRules _rules = MetadataSourceRules.Empty();
    private List<string> _currentOrder = [];

    public MetadataSourceRules CurrentRules => _rules;

    public MetadataSourcesWindow(LibraryStore store, ResolvedAppearancePalette? palette = null)
    {
        _store = store;
        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = "Metadata sources";
        Width = 640;
        Height = 520;
        MinWidth = 520;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var root = new Grid
        {
            Margin = new Thickness(22),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto"),
            RowSpacing = 12
        };

        root.Children.Add(new TextBlock
        {
            Text = "Metadata sources by field",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        });

        var selectors = new WrapPanel { ItemSpacing = 10, LineSpacing = 8 };
        _contextCombo = new ComboBox
        {
            Width = 170,
            ItemsSource = new[] { "PC", "Emulation" },
            SelectedIndex = 0
        };
        _contextCombo.SelectionChanged += (_, _) => ReloadCurrentSlotOrder();

        var slots = Enum.GetValues<GameMetadataField>()
            .Where(f => f != GameMetadataField.UserRating)
            .Select(f => f.ToString())
            .Concat(Enum.GetValues<MetadataImageRole>().Select(r => r.ToString()))
            .ToArray();
        _slotCombo = new ComboBox
        {
            Width = 220,
            ItemsSource = slots,
            SelectedIndex = 0
        };
        _slotCombo.SelectionChanged += (_, _) => ReloadCurrentSlotOrder();
        selectors.Children.Add(_contextCombo);
        selectors.Children.Add(_slotCombo);
        Grid.SetRow(selectors, 1);
        root.Children.Add(selectors);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12
        };
        _orderList = new ListBox
        {
            Background = AvaloniaAppearanceService.Brush(active, "SurfaceBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(active, "LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        body.Children.Add(_orderList);

        var controls = new StackPanel { Spacing = 8 };
        var upBtn = new Button { Content = "Move up", MinWidth = 120 };
        upBtn.Click += (_, _) => MoveSelected(-1);
        var downBtn = new Button { Content = "Move down", MinWidth = 120 };
        downBtn.Click += (_, _) => MoveSelected(1);
        var saveBtn = new Button { Content = "Save order", Classes = { "accent" }, MinWidth = 120 };
        saveBtn.Click += async (_, _) => await SaveCurrentSlotAsync(resetToDefault: false);
        var resetBtn = new Button { Content = "Reset default", MinWidth = 120 };
        resetBtn.Click += async (_, _) => await SaveCurrentSlotAsync(resetToDefault: true);
        controls.Children.Add(upBtn);
        controls.Children.Add(downBtn);
        controls.Children.Add(saveBtn);
        controls.Children.Add(resetBtn);
        Grid.SetColumn(controls, 1);
        body.Children.Add(controls);
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        var cpRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _checkpointText = new TextBlock
        {
            Foreground = AvaloniaAppearanceService.Brush(active, "MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        _clearCheckpointBtn = new Button { Content = "Clear pending batch", IsVisible = false };
        _clearCheckpointBtn.Click += async (_, _) =>
        {
            await MetadataBatchCheckpointService.ClearAsync(_store);
            await RefreshCheckpointAsync();
        };
        cpRow.Children.Add(_checkpointText);
        Grid.SetColumn(_clearCheckpointBtn, 1);
        cpRow.Children.Add(_clearCheckpointBtn);
        Grid.SetRow(cpRow, 3);
        root.Children.Add(cpRow);

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        _statusText = new TextBlock
        {
            Foreground = AvaloniaAppearanceService.Brush(active, "MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var closeBtn = new Button { Content = "Close", IsCancel = true, MinWidth = 100 };
        closeBtn.Click += (_, _) => Close();
        footer.Children.Add(_statusText);
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await LoadAsync();
    }

    internal async Task LoadAsync()
    {
        _rules = await _store.GetMetadataSourceRulesAsync();
        ReloadCurrentSlotOrder();
        await RefreshCheckpointAsync();
    }

    internal void MoveSelected(int delta)
    {
        var idx = _orderList.SelectedIndex;
        if (idx < 0 || idx >= _currentOrder.Count) return;
        var next = idx + delta;
        if (next < 0 || next >= _currentOrder.Count) return;
        (_currentOrder[idx], _currentOrder[next]) = (_currentOrder[next], _currentOrder[idx]);
        _orderList.ItemsSource = _currentOrder.ToArray();
        _orderList.SelectedIndex = next;
    }

    internal async Task SaveCurrentSlotAsync(bool resetToDefault)
    {
        if (_slotCombo.SelectedItem is not string slot) return;
        var pc = new Dictionary<string, string[]>(_rules.Pc, StringComparer.Ordinal);
        var emu = new Dictionary<string, string[]>(_rules.Emulation, StringComparer.Ordinal);
        var target = _contextCombo.SelectedIndex == 1 ? emu : pc;
        if (resetToDefault) target.Remove(slot);
        else target[slot] = _currentOrder.ToArray();

        _rules = new MetadataSourceRules(pc, emu);
        await _store.SaveMetadataSourceRulesAsync(_rules);
        ReloadCurrentSlotOrder();
        _statusText.Text = resetToDefault ? $"Default order restored for {slot}." : $"Saved priority for {slot}.";
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.Up:
                if (_orderList.ItemCount > 0) _orderList.SelectedIndex = Math.Max(0, _orderList.SelectedIndex - 1);
                break;
            case GamepadNavigationAction.Down:
                if (_orderList.ItemCount > 0) _orderList.SelectedIndex = Math.Min(_orderList.ItemCount - 1, _orderList.SelectedIndex + 1);
                break;
            case GamepadNavigationAction.Left: MoveSelected(-1); break;
            case GamepadNavigationAction.Right: MoveSelected(1); break;
            case GamepadNavigationAction.Play: _ = SaveCurrentSlotAsync(false); break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private void ReloadCurrentSlotOrder()
    {
        if (_slotCombo.SelectedItem is not string slot) return;
        var emulated = _contextCombo.SelectedIndex == 1;
        var defaults = emulated ? DefaultEmulationProviders : DefaultPcProviders;
        _currentOrder = _rules.GetOrder(emulated, slot).Concat(defaults).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _orderList.ItemsSource = _currentOrder.ToArray();
        if (_currentOrder.Count > 0) _orderList.SelectedIndex = 0;
    }

    private async Task RefreshCheckpointAsync()
    {
        var cp = await MetadataBatchCheckpointService.LoadAsync(_store);
        if (cp is null)
        {
            _checkpointText.Text = "No pending interrupted metadata batches.";
            _clearCheckpointBtn.IsVisible = false;
        }
        else
        {
            _checkpointText.Text = $"Pending batch {cp.BatchId[..Math.Min(6, cp.BatchId.Length)]}: {cp.RemainingGameIds.Length} of {cp.TotalCount} games remaining.";
            _clearCheckpointBtn.IsVisible = true;
        }
    }
}
