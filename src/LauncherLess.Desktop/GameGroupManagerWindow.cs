using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;

namespace LauncherLess.Desktop;

public sealed class GameGroupManagerWindow : Window
{
    private readonly LibraryStore _store;
    private readonly ListBox _suggestions = new() { DisplayMemberPath = nameof(DuplicateSuggestion.Preview), MinHeight = 180 };
    private readonly TextBlock _suggestionDetails = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 10) };
    private readonly ComboBox _first = GameCombo();
    private readonly ComboBox _second = GameCombo();
    private readonly ComboBox _canonical = GameCombo();
    private readonly ComboBox _splitGame = GameCombo();
    private readonly ListBox _copies = new() { SelectionMode = SelectionMode.Extended, DisplayMemberPath = nameof(GameCopy.DisplayLabel), MinHeight = 130 };
    private readonly TextBox _splitTitle = new() { MinWidth = 260, Margin = new Thickness(0, 8, 8, 0) };
    private List<Game> _games = [];
    private IReadOnlyList<DuplicateSuggestion> _duplicateSuggestions = [];

    private readonly long? _initialGameId;

    public GameGroupManagerWindow(LibraryStore store, long? initialGameId = null)
    {
        _store = store;
        _initialGameId = initialGameId;
        Title = LocalizationService.Translate("Organizar juegos"); Width = 760; Height = 620; MinWidth = 640; MinHeight = 500;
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
        Content = root;
        Loaded += async (_, _) => await ReloadAsync();
        _suggestions.SelectionChanged += (_, _) => UpdateSuggestionPreview();
        _splitGame.SelectionChanged += (_, _) => UpdateSplitCopies();
    }

    private TabItem BuildSuggestionsTab()
    {
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Estas coincidencias solo se proponen: LauncherLess nunca las fusiona automáticamente."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(_suggestions); panel.Children.Add(_suggestionDetails);
        var buttons = new WrapPanel();
        buttons.Children.Add(Button("Actualizar sugerencias", async () => await ReloadAsync()));
        buttons.Children.Add(Button("Fusionar y conservar el primero", MergeSuggestedAsync));
        panel.Children.Add(buttons);
        return new TabItem { Header = LocalizationService.Translate("Sugerencias"), Content = panel };
    }

    private TabItem BuildMergeTab()
    {
        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock { Text = LocalizationService.Translate("Elige los dos juegos y cuál conservar. Las copias y sesiones se trasladarán al juego principal.") });
        panel.Children.Add(Labelled("Juego que se añadirá al grupo", _first));
        panel.Children.Add(Labelled("Segundo juego", _second));
        panel.Children.Add(Labelled("Juego principal; se conserva su título y portada", _canonical));
        var preview = new TextBlock { Text = LocalizationService.Translate("La fusión une etiquetas y colecciones, conserva los favoritos si alguno está marcado y mantiene oculto el grupo solo si ambos lo estaban."), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 14, 0, 12) };
        panel.Children.Add(preview);
        panel.Children.Add(Button("Fusionar juegos seleccionados", MergeManualAsync));
        return new TabItem { Header = LocalizationService.Translate("Fusionar"), Content = panel };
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
        return new TabItem { Header = LocalizationService.Translate("Separar copias"), Content = panel };
    }

    private async Task ReloadAsync()
    {
        try
        {
            _games = (await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId))
                .Concat(await _store.GetGamesAsync("", "hidden", LibraryStore.AllCollectionsId))
                .GroupBy(game => game.Id).Select(group => group.First()).OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            _duplicateSuggestions = await _store.GetDuplicateSuggestionsAsync();
            _suggestions.ItemsSource = _duplicateSuggestions;
            foreach (var combo in new[] { _first, _second, _canonical, _splitGame }) combo.ItemsSource = _games;
            if (_games.Count > 0)
            {
                _first.SelectedItem = _games.FirstOrDefault(game => game.Id == OwnerSelectedGameId()) ?? _games[0]; _second.SelectedItem = _games.FirstOrDefault(game => game.Id != ((Game)_first.SelectedItem).Id) ?? _games[0]; _canonical.SelectedItem = _first.SelectedItem;
                _splitGame.SelectedItem = _games.FirstOrDefault(game => game.Id == OwnerSelectedGameId()) ?? _games[0];
            }
            UpdateSplitCopies(); UpdateSuggestionPreview();
        }
        catch (Exception error) { MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo cargar la biblioteca"), MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private long OwnerSelectedGameId() => _initialGameId ?? (Owner?.DataContext is LauncherLess.Desktop.ViewModels.MainViewModel vm ? vm.SelectedGame?.Id ?? 0 : 0);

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

    private async Task MergeSuggestedAsync()
    {
        if (_suggestions.SelectedItem is not DuplicateSuggestion suggestion) { MessageBox.Show(this, LocalizationService.Translate("Selecciona una sugerencia para ver su comparación.")); return; }
        var preview = LocalizationService.Format("Se conservará «{0}» y se moverán {1} copia(s) de «{2}».\n\nHoras combinadas: {3}\nEtiquetas: {4} · {5}",
            suggestion.First.Title, suggestion.Second.Copies.Count, suggestion.Second.Title,
            Game.FormatDuration(suggestion.First.PlaytimeSeconds + suggestion.Second.PlaytimeSeconds), suggestion.First.Tags, suggestion.Second.Tags);
        if (MessageBox.Show(this, preview, LocalizationService.Translate("Confirmar agrupación"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ExecuteAsync(() => _store.MergeGamesAsync(suggestion.First.Id, suggestion.Second.Id));
    }

    private async Task MergeManualAsync()
    {
        if (_first.SelectedItem is not Game first || _second.SelectedItem is not Game second || _canonical.SelectedItem is not Game canonical || first.Id == second.Id || canonical.Id != first.Id && canonical.Id != second.Id)
        { MessageBox.Show(this, LocalizationService.Translate("Selecciona dos juegos distintos y uno de ellos como principal.")); return; }
        var other = canonical.Id == first.Id ? second : first;
        if (MessageBox.Show(this, LocalizationService.Format("Fusionar «{0}» dentro de «{1}»?\n\nSe moverán sus copias, horas, sesiones y colecciones. La portada y el título principal se conservarán.", other.Title, canonical.Title), LocalizationService.Translate("Confirmar agrupación"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ExecuteAsync(() => _store.MergeGamesAsync(canonical.Id, other.Id));
    }

    private async Task SplitSelectedAsync()
    {
        if (_splitGame.SelectedItem is not Game game) return;
        var copies = _copies.SelectedItems.Cast<GameCopy>().ToArray();
        if (copies.Length == 0 || copies.Length >= game.Copies.Count) { MessageBox.Show(this, LocalizationService.Translate("Elige al menos una copia y deja otra en el grupo original.")); return; }
        if (MessageBox.Show(this, LocalizationService.Format("Separar {0} copia(s) de «{1}» como «{2}»?", copies.Length, game.Title, _splitTitle.Text.Trim()), LocalizationService.Translate("Confirmar separación"), MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        await ExecuteAsync(async () => await _store.SplitGameCopiesAsync(game.Id, copies.Select(copy => copy.Id).ToArray(), _splitTitle.Text));
    }

    private async Task ExecuteAsync(Func<Task> action)
    {
        try { await action(); await ReloadAsync(); }
        catch (Exception error) { MessageBox.Show(this, LocalizationService.Translate(error.Message), LocalizationService.Translate("No se pudo cambiar el grupo"), MessageBoxButton.OK, MessageBoxImage.Warning); }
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
