using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace LaunchLess.Desktop;

public sealed class GameGroupManagerWindow : Window
{
    private readonly LibraryStore _store;
    private readonly LibraryOperationGate? _operationGate;
    private readonly ListBox _suggestions = new() { DisplayMemberPath = nameof(DuplicateSuggestion.Preview), MinHeight = 180 };
    private readonly TextBlock _suggestionDetails = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 10) };
    private readonly ComboBox _first = GameCombo();
    private readonly ComboBox _second = GameCombo();
    private readonly ComboBox _canonical = GameCombo();
    private readonly ComboBox _splitGame = GameCombo();
    private readonly ListBox _copies = new() { SelectionMode = SelectionMode.Extended, DisplayMemberPath = nameof(GameCopy.DisplayLabel), MinHeight = 130 };
    private readonly ComboBox _manageGame = GameCombo();
    private readonly ListBox _manageCopies = new() { DisplayMemberPath = nameof(GameCopy.DisplayLabel), MinHeight = 150 };
    private readonly ListBox _collections = new() { DisplayMemberPath = nameof(SidebarCollection.Name), MinHeight = 150 };
    private readonly TextBox _collectionName = new() { MinWidth = 260, Margin = new Thickness(0, 8, 8, 0) };
    private readonly TextBox _splitTitle = new() { MinWidth = 260, Margin = new Thickness(0, 8, 8, 0) };
    private List<Game> _games = [];
    private IReadOnlyList<DuplicateSuggestion> _duplicateSuggestions = [];

    private readonly long? _initialGameId;

    public GameGroupManagerWindow(LibraryStore store, long? initialGameId = null, LibraryOperationGate? operationGate = null)
    {
        _store = store;
        _operationGate = operationGate;
        _initialGameId = initialGameId;
        Title = LocalizationService.Translate("Organizar juegos");
        var workArea = SystemParameters.WorkArea;
        MaxWidth = Math.Max(1, workArea.Width);
        MaxHeight = Math.Max(1, workArea.Height);
        Width = Math.Min(760, MaxWidth);
        Height = Math.Min(620, MaxHeight);
        MinWidth = Math.Min(640, Width);
        MinHeight = Math.Min(500, Height);
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new DockPanel { Margin = new Thickness(22) };
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        heading.Children.Add(new TextBlock { Text = LocalizationService.Translate("Organizar juegos"), FontSize = 25, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = LocalizationService.Translate("Revisa las sugerencias antes de fusionar. Las ediciones distintas se mantienen separadas."), Margin = new Thickness(0, 5, 0, 0), TextWrapping = TextWrapping.Wrap });
        DockPanel.SetDock(heading, Dock.Top); root.Children.Add(heading);
        var tabs = new TabControl(); root.Children.Add(tabs);
        tabs.Items.Add(BuildSuggestionsTab()); tabs.Items.Add(BuildMergeTab()); tabs.Items.Add(BuildSplitTab());
        tabs.Items.Add(BuildCopyManagerTab()); tabs.Items.Add(BuildCollectionsTab());
        Content = root;
        DialogWindowAppearance.UseTitleBar(this);
        Loaded += async (_, _) => await ReloadAsync();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
        _suggestions.SelectionChanged += (_, _) => UpdateSuggestionPreview();
        _splitGame.SelectionChanged += (_, _) => UpdateSplitCopies();
        _manageGame.SelectionChanged += (_, _) => UpdateManagedCopies();
        _manageCopies.SelectionChanged += (_, _) => UpdateCopyManagementAction();
        _collections.SelectionChanged += (_, _) => UpdateCollectionName();
    }

    private static ScrollViewer ScrollTab(UIElement content) => new()
    {
        Content = content,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    private TabItem BuildSuggestionsTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Estas coincidencias solo se proponen: LaunchLess nunca las fusiona automáticamente."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(_suggestions); panel.Children.Add(_suggestionDetails);
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Actualizar sugerencias", async () => await ReloadAsync()));
        buttons.Children.Add(Button("Fusionar y conservar el primero", MergeSuggestedAsync));
        panel.Children.Add(buttons);
        return new TabItem { Header = LocalizationService.Translate("Sugerencias"), Content = ScrollTab(panel) };
    }

    private TabItem BuildMergeTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Elige los dos juegos y cuál conservar. Las copias y sesiones se trasladarán al juego principal."), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(Labelled("Juego que se añadirá al grupo", _first));
        panel.Children.Add(Labelled("Segundo juego", _second));
        panel.Children.Add(Labelled("Juego principal; se conserva su título y portada", _canonical));
        var preview = new TextBlock { Text = LocalizationService.Translate("La fusión une etiquetas y colecciones, conserva los favoritos si alguno está marcado y mantiene oculto el grupo solo si ambos lo estaban."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 12) };
        panel.Children.Add(preview);
        panel.Children.Add(Button("Fusionar juegos seleccionados", MergeManualAsync));
        return new TabItem { Header = LocalizationService.Translate("Fusionar"), Content = ScrollTab(panel) };
    }

    private TabItem BuildSplitTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Selecciona las copias que deben convertirse en un juego independiente. Las sesiones siguen a su copia."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(Labelled("Juego agrupado", _splitGame));
        panel.Children.Add(_copies);
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = LocalizationService.Translate("Título del nuevo juego"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        row.Children.Add(_splitTitle);
        panel.Children.Add(row);
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Se propone el título original de la copia. Puedes cambiarlo antes de separar."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 12) });
        panel.Children.Add(Button("Separar copias seleccionadas", SplitSelectedAsync));
        return new TabItem { Header = LocalizationService.Translate("Separar copias"), Content = ScrollTab(panel) };
    }

    private TabItem BuildCopyManagerTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Retirar una copia la oculta de uso y de nuevas importaciones; conserva sesiones, historial y archivos. No desinstala el juego."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(Labelled("Juego", _manageGame));
        panel.Children.Add(_manageCopies);
        var action = Button("Retirar copia", ToggleManagedCopyAsync);
        action.IsEnabled = false;
        _manageCopies.Tag = action;
        panel.Children.Add(action);
        return new TabItem { Header = LocalizationService.Translate("Copias"), Content = ScrollTab(panel) };
    }

    private TabItem BuildCollectionsTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Renombrar conserva la selección y las membresías. Borrar una colección solo borra sus membresías; los juegos y filtros guardados se conservan."),
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
        });
        panel.Children.Add(_collections);
        panel.Children.Add(_collectionName);
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(Button("Renombrar colección", RenameCollectionAsync));
        buttons.Children.Add(Button("Borrar colección", DeleteCollectionAsync));
        panel.Children.Add(buttons);
        return new TabItem { Header = LocalizationService.Translate("Colecciones"), Content = ScrollTab(panel) };
    }

    private async Task ReloadAsync()
    {
        try
        {
            var selectedCollectionId = (_collections.SelectedItem as SidebarCollection)?.Id;
            var ownerSelectedId = OwnerSelectedGameId();
            var (games, duplicateSuggestions, collections) = await Task.Run(async () =>
            {
                var loadedGames = (await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId))
                    .OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
                var loadedSuggestions = await _store.GetDuplicateSuggestionsAsync();
                var loadedCollections = await _store.GetSidebarCollectionsAsync();
                return (loadedGames, loadedSuggestions, loadedCollections);
            });
            _games = games;
            _duplicateSuggestions = duplicateSuggestions;
            _suggestions.ItemsSource = _duplicateSuggestions;
            foreach (var combo in new[] { _first, _second, _canonical, _splitGame, _manageGame }) combo.ItemsSource = _games;
            if (_games.Count > 0)
            {
                _first.SelectedItem = _games.FirstOrDefault(game => game.Id == ownerSelectedId) ?? _games[0];
                _second.SelectedItem = _games.FirstOrDefault(game => game.Id != ((Game)_first.SelectedItem).Id) ?? _games[0];
                _canonical.SelectedItem = _first.SelectedItem;
                _splitGame.SelectedItem = _games.FirstOrDefault(game => game.Id == ownerSelectedId) ?? _games[0];
                _manageGame.SelectedItem = _games.FirstOrDefault(game => game.Id == ownerSelectedId) ?? _games[0];
            }
            _collections.ItemsSource = collections;
            _collections.SelectedItem = collections.FirstOrDefault(collection => collection.Id == selectedCollectionId);
            UpdateSplitCopies(); UpdateManagedCopies(); UpdateCollectionName(); UpdateSuggestionPreview();
        }
        catch (Exception error) { DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo cargar la biblioteca"), AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private long OwnerSelectedGameId() => _initialGameId ?? (Owner?.DataContext is LaunchLess.Desktop.ViewModels.MainViewModel vm ? vm.SelectedGame?.Id ?? 0 : 0);

    private void UpdateSuggestionPreview()
    {
        if (_suggestions.SelectedItem is not DuplicateSuggestion item) { _suggestionDetails.Text = LocalizationService.Translate("No hay coincidencias aproximadas pendientes."); return; }
        _suggestionDetails.Text = LocalizationService.Format("{0}\n{1} copias · {2}  +  {3} copias · {4}\nConservando el primero: {5}",
            item.SimilarityLabel, item.First.Copies.Count, item.First.PlaytimeLabel, item.Second.Copies.Count, item.Second.PlaytimeLabel, item.First.Title);
    }

    private void UpdateSplitCopies()
    {
        if (_splitGame.SelectedItem is not Game game) { _copies.ItemsSource = null; return; }
        _copies.ItemsSource = game.Copies;
        _splitTitle.Text = game.Copies.FirstOrDefault(copy => !string.IsNullOrWhiteSpace(copy.SourceTitle))?.SourceTitle ?? game.Title;
    }

    private void UpdateManagedCopies()
    {
        if (_manageGame.SelectedItem is not Game game) { _manageCopies.ItemsSource = null; UpdateCopyManagementAction(); return; }
        _manageCopies.ItemsSource = game.Copies;
        _manageCopies.SelectedItem = game.Copies.FirstOrDefault(copy => copy.IsRetired) ?? game.Copies.FirstOrDefault();
        UpdateCopyManagementAction();
    }

    private void UpdateCopyManagementAction()
    {
        if (_manageCopies.Tag is not Button button) return;
        var selected = _manageCopies.SelectedItem as GameCopy;
        button.IsEnabled = selected is not null;
        button.Content = LocalizationService.Translate(selected?.IsRetired == true ? "Restaurar copia" : "Retirar copia");
    }

    private async Task ToggleManagedCopyAsync()
    {
        if (_manageCopies.SelectedItem is not GameCopy copy) return;
        var title = _manageGame.SelectedItem is Game game ? game.Title : copy.DisplayLabel;
        var preview = copy.IsRetired
            ? LocalizationService.Format("Restaurar «{0}» de {1}?", title, copy.DisplayLabel)
            : LocalizationService.Format("Retirar «{0}» de {1}?\n\nSe conservarán los archivos, las sesiones y el historial. La operación se bloqueará si hay una partida o un trabajo activo.", title, copy.DisplayLabel);
        if (!DialogService.Confirm(this, preview, "Confirmar cambio de copia", copy.IsRetired ? "Restaurar copia" : "Retirar copia")) return;
        var copyId = copy.Id;
        var retire = !copy.IsRetired;
        await ExecuteAsync(() => _store.SetGameCopyRetiredAsync(copyId, retire));
        _manageGame.SelectedItem = _games.FirstOrDefault(candidate => candidate.Id == copy.GameId);
        _manageCopies.SelectedItem = (_manageGame.SelectedItem as Game)?.Copies.FirstOrDefault(candidate => candidate.StableId == copy.StableId);
        UpdateCopyManagementAction();
    }

    private void UpdateCollectionName() => _collectionName.Text = (_collections.SelectedItem as SidebarCollection)?.Name ?? "";

    private async Task RenameCollectionAsync()
    {
        if (_collections.SelectedItem is not SidebarCollection collection) { DialogService.Show(this, LocalizationService.Translate("Selecciona una colección.")); return; }
        var newName = _collectionName.Text;
        await ExecuteAsync(() => _store.RenameCollectionAsync(collection.Id, newName));
    }

    private async Task DeleteCollectionAsync()
    {
        if (_collections.SelectedItem is not SidebarCollection collection) { DialogService.Show(this, LocalizationService.Translate("Selecciona una colección.")); return; }
        var preview = LocalizationService.Format("Borrar «{0}»?\n\nSe quitará de {1} juego(s). Los juegos y el contenido guardado se conservarán.", collection.Name, collection.GameIds.Count);
        if (!DialogService.Confirm(this, preview, "Confirmar borrado de colección", "Eliminar")) return;
        await ExecuteAsync(() => _store.DeleteCollectionAsync(collection.Id));
    }

    private async Task MergeSuggestedAsync()
    {
        if (_suggestions.SelectedItem is not DuplicateSuggestion suggestion) { DialogService.Show(this, LocalizationService.Translate("Selecciona una sugerencia para ver su comparación.")); return; }
        var preview = LocalizationService.Format("Se conservará «{0}» y se moverán {1} copia(s) de «{2}».\n\nHoras combinadas: {3}\nEtiquetas: {4} · {5}",
            suggestion.First.Title, suggestion.Second.Copies.Count, suggestion.Second.Title,
            Game.FormatDuration(suggestion.First.PlaytimeSeconds + suggestion.Second.PlaytimeSeconds), suggestion.First.Tags, suggestion.Second.Tags);
        if (!DialogService.Confirm(this, preview, "Confirmar agrupación", "Agrupar")) return;
        await ExecuteAsync(() => _store.MergeGamesAsync(suggestion.First.Id, suggestion.Second.Id));
    }

    private async Task MergeManualAsync()
    {
        if (_first.SelectedItem is not Game first || _second.SelectedItem is not Game second || _canonical.SelectedItem is not Game canonical || first.Id == second.Id || canonical.Id != first.Id && canonical.Id != second.Id)
        { DialogService.Show(this, LocalizationService.Translate("Selecciona dos juegos distintos y uno de ellos como principal.")); return; }
        var other = canonical.Id == first.Id ? second : first;
        if (!DialogService.Confirm(this, LocalizationService.Format("Fusionar «{0}» dentro de «{1}»?\n\nSe moverán sus copias, horas, sesiones y colecciones. La portada y el título principal se conservarán.", other.Title, canonical.Title), "Confirmar agrupación", "Agrupar")) return;
        await ExecuteAsync(() => _store.MergeGamesAsync(canonical.Id, other.Id));
    }

    private async Task SplitSelectedAsync()
    {
        if (_splitGame.SelectedItem is not Game game) return;
        var copies = _copies.SelectedItems.Cast<GameCopy>().ToArray();
        if (copies.Length == 0 || copies.Length >= game.Copies.Count) { DialogService.Show(this, LocalizationService.Translate("Elige al menos una copia y deja otra en el grupo original.")); return; }
        if (!DialogService.Confirm(this, LocalizationService.Format("Separar {0} copia(s) de «{1}» como «{2}»?", copies.Length, game.Title, _splitTitle.Text.Trim()), "Confirmar separación", "Separar")) return;
        var copyIds = copies.Select(copy => copy.Id).ToArray();
        var splitTitle = _splitTitle.Text;
        await ExecuteAsync(async () => await _store.SplitGameCopiesAsync(game.Id, copyIds, splitTitle));
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try
        {
            if (_operationGate is null)
            {
                await Task.Run(async () =>
                {
                    await action();
                    await CollectMetadataImagesAsync();
                });
            }
            else
            {
                await using var lease = await _operationGate.EnterAsync();
                await Task.Run(async () =>
                {
                    await action();
                    await CollectMetadataImagesAsync();
                });
            }
            await ReloadAsync();
        }
        catch (Exception error) { DialogService.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo cambiar el grupo"), AppDialogButtons.OK, AppDialogKind.Warning); }
    }

    private async Task CollectMetadataImagesAsync()
    {
        try
        {
            var dataRoot = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            using var images = new MetadataImageStore(dataRoot);
            await images.CollectUnreferencedAsync(_store);
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Group management deferred metadata image cleanup: {0}", error.Message); }
    }

    private async Task ExecuteAsync(Func<Task<long>> action) => await ExecuteAsync(async () => { _ = await action(); });

    private static ComboBox GameCombo() => new() { DisplayMemberPath = nameof(Game.Title), MinWidth = 350, Margin = new Thickness(0, 5, 0, 8) };
    private static UIElement Labelled(string label, UIElement control)
    {
        var panel = new StackPanel(); panel.Children.Add(new TextBlock { Text = LocalizationService.Translate(label), Margin = new Thickness(0, 9, 0, 0) }); panel.Children.Add(control); return panel;
    }
    private static Button Button(string label, Func<Task> action)
    {
        var button = new Button { Content = LocalizationService.Translate(label), Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0), MinWidth = 120 };
        button.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        button.Click += async (_, _) => await action(); return button;
    }
}
