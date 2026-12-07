using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Core.Services.Metadata;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LaunchLess-themed window for detecting probable duplicate titles across stores,
/// merging copies into a unified game group, splitting copies out, and selecting the preferred/primary copy.
/// </summary>
public sealed class GameGroupManagerWindow : Window
{
    private readonly LibraryStore _store;
    private readonly long? _focusGameId;
    private readonly TabControl _tabs;
    private readonly ListBox _suggestionsList;
    private readonly TextBlock _suggestionDetails;
    private readonly ComboBox _mergeFirstCombo;
    private readonly ComboBox _mergeSecondCombo;
    private readonly ComboBox _mergeCanonicalCombo;
    private readonly ComboBox _splitGameCombo;
    private readonly ListBox _splitCopiesList;
    private readonly TextBox _splitTitleBox;
    private readonly ComboBox _manageGameCombo;
    private readonly ListBox _manageCopiesList;
    private readonly Button _setPrimaryBtn;
    private readonly Button _toggleRetireBtn;
    private readonly TextBlock _statusText;

    private List<Game> _games = [];
    private IReadOnlyList<DuplicateSuggestion> _suggestions = [];
    private Dictionary<long, string> _preferredCopyByGameId = [];
    private bool _busy;

    public bool Changed { get; private set; }

    public static string PreferredCopyPreferenceKey(long gameId) =>
        $"game.preferredCopy.{gameId.ToString(CultureInfo.InvariantCulture)}";

