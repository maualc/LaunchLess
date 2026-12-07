using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Import;
using Microsoft.Win32;

namespace LaunchLess.Desktop;

/// <summary>
/// 3-step themed library importer window for Playnite 9/10/11 (folder or .zip) and LaunchLess JSON exchange.
/// Step 1: Pick source -> Step 2: Inspect KPIs, virtualized preview, & policies -> Step 3: Commit + one-click rollback.
/// </summary>
public sealed class LibraryImportWindow : Window
{
    private readonly LibraryStore _store;
    private readonly LibraryImportEngine _engine;
    private readonly Func<Task> _onLibraryMutatedAsync;
    private readonly ObservableCollection<PreviewRow> _visibleRows = [];

    private readonly Grid _step1Panel;
    private readonly Grid _step2Panel;
    private readonly Grid _step3Panel;

    private readonly TextBlock _sourceStatusText;
    private readonly TextBlock _kpiText;
    private readonly TextBlock _warningsText;
    private readonly ListView _previewList;
    private readonly CheckBox _chkStatuses;
    private readonly CheckBox _chkTags;
    private readonly CheckBox _chkCollections;
    private readonly CheckBox _chkFavoritesHidden;
    private readonly CheckBox _chkNotes;
    private readonly CheckBox _chkCovers;
    private readonly ComboBox _playtimePolicyCombo;
    private readonly ComboBox _collisionPolicyCombo;
    private readonly Button _commitButton;
    private readonly Button _backToSourceButton;

    private readonly ProgressBar _progressBar;
    private readonly TextBlock _resultSummaryText;
    private readonly Button _cancelCommitButton;
    private readonly Button _undoImportButton;
    private readonly Button _closeFinishButton;

    private ImportedLibraryPackage? _package;
    private ImportPreviewReport? _preview;
    private ImportCommitResult? _lastResult;
    private string _activeFilter = "all";
    private CancellationTokenSource? _workCts;

    public bool LibraryChanged { get; private set; }

