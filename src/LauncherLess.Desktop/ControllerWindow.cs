using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Threading;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Offers;
using LauncherLess.Desktop.Models.Offers;
using LauncherLess.Desktop.ViewModels;
using Forms = System.Windows.Forms;

namespace LauncherLess.Desktop;

// Presentation-only window. The desktop application continues to own all services.
public sealed partial class ControllerWindow : Window
{
    public string SyncStatus { get; set; } = "Consulta el estado de sincronización en Conexiones.";
    private readonly LibraryStore _store;
    private readonly MainViewModel _vm;
    private readonly ControllerLibraryService _library;
    private readonly OffersCacheStore _offersCache;
    private readonly ControllerInputService _input;
    private readonly Action<int> _desktop;
    private readonly Action<string> _openOffer;
    private readonly Grid _root = new();
    private readonly DockPanel _shell = new() { Margin = new Thickness(40, 22, 40, 18) };
    private readonly StackPanel _body = new();
    private readonly StackPanel _homeInfo = new();
    private readonly TextBlock _hints = new() { FontSize = 18, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _notice = new() { FontSize = 19, TextWrapping = TextWrapping.Wrap };
    private readonly Image _background = new() { Stretch = Stretch.UniformToFill };
    private readonly Border _scrim = new() { IsHitTestVisible = false, Background = new LinearGradientBrush(new GradientStopCollection { new(Color.FromArgb(190, 8, 14, 24), 0), new(Color.FromArgb(100, 8, 14, 24), .5), new(Color.FromArgb(15, 8, 14, 24), 1) }, new Point(0, 1), new Point(1, 0)) };
    private readonly TextBlock _clock = new() { Foreground = Brushes.White, FontSize = 21, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 12) };
    private readonly FileImageConverter _images = new();
    private readonly List<Button> _covers = [];
    private readonly Dictionary<string, Button> _navButtons = [];
    private string _lastSignature = "";
    private readonly List<Action> _unwire = [];
    private List<Game> _games = [];
    private List<(GameOffer Offer, Game Game)> _linkedOffers = [];
    private ControllerFilter _filter = new("current", "Biblioteca");
    private string _screen = "Inicio";
    private long? _focusedGame;
    private int _page, _generation;
    private bool _partial = true, _closed, _launching, _refreshing, _swap, _reducedMotion;
    private string _labels = "Automático";
    private FrameworkElement? _modal;
    private IInputElement? _returnFocus;
    private Game? _detail;
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(20) };
    private readonly CancellationTokenSource _discoveryCancellation = new();
    public ControllerWindow(LibraryStore store, MainViewModel vm, OffersCacheStore offersCache, Action<int> desktop, Action<string> openOffer)
    {
        _store = store; _vm = vm; _offersCache = offersCache; _desktop = desktop; _openOffer = openOffer; _library = new(store);
        Title = "LauncherLess · Modo mando"; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual; FontSize = 24;
        SetResourceReference(BackgroundProperty, "CanvasBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        DataContext = vm; Content = _root; _root.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        _root.Children.Add(_background); _root.Children.Add(_scrim); _root.Children.Add(_shell);
        InitializeConsolePresentation();
        var footer = new StackPanel(); footer.Children.Add(_notice); footer.Children.Add(_hints);
        DockPanel.SetDock(footer, Dock.Bottom); _shell.Children.Add(footer);
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var utilities = new StackPanel { Orientation = Orientation.Horizontal }; utilities.Children.Add(IconButton("Buscar", Search)); utilities.Children.Add(IconButton("Filtros", Filters));
        utilities.Children.Add(IconButton("Actualizar", () => _ = Safe(async () => { await _vm.RefreshAsync(); await ReloadAsync(); }))); utilities.Children.Add(IconButton("Menú", QuickMenu));
        utilities.Children.Add(_clock); DockPanel.SetDock(utilities, Dock.Right); header.Children.Add(utilities);
        var nav = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var name in new[] { "Inicio", "Biblioteca", "Logros", "Ofertas", "Perfil", "Ajustes" })
        {
            var button = IconButton(name, () => Go(name));
            var content = new StackPanel(); var icon = ControllerIcons.Create(name, 23); icon.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(icon); content.Children.Add(new TextBlock { Text = name, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) });
            button.Content = content; button.Width = 78; button.MinHeight = 64; button.Padding = new Thickness(6);
            _navButtons[name] = button; nav.Children.Add(button);
        }
        header.Children.Add(nav); DockPanel.SetDock(header, Dock.Top); _shell.Children.Add(header); _clock.Text = DateTime.Now.ToString("HH:mm");
        _shell.Children.Add(new ScrollViewer { Content = _body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _input = new(new SdlGamepadBackend()) { OwnsFocus = () => IsActive && IsVisible && !_launching };
        _hints.Text = "Enter  Aceptar     Esc  Volver     F11  Escritorio"; _hints.Foreground = Brushes.White; _notice.Foreground = Brushes.White;
        _input.Action += Input;
        PreviewKeyDown += KeyInput;
        PreviewMouseMove += (_, _) => Mouse.OverrideCursor = null;
        SizeChanged += (_, _) => { if (_games.Count > 0 && _detail is null && _modal is null && _screen is "Inicio" or "Biblioteca" or "Ofertas") Render(); };
        Activated += async (_, _) => await Safe(async () =>
        {
            if (_detail is { } previous)
            {
                await _vm.RefreshAsync();
                _detail = (await _library.LoadAsync(_partial, _filter)).FirstOrDefault(g => g.Id == previous.Id);
                if (_detail is not null) _vm.SelectLibraryGameCommand.Execute(_detail);
                Render();
            }
            else await ReloadAsync();
        });
        _vm.PropertyChanged += VmChanged;
        _refresh.Tick += async (_, _) => { _clock.Text = DateTime.Now.ToString("HH:mm"); if (IsActive && _modal is null && _detail is null && _screen is "Inicio" or "Biblioteca" or "Ofertas") await Safe(ReloadAsync); };
        Loaded += async (_, _) =>
        {
            try
            {
                _partial = await _store.GetPreferenceAsync("controller.partial") != "false";
                _swap = await _store.GetPreferenceAsync("controller.swap") == "true";
                _reducedMotion = await _store.GetPreferenceAsync("controller.reducedMotion") == "true";
                _labels = await _store.GetPreferenceAsync("controller.labels") ?? "Automático";
                var last = await _store.GetPreferenceAsync("controller.lastPreset");
                _filter = (await _library.PresetsAsync()).FirstOrDefault(p => p.Id == last) ?? _filter;
                var monitor = await _store.GetPreferenceAsync("controller.monitor");
                SetMonitor(Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == monitor) ?? Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle));
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
                await ReloadAsync(); _refresh.Start();
                _ = DiscoverCompatibilityAsync();
            }
            catch (Exception error) { Fail(error); }
        };
        Closed += (_, _) =>
        {
            _closed = true; ++_generation; _refresh.Stop(); _input.Dispose(); _vm.PropertyChanged -= VmChanged;
            _discoveryCancellation.Cancel();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            ClearBindings(); Mouse.OverrideCursor = null;
        };
    }
    private void DisplayChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() => SetMonitor(Forms.Screen.AllScreens.FirstOrDefault(s => s.Bounds.Contains((int)Left, (int)Top)) ?? Forms.Screen.PrimaryScreen!)));
    private void SetMonitor(Forms.Screen screen)
    {
        WindowState = WindowState.Normal;
        var source = PresentationSource.FromVisual(this); var matrix = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var p = matrix.Transform(new Point(screen.Bounds.Left, screen.Bounds.Top));
        var size = matrix.Transform(new Vector(screen.Bounds.Width, screen.Bounds.Height));
        Left = p.X; Top = p.Y; Width = size.X; Height = size.Y;
    }
    private void Fail(Exception error) => _notice.Text = error.Message;
    private async Task DiscoverCompatibilityAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try { await _vm.RefreshControllerCompatibilityAsync(timeout.Token); }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (!_closed) Fail(error); }
        finally { if (!_closed && _detail is null && _modal is null) await Safe(ReloadAsync); }
    }
    private async Task Safe(Func<Task> action) { try { await action(); } catch (Exception error) { Fail(error); } }
    private Button Button(string label, Action action)
    {
        var button = new Button { Content = label, FontSize = 22, MinHeight = 56, Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 12, 12) };
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => { try { action(); } catch (Exception error) { Fail(error); } };
        button.BorderThickness = new Thickness(2);
        button.GotKeyboardFocus += (_, _) => { button.SetResourceReference(Border.BorderBrushProperty, "AccentBrush"); button.BringIntoView(); MoveConsoleFocus(button); };
        button.LostKeyboardFocus += (_, _) => button.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return button;
    }
    private Button AsyncButton(string label, Func<Task> action) => Button(label, () => _ = Safe(action));
    private Button IconButton(string name, Action action)
    {
        var button = Button(name, action); button.Content = ControllerIcons.Create(name);
        button.SetResourceReference(StyleProperty, "NavigationButton"); button.ToolTip = name;
        button.LostKeyboardFocus += (_, _) => button.BorderBrush = Brushes.Transparent;
        button.Width = 52; button.MinHeight = 48; button.Padding = new Thickness(12); button.Margin = new Thickness(0, 0, 10, 8); return button;
    }
    private TextBlock Text(string value, int size = 24) => new() { Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 15) };
    private void BoundText(Panel panel, string path, int size = 24)
    {
        var text = Text("", size); text.SetBinding(TextBlock.TextProperty, new Binding(path)); panel.Children.Add(text);
    }
    private void ClearBindings() { foreach (var action in _unwire) action(); _unwire.Clear(); }
    private async void Go(string screen)
    {
        _achievementPage = false; _screen = screen; _detail = null; _page = 0; await Safe(ReloadAsync);
    }
    private async Task ReloadAsync()
    {
        if (_closed || _refreshing || _modal is not null) return;
        if (_screen is "Ajustes" or "Perfil") { Render(); return; }
        _refreshing = true; var generation = ++_generation;
        try
        {
            var result = await _library.LoadAsync(_partial, _filter);
            if (_closed || generation != _generation) return;
            _games = result.ToList();
            if (_screen == "Ofertas") await LoadControllerOffersAsync(generation);
            var signature = _screen + string.Join("|", result.Select(g => $"{g.Id}:{g.Title}:{g.IsFavorite}:{g.PlaytimeSeconds}:{string.Join(',', g.Copies.Select(c => c.Id + c.InstallState))}"))
                + string.Join("|", _linkedOffers.Select(row => $"{row.Offer.OfferId}:{row.Offer.CurrentPrice?.MinorUnits}:{row.Game.Id}"));
            if (_games.Count > 0 && signature == _lastSignature && _body.Children.Count > 0) return;
            _lastSignature = signature; _games = result.ToList();
            Render();
        }
        catch (Exception error)
        {
            _body.Children.Clear(); _body.Children.Add(Text(error.Message));
            _body.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); Go("Biblioteca"); }));
            _body.Children.Add(Button("Ajustes", () => Go("Ajustes"))); FocusFirst(_body); Fail(error);
        }
        finally { _refreshing = false; }
    }
    private void Render()
    {
        ClearBindings(); _body.Children.Clear(); _covers.Clear();
        _consoleFocus.Visibility = Visibility.Collapsed;
        foreach (var path in Descendants(_shell).OfType<System.Windows.Shapes.Path>())
            if (_screen == "Inicio" && _detail is null) path.Stroke = Brushes.White; else path.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        foreach (var (name, button) in _navButtons)
        {
            if (_screen == "Inicio" && _detail is null) button.Foreground = Brushes.White; else button.SetResourceReference(ForegroundProperty, "TextBrush");
            if (name == _screen) foreach (var icon in Descendants(button).OfType<System.Windows.Shapes.Path>()) icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
        }
        if (_detail is not null) { _background.Opacity = .12; _scrim.Opacity = 0; if (_achievementPage) Achievements(); else Details(_detail); return; }
        var home = _screen == "Inicio" && _detail is null;
        _background.Opacity = home ? 1 : .12; _scrim.Opacity = home ? 1 : 0;
        if (!home && _screen is not "Ofertas" and not "Logros") _body.Children.Add(Text(_screen, 36));
        if (_screen == "Ajustes") { Settings(); return; }
        if (_screen == "Perfil") { Profile(); return; }
        if (_screen == "Logros") { TrophyLibrary(); return; }
        if (_screen == "Ofertas") { RenderOffers(); return; }
        if (!home && _filter.Id != "current") _body.Children.Add(Text(_filter.Name, 20));
        var games = home ? _games.OrderByDescending(g => g.LastPlayedAtUtc.HasValue).ThenByDescending(g => g.LastPlayedAtUtc).ThenByDescending(g => g.PlaytimeSeconds).ThenBy(g => g.Title).Take(12).ToList() : _games;
        if (games.Count == 0)
        {
            _body.Children.Add(Text("No hay juegos compatibles para este filtro."));
            _body.Children.Add(Button("Biblioteca completa", () => Go("Biblioteca")));
            _body.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); Go("Biblioteca"); }));
            _body.Children.Add(Button("Revisar juegos en el escritorio", () => _desktop(0))); FocusFirst(_body); return;
        }
        // Only materialize one viewport-sized page; stable IDs preserve focus across pages.
        const int pageSize = 12; _page = Math.Clamp(_page, 0, (games.Count - 1) / pageSize);
        Panel row = _screen == "Inicio" ? new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 12, 10, 12) } : new UniformGrid { Columns = Math.Max(3, (int)(Width / 270)), Margin = new Thickness(0, 5, 0, 15) };
        foreach (var game in games.Skip(_page * pageSize).Take(pageSize))
        {
            var card = Button(game.Title, () => { _detail = game; _vm.SelectLibraryGameCommand.Execute(game); Render(); });
            card.SetResourceReference(StyleProperty, "NavigationButton"); card.Padding = new Thickness(8); card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            card.Tag = game.Id;
            if (home) { card.Width = Math.Clamp(Width * .066, 84, 130); card.Padding = new Thickness(5); card.ToolTip = game.Title; }
            var stack = new StackPanel(); var art = new Grid { Height = home ? Math.Clamp(Width * .066, 84, 130) - 10 : Math.Clamp(Height * .23, 110, 250), ClipToBounds = true };
            art.SetResourceReference(Panel.BackgroundProperty, "RaisedBrush");
            var initials = Text(game.Initials, 40); initials.HorizontalAlignment = HorizontalAlignment.Center; initials.VerticalAlignment = VerticalAlignment.Center; art.Children.Add(initials);
            art.Children.Add(new Image { Source = _images.Convert(game.ArtworkSource!, typeof(ImageSource), 320, System.Globalization.CultureInfo.CurrentCulture) as ImageSource, Stretch = Stretch.UniformToFill });
            stack.Children.Add(art); if (!home) stack.Children.Add(Text(game.Title, 21)); card.Content = stack;
            card.GotKeyboardFocus += (_, _) => Preview(game);
            card.RenderTransformOrigin = new Point(.5, .5);
            card.GotKeyboardFocus += (_, _) => AnimateCover(card, home ? 1.06 : 1.025);
            card.LostKeyboardFocus += (_, _) => { AnimateCover(card, 1); card.BorderBrush = Brushes.Transparent; };
            row.Children.Add(card); _covers.Add(card);
        }
        if (_screen == "Inicio") _body.Children.Add(new ScrollViewer { Content = row, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        else _body.Children.Add(row);
        if (_screen == "Biblioteca")
        {
            var paging = new WrapPanel();
            paging.Children.Add(Button("Anterior", () => { _page = Math.Max(0, _page - 1); Render(); }));
            paging.Children.Add(Text($"{games.Count} juegos · página {_page + 1} / {(games.Count + pageSize - 1) / pageSize}", 21));
            paging.Children.Add(Button("Siguiente", () => { if ((_page + 1) * pageSize < games.Count) _page++; Render(); })); _body.Children.Add(paging);
        }
        if (home) { _homeInfo.Margin = new Thickness(22, Math.Clamp(Height * .15, 60, 170), 0, 0); _homeInfo.MaxWidth = Math.Max(400, Width * .48); _homeInfo.HorizontalAlignment = HorizontalAlignment.Left; _homeInfo.SetValue(TextElement.ForegroundProperty, Brushes.White); _body.Children.Add(_homeInfo); }
        var chosen = _covers.FirstOrDefault(c => (long)c.Tag == _focusedGame) ?? _covers[0];
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (!_closed && _modal is null) chosen.Focus(); }));
    }
    private async Task LoadControllerOffersAsync(int generation)
    {
        var country = _vm.CurrentOfferCountry;
        var stores = _vm.CurrentOfferStoreIds;
        var scope = OffersCatalogService.ScopeFor("IsThereAnyDeal", country, stores);
        var snapshot = (await _offersCache.GetSnapshotsAsync()).FirstOrDefault(item => item.Provider == "IsThereAnyDeal" && item.ScopeId == scope);
        if (_closed || generation != _generation) return;
        if (snapshot is null || _games.Count == 0) { _linkedOffers = []; return; }
        var gameById = _games.ToDictionary(game => game.Id);
        var links = await _store.GetOfferProductLinksAsync("IsThereAnyDeal");
        _linkedOffers = snapshot.Offers
            .Where(offer => offer.Kind == GameOfferKind.Discount && offer.DiscountPercent is > 0
                && links.TryGetValue(offer.OfferId, out var gameId) && gameById.ContainsKey(gameId))
            .Select(offer => (offer, gameById[links[offer.OfferId]]))
            .OrderByDescending(row => row.offer.DiscountPercent)
            .ThenBy(row => row.offer.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(row => (row.offer, row.Item2))
            .ToList();
    }

    private void RenderOffers()
    {
        _body.Children.Add(Text("Descuentos para tus juegos compatibles", 32));
        _body.Children.Add(Text("Solo aparecen ofertas vinculadas manualmente a juegos que admiten mando.", 19));
        if (_linkedOffers.Count == 0)
        {
            _body.Children.Add(Text("No hay descuentos vinculados a juegos compatibles."));
            _body.Children.Add(Button("Abrir ofertas en el escritorio", () => _desktop(0)));
            FocusFirst(_body);
            return;
        }

        var list = new StackPanel();
        foreach (var (offer, game) in _linkedOffers)
        {
            var label = $"{game.Title} · {offer.Title}\n{offer.Store} · {offer.CurrentPriceLabel} · -{offer.DiscountPercent}%";
            var item = Button(label, () => ShowOfferDetails(offer, game));
            item.HorizontalContentAlignment = HorizontalAlignment.Left;
            item.MinHeight = 86;
            item.Margin = new Thickness(0, 0, 0, 10);
            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = game.Title, FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = $"{offer.Title} · {offer.Store}", FontSize = 18, TextWrapping = TextWrapping.Wrap, Opacity = .85 });
            text.Children.Add(new TextBlock { Text = $"{offer.CurrentPriceLabel} · -{offer.DiscountPercent}%", FontSize = 19, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            item.Content = text;
            list.Children.Add(item);
        }
        _body.Children.Add(list);
        FocusFirst(list);
    }

    private void ShowOfferDetails(GameOffer offer, Game game)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(offer.Title, 32));
        panel.Children.Add(Text($"{game.Title} · {offer.Store}", 22));
        panel.Children.Add(Text($"{offer.CurrentPriceLabel} · {offer.KindLabel}", 24));
        if (offer.OriginalPrice is { } original) panel.Children.Add(Text($"Antes: {original.ToDisplayString()}", 19));
        if (offer.EndsAtUtc is { } expiry) panel.Children.Add(Text($"Termina {expiry.ToLocalTime():g}", 19));
        if (Uri.TryCreate(offer.Url, UriKind.Absolute, out var uri) && IsTrustedOfferUrl(uri))
            panel.Children.Add(Button("Abrir oferta", () => _openOffer(uri.AbsoluteUri)));
        panel.Children.Add(Button("Ver juego", () => { Dismiss(); _detail = game; _vm.SelectLibraryGameCommand.Execute(game); Render(); }));
        ShowModal(panel);
    }

    private static bool IsTrustedOfferUrl(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
        && (uri.IdnHost.Equals("itad.link", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.Equals("isthereanydeal.com", StringComparison.OrdinalIgnoreCase)
            || uri.IdnHost.EndsWith(".isthereanydeal.com", StringComparison.OrdinalIgnoreCase));
    private void Preview(Game game)
    {
        _focusedGame = game.Id;
        _background.Source = _images.Convert(game.HeroArtworkSource!, typeof(ImageSource), 1600, System.Globalization.CultureInfo.CurrentCulture) as ImageSource;
        AnimateGamePreview();
        _notice.Text = "";
        if (_screen == "Inicio" && _detail is null)
        {
            _homeInfo.Children.Clear(); _homeInfo.Children.Add(Text(game.Title, 42)); _homeInfo.Children.Add(Text(game.SourcesLabel + " · " + game.PlaytimeLabel, 20));
            var copy = game.Copies.FirstOrDefault(c => c.IsInstalled) ?? game.Copies[0];
            var actions = new WrapPanel(); var play = AsyncButton(copy.IsInstalled ? "Jugar" : "Abrir tienda", () => LaunchAsync(game, copy));
            play.SetResourceReference(StyleProperty, "PrimaryButton"); play.SetResourceReference(ForegroundProperty, "AccentTextBrush"); play.MinWidth = 190; actions.Children.Add(play);
            actions.Children.Add(IconButton("Menú", () => Context(game))); _homeInfo.Children.Add(actions);
            var trophies = Button("Tus trofeos", () => Go("Logros"));
            var trophyContent = new StackPanel();
            var trophyTitle = new StackPanel { Orientation = Orientation.Horizontal };
            trophyTitle.Children.Add(ControllerIcons.Create("Logros", 25));
            trophyTitle.Children.Add(new TextBlock { Text = "  Tus trofeos", FontSize = 22 }); trophyContent.Children.Add(trophyTitle);
            BoundText(trophyContent, "Profile.AchievementCountLabel", 18);
            trophies.Content = trophyContent; trophies.HorizontalContentAlignment = HorizontalAlignment.Left;
            trophies.Margin = new Thickness(0, 20, 0, 12); _homeInfo.Children.Add(trophies);
        }
    }
    private async Task LaunchAsync(Game game, GameCopy copy)
    {
        if (_launching) return;
        if (!ControllerLibraryService.Eligible(await _library.SupportAsync(copy), _partial)) throw new InvalidOperationException("Esta copia ya no tiene compatibilidad confirmada.");
        var current = (await _library.LoadAsync(_partial, _filter)).FirstOrDefault(g => g.Id == game.Id);
        var target = current?.Copies.FirstOrDefault(c => c.Id == copy.Id);
        if (current is null || target is null) throw new InvalidOperationException("La copia ha cambiado. Actualiza la biblioteca.");
        _vm.SelectedGame = current; _vm.SelectedGameCopy = target; _launching = true;
        try { await _vm.LaunchGameCommand.ExecuteAsync(); _notice.Text = _vm.StatusMessage; }
        finally { _launching = false; }
    }
    private void Details(Game game)
    {
        Preview(game); _body.Children.Add(Text(game.Title, 40));
        _body.Children.Add(Button("Volver a la biblioteca", Back));
        var row = new WrapPanel();
        foreach (var copy in game.Copies) row.Children.Add(AsyncButton((copy.IsInstalled ? "Jugar · " : "Abrir tienda · ") + copy.DisplayLabel, () => LaunchAsync(game, copy)));
        row.Children.Add(AsyncButton(game.IsFavorite ? "Quitar favorito" : "Añadir favorito", async () => { _vm.SelectedGame = game; await _vm.ToggleFavoriteCommand.ExecuteAsync(); _detail = null; await ReloadAsync(); }));
        row.Children.Add(Button("Editar en escritorio", () => { _vm.SelectedGame = game; _desktop(0); _vm.EditGameCommand.Execute(null); }));
        _body.Children.Add(row);
        if (_partial) _body.Children.Add(Text("Las copias de compatibilidad parcial pueden requerir teclado o ratón.", 19));
        BoundText(_body, "SelectedMetadataDescription"); BoundText(_body, "SelectedMetadataGenres"); BoundText(_body, "SelectedMetadataCompanies");
        _body.Children.Add(Button("Logros", Achievements)); FocusFirst(row);
    }
    private void Achievements()
    {
        ClearBindings(); _achievementPage = true; _consoleFocus.Visibility = Visibility.Collapsed; _body.Children.Clear();
        var panel = new StackPanel(); panel.Children.Add(Button("Volver al juego", Back)); panel.Children.Add(Text(_detail!.Title + " · Logros", 32));
        AddTrophySummary(panel);
        var controls = new WrapPanel(); panel.Children.Add(controls);
        var copy = new ComboBox { ItemsSource = _detail!.Copies, DisplayMemberPath = "DisplayLabel", Width = 300, MinHeight = 56, FontSize = 24, Margin = new Thickness(0, 0, 12, 12) };
        copy.SelectedItem = _detail.Copies.FirstOrDefault(c => c.Id == _vm.SelectedGameCopy?.Id) ?? _detail.Copies[0];
        _vm.SelectedGameCopy = (GameCopy)copy.SelectedItem;
        copy.SelectionChanged += (_, _) => { if (copy.SelectedItem is GameCopy c) _vm.SelectedGameCopy = c; };
        controls.Children.Add(copy); BoundText(panel, "SelectedAchievementStatus", 18);
        var sync = AsyncButton("Sincronizar logros", () => _vm.SyncAchievementsCommand.ExecuteAsync());
        sync.SetBinding(IsEnabledProperty, new Binding("CanSyncSelectedCopy")); controls.Children.Add(sync);
        var filter = new ComboBox { ItemsSource = _vm.AchievementFilters, Width = 190, MinHeight = 56, FontSize = 24, Margin = new Thickness(0, 0, 12, 12) };
        filter.SetBinding(ComboBox.SelectedItemProperty, new Binding("SelectedAchievementFilter") { Mode = BindingMode.TwoWay }); controls.Children.Add(filter);
        var order = new ComboBox { ItemsSource = _vm.AchievementSortOptions, Width = 230, FontSize = 24, MinHeight = 56, Margin = new Thickness(0, 0, 12, 12) };
        order.SetBinding(ComboBox.SelectedItemProperty, new Binding("SelectedAchievementSort") { Mode = BindingMode.TwoWay }); controls.Children.Add(order);
        controls.Children.Add(Button("Buscar logros", () => Keyboard("Buscar logros", _vm.SelectedAchievementSearchText, value => { _vm.SelectedAchievementSearchText = value; Achievements(); })));
        var list = new ListBox { MaxHeight = Math.Max(200, Height * .48), FontSize = 22, DisplayMemberPath = "DisplayName", ItemsSource = _vm.VisibleAchievements };
        // Use a readable wrapping row with icon and complete achievement text.
        var template = AchievementRowTemplate();
        list.DisplayMemberPath = ""; list.ItemTemplate = template;
        panel.Children.Add(list); _body.Children.Add(panel); FocusFirst(panel);
    }
    private void Profile()
    {
        _body.Children.Add(Text("Tiempo jugado", 20)); BoundText(_body, "Profile.PlaytimeLabel", 32);
        _body.Children.Add(Text("Juegos", 20)); BoundText(_body, "Profile.GamesTotal");
        _body.Children.Add(Text("Platinos", 20)); BoundText(_body, "Profile.PlatinumGames");
        var period = new ComboBox { ItemsSource = _vm.ActivityPeriodOptions, MinHeight = 56, FontSize = 24 };
        period.SetBinding(ComboBox.SelectedItemProperty, new Binding("SelectedActivityPeriod") { Mode = BindingMode.TwoWay }); _body.Children.Add(period);
        var list = new ListBox { ItemsSource = _vm.ActivityWeeks, DisplayMemberPath = "Tooltip", FontSize = 22, MaxHeight = Height * .55 }; _body.Children.Add(list); FocusFirst(_body);
    }
    private void Settings()
    {
        _body.Children.Add(AsyncButton("Restablecer filtros guardados", async () => { await _library.SavePresetsAsync([]); _filter = new("current", "Biblioteca"); _notice.Text = "Filtros restablecidos."; }));
        _body.Children.Add(Button("Cambiar mando activo", () => { _input.ReleaseDevice(); _notice.Text = "Suelta los botones y pulsa uno en el mando que quieras usar."; }));
        Toggle(_body, "Iniciar en modo mando", "controller.startup");
        Toggle(_body, "Incluir juegos con soporte parcial", "controller.partial", value => _partial = value, defaultValue: true);
        Toggle(_body, "Intercambiar confirmar y cancelar", "controller.swap", value => _swap = value);
        Toggle(_body, "Movimiento reducido", "controller.reducedMotion", value => _reducedMotion = value);
        var labels = new ComboBox { ItemsSource = new[] { "Automático", "Xbox", "PlayStation" }, SelectedItem = _labels, MinHeight = 56, FontSize = 24 };
        labels.SelectionChanged += async (_, _) => await Safe(async () => { _labels = (string)labels.SelectedItem; await _store.SetPreferenceAsync("controller.labels", _labels); });
        _body.Children.Add(Text("Símbolos de botones")); _body.Children.Add(labels);
        var monitor = new ComboBox { ItemsSource = Forms.Screen.AllScreens, DisplayMemberPath = "DeviceName", MinHeight = 56, FontSize = 24 };
        monitor.SelectedItem = Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        monitor.SelectionChanged += async (_, _) => await Safe(async () => { if (monitor.SelectedItem is Forms.Screen s) { SetMonitor(s); await _store.SetPreferenceAsync("controller.monitor", s.DeviceName); } });
        _body.Children.Add(Text("Pantalla")); _body.Children.Add(monitor);
        var theme = new ComboBox { ItemsSource = _vm.ThemeOptions, SelectedItem = _vm.ThemePreference, MinHeight = 56, FontSize = 24 };
        theme.SelectionChanged += (_, _) => _vm.ThemePreference = (string)theme.SelectedItem; _body.Children.Add(Text("Tema")); _body.Children.Add(theme);
        _body.Children.Add(Button("Ajustes avanzados en escritorio", () => _desktop(2))); FocusFirst(_body);
    }
    private async void Toggle(Panel panel, string label, string key, Action<bool>? changed = null, bool defaultValue = false)
    {
        var check = new CheckBox { Content = label, FontSize = 24, MinHeight = 56, Margin = new Thickness(0, 6, 0, 6) };
        panel.Children.Add(check);
        try { var saved = await _store.GetPreferenceAsync(key); check.IsChecked = saved is null ? defaultValue : saved == "true"; }
        catch (Exception error) { Fail(error); }
        check.Click += async (_, _) => await Safe(async () => { var value = check.IsChecked == true; await _store.SetPreferenceAsync(key, value ? "true" : "false"); changed?.Invoke(value); });
    }
    private void Search() => Keyboard("Buscar juego", _filter.Search, value => { _filter = _filter with { Search = value }; Go("Biblioteca"); });
    private void Keyboard(string title, string value, Action<string> accept)
    {
        var panel = new StackPanel(); panel.Children.Add(Text(title, 32));
        var input = new TextBox { Text = value, FontSize = 26, MinHeight = 56 }; panel.Children.Add(input);
        var keys = new UniformGrid { Columns = 10, Margin = new Thickness(0, 15, 0, 10) };
        foreach (var key in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ÁÉÍÓÚÑ") { var ch = key; keys.Children.Add(Button(ch.ToString(), () => input.Text += ch)); }
        panel.Children.Add(keys);
        var actions = new WrapPanel(); actions.Children.Add(Button("Espacio", () => input.Text += " ")); actions.Children.Add(Button("Borrar", () => { if (input.Text.Length > 0) input.Text = input.Text[..^1]; })); actions.Children.Add(Button("Limpiar", () => input.Clear()));
        actions.Children.Add(Button("Aceptar", () => { Dismiss(); accept(input.Text.Trim()); })); panel.Children.Add(actions); ShowModal(panel);
    }
    private async void Filters()
    {
        await Safe(async () =>
        {
            var presets = await _library.PresetsAsync(); var collections = await _store.GetSidebarCollectionsAsync();
            var panel = new StackPanel(); panel.Children.Add(Text("Filtros guardados", 32));
            var current = _filter;
            var providers = new ComboBox { ItemsSource = new[] { "", "Steam", "Epic", "GOG", "Rockstar", "Equipo", "Emulador" }, SelectedItem = current.Provider, MinHeight = 56, FontSize = 24 };
            panel.Children.Add(Text("Tienda (vacío: todas)", 20)); panel.Children.Add(providers);
            var categoryItems = new[] { new SidebarCollection(0, "Todas las colecciones", new HashSet<long>()) }.Concat(collections).ToArray();
            var category = new ComboBox { ItemsSource = categoryItems, DisplayMemberPath = "Name", SelectedItem = categoryItems.FirstOrDefault(c => c.Id == current.CollectionId) ?? categoryItems[0], MinHeight = 56, FontSize = 24 };
            panel.Children.Add(category);
            var fav = new CheckBox { Content = "Favoritos", IsChecked = current.Favorites, MinHeight = 56 }; var installed = new CheckBox { Content = "Solo instalados", IsChecked = current.Installed, MinHeight = 56 }; var hidden = new CheckBox { Content = "Ver ocultos", IsChecked = current.Hidden, MinHeight = 56 };
            panel.Children.Add(fav); panel.Children.Add(installed); panel.Children.Add(hidden);
            var sort = new ComboBox { ItemsSource = new[] { "Title", "Recent", "Playtime" }, SelectedItem = current.Sort, MinHeight = 56, FontSize = 24 }; panel.Children.Add(sort);
            ControllerFilter Read() => current with { Provider = providers.SelectedItem as string ?? "", CollectionId = category.SelectedItem is SidebarCollection { Id: > 0 } c ? c.Id : null, Favorites = fav.IsChecked == true, Installed = installed.IsChecked == true, Hidden = hidden.IsChecked == true, Sort = sort.SelectedItem as string ?? "Title" };
            panel.Children.Add(Button("Aplicar", () => { _filter = Read(); Dismiss(); Go("Biblioteca"); }));
            panel.Children.Add(Button("Guardar como…", () => { var preset = Read(); Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) throw new InvalidOperationException("El nombre debe tener entre 1 y 80 caracteres."); var saved = preset with { Id = Guid.NewGuid().ToString("N"), Name = name }; presets.Add(saved); await _library.SavePresetsAsync(presets); _filter = saved; await _store.SetPreferenceAsync("controller.lastPreset", saved.Id); Go("Biblioteca"); })); }));
            foreach (var preset in presets)
            {
                var row = new WrapPanel(); row.Children.Add(AsyncButton(preset.Name, async () => { _filter = preset; await _store.SetPreferenceAsync("controller.lastPreset", preset.Id); Dismiss(); Go("Biblioteca"); }));
                row.Children.Add(AsyncButton("Actualizar", async () => { var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = Read() with { Id = preset.Id, Name = preset.Name }; await _library.SavePresetsAsync(presets); Dismiss(); Filters(); }));
                row.Children.Add(Button("Renombrar", () => { Dismiss(); Keyboard("Nombre del filtro", preset.Name, name => _ = Safe(async () => { if (name.Length is < 1 or > 80) return; var index = presets.FindIndex(p => p.Id == preset.Id); presets[index] = preset with { Name = name }; await _library.SavePresetsAsync(presets); Filters(); })); }));
                row.Children.Add(AsyncButton("Eliminar", async () => { presets.Remove(preset); await _library.SavePresetsAsync(presets); Dismiss(); Filters(); })); panel.Children.Add(row);
            }
            panel.Children.Add(Button("Limpiar filtros", () => { _filter = new("current", "Biblioteca"); Dismiss(); Go("Biblioteca"); })); ShowModal(panel);
        });
    }
    private void QuickMenu()
    {
        var panel = new StackPanel(); panel.Children.Add(Text("LauncherLess", 32)); panel.Children.Add(Text(SyncStatus, 20)); BoundText(panel, "StatusMessage", 20);
        foreach (var screen in new[] { "Inicio", "Biblioteca", "Ofertas", "Perfil", "Ajustes" }) panel.Children.Add(Button(screen, () => { Dismiss(); Go(screen); }));
        panel.Children.Add(AsyncButton("Actualizar biblioteca", async () => { await _vm.RefreshAsync(); Dismiss(); await ReloadAsync(); }));
        panel.Children.Add(Button("Conexiones y sincronización", () => _desktop(3)));
        panel.Children.Add(Button("Volver al escritorio", Close)); ShowModal(panel);
    }
    private void Context(Game game)
    {
        _vm.SelectLibraryGameCommand.Execute(game);
        var panel = new StackPanel(); panel.Children.Add(Text(game.Title, 32));
        panel.Children.Add(Button("Ver ficha y copias", () => { Dismiss(); _detail = game; Render(); }));
        panel.Children.Add(AsyncButton(game.IsFavorite ? "Quitar favorito" : "Añadir favorito", async () => { _vm.SelectedGame = game; await _vm.ToggleFavoriteCommand.ExecuteAsync(); Dismiss(); await ReloadAsync(); }));
        panel.Children.Add(AsyncButton(game.IsHidden ? "Mostrar" : "Ocultar", async () => { _vm.SelectedGame = game; await _vm.ToggleHiddenCommand.ExecuteAsync(); Dismiss(); await ReloadAsync(); }));
        panel.Children.Add(Button("Editar en escritorio", () => { _vm.SelectedGame = game; _desktop(0); _vm.EditGameCommand.Execute(null); }));
        foreach (var copy in game.Copies.Where(c => c.IsInstalled)) panel.Children.Add(AsyncButton("Desinstalar · " + copy.DisplayLabel, async () =>
        {
            var service = new GameUninstallService(_store);
            var capability = await service.GetCapabilityAsync(copy);
            if (!capability.Available) throw new InvalidOperationException(capability.Reason);
            var confirm = new StackPanel(); confirm.Children.Add(Text("¿Desinstalar " + game.Title + "?", 32));
            confirm.Children.Add(Text(copy.DisplayLabel + " · " + capability.Location));
            confirm.Children.Add(AsyncButton("Confirmar desinstalación", async () => { await service.UninstallAsync(copy); Dismiss(); _notice.Text = "Se ha solicitado la desinstalación. Actualiza las instalaciones al terminar."; })); ShowModal(confirm);
        }));
        ShowModal(panel);
    }
    private void ShowModal(Panel content)
    {
        Dismiss(); _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        var dock = new DockPanel(); var close = Button("Volver", Dismiss); DockPanel.SetDock(close, Dock.Bottom); dock.Children.Add(close);
        dock.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var border = new Border { Padding = new Thickness(32), Margin = new Thickness(Math.Max(20, Width * .12), 25, Math.Max(20, Width * .12), 25), Child = dock };
        border.SetResourceReference(Border.BackgroundProperty, "CanvasBrush"); border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush"); border.BorderThickness = new Thickness(2);
        _modal = border; _root.Children.Add(border); KeyboardNavigation.SetTabNavigation(border, KeyboardNavigationMode.Cycle); FocusFirst(content);
    }
    private void Dismiss() { if (_modal is null) return; _root.Children.Remove(_modal); _modal = null; _returnFocus?.Focus(); }
    private void Back() { if (_modal is not null) { Dismiss(); return; } if (_achievementPage) { _achievementPage = false; Render(); return; } if (_detail is not null) { _detail = null; Render(); return; } if (_screen != "Inicio") Go("Inicio"); else QuickMenu(); }
    private void KeyInput(object sender, KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.FocusedElement is Button && e.Key is Key.Up or Key.Down or Key.Left or Key.Right)
        {
            Input(e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right }); Mouse.OverrideCursor = null; e.Handled = true; return;
        }
        if (e.Key == Key.F11) { Close(); e.Handled = true; return; }
        if (e.Key == Key.Escape) { Back(); e.Handled = true; return; }
        if (e.Key == Key.F10) { QuickMenu(); e.Handled = true; return; }
        if (e.Key == Key.F && System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control) { Search(); e.Handled = true; }
    }
    private void Input(ControllerAction action)
    {
        if (_swap) action = action == ControllerAction.Confirm ? ControllerAction.Back : action == ControllerAction.Back ? ControllerAction.Confirm : action;
        Mouse.OverrideCursor = Cursors.None;
        var ps = _labels == "PlayStation" || _labels == "Automático" && _input.PlayStation;
        var confirm = ps ? (_swap ? "Círculo" : "Cruz") : (_swap ? "B" : "A");
        var cancel = ps ? (_swap ? "Cruz" : "Círculo") : (_swap ? "A" : "B");
        _hints.Text = $"{confirm}  Aceptar     {cancel}  Volver"; _hints.ToolTip = _input.Name;
        if (action == ControllerAction.Back) { Back(); return; }
        if (action == ControllerAction.Menu) { if (_modal is not null) Dismiss(); else QuickMenu(); return; }
        if (action == ControllerAction.Search && _modal is null) { Search(); return; }
        if (action is ControllerAction.Next or ControllerAction.Previous && _modal is null)
        {
            var screens = new[] { "Inicio", "Biblioteca", "Logros", "Ofertas", "Perfil", "Ajustes" }; var index = Array.IndexOf(screens, _screen); Go(screens[(index + (action == ControllerAction.Next ? 1 : screens.Length - 1)) % screens.Length]); return;
        }
        if (action == ControllerAction.Context && _modal is null) { if (_focusedGame is { } id && _games.FirstOrDefault(g => g.Id == id) is { } game) Context(game); return; }
        var focused = System.Windows.Input.Keyboard.FocusedElement as FrameworkElement;
        if (_modal is null && focused is Button { Tag: long } cover && _screen == "Biblioteca" && action is ControllerAction.Left or ControllerAction.Right)
        {
            var index = _covers.IndexOf(cover);
            if (action == ControllerAction.Right && index == _covers.Count - 1 && (_page + 1) * 12 < _games.Count) { _page++; _focusedGame = _games[_page * 12].Id; Render(); return; }
            if (action == ControllerAction.Left && index == 0 && _page > 0) { _page--; _focusedGame = _games[Math.Min(_games.Count - 1, _page * 12 + 11)].Id; Render(); return; }
        }
        if (action == ControllerAction.Confirm)
        {
            if (focused is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (focused is CheckBox check) { check.IsChecked = !check.IsChecked; check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); }
            return;
        }
        if (focused is ComboBox combo && action is ControllerAction.Left or ControllerAction.Right)
        { combo.SelectedIndex = Math.Clamp(combo.SelectedIndex + (action == ControllerAction.Right ? 1 : -1), 0, combo.Items.Count - 1); return; }
        if (ParentList(focused) is { } list && action is ControllerAction.Up or ControllerAction.Down)
        { list.SelectedIndex = Math.Clamp(list.SelectedIndex + (action == ControllerAction.Down ? 1 : -1), 0, list.Items.Count - 1); if (list.SelectedItem is not null) list.ScrollIntoView(list.SelectedItem); return; }
        var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
        var next = focused?.PredictFocus(direction) as FrameworkElement;
        if (next is not null && (_modal is null || IsInside(next, _modal))) { next.Focus(); next.BringIntoView(); }
    }
    private static bool IsInside(DependencyObject element, DependencyObject ancestor)
    { for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node)) if (node == ancestor) return true; return false; }
    private void FocusFirst(DependencyObject panel)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => { if (_closed) return; var target = Descendants(panel).OfType<Control>().FirstOrDefault(c => c.Focusable && c.IsEnabled && c.IsVisible); target?.Focus(); }));
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    { for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) { var child = VisualTreeHelper.GetChild(root, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; } }
    private void VmChanged(object? sender, PropertyChangedEventArgs e)
    { if (e.PropertyName == nameof(MainViewModel.StatusMessage)) _notice.Text = _vm.StatusMessage; }
}
