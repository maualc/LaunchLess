using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LaunchLess.Desktop;

/// <summary>
/// Allows manual linking or unlinking of an emulated ROM copy against the local
/// RetroAchievements console catalog (useful for hacks, translations, or unsupported disc containers).
/// </summary>
public sealed class RetroAchievementsLinkWindow : Window
{
    private readonly LibraryStore _store;
    private readonly RetroAchievementsHashIndexService? _hashIndexService;
    private readonly long _gameCopyId;
    private readonly ComboBox _consoleSelector = new() { Height = 34, MinWidth = 220 };
    private readonly TextBox _searchBox = new() { Height = 34, Padding = new Thickness(9, 6, 9, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly ListBox _results = new() { Margin = new Thickness(0, 10, 0, 10), Background = System.Windows.Media.Brushes.Transparent, BorderThickness = new Thickness(1) };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _bindButton = new() { Content = LocalizationService.Translate("Vincular juego seleccionado"), IsDefault = true };
    private readonly Button _refreshIndexButton = new() { Content = LocalizationService.Translate("Actualizar índice RA") };
    private readonly CancellationTokenSource _cts = new();

    public bool BindingChanged { get; private set; }

    public RetroAchievementsLinkWindow(
        LibraryStore store,
        long gameCopyId,
        string initialQuery,
        int initialConsoleId,
        RetroAchievementsHashIndexService? hashIndexService = null)
    {
        _store = store;
        _gameCopyId = gameCopyId;
        _hashIndexService = hashIndexService;

        Title = LocalizationService.Translate("Vincular ROM con RetroAchievements");
        Width = 660;
        Height = 560;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this, allowMinimize: false, allowMaximize: true);

        var root = new DockPanel { Margin = new Thickness(20) };
        root.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        Content = root;

        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        header.Children.Add(new TextBlock
        {
            Text = LocalizationService.Translate("Vincular ROM con RetroAchievements"),
            FontSize = 22,
            FontWeight = FontWeights.SemiBold
        });
        var subtitle = new TextBlock
        {
            Text = LocalizationService.Translate("Busca el juego oficial en el catálogo local de RetroAchievements para enlazar manualmente esta ROM."),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0)
        };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        header.Children.Add(subtitle);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);

        var filters = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        filters.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var consoleChoices = new List<ConsoleChoice> { new(null, LocalizationService.Translate("Todas las consolas")) };
        consoleChoices.AddRange(EmulationSystemCatalog.All.Select(sys => new ConsoleChoice(sys.RaConsoleId, $"{sys.DisplayName} ({sys.ShortName})")));
        _consoleSelector.ItemsSource = consoleChoices;
        _consoleSelector.DisplayMemberPath = nameof(ConsoleChoice.Label);
        _consoleSelector.SelectedItem = consoleChoices.FirstOrDefault(c => c.ConsoleId == initialConsoleId) ?? consoleChoices[0];
        _consoleSelector.SelectionChanged += async (_, _) => await SearchAsync();
        Grid.SetColumn(_consoleSelector, 0);
        filters.Children.Add(_consoleSelector);

