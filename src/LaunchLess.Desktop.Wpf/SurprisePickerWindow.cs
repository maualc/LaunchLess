using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

/// <summary>
/// Themed Desktop explainable Surprise picker dialog powered by SurpriseSelectionService and HowLongToBeatLibraryIndex.
/// </summary>
public sealed class SurprisePickerWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly ComboBox _poolCombo;
    private readonly ComboBox _durationCombo;
    private readonly ComboBox _metricCombo;
    private readonly CheckBox _includeWithoutHltb;
    private readonly TextBlock _candidateCountText;
    private readonly TextBlock _winnerTitleText;
    private readonly TextBlock _winnerMetaText;
    private readonly TextBlock _explanationText;
    private readonly Button _openButton;
    private readonly Button _playButton;
    private readonly Button _spinButton;
    private readonly Button _hydrateButton;
    private readonly TextBlock _hydrateStatus;
    private CancellationTokenSource? _hydrateCts;
    private Game? _currentWinner;
    private long? _lastPickedId;

    public Game? SelectedWinnerToOpen { get; private set; }
    public bool LaunchRequested { get; private set; }

    public SurprisePickerWindow(
        MainViewModel vm,
        SurprisePoolKind initialPool = SurprisePoolKind.Installed,
        SurpriseDurationBucket initialDuration = SurpriseDurationBucket.Short)
    {
        _vm = vm;
        Title = LocalizationService.TranslateKey("SurprisePickerTitle");
        Width = 600;
        MinWidth = 500;
        SizeToContent = SizeToContent.Height;
        MaxHeight = 720;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        FontFamily = new FontFamily("Segoe UI");

        var root = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };

        // Filter selectors row
        var selectors = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        selectors.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var poolCol = new StackPanel();
        poolCol.Children.Add(MutedLabel(LocalizationService.TranslateKey("SurprisePickerPoolLabel")));
        _poolCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), DisplayMemberPath = nameof(EnumOption<SurprisePoolKind>.Label) };
        foreach (var pool in Enum.GetValues<SurprisePoolKind>())
            _poolCombo.Items.Add(new EnumOption<SurprisePoolKind>(pool, SurpriseSelectionService.PoolLabel(pool)));
        _poolCombo.SelectedIndex = (int)initialPool;
        poolCol.Children.Add(_poolCombo);
        Grid.SetColumn(poolCol, 0);
        selectors.Children.Add(poolCol);

        var durCol = new StackPanel();
        durCol.Children.Add(MutedLabel(LocalizationService.TranslateKey("SurprisePickerDurationLabel")));
        _durationCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), DisplayMemberPath = nameof(EnumOption<SurpriseDurationBucket>.Label) };
        foreach (var bucket in new[] { SurpriseDurationBucket.Any, SurpriseDurationBucket.Short, SurpriseDurationBucket.Medium, SurpriseDurationBucket.Long, SurpriseDurationBucket.Epic })
            _durationCombo.Items.Add(new EnumOption<SurpriseDurationBucket>(bucket, SurpriseSelectionService.DurationBucketLabel(bucket)));
        _durationCombo.SelectedIndex = initialDuration switch
        {
            SurpriseDurationBucket.Short => 1,
            SurpriseDurationBucket.Medium => 2,
            SurpriseDurationBucket.Long => 3,
            SurpriseDurationBucket.Epic => 4,
            _ => 0
        };
        durCol.Children.Add(_durationCombo);
        Grid.SetColumn(durCol, 2);
        selectors.Children.Add(durCol);

        var metricCol = new StackPanel();
        metricCol.Children.Add(MutedLabel(LocalizationService.TranslateKey("SurprisePickerMetricLabel")));
        _metricCombo = new ComboBox { Height = 34, Margin = new Thickness(0, 4, 0, 0), DisplayMemberPath = nameof(EnumOption<SurpriseDurationMetric>.Label) };
        _metricCombo.Items.Add(new EnumOption<SurpriseDurationMetric>(SurpriseDurationMetric.MainStory, LocalizationService.TranslateKey("SurpriseMetricMain")));
        _metricCombo.Items.Add(new EnumOption<SurpriseDurationMetric>(SurpriseDurationMetric.MainPlusExtra, LocalizationService.TranslateKey("SurpriseMetricMainExtra")));
        _metricCombo.SelectedIndex = 0;
        metricCol.Children.Add(_metricCombo);
        Grid.SetColumn(metricCol, 4);
        selectors.Children.Add(metricCol);

        root.Children.Add(selectors);

        _includeWithoutHltb = new CheckBox
        {
            Content = LocalizationService.TranslateKey("SurpriseIncludeWithoutHltb"),
            IsChecked = initialDuration == SurpriseDurationBucket.Any,
            Margin = new Thickness(0, 2, 0, 10)
        };
        root.Children.Add(_includeWithoutHltb);

        _candidateCountText = new TextBlock { FontSize = 12, Margin = new Thickness(0, 0, 0, 10) };
        _candidateCountText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(_candidateCountText);

        // Winner card
        var winnerCard = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 14)
        };
        winnerCard.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        winnerCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var winnerStack = new StackPanel();
        _winnerTitleText = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _winnerMetaText = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        _winnerMetaText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _explanationText = new TextBlock { FontSize = 12, Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        _explanationText.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");

        winnerStack.Children.Add(_winnerTitleText);
        winnerStack.Children.Add(_winnerMetaText);
        winnerStack.Children.Add(_explanationText);
        winnerCard.Child = winnerStack;
        root.Children.Add(winnerCard);

        // HLTB polite hydration row
        var hydrateRow = new DockPanel { Margin = new Thickness(0, 0, 0, 14), LastChildFill = true };
        _hydrateButton = new Button
        {
            Content = LocalizationService.TranslateKey("SurprisePickerHydrateButton"),
            Padding = new Thickness(10, 5, 10, 5),
            Height = 32
        };
        _hydrateButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _hydrateButton.Click += HydrateMissing_Click;
        DockPanel.SetDock(_hydrateButton, Dock.Left);
        hydrateRow.Children.Add(_hydrateButton);

        _hydrateStatus = new TextBlock
        {
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        _hydrateStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        hydrateRow.Children.Add(_hydrateStatus);
        root.Children.Add(hydrateRow);

        // Action buttons
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _spinButton = new Button
        {
            Content = LocalizationService.TranslateKey("SurprisePickerSpinAgain"),
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _spinButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _spinButton.Click += (_, _) => SpinNow();

        _openButton = new Button
        {
            Content = LocalizationService.TranslateKey("SurprisePickerOpenDetails"),
            Height = 34,
            Padding = new Thickness(14, 0, 14, 0),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _openButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _openButton.Click += (_, _) =>
        {
            if (_currentWinner is null) return;
            SelectedWinnerToOpen = _currentWinner;
            LaunchRequested = false;
            DialogResult = true;
            Close();
        };

        _playButton = new Button
        {
            Content = LocalizationService.TranslateKey("SurprisePickerPlay"),
            Height = 34,
            Padding = new Thickness(16, 0, 16, 0),
            IsDefault = true
        };
        _playButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _playButton.Click += (_, _) =>
        {
            if (_currentWinner is null) return;
            SelectedWinnerToOpen = _currentWinner;
            LaunchRequested = true;
            DialogResult = true;
            Close();
        };

        actions.Children.Add(_spinButton);
        actions.Children.Add(_openButton);
        actions.Children.Add(_playButton);
        root.Children.Add(actions);

        Content = root;
        DialogWindowAppearance.UseTitleBar(this);

        _poolCombo.SelectionChanged += (_, _) => SpinNow();
        _durationCombo.SelectionChanged += (_, _) =>
        {
            var bucket = SelectedDuration;
            _includeWithoutHltb.IsChecked = bucket == SurpriseDurationBucket.Any;
            SpinNow();
        };
        _metricCombo.SelectionChanged += (_, _) => SpinNow();
        _includeWithoutHltb.Checked += (_, _) => SpinNow();
        _includeWithoutHltb.Unchecked += (_, _) => SpinNow();

        Closed += (_, _) => { _hydrateCts?.Cancel(); _hydrateCts?.Dispose(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; Close(); e.Handled = true; }
        };

        SpinNow();
    }

    private SurprisePoolKind SelectedPool => (_poolCombo.SelectedItem as EnumOption<SurprisePoolKind>)?.Value ?? SurprisePoolKind.Installed;
    private SurpriseDurationBucket SelectedDuration => (_durationCombo.SelectedItem as EnumOption<SurpriseDurationBucket>)?.Value ?? SurpriseDurationBucket.Any;
    private SurpriseDurationMetric SelectedMetric => (_metricCombo.SelectedItem as EnumOption<SurpriseDurationMetric>)?.Value ?? SurpriseDurationMetric.MainStory;

    private void SpinNow()
    {
        var criteria = new SurpriseSelectionCriteria(
            Pool: SelectedPool,
            DurationBucket: SelectedDuration,
            DurationMetric: SelectedMetric,
            IncludeGamesWithoutHltb: _includeWithoutHltb.IsChecked == true,
            ExcludeLastPickedGameId: _lastPickedId);

        var result = _vm.ChooseSurpriseExplainable(criteria);
        _currentWinner = result.Winner;
        _lastPickedId = result.Winner?.Id;

        _candidateCountText.Text = LocalizationService.FormatKey("SurprisePickerCandidatePreview", result.EligibleCount, result.ExcludedMissingHltbCount);
        _explanationText.Text = result.ExplanationSummary;

        if (result.Winner is { } winner)
        {
            _winnerTitleText.Text = winner.Title;
            var metaParts = new List<string> { winner.InstalledStateLabel, winner.PlaytimeLabel };
            if (winner.HltbMainMinutes is > 0) metaParts.Add("HLTB: " + winner.HltbCompactSummary);
            if (!string.IsNullOrWhiteSpace(winner.PrimaryStoreLabel)) metaParts.Add(winner.PrimaryStoreLabel);
            _winnerMetaText.Text = string.Join(" · ", metaParts);
            _openButton.IsEnabled = true;
            _playButton.IsEnabled = winner.IsInstalled;
        }
        else
        {
            _winnerTitleText.Text = LocalizationService.TranslateKey("SurpriseEmpty");
            _winnerMetaText.Text = "";
            _openButton.IsEnabled = false;
            _playButton.IsEnabled = false;
        }
    }

    private async void HydrateMissing_Click(object sender, RoutedEventArgs e)
    {
        if (_hydrateCts is not null)
        {
            _hydrateCts.Cancel();
            return;
        }
        _hydrateCts = new CancellationTokenSource();
        _hydrateButton.Content = LocalizationService.Translate("Cancelar");
        try
        {
            var (updated, notFound) = await _vm.HydrateMissingHltbAsync(
                maxGames: 25,
                progress: (done, total) => Dispatcher.BeginInvoke(() =>
                    _hydrateStatus.Text = LocalizationService.FormatKey("SurprisePickerHydratingStatus", done, total)),
                ct: _hydrateCts.Token);
            _hydrateStatus.Text = LocalizationService.FormatKey("SurprisePickerHydrateDone", updated, notFound);
            SpinNow();
        }
        catch (OperationCanceledException)
        {
            _hydrateStatus.Text = LocalizationService.Translate("Cancelado.");
        }
        catch (Exception ex)
        {
            _hydrateStatus.Text = LocalizationService.Translate(ex.Message);
        }
        finally
        {
            _hydrateCts?.Dispose();
            _hydrateCts = null;
            _hydrateButton.Content = LocalizationService.TranslateKey("SurprisePickerHydrateButton");
        }
    }

    private static TextBlock MutedLabel(string text)
    {
        var tb = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return tb;
    }

    private sealed record EnumOption<T>(T Value, string Label);
}