    public LibraryImportWindow(LibraryStore store, Func<Task> onLibraryMutatedAsync)
    {
        _store = store;
        _engine = new LibraryImportEngine(store);
        _onLibraryMutatedAsync = onLibraryMutatedAsync;

        Title = LocalizationService.TranslateKey("ImportLibraryWindowTitle");
        Width = 920;
        Height = 680;
        MinWidth = 760;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "WindowBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: false, allowMaximize: true);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (_workCts is not null) _workCts.Cancel();
                else Close();
                e.Handled = true;
            }
        };
        Closed += (_, _) =>
        {
            _workCts?.Cancel();
            _workCts?.Dispose();
            _workCts = null;
        };

        var root = new Grid { Margin = new Thickness(24, 18, 24, 22) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ImportLibraryWindowTitle"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold
        });
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ImportLibraryWindowSubtitle"),
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        });
        ((TextBlock)header.Children[1]).SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        root.Children.Add(header);

        // STEP 1: Source selection
        _step1Panel = new Grid { Visibility = Visibility.Visible };
        Grid.SetRow(_step1Panel, 1);
        var step1Stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        var sourceCard = CreateSurfaceCard();
        var sourceInner = new StackPanel();
        sourceInner.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ImportStep1Heading"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8)
        });
        var passiveNote = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ImportPlayniteSafetyNote"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Margin = new Thickness(0, 0, 0, 14)
        };
        passiveNote.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        sourceInner.Children.Add(passiveNote);

        var buttonsWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var detectBtn = CreateActionButton("ImportDetectPlayniteButton", primary: true);
        detectBtn.Click += async (_, _) =>
        {
            var detected = PlayniteLibraryReader.TryDetectDefaultLibraryFolder();
            if (detected is null)
            {
                _sourceStatusText!.Text = LocalizationService.TranslateKey("ImportPlayniteNotDetected");
                return;
            }
            await LoadPlayniteSourceAsync(detected);
        };
        var pickFolderBtn = CreateActionButton("ImportPickPlayniteFolderButton", primary: false);
        pickFolderBtn.Click += async (_, _) =>
        {
            var dlg = new OpenFolderDialog { Title = LocalizationService.TranslateKey("ImportPickPlayniteFolderButton") };
            if (dlg.ShowDialog(this) == true) await LoadPlayniteSourceAsync(dlg.FolderName);
        };
        var pickZipBtn = CreateActionButton("ImportPickPlayniteZipButton", primary: false);
        pickZipBtn.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Filter = "Playnite backup (*.zip)|*.zip",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dlg.ShowDialog(this) == true) await LoadPlayniteSourceAsync(dlg.FileName);
        };
        var pickJsonBtn = CreateActionButton("ImportPickExchangeJsonButton", primary: false);
        pickJsonBtn.Click += async (_, _) =>
        {
            var dlg = new OpenFileDialog
            {
                Filter = "LaunchLess exchange (*.json)|*.json",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dlg.ShowDialog(this) == true) await LoadExchangeJsonAsync(dlg.FileName);
        };
        var exportJsonBtn = CreateActionButton("ExportExchangeJsonButton", primary: false);
        exportJsonBtn.Click += async (_, _) => await ExportExchangeJsonAsync();

        buttonsWrap.Children.Add(detectBtn);
        buttonsWrap.Children.Add(pickFolderBtn);
        buttonsWrap.Children.Add(pickZipBtn);
        buttonsWrap.Children.Add(pickJsonBtn);
        buttonsWrap.Children.Add(exportJsonBtn);
        sourceInner.Children.Add(buttonsWrap);

        _sourceStatusText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
        _sourceStatusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        sourceInner.Children.Add(_sourceStatusText);

        sourceCard.Child = sourceInner;
        step1Stack.Children.Add(sourceCard);
        _step1Panel.Children.Add(step1Stack);
        root.Children.Add(_step1Panel);

        // STEP 2: Preview & policies
        _step2Panel = new Grid { Visibility = Visibility.Collapsed };
        Grid.SetRow(_step2Panel, 1);
        _step2Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _step2Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _step2Panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _step2Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _step2Panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var kpiCard = CreateSurfaceCard(margin: new Thickness(0, 0, 0, 10), padding: new Thickness(14, 10, 14, 10));
        var kpiStack = new StackPanel();
        _kpiText = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        _warningsText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        _warningsText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        kpiStack.Children.Add(_kpiText);
        kpiStack.Children.Add(_warningsText);
        kpiCard.Child = kpiStack;
        _step2Panel.Children.Add(kpiCard);

        var filterBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        Grid.SetRow(filterBar, 1);
        foreach (var (id, key) in new[]
        {
            ("all", "ImportFilterAll"),
            ("new", "ImportFilterNew"),
            ("matched", "ImportFilterMatched"),
            ("broken", "ImportFilterBroken"),
            ("unmapped", "ImportFilterUnmapped")
        })
        {
            var filterBtn = CreateActionButton(key, primary: false);
            filterBtn.Padding = new Thickness(10, 4, 10, 4);
            filterBtn.Click += (_, _) => { _activeFilter = id; PopulatePreviewRows(); };
            filterBar.Children.Add(filterBtn);
        }
        _step2Panel.Children.Add(filterBar);

        _previewList = new ListView
        {
            ItemsSource = _visibleRows,
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1)
        };
        _previewList.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _previewList.SetResourceReference(BorderBrushProperty, "LineBrush");
        VirtualizingPanel.SetIsVirtualizing(_previewList, true);
        VirtualizingPanel.SetVirtualizationMode(_previewList, VirtualizationMode.Recycling);
        ScrollViewer.SetCanContentScroll(_previewList, true);
        var gridView = new GridView();
        gridView.Columns.Add(new GridViewColumn { Header = LocalizationService.TranslateKey("ImportColumnTitle"), Width = 280, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PreviewRow.Title)) });
        gridView.Columns.Add(new GridViewColumn { Header = LocalizationService.TranslateKey("ImportColumnStore"), Width = 120, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PreviewRow.Store)) });
        gridView.Columns.Add(new GridViewColumn { Header = LocalizationService.TranslateKey("ImportColumnStatus"), Width = 160, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PreviewRow.ResolutionLabel)) });
        gridView.Columns.Add(new GridViewColumn { Header = LocalizationService.TranslateKey("ImportColumnDetails"), Width = 260, DisplayMemberBinding = new System.Windows.Data.Binding(nameof(PreviewRow.Details)) });
        _previewList.View = gridView;
        Grid.SetRow(_previewList, 2);
        _step2Panel.Children.Add(_previewList);

        var optionsCard = CreateSurfaceCard(margin: new Thickness(0, 0, 0, 12), padding: new Thickness(14, 10, 14, 10));
        Grid.SetRow(optionsCard, 3);
        var optionsStack = new StackPanel();
        var togglesWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _chkStatuses = CreateToggle("ImportFieldStatuses", true);
        _chkTags = CreateToggle("ImportFieldTags", true);
        _chkCollections = CreateToggle("ImportFieldCollections", true);
        _chkFavoritesHidden = CreateToggle("ImportFieldFavoritesHidden", true);
        _chkNotes = CreateToggle("ImportFieldNotes", true);
        _chkCovers = CreateToggle("ImportFieldCovers", true);
        togglesWrap.Children.Add(_chkStatuses);
        togglesWrap.Children.Add(_chkTags);
        togglesWrap.Children.Add(_chkCollections);
        togglesWrap.Children.Add(_chkFavoritesHidden);
        togglesWrap.Children.Add(_chkNotes);
        togglesWrap.Children.Add(_chkCovers);
        optionsStack.Children.Add(togglesWrap);

        var policyGrid = new Grid();
        policyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        policyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        policyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var playtimeBox = new StackPanel();
        playtimeBox.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("ImportPlaytimePolicyLabel"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _playtimePolicyCombo = new ComboBox();
        _playtimePolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportPlaytimePolicy.OrganizationOnly, Content = LocalizationService.TranslateKey("ImportPlaytimeOrganizationOnly") });
        _playtimePolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportPlaytimePolicy.LocalOrEmptyOnly, Content = LocalizationService.TranslateKey("ImportPlaytimeLocalOrEmpty") });
        _playtimePolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportPlaytimePolicy.OverwriteLocal, Content = LocalizationService.TranslateKey("ImportPlaytimeOverwriteLocal") });
        _playtimePolicyCombo.SelectedIndex = 0;
        playtimeBox.Children.Add(_playtimePolicyCombo);
        policyGrid.Children.Add(playtimeBox);

        var collisionBox = new StackPanel();
        Grid.SetColumn(collisionBox, 2);
        collisionBox.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("ImportCollisionPolicyLabel"), FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        _collisionPolicyCombo = new ComboBox();
        _collisionPolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportCollisionPolicy.FillEmptyOnly, Content = LocalizationService.TranslateKey("ImportCollisionFillEmpty") });
        _collisionPolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportCollisionPolicy.MergeKeepLocal, Content = LocalizationService.TranslateKey("ImportCollisionMergeKeepLocal") });
        _collisionPolicyCombo.Items.Add(new ComboBoxItem { Tag = ImportCollisionPolicy.PreferImported, Content = LocalizationService.TranslateKey("ImportCollisionPreferImported") });
        _collisionPolicyCombo.SelectedIndex = 0;
        collisionBox.Children.Add(_collisionPolicyCombo);
        policyGrid.Children.Add(collisionBox);

        optionsStack.Children.Add(policyGrid);
        optionsCard.Child = optionsStack;
        _step2Panel.Children.Add(optionsCard);

        var step2Footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(step2Footer, 4);
        _backToSourceButton = CreateActionButton("ImportBackButton", primary: false);
        _backToSourceButton.Click += (_, _) => ShowStep(1);
        _commitButton = CreateActionButton("ImportConfirmButton", primary: true);
        _commitButton.Click += async (_, _) => await CommitImportAsync();
        step2Footer.Children.Add(_backToSourceButton);
        step2Footer.Children.Add(_commitButton);
        _step2Panel.Children.Add(step2Footer);
        root.Children.Add(_step2Panel);

        // STEP 3: Progress & reversible result
        _step3Panel = new Grid { Visibility = Visibility.Collapsed };
        Grid.SetRow(_step3Panel, 1);
        var resultCard = CreateSurfaceCard();
        var resultStack = new StackPanel();
        resultStack.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ImportStep3Heading"),
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 12)
        });
        _progressBar = new ProgressBar { Height = 8, Minimum = 0, Maximum = 100, Margin = new Thickness(0, 0, 0, 12) };
        resultStack.Children.Add(_progressBar);
        _resultSummaryText = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, Margin = new Thickness(0, 0, 0, 16) };
        resultStack.Children.Add(_resultSummaryText);

        var step3Buttons = new WrapPanel();
        _cancelCommitButton = CreateActionButton("ImportCancelButton", primary: false);
        _cancelCommitButton.Click += (_, _) => _workCts?.Cancel();
        _undoImportButton = CreateActionButton("ImportUndoButton", primary: false);
        _undoImportButton.Visibility = Visibility.Collapsed;
        _undoImportButton.Click += async (_, _) => await UndoImportAsync();
        _closeFinishButton = CreateActionButton("ImportCloseButton", primary: true);
        _closeFinishButton.Visibility = Visibility.Collapsed;
        _closeFinishButton.Click += (_, _) => Close();
        step3Buttons.Children.Add(_cancelCommitButton);
        step3Buttons.Children.Add(_undoImportButton);
        step3Buttons.Children.Add(_closeFinishButton);
        resultStack.Children.Add(step3Buttons);
        resultCard.Child = resultStack;
        _step3Panel.Children.Add(resultCard);
        root.Children.Add(_step3Panel);

        Content = root;
    }

    private void ShowStep(int step)
    {
        _step1Panel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        _step2Panel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        _step3Panel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    private ImportOptions BuildOptions() => new(
        ImportCompletionStatus: _chkStatuses.IsChecked == true,
        ImportTags: _chkTags.IsChecked == true,
        ImportCollections: _chkCollections.IsChecked == true,
        ImportFavoritesAndHidden: _chkFavoritesHidden.IsChecked == true,
        ImportNotes: _chkNotes.IsChecked == true,
        ImportLocalCovers: _chkCovers.IsChecked == true,
        PlaytimePolicy: (_playtimePolicyCombo.SelectedItem as ComboBoxItem)?.Tag is ImportPlaytimePolicy pp ? pp : ImportPlaytimePolicy.OrganizationOnly,
        CollisionPolicy: (_collisionPolicyCombo.SelectedItem as ComboBoxItem)?.Tag is ImportCollisionPolicy cp ? cp : ImportCollisionPolicy.FillEmptyOnly);

    private async Task LoadPlayniteSourceAsync(string path)
    {
        await RunAnalysisAsync(() => PlayniteLibraryReader.ReadAsync(path, cancellationToken: _workCts!.Token));
    }

    private async Task LoadExchangeJsonAsync(string path)
    {
        await RunAnalysisAsync(() => LibraryExchangeService.ReadAsync(path, _workCts!.Token));
    }

    private async Task RunAnalysisAsync(Func<Task<ImportedLibraryPackage>> loadPackage)
    {
        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        _sourceStatusText.Text = LocalizationService.TranslateKey("ImportAnalyzingStatus");
        try
        {
            _package = await loadPackage();
            _preview = await _engine.AnalyzeAsync(_package, BuildOptions(), cancellationToken: _workCts.Token);
            _activeFilter = "all";
            _kpiText.Text = LocalizationService.FormatKey("ImportPreviewKpiSummary",
                _preview.NewCount, _preview.MatchedCount, _preview.MergeableDuplicatesCount,
                _preview.BrokenPathCount, _preview.SkippedFieldCount);
            _warningsText.Text = _preview.Warnings.Count > 0
                ? string.Join(" · ", _preview.Warnings)
                : LocalizationService.FormatKey("ImportPreviewReadyNote", _package.FormatVersion);
            PopulatePreviewRows();
            ShowStep(2);
        }
        catch (OperationCanceledException)
        {
            _sourceStatusText.Text = LocalizationService.TranslateKey("ImportCancelledStatus");
        }
        catch (Exception error)
        {
            _sourceStatusText.Text = LocalizationService.Translate(error.Message);
        }
        finally
        {
            _workCts?.Dispose();
            _workCts = null;
        }
    }

    private void PopulatePreviewRows()
    {
        _visibleRows.Clear();
        if (_preview is null) return;
        foreach (var item in _preview.Items)
        {
            var include = _activeFilter switch
            {
                "new" => item.Resolution is ImportItemResolution.NewGame or ImportItemResolution.MergeableDuplicate,
                "matched" => item.Resolution == ImportItemResolution.MatchedExisting,
                "broken" => item.HasBrokenPath,
                "unmapped" => item.Resolution == ImportItemResolution.UnmappedPlugin || item.Record.SkippedPluginFieldCount > 0,
                _ => true
            };
            if (!include) continue;
            _visibleRows.Add(new PreviewRow(item.Record.Title, item.Record.Store, item.DetailText, BuildRowDetails(item)));
        }
    }

    private static string BuildRowDetails(ImportPreviewItem item)
    {
        var parts = new List<string>(3);
        if (item.Record.Collections.Count > 0) parts.Add(string.Join(", ", item.Record.Collections.Take(2)));
        if (item.Record.Tags.Count > 0) parts.Add("#" + string.Join(", #", item.Record.Tags.Take(2)));
        if (item.Record.IsUnmappedPlugin) parts.Add($"Plugin {item.Record.UnmappedPluginId}");
        return string.Join(" · ", parts);
    }

    private async Task CommitImportAsync()
    {
        if (_preview is null) return;
        ShowStep(3);
        _progressBar.Value = 0;
        _resultSummaryText.Text = LocalizationService.TranslateKey("ImportCommittingStatus");
        _cancelCommitButton.Visibility = Visibility.Visible;
        _undoImportButton.Visibility = Visibility.Collapsed;
        _closeFinishButton.Visibility = Visibility.Collapsed;

        _workCts?.Cancel();
        _workCts?.Dispose();
        _workCts = new CancellationTokenSource();
        try
        {
            var progress = new Progress<ImportProgress>(p =>
            {
                if (p.Total > 0) _progressBar.Value = Math.Clamp(100.0 * p.Processed / p.Total, 0, 100);
            });
            _lastResult = await _engine.CommitAsync(_preview, BuildOptions(), progress, _workCts.Token);
            LibraryChanged = true;
            await _onLibraryMutatedAsync();
            _progressBar.Value = 100;
            _resultSummaryText.Text = LocalizationService.FormatKey("ImportCommitSummary",
                _lastResult.AddedGames, _lastResult.UpdatedGames, _lastResult.PlaytimeUpdated, _lastResult.ElapsedMs);
            _undoImportButton.Visibility = !string.IsNullOrWhiteSpace(_lastResult.RollbackBackupPath) ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            _resultSummaryText.Text = LocalizationService.TranslateKey("ImportCancelledStatus");
        }
        catch (Exception error)
        {
            _resultSummaryText.Text = LocalizationService.Translate(error.Message);
        }
        finally
        {
            _cancelCommitButton.Visibility = Visibility.Collapsed;
            _closeFinishButton.Visibility = Visibility.Visible;
            _workCts?.Dispose();
            _workCts = null;
        }
    }

    private async Task UndoImportAsync()
    {
        if (_lastResult?.RollbackBackupPath is not { } backupPath) return;
        _undoImportButton.IsEnabled = false;
        _resultSummaryText.Text = LocalizationService.TranslateKey("ImportUndoingStatus");
        try
        {
            await _engine.RollbackAsync(backupPath);
            LibraryChanged = true;
            await _onLibraryMutatedAsync();
            _resultSummaryText.Text = LocalizationService.TranslateKey("ImportUndoSuccess");
            _undoImportButton.Visibility = Visibility.Collapsed;
        }
        catch (Exception error)
        {
            _resultSummaryText.Text = LocalizationService.Translate(error.Message);
            _undoImportButton.IsEnabled = true;
        }
    }

    private async Task ExportExchangeJsonAsync()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "LaunchLess exchange (*.json)|*.json",
            DefaultExt = ".json",
            AddExtension = true,
            FileName = $"launchless-exchange-{DateTime.Now:yyyy-MM-dd}.json"
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var count = await LibraryExchangeService.ExportAsync(_store, dlg.FileName, relativePaths: false);
            _sourceStatusText.Text = LocalizationService.FormatKey("ExportExchangeJsonSuccess", count);
        }
        catch (Exception error)
        {
            _sourceStatusText.Text = LocalizationService.Translate(error.Message);
        }
    }

    private static Border CreateSurfaceCard(Thickness? margin = null, Thickness? padding = null)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            Padding = padding ?? new Thickness(18),
            Margin = margin ?? new Thickness(0)
        };
        border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return border;
    }

    private static Button CreateActionButton(string resourceKey, bool primary)
    {
        var btn = new Button
        {
            Content = LocalizationService.TranslateKey(resourceKey),
            Margin = new Thickness(0, 0, 8, 8)
        };
        btn.SetResourceReference(StyleProperty, primary ? "PrimaryButton" : "SecondaryButton");
        return btn;
    }

    private static CheckBox CreateToggle(string resourceKey, bool isChecked) => new()
    {
        Content = LocalizationService.TranslateKey(resourceKey),
        IsChecked = isChecked,
        Margin = new Thickness(0, 0, 14, 6)
    };

    private sealed record PreviewRow(string Title, string Store, string ResolutionLabel, string Details);
}
