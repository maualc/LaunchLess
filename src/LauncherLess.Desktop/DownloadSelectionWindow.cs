using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public partial class DownloadSelectionWindow : Window
{
    public sealed class Entry(Game game, GameCopy copy)
    {
        public Game Game { get; } = game;
        public GameCopy Copy { get; } = copy;
        public bool Selected { get; set; }
        public string AccessibleName => Game.Title + " · " + Copy.DisplayLabel;
    }

    private readonly List<Entry> _entries;
    private bool _ready;
    private bool Spanish => LocalizationService.CurrentCode == "es-ES";
    private string Label(string english, string spanish) => Spanish ? spanish : english;
    public IReadOnlyList<(Game Game, GameCopy Copy)> SelectedCopies => _entries.Where(entry => entry.Selected)
        .Select(entry => (entry.Game, entry.Copy)).ToArray();

    public DownloadSelectionWindow(IEnumerable<Game> games)
    {
        _entries = games.Where(game => !game.IsHidden).SelectMany(game => game.Copies
                .Where(copy => !copy.IsRetired && copy.Store is "Epic" or "GOG" or "Amazon"
                    && (!copy.IsInstalled || copy.IsManagedInstallation))
                .Select(copy => new Entry(game, copy)))
            .OrderBy(entry => entry.Game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(entry => entry.Copy.Store, StringComparer.CurrentCultureIgnoreCase).ToList();
        InitializeComponent();
        Title = Label("Download or update games", "Descargar o actualizar juegos");
        MinimizeButton.ToolTip = Label("Minimize", "Minimizar");
        CloseButton.ToolTip = Label("Close", "Cerrar");
        SearchHint.Text = Label("Search games", "Buscar juegos");
        AutomationProperties.SetName(Search, SearchHint.Text);
        AutomationProperties.SetName(Filter, Label("Filter games", "Filtrar juegos"));
        Filter.ItemsSource = new[] { Label("All games", "Todos los juegos"), Label("Not installed", "No instalados"), Label("Installed", "Instalados"), "Epic Games", "GOG", "Amazon Games" };
        Filter.SelectedIndex = 0;
        Empty.Text = Label("No games match the current filters.", "No hay juegos que coincidan con los filtros.");
        Continue.Content = Label("Set up downloads", "Configurar descargas");
        Cancel.Content = Label("Cancel", "Cancelar");
        _ready = true;
        RefreshItems();
        Loaded += (_, _) => Search.Focus();
    }

    private void RefreshItems()
    {
        if (!_ready) return;
        var query = Search.Text.Trim();
        var filter = Filter.SelectedIndex;
        var matches = _entries.Where(entry =>
            (query.Length == 0 || entry.Game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || entry.Copy.DisplayLabel.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            && (filter switch { 1 => !entry.Copy.IsInstalled, 2 => entry.Copy.IsInstalled,
                3 => entry.Copy.Store == "Epic", 4 => entry.Copy.Store == "GOG", 5 => entry.Copy.Store == "Amazon", _ => true })).ToArray();
        // Virtualize pairs to keep the two-column layout without decoding off-screen artwork.
        Items.ItemsSource = matches.Chunk(2).ToArray();
        Empty.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = _entries.Count(entry => entry.Selected);
        SelectionCount.Text = string.Format(CultureInfo.CurrentCulture, Label("{0} selected", "{0} seleccionados"), count);
        Continue.IsEnabled = count > 0;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        SearchHint.Visibility = Search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshItems();
    }
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => RefreshItems();
    private void Selection_Click(object sender, RoutedEventArgs e) => UpdateSelection();
    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Continue_Click(object sender, RoutedEventArgs e)
    {
        if (_entries.Any(entry => entry.Selected)) DialogResult = true;
    }
}