    public GameGroupManagerWindow(LibraryStore store, long? focusGameId = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _focusGameId = focusGameId;

        var active = AvaloniaAppearanceService.Current;
        Title = Loc.T("UiGroupsTitle", "Game groups & duplicates");
        Width = 820;
        Height = 620;
        MinWidth = 640;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        var surfaceBrush = AvaloniaAppearanceService.Brush(active, "SurfaceBrush");
        var lineBrush = AvaloniaAppearanceService.Brush(active, "LineBrush");
        var mutedBrush = AvaloniaAppearanceService.Brush(active, "MutedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(active, "TextBrush");

        _suggestionsList = StyledList(surfaceBrush, lineBrush, 200);
        _suggestionsList.SelectionChanged += (_, _) => UpdateSuggestionDetails();
        _suggestionDetails = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = mutedBrush };

        _mergeFirstCombo = GameCombo();
        _mergeSecondCombo = GameCombo();
        _mergeCanonicalCombo = GameCombo();

        _splitGameCombo = GameCombo();
        _splitGameCombo.SelectionChanged += (_, _) => UpdateSplitCopies();
        _splitCopiesList = StyledList(surfaceBrush, lineBrush, 160);
        _splitCopiesList.SelectionMode = SelectionMode.Multiple;
        _splitTitleBox = new TextBox { MinWidth = 280, PlaceholderText = Loc.T("UiAddGameTitleLabel", "Title") };

        _manageGameCombo = GameCombo();
        _manageGameCombo.SelectionChanged += (_, _) => UpdateManagedCopies();
        _manageCopiesList = StyledList(surfaceBrush, lineBrush, 190);
        _manageCopiesList.SelectionChanged += (_, _) => UpdateCopyButtons();
        _setPrimaryBtn = new Button { Content = Loc.T("UiGroupsSetPrimary", "Set as preferred / primary copy"), Classes = { "accent" }, IsEnabled = false };
        _setPrimaryBtn.Click += async (_, _) => await SetPreferredCopyAsync();
        _toggleRetireBtn = new Button { Content = Loc.T("UiGroupsRetireCopy", "Retire copy"), IsEnabled = false };
        _toggleRetireBtn.Click += async (_, _) => await ToggleRetireCopyAsync();

        _statusText = new TextBlock { Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        _tabs = new TabControl();
        _tabs.Items.Add(BuildSuggestionsTab(mutedBrush));
        _tabs.Items.Add(BuildMergeTab(mutedBrush));
        _tabs.Items.Add(BuildSplitTab(mutedBrush));
        _tabs.Items.Add(BuildCopiesTab(mutedBrush));
        if (_focusGameId is > 0) _tabs.SelectedIndex = 3;

        var header = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = Loc.T("UiGroupsTitle", "Game groups & duplicates"), FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = textBrush },
                new TextBlock { Text = Loc.T("UiGroupsSubtitle", "Review probable duplicate titles across stores, merge or split copies, and pick your primary copy."), Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap }
            }
        };

        var closeBtn = new Button { Content = Loc.T("UiClose", "Close"), IsCancel = true, MinWidth = 100 };
        closeBtn.Click += (_, _) => Close();
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        footer.Children.Add(_statusText);
        Grid.SetColumn(closeBtn, 1);
        footer.Children.Add(closeBtn);

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 12
        };
        root.Children.Add(header);
        Grid.SetRow(_tabs, 1);
        root.Children.Add(_tabs);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);

        Content = root;
        Opened += async (_, _) => await ReloadAsync();
    }

    private TabItem BuildSuggestionsTab(IBrush muted)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Estas coincidencias solo se proponen: LaunchLess nunca las fusiona automáticamente."),
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(_suggestionsList);
        panel.Children.Add(_suggestionDetails);

        var refreshBtn = new Button { Content = Loc.T("UiRefresh", "Refresh") };
        refreshBtn.Click += async (_, _) => await ReloadAsync();
        var mergeFirstBtn = new Button { Content = Loc.T("UiGroupsMergeKeepFirst", "Merge (keep first)"), Classes = { "accent" } };
        mergeFirstBtn.Click += async (_, _) => await MergeSuggestedAsync(keepFirst: true);
        var mergeSecondBtn = new Button { Content = Loc.T("UiGroupsMergeKeepSecond", "Merge (keep second)") };
        mergeSecondBtn.Click += async (_, _) => await MergeSuggestedAsync(keepFirst: false);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        actions.Children.Add(refreshBtn);
        actions.Children.Add(mergeFirstBtn);
        actions.Children.Add(mergeSecondBtn);
        panel.Children.Add(actions);

        return new TabItem { Header = Loc.T("UiGroupsTabSuggestions", "Duplicate suggestions"), Content = new ScrollViewer { Content = panel } };
    }

    private TabItem BuildMergeTab(IBrush muted)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Elige los dos juegos y cuál conservar. Las copias y sesiones se trasladarán al juego principal."),
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(Labeled(LocalizationService.Translate("Juego que se añadirá al grupo"), _mergeFirstCombo));
        panel.Children.Add(Labeled(LocalizationService.Translate("Segundo juego"), _mergeSecondCombo));
        panel.Children.Add(Labeled(LocalizationService.Translate("Juego principal; se conserva su título y portada"), _mergeCanonicalCombo));
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("La fusión une etiquetas y colecciones, conserva los favoritos si alguno está marcado y mantiene oculto el grupo solo si ambos lo estaban."),
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        var mergeBtn = new Button { Content = Loc.T("UiGroupsMergeSelected", "Merge selected games"), Classes = { "accent" } };
        mergeBtn.Click += async (_, _) => await MergeManualAsync();
        panel.Children.Add(mergeBtn);

        return new TabItem { Header = Loc.T("UiGroupsTabMerge", "Merge games"), Content = new ScrollViewer { Content = panel } };
    }

    private TabItem BuildSplitTab(IBrush muted)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Selecciona las copias que deben convertirse en un juego independiente. Las sesiones siguen a su copia."),
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(Labeled(LocalizationService.Translate("Juego agrupado"), _splitGameCombo));
        panel.Children.Add(_splitCopiesList);
        panel.Children.Add(Labeled(LocalizationService.Translate("Título del nuevo juego"), _splitTitleBox));
        var splitBtn = new Button { Content = Loc.T("UiGroupsSplitSelected", "Split selected copies"), Classes = { "accent" } };
        splitBtn.Click += async (_, _) => await SplitSelectedAsync();
        panel.Children.Add(splitBtn);

        return new TabItem { Header = Loc.T("UiGroupsTabSplit", "Split copies"), Content = new ScrollViewer { Content = panel } };
    }

    private TabItem BuildCopiesTab(IBrush muted)
    {
        var panel = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Elige qué copia se usa por defecto al lanzar el juego o retira copias que ya no quieras ver."),
            Foreground = muted,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(Labeled(Loc.T("UiLibrary", "Game"), _manageGameCombo));
        panel.Children.Add(_manageCopiesList);

        var actions = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        actions.Children.Add(_setPrimaryBtn);
        actions.Children.Add(_toggleRetireBtn);
        panel.Children.Add(actions);

        return new TabItem { Header = Loc.T("UiGroupsTabCopies", "Primary copy & copies"), Content = new ScrollViewer { Content = panel } };
    }

    private async Task ReloadAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var prevManageId = SelectedGame(_manageGameCombo)?.Id ?? _focusGameId;
            var prevSplitId = SelectedGame(_splitGameCombo)?.Id ?? _focusGameId;
            var (games, suggestions, prefs) = await Task.Run(async () =>
            {
                var loadedGames = (await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId))
                    .OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                var loadedSuggestions = await _store.GetDuplicateSuggestionsAsync();
                var allPrefs = await _store.GetAllPreferencesAsync();
                return (loadedGames, loadedSuggestions, allPrefs);
            });

            _games = games;
            _suggestions = suggestions;
            _preferredCopyByGameId = new Dictionary<long, string>();
            foreach (var kv in prefs)
            {
                if (kv.Key.StartsWith("game.preferredCopy.", StringComparison.Ordinal)
                    && long.TryParse(kv.Key["game.preferredCopy.".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var gid)
                    && !string.IsNullOrWhiteSpace(kv.Value))
                {
                    _preferredCopyByGameId[gid] = kv.Value;
                }
            }

            _suggestionsList.ItemsSource = _suggestions
                .Select(s => $"{s.Preview}  [{s.Similarity:P0}]")
                .ToArray();
            if (_suggestions.Count > 0) _suggestionsList.SelectedIndex = 0;

            var gameItems = _games.Select(FormatGameOption).ToArray();
            foreach (var combo in new[] { _mergeFirstCombo, _mergeSecondCombo, _mergeCanonicalCombo, _splitGameCombo, _manageGameCombo })
                combo.ItemsSource = gameItems;

            if (_games.Count > 0)
            {
                var firstIdx = prevManageId is > 0 ? Math.Max(0, _games.FindIndex(g => g.Id == prevManageId)) : 0;
                var secondIdx = _games.Count > 1 ? (firstIdx == 0 ? 1 : 0) : 0;
                var splitIdx = prevSplitId is > 0 ? Math.Max(0, _games.FindIndex(g => g.Id == prevSplitId)) : firstIdx;
                _mergeFirstCombo.SelectedIndex = firstIdx;
                _mergeSecondCombo.SelectedIndex = secondIdx;
                _mergeCanonicalCombo.SelectedIndex = firstIdx;
                _splitGameCombo.SelectedIndex = splitIdx;
                _manageGameCombo.SelectedIndex = firstIdx;
            }

            UpdateSuggestionDetails();
            UpdateSplitCopies();
            UpdateManagedCopies();
            _statusText.Text = _suggestions.Count == 0
                ? LocalizationService.Format("{0} games loaded · no duplicate suggestions.", _games.Count)
                : LocalizationService.Format("{0} games loaded · {1} duplicate suggestion(s).", _games.Count, _suggestions.Count);
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private void UpdateSuggestionDetails()
    {
        var idx = _suggestionsList.SelectedIndex;
        if (idx < 0 || idx >= _suggestions.Count)
        {
            _suggestionDetails.Text = LocalizationService.Translate("No hay coincidencias aproximadas pendientes.");
            return;
        }
        var item = _suggestions[idx];
        _suggestionDetails.Text = $"{item.SimilarityLabel}\n"
            + $"1) {item.First.Title} ({item.First.SourcesLabel}) · {item.First.SourceCopies.Count} copy(ies) · {item.First.PlaytimeLabel}\n"
            + $"2) {item.Second.Title} ({item.Second.SourcesLabel}) · {item.Second.SourceCopies.Count} copy(ies) · {item.Second.PlaytimeLabel}";
    }

    private void UpdateSplitCopies()
    {
        var game = SelectedGame(_splitGameCombo);
        if (game is null)
        {
            _splitCopiesList.ItemsSource = Array.Empty<string>();
            _splitTitleBox.Text = "";
            return;
        }
        _splitCopiesList.ItemsSource = game.SourceCopies.Select(FormatCopyRow).ToArray();
        _splitTitleBox.Text = game.SourceCopies.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.SourceTitle))?.SourceTitle ?? game.Title;
    }

    private void UpdateManagedCopies()
    {
        var game = SelectedGame(_manageGameCombo);
        if (game is null)
        {
            _manageCopiesList.ItemsSource = Array.Empty<string>();
            UpdateCopyButtons();
            return;
        }
        _preferredCopyByGameId.TryGetValue(game.Id, out var preferredKey);
        _manageCopiesList.ItemsSource = game.SourceCopies.Select(c => FormatManagedCopyRow(c, preferredKey)).ToArray();
        if (game.SourceCopies.Count > 0) _manageCopiesList.SelectedIndex = 0;
        UpdateCopyButtons();
    }

    private void UpdateCopyButtons()
    {
        var game = SelectedGame(_manageGameCombo);
        var idx = _manageCopiesList.SelectedIndex;
        if (game is null || idx < 0 || idx >= game.SourceCopies.Count)
        {
            _setPrimaryBtn.IsEnabled = false;
            _toggleRetireBtn.IsEnabled = false;
            return;
        }
        var copy = game.SourceCopies[idx];
        _setPrimaryBtn.IsEnabled = !copy.IsRetired;
        _toggleRetireBtn.IsEnabled = true;
        _toggleRetireBtn.Content = copy.IsRetired
            ? Loc.T("UiGroupsRestoreCopy", "Restore copy")
            : Loc.T("UiGroupsRetireCopy", "Retire copy");
    }

    private async Task MergeSuggestedAsync(bool keepFirst)
    {
        var idx = _suggestionsList.SelectedIndex;
        if (idx < 0 || idx >= _suggestions.Count) return;
        var s = _suggestions[idx];
        var keep = keepFirst ? s.First : s.Second;
        var merge = keepFirst ? s.Second : s.First;
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            Loc.T("UiGroupsTabMerge", "Merge games"),
            $"Keep \"{keep.Title}\" ({keep.SourcesLabel}) and move {merge.SourceCopies.Count} copy(ies) from \"{merge.Title}\" ({merge.SourcesLabel})?\n\nCombined playtime: {Game.FormatDuration(keep.PlaytimeSeconds + merge.PlaytimeSeconds)}",
            Loc.T("UiGroupsMergeSelected", "Merge"));
        if (!confirmed) return;
        await RunMutationAsync(async () =>
        {
            await _store.MergeGamesAsync(keep.Id, merge.Id);
            await CollectUnreferencedImagesAsync();
        }, $"Merged \"{merge.Title}\" into \"{keep.Title}\".");
    }

    private async Task MergeManualAsync()
    {
        var first = SelectedGame(_mergeFirstCombo);
        var second = SelectedGame(_mergeSecondCombo);
        var canonical = SelectedGame(_mergeCanonicalCombo);
        if (first is null || second is null || canonical is null || first.Id == second.Id
            || (canonical.Id != first.Id && canonical.Id != second.Id))
        {
            _statusText.Text = LocalizationService.Translate("Selecciona dos juegos distintos y uno de ellos como principal.");
            return;
        }
        var other = canonical.Id == first.Id ? second : first;
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            Loc.T("UiGroupsTabMerge", "Merge games"),
            $"Merge \"{other.Title}\" into \"{canonical.Title}\"? All copies, sessions, tags, and collections will be combined.",
            Loc.T("UiGroupsMergeSelected", "Merge"));
        if (!confirmed) return;
        await RunMutationAsync(async () =>
        {
            await _store.MergeGamesAsync(canonical.Id, other.Id);
            await CollectUnreferencedImagesAsync();
        }, $"Merged \"{other.Title}\" into \"{canonical.Title}\".");
    }

    private async Task SplitSelectedAsync()
    {
        var game = SelectedGame(_splitGameCombo);
        if (game is null) return;
        var selectedIndices = _splitCopiesList.Selection.SelectedIndexes
            .Where(i => i >= 0 && i < game.SourceCopies.Count)
            .Distinct()
            .ToArray();
        if (selectedIndices.Length == 0 || selectedIndices.Length >= game.SourceCopies.Count)
        {
            _statusText.Text = LocalizationService.Translate("Elige al menos una copia y deja otra en el grupo original.");
            return;
        }
        var copyIds = selectedIndices.Select(i => game.SourceCopies[i].Id).ToArray();
        var newTitle = _splitTitleBox.Text?.Trim();
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            Loc.T("UiGroupsTabSplit", "Split copies"),
            $"Split {copyIds.Length} copy(ies) out of \"{game.Title}\" into \"{(string.IsNullOrWhiteSpace(newTitle) ? game.Title : newTitle)}\"?",
            Loc.T("UiGroupsSplitSelected", "Split"));
        if (!confirmed) return;
        await RunMutationAsync(async () =>
        {
            await _store.SplitGameCopiesAsync(game.Id, copyIds, newTitle);
        }, $"Split {copyIds.Length} copy(ies) into a separate game.");
    }

    private async Task SetPreferredCopyAsync()
    {
        var game = SelectedGame(_manageGameCombo);
        var idx = _manageCopiesList.SelectedIndex;
        if (game is null || idx < 0 || idx >= game.SourceCopies.Count) return;
        var copy = game.SourceCopies[idx];
        var key = PreferredCopyPreferenceKey(game.Id);
        var value = !string.IsNullOrWhiteSpace(copy.StableId)
            ? copy.StableId
            : copy.Id.ToString(CultureInfo.InvariantCulture);
        await RunMutationAsync(async () =>
        {
            await _store.SetPreferenceAsync(key, value);
        }, $"Set {copy.DisplayLabel} as preferred copy for \"{game.Title}\".");
    }

    private async Task ToggleRetireCopyAsync()
    {
        var game = SelectedGame(_manageGameCombo);
        var idx = _manageCopiesList.SelectedIndex;
        if (game is null || idx < 0 || idx >= game.SourceCopies.Count) return;
        var copy = game.SourceCopies[idx];
        var retire = !copy.IsRetired;
        var confirmed = await ConfirmDialog.ShowAsync(
            this,
            retire ? Loc.T("UiGroupsRetireCopy", "Retire copy") : Loc.T("UiGroupsRestoreCopy", "Restore copy"),
            retire
                ? $"Retire {copy.DisplayLabel} from \"{game.Title}\"? Local files, sessions, and history are preserved."
                : $"Restore {copy.DisplayLabel} in \"{game.Title}\"?",
            retire ? Loc.T("UiGroupsRetireCopy", "Retire copy") : Loc.T("UiGroupsRestoreCopy", "Restore copy"),
            isDestructive: retire);
        if (!confirmed) return;
        await RunMutationAsync(async () =>
        {
            await _store.SetGameCopyRetiredAsync(copy.Id, retire);
        }, retire ? $"Retired {copy.DisplayLabel}." : $"Restored {copy.DisplayLabel}.");
    }

    private async Task RunMutationAsync(Func<Task> action, string successMessage)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            await action();
            Changed = true;
            _busy = false;
            await ReloadAsync();
            _statusText.Text = successMessage;
        }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task CollectUnreferencedImagesAsync()
    {
        try
        {
            var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath));
            if (string.IsNullOrWhiteSpace(dataRoot)) return;
            using var images = new CoreMetadataImageStore(dataRoot);
            await images.CollectUnreferencedAsync(_store);
        }
        catch { }
    }

    private Game? SelectedGame(ComboBox combo) =>
        combo.SelectedIndex >= 0 && combo.SelectedIndex < _games.Count ? _games[combo.SelectedIndex] : null;

    private static string FormatGameOption(Game g) =>
        g.SourceCopies.Count > 1
            ? $"{g.Title}  [{g.SourcesLabel} · {g.SourceCopies.Count} copies]"
            : $"{g.Title}  [{(string.IsNullOrWhiteSpace(g.SourcesLabel) ? g.Platform : g.SourcesLabel)}]";

    private static string FormatCopyRow(GameCopy copy) =>
        $"{copy.DisplayLabel} · {copy.StatusLabel} · {copy.PlaytimeLabel}";

    private static string FormatManagedCopyRow(GameCopy copy, string? preferredKey)
    {
        var isPreferred = !string.IsNullOrWhiteSpace(preferredKey)
            && (string.Equals(preferredKey, copy.StableId, StringComparison.Ordinal)
                || string.Equals(preferredKey, copy.Id.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal));
        var prefix = isPreferred ? "★ [Primary] " : "";
        return $"{prefix}{copy.DisplayLabel} · {copy.StatusLabel} · {copy.PlaytimeLabel}";
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back: Close(); break;
            case GamepadNavigationAction.NextTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex + 1) % _tabs.ItemCount;
                break;
            case GamepadNavigationAction.PrevTab:
                _tabs.SelectedIndex = (_tabs.SelectedIndex - 1 + _tabs.ItemCount) % _tabs.ItemCount;
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    private static ComboBox GameCombo() => new() { HorizontalAlignment = HorizontalAlignment.Stretch };

    private static StackPanel Labeled(string label, Control control) => new()
    {
        Spacing = 4,
        Children = { new TextBlock { Text = label, FontWeight = FontWeight.Medium }, control }
    };

    private static ListBox StyledList(IBrush bg, IBrush border, double minHeight) => new()
    {
        Background = bg,
        BorderBrush = border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        MinHeight = minHeight,
        MaxHeight = 260
    };
}
