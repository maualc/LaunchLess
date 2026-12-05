using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record SurprisePickerResult(Game Winner, bool PlayNow);

internal sealed partial class SurprisePickerWindow : Window
{
    private static readonly SurprisePoolKind[] Pools =
    [
        SurprisePoolKind.Installed,
        SurprisePoolKind.NotPlayed,
        SurprisePoolKind.PlanToPlay,
        SurprisePoolKind.CurrentFilter,
        SurprisePoolKind.All
    ];

    private static readonly SurpriseDurationBucket[] Durations =
    [
        SurpriseDurationBucket.Any,
        SurpriseDurationBucket.Short,
        SurpriseDurationBucket.Medium,
        SurpriseDurationBucket.Long,
        SurpriseDurationBucket.Epic
    ];

    private readonly IReadOnlyList<Game> _allGames;
    private readonly IReadOnlyList<Game> _filteredGames;
    private readonly Func<long, bool> _canPlay;
    private readonly HowLongToBeatLibraryIndex? _hltb;
    private readonly IReadOnlyDictionary<long, LocalGameActivity>? _activity;
    private readonly ComboBox _poolBox;
    private readonly ComboBox _durationBox;
    private readonly CheckBox _includeNoHltb;
    private readonly Control[] _stops;
    private Game? _winner;
    private bool _ready;

    public SurprisePickerWindow(
        IReadOnlyList<Game> allGames,
        IReadOnlyList<Game> filteredGames,
        Func<long, bool> canPlay,
        HowLongToBeatLibraryIndex? hltb = null,
        IReadOnlyDictionary<long, LocalGameActivity>? activity = null)
    {
        (_allGames, _filteredGames, _canPlay, _hltb, _activity) = (allGames, filteredGames, canPlay, hltb, activity);
        AvaloniaXamlLoader.Load(this);
        _poolBox = Find<ComboBox>("PoolBox");
        _durationBox = Find<ComboBox>("DurationBox");
        _includeNoHltb = Find<CheckBox>("IncludeNoHltbBox");
        _poolBox.ItemsSource = Pools.Select(SurpriseSelectionService.PoolLabel).ToArray();
        _durationBox.ItemsSource = Durations.Select(bucket => SurpriseSelectionService.DurationBucketLabel(bucket)).ToArray();
        _poolBox.SelectedIndex = 0;
        _durationBox.SelectedIndex = 0;
        _includeNoHltb.IsChecked = true;
        _stops = [_poolBox, _durationBox, _includeNoHltb, Find<Button>("SpinButton"), Find<Button>("SelectButton"),
            Find<Button>("PlayButton"), Find<Button>("CloseButton")];
        _ready = true;
        Spin(excludePrevious: false);
        Opened += (_, _) => Find<Button>("SpinButton").Focus();
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back) { Close(); return; }
        var stops = _stops.Where(control => control.IsEnabled && control.IsEffectivelyVisible).ToArray();
        var index = Array.FindIndex(stops, control => control.IsKeyboardFocusWithin);
        if (action is GamepadNavigationAction.Up or GamepadNavigationAction.Down || index < 0)
        {
            var step = action == GamepadNavigationAction.Up ? -1 : 1;
            stops[Math.Clamp(index + step, 0, stops.Length - 1)].Focus();
            return;
        }
        switch (stops[index])
        {
            case ComboBox { ItemCount: > 0 } box when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                box.SelectedIndex = Math.Clamp(box.SelectedIndex + (action == GamepadNavigationAction.Left ? -1 : 1), 0, box.ItemCount - 1);
                break;
            case CheckBox toggle when action == GamepadNavigationAction.Play:
                toggle.IsChecked = toggle.IsChecked != true;
                break;
            case Button button when action == GamepadNavigationAction.Play:
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
            case Button when action is GamepadNavigationAction.Left or GamepadNavigationAction.Right:
                var next = index + (action == GamepadNavigationAction.Right ? 1 : -1);
                stops[Math.Clamp(next, 0, stops.Length - 1)].Focus();
                break;
        }
    }

    private void CriteriaChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (ReferenceEquals(sender, _durationBox))
        {
            var bucket = SelectedDuration();
            _ready = false;
            _includeNoHltb.IsChecked = bucket == SurpriseDurationBucket.Any;
            _ready = true;
        }
        Spin(excludePrevious: false);
    }

    private void Spin(bool excludePrevious)
    {
        var pool = Pools[Math.Clamp(_poolBox.SelectedIndex, 0, Pools.Length - 1)];
        var duration = SelectedDuration();
        var source = pool == SurprisePoolKind.CurrentFilter ? _filteredGames : _allGames;
        var criteria = new SurpriseSelectionCriteria(
            Pool: pool,
            DurationBucket: duration,
            IncludeGamesWithoutHltb: _includeNoHltb.IsChecked == true,
            ExcludeLastPickedGameId: excludePrevious ? _winner?.Id : null);

        var result = SurpriseSelectionService.Choose(source, criteria, _hltb, _activity);
        _winner = result.Winner;
        Find<TextBlock>("PickedSource").Text = _winner is null ? "" : _winner.Platform;
        Find<TextBlock>("PickedTitle").Text = _winner?.Title ?? "No matching games";
        Find<TextBlock>("ExplanationText").Text = result.ExplanationSummary;
        Find<Button>("SpinButton").IsEnabled = result.EligibleCount > 1;
        Find<Button>("SelectButton").IsEnabled = _winner is not null;
        Find<Button>("PlayButton").IsEnabled = _winner is not null && _canPlay(_winner.Id);
    }

    private SurpriseDurationBucket SelectedDuration() =>
        Durations[Math.Clamp(_durationBox.SelectedIndex, 0, Durations.Length - 1)];

    private void SpinClicked(object? sender, RoutedEventArgs e) => Spin(excludePrevious: true);
    private void SelectClicked(object? sender, RoutedEventArgs e) { if (_winner is not null) Close(new SurprisePickerResult(_winner, PlayNow: false)); }
    private void PlayClicked(object? sender, RoutedEventArgs e) { if (_winner is not null) Close(new SurprisePickerResult(_winner, PlayNow: true)); }
    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
    private T Find<T>(string name) where T : Control => this.FindControl<T>(name)!;
}