        _searchBox.Text = initialQuery ?? "";
        Presentation.SearchBoxFocus.SetClearFocusOnOutsideClick(_searchBox, true);
        _searchBox.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        _searchBox.SetResourceReference(ForegroundProperty, "TextBrush");
        _searchBox.SetResourceReference(BorderBrushProperty, "LineBrush");
        _searchBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); }
        };
        Grid.SetColumn(_searchBox, 2);
        filters.Children.Add(_searchBox);

        var searchButton = new Button { Content = LocalizationService.Translate("Buscar") };
        searchButton.SetResourceReference(StyleProperty, "SecondaryButton");
        searchButton.Click += async (_, _) => await SearchAsync();
        Grid.SetColumn(searchButton, 4);
        filters.Children.Add(searchButton);

        DockPanel.SetDock(filters, Dock.Top);
        root.Children.Add(filters);

        var footer = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_status);

        var buttonRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
        _refreshIndexButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _refreshIndexButton.IsEnabled = _hashIndexService is not null;
        _refreshIndexButton.Click += async (_, _) => await RefreshConsoleIndexAsync();
        DockPanel.SetDock(_refreshIndexButton, Dock.Left);
        buttonRow.Children.Add(_refreshIndexButton);

        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = LocalizationService.Translate("Cerrar"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => Close();
        _bindButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _bindButton.IsEnabled = false;
        _bindButton.Click += async (_, _) => await BindSelectedAsync();
        rightButtons.Children.Add(cancel);
        rightButtons.Children.Add(_bindButton);
        DockPanel.SetDock(rightButtons, Dock.Right);
        buttonRow.Children.Add(rightButtons);

        footer.Children.Add(buttonRow);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        _results.SetResourceReference(BorderBrushProperty, "LineBrush");
        _results.SetResourceReference(ForegroundProperty, "TextBrush");
        _results.DisplayMemberPath = nameof(CatalogOption.Label);
        _results.SelectionChanged += (_, _) => _bindButton.IsEnabled = _results.SelectedItem is CatalogOption;
        _results.MouseDoubleClick += async (_, _) => { if (_results.SelectedItem is CatalogOption) await BindSelectedAsync(); };
        root.Children.Add(_results);

        Loaded += async (_, _) => await SearchAsync();
        Closed += (_, _) => { _cts.Cancel(); _cts.Dispose(); };
    }

    private async Task SearchAsync()
    {
        try
        {
            var consoleId = (_consoleSelector.SelectedItem as ConsoleChoice)?.ConsoleId;
            var matches = await _store.SearchRetroAchievementsCatalogAsync(consoleId, _searchBox.Text, 80, _cts.Token);
            var options = matches.Select(game =>
            {
                var consoleName = EmulationSystemCatalog.FindByRaConsoleId(game.RaConsoleId)?.DisplayName ?? $"RA #{game.RaConsoleId}";
                var achievementsText = game.NumAchievements > 0
                    ? LocalizationService.Format("{0} logros · {1} pts", game.NumAchievements, game.Points)
                    : LocalizationService.Translate("Sin set de logros");
                return new CatalogOption(game, consoleName, $"{game.Title}  —  {consoleName}  ·  ID {game.RaGameId}  ·  {achievementsText}");
            }).ToArray();

            _results.ItemsSource = options;
            _bindButton.IsEnabled = false;
            _status.Text = options.Length == 0
                ? LocalizationService.Translate("Sin resultados en el índice local. Pulsa «Actualizar índice RA» para descargar el catálogo de esta consola.")
                : LocalizationService.Format("{0} juegos encontrados en el índice local.", options.Length);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
    }

    private async Task RefreshConsoleIndexAsync()
    {
        if (_hashIndexService is null) return;
        var consoleId = (_consoleSelector.SelectedItem as ConsoleChoice)?.ConsoleId;
        if (consoleId is null)
        {
            _status.Text = LocalizationService.Translate("Selecciona una consola concreta antes de actualizar su índice de RetroAchievements.");
            return;
        }
        _refreshIndexButton.IsEnabled = false;
        _status.Text = LocalizationService.Translate("Actualizando índice de RetroAchievements…");
        try
        {
            var result = await _hashIndexService.EnsureConsoleIndexAsync(consoleId.Value, forceRefresh: true, _cts.Token);
            _status.Text = result.Notice ?? LocalizationService.Format("Índice actualizado ({0} hashes).", result.HashCount);
            await SearchAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { _status.Text = error.Message; }
        finally { _refreshIndexButton.IsEnabled = true; }
    }

    private async Task BindSelectedAsync()
    {
        if (_results.SelectedItem is not CatalogOption selected) return;
        _bindButton.IsEnabled = false;
        try
        {
            await _store.BindRomToRetroAchievementsAsync(
                _gameCopyId,
                selected.Game.RaGameId,
                selected.Game.Title,
                selected.ConsoleName,
                selected.Game.BoxArtUrl ?? selected.Game.ImageIconUrl,
                "UserConfirmed",
                _cts.Token);
            BindingChanged = true;
            DialogResult = true;
            Close();
        }
        catch (Exception error)
        {
            _status.Text = error.Message;
            _bindButton.IsEnabled = true;
        }
    }

    private sealed record ConsoleChoice(int? ConsoleId, string Label);
    private sealed record CatalogOption(RetroAchievementsCatalogGame Game, string ConsoleName, string Label);
}
