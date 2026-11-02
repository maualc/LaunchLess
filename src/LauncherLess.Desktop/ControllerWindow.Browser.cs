using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private const int BrowserTabLimit = 8;
    private static readonly TimeSpan BrowserStartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly byte[] BrowserSessionEntropy = System.Text.Encoding.UTF8.GetBytes("LauncherLess/ControllerBrowser/v1");
    private static readonly MethodInfo? BrowserMouseInputMethod = typeof(WebView2CompositionControl).GetMethod("SendMouseInput", BindingFlags.Instance | BindingFlags.NonPublic);
    private readonly Grid _browserPages = new();
    private readonly StackPanel _browserTabStrip = new() { Orientation = Orientation.Horizontal };
    private Button _browserNewTabButton = null!;
    private readonly StackPanel _browserControls = new() { Orientation = Orientation.Horizontal };
    private readonly TextBox _browserAddress = new() { FontSize = 15, MinHeight = 32, Padding = new Thickness(8, 3, 8, 3), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _browserAddressPlaceholder = new() { Text = LocalizationService.Translate("Dirección web o búsqueda en Google"), FontSize = 14, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Opacity = .75 };
    private readonly ConsoleVirtualKeyboard _browserKeyboard = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(12, 8, 12, 4) };
    private readonly Border _browserStatusCard = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(28), CornerRadius = new CornerRadius(10), MaxWidth = 620 };
    private readonly TextBlock _browserStatusText = new() { FontSize = 22, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) };
    private readonly Canvas _browserPointerLayer = new() { IsHitTestVisible = false, ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly System.Windows.Shapes.Path _browserPointerShape = new() { Width = 22, Height = 27, Stretch = Stretch.Fill, Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z"), StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
    private Button? _browserRetryButton;
    private readonly List<BrowserTab> _browserTabs = [];
    private CoreWebView2Environment? _browserEnvironment;
    private Task? _browserInitialization;
    private int _browserInitializationGeneration;
    private string _browserInitializationStage = "preparar perfil y sesión";
    private string _browserProfilePath = "";
    private string _browserSessionPath = "";
    private BrowserTab? _activeBrowserTab;
    private bool _browserSessionLoaded, _browserReady, _browserToolbarMode, _browserAddressOwnsTyping, _browserTriggerLeft, _browserTriggerRight, _browserStartupFailed;
    private bool _browserMouseDown;
    private float _browserScrollX, _browserScrollY;
    private DateTime _browserLastSampleUtc;
    private Point? _browserPointer;
    private readonly TranslateTransform _browserPointerTransform = new();
    private DispatcherTimer? _browserSessionSaveTimer;
    private int _browserSessionRestores;

    private sealed class BrowserTab
    {
        public required Guid Id { get; init; }
        public required string Url { get; set; }
        public required Grid Page { get; init; }
        public required WebView2CompositionControl View { get; init; }
        public required Button Selector { get; set; }
        public TextBlock Label { get; } = new();
        public string Title { get; set; } = LocalizationService.Translate("Nueva pestaña");
        public bool UsesDefaultTitle { get; set; } = true;
        public bool IsInitialized { get; set; }
        public bool IsInitializing { get; set; }
        public bool IsLoading { get; set; }
        public bool HasLoadError { get; set; }
        public bool IsDisposed { get; set; }
        public Task? Initialization { get; set; }
        public ulong NavigationId { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
        public Action<CoreWebView2MouseEventKind, CoreWebView2MouseEventVirtualKeys, uint, System.Drawing.Point>? SendMouse { get; set; }
    }

    private sealed record BrowserSession(int Version, List<string> Urls, int ActiveIndex);
    private void InitializeControllerBrowserSurface()
    {
        _browserRoot.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var tabsScroll = new ScrollViewer { Content = _browserTabStrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, MinHeight = 48 };
        _browserNewTabButton = BrowserToolbarButton("Abrir nueva pestaña en Google", () => _ = CreateBrowserTabAsync(null, true));
        _browserTabStrip.Children.Add(_browserNewTabButton);
        Grid.SetRow(tabsScroll, 0); _browserRoot.Children.Add(tabsScroll);

        var toolbar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 8) };
        _browserControls.Children.Add(BrowserToolbarButton("Atrás", () => BrowserBack()));
        _browserControls.Children.Add(BrowserToolbarButton("Adelante", () => BrowserForward()));
        _browserControls.Children.Add(BrowserToolbarButton("Recargar", () => BrowserReload()));
        DockPanel.SetDock(_browserControls, Dock.Left); toolbar.Children.Add(_browserControls);
        _browserAddress.SetResourceReference(BackgroundProperty, "RaisedBrush"); _browserAddress.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(_browserAddress, LocalizationService.Translate("Dirección o búsqueda web"));
        _browserAddress.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NavigateBrowserAddress(); e.Handled = true; } };
        _browserAddress.TextChanged += (_, _) => UpdateBrowserAddressPlaceholder();
        _browserAddress.GotKeyboardFocus += (_, _) =>
        {
            _browserToolbarMode = true; _browserAddressOwnsTyping = true;
            UpdateBrowserAddressPlaceholder();
            if (_screen == "Navegador" && _browserKeyboard.Visibility != Visibility.Visible) ShowBrowserKeyboard(true);
        };
        _browserAddress.LostKeyboardFocus += (_, _) => { _browserAddressOwnsTyping = false; UpdateBrowserAddressPlaceholder(); };
        _browserKeyboard.TextEntered += SendBrowserText;
        _browserKeyboard.BackspaceRequested += () => SendBrowserKeyboardKey(0x08);
        _browserKeyboard.CursorLeftRequested += () => SendBrowserKeyboardKey(0x25);
        _browserKeyboard.CursorRightRequested += () => SendBrowserKeyboardKey(0x27);
        _browserKeyboard.ClearRequested += ClearBrowserText;
        _browserKeyboard.SubmitRequested += SubmitBrowserKeyboard;
        _browserKeyboard.DismissRequested += HideBrowserKeyboard;
        _browserKeyboard.LayoutChanged += ScheduleAccessibilityAppearance;
        _browserAddressPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var addressHost = new Grid(); addressHost.Children.Add(_browserAddress); addressHost.Children.Add(_browserAddressPlaceholder);
        toolbar.Children.Add(addressHost); Grid.SetRow(toolbar, 1); _browserRoot.Children.Add(toolbar);
        _browserPages.ClipToBounds = true;
        Grid.SetRow(_browserPages, 2); _browserRoot.Children.Add(_browserPages);
        _browserPointerShape.Fill = Brushes.White;
        _browserPointerShape.Stroke = Brushes.Black;
        _browserPointerLayer.Children.Add(_browserPointerShape);
        _browserPointerShape.RenderTransform = _browserPointerTransform;
        Grid.SetRow(_browserPointerLayer, 0); Grid.SetRowSpan(_browserPointerLayer, 3); Grid.SetZIndex(_browserPointerLayer, 20); _browserRoot.Children.Add(_browserPointerLayer);
        _browserPages.SizeChanged += (_, _) =>
        {
            if (_screen != "Navegador" || _closed) return;
            EnsureBrowserPointerAtCenter();
            if (_browserKeyboard.Visibility == Visibility.Visible) _browserKeyboard.Refresh();
        };
        _browserStatusCard.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        _browserStatusCard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush"); _browserStatusCard.BorderThickness = new Thickness(2);
        var statusContent = new StackPanel(); _browserStatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush"); statusContent.Children.Add(_browserStatusText);
        _browserRetryButton = Button("Reintentar", () =>
        {
            if (_browserStartupFailed) _ = RetryControllerBrowserAsync();
            else BrowserReload();
        });
        _browserRetryButton.Visibility = Visibility.Collapsed;
        statusContent.Children.Add(_browserRetryButton); _browserStatusCard.Child = statusContent;
        Grid.SetRow(_browserStatusCard, 2); Grid.SetZIndex(_browserStatusCard, 5); _browserRoot.Children.Add(_browserStatusCard);
        _browserKeyboard.SetResourceReference(Border.BackgroundProperty, "CanvasBrush"); _browserKeyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        Grid.SetRow(_browserKeyboard, 2); Grid.SetZIndex(_browserKeyboard, 10); _browserRoot.Children.Add(_browserKeyboard);
        ToolTipService.SetIsEnabled(_browserRoot, false);
    }

    private Button BrowserToolbarButton(string accessibleName, Action action)
    {
        var button = Button(accessibleName, action); button.Width = 48; button.MinHeight = 48; button.FontSize = 16; button.Padding = new Thickness(12); button.Margin = new Thickness(0, 0, 6, 0); button.Focusable = true;
        var iconName = accessibleName switch
        {
            "Abrir nueva pestaña en Google" => "Nueva pestaña",
            "Atrás" => "Página anterior",
            "Adelante" => "Página siguiente",
            _ => "Actualizar"
        };
        var icon = ControllerIcons.Create(iconName, 20);
        icon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(System.Windows.Controls.Button.Foreground)) { Source = button });
        button.Content = icon;
        AutomationProperties.SetName(button, LocalizationService.Translate(accessibleName)); return button;
    }

    private void RefreshControllerBrowserLocalization()
    {
        _browserAddressPlaceholder.Text = LocalizationService.Translate("Dirección web o búsqueda en Google");
        AutomationProperties.SetName(_browserAddress, LocalizationService.Translate("Dirección o búsqueda web"));

        var toolbarNames = new[] { "Atrás", "Adelante", "Recargar" };
        foreach (var (button, name) in _browserControls.Children.OfType<Button>().Zip(toolbarNames))
            AutomationProperties.SetName(button, LocalizationService.Translate(name));
        if (_browserNewTabButton is not null)
            AutomationProperties.SetName(_browserNewTabButton, LocalizationService.Translate("Abrir nueva pestaña en Google"));
        if (_browserRetryButton is not null)
        {
            var label = LocalizationService.Translate("Reintentar");
            _browserRetryButton.Content = label;
            AutomationProperties.SetName(_browserRetryButton, label);
        }

        foreach (var tab in _browserTabs)
        {
            if (tab.UsesDefaultTitle) tab.Title = LocalizationService.Translate("Nueva pestaña");
            UpdateBrowserTabLabel(tab);
            AutomationProperties.SetName(tab.Selector, tab.Title);
            foreach (var closeButton in Descendants(tab.Selector).OfType<Button>().Where(button => Equals(button.Content, LocalizationService.Translate("×"))))
                AutomationProperties.SetName(closeButton, LocalizationService.Translate("Cerrar pestaña"));
        }

        if (_browserKeyboard.Visibility == Visibility.Visible) _browserKeyboard.Refresh();
        if (_browserStatusCard.Visibility == Visibility.Visible) UpdateBrowserStatus();
    }

    private async void ActivateControllerBrowser()
    {
        if (_closed || _screen != "Navegador") return;
        _browserPointerLayer.Visibility = Visibility.Visible;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(EnsureBrowserPointerAtCenter));
        var generation = _browserInitializationGeneration;
        try
        {
            if (_browserInitialization is null)
            {
                generation = ++_browserInitializationGeneration;
                _browserStartupFailed = false;
                _browserStatusCard.Visibility = Visibility.Collapsed;
                _browserInitialization = InitializeControllerBrowserAsync(generation);
            }
            else generation = _browserInitializationGeneration;
            await _browserInitialization.WaitAsync(BrowserStartupTimeout);
            if (_closed || generation != _browserInitializationGeneration || _screen != "Navegador" || !_browserReady) return;
            _browserToolbarMode = false; _browserLastSampleUtc = DateTime.UtcNow;
            if (_activeBrowserTab is { IsInitialized: true } activeTab) { activeTab.View.CoreWebView2.IsMuted = false; activeTab.View.Focus(); }
            EnsureBrowserPointerAtCenter();
        }
        catch (TimeoutException) when (generation == _browserInitializationGeneration)
        {
            ObserveBrowserInitialization(_browserInitialization);
            _browserInitializationGeneration++;
            _browserInitialization = null;
            ShowBrowserStartupFailure("WebView2 no respondió al iniciar en 20 segundos. Comprueba que el runtime está instalado y que Windows permite acceder a los datos del navegador.", new TimeoutException("El inicio de WebView2 superó los 20 segundos."));
        }
        catch (Exception error)
        {
            if (generation != _browserInitializationGeneration) return;
            _browserInitialization = null;
            ShowBrowserStartupFailure("No se pudo iniciar el navegador. Comprueba que WebView2 está instalado y que Windows permite acceder a los datos del navegador.", error);
        }
    }

    private async Task InitializeControllerBrowserAsync(int generation)
    {
        SetBrowserReadyState(false);
        _browserStatusText.Text = LocalizationService.Translate("Iniciando el navegador…");
        UpdateBrowserStatus();
        _browserInitializationStage = "preparar perfil y sesión";
        if (!_browserSessionLoaded) await LoadBrowserSessionAsync(generation);
        if (generation != _browserInitializationGeneration || _closed) return;
        _browserInitializationStage = "inicializar la pestaña activa";
        if (_browserTabs.Count == 0) await CreateBrowserTabAsync(null, true, generation);
        else if (_activeBrowserTab is { IsInitialized: false } tab)
        {
            tab.IsLoading = true;
            UpdateBrowserStatus();
            await InitializeBrowserTabAsync(tab, generation);
        }
        if (generation != _browserInitializationGeneration || _closed) return;
        if (!_browserStartupFailed)
        {
            SetBrowserReadyState(true);
            UpdateBrowserStatus();
        }
    }

    private async Task RetryControllerBrowserAsync()
    {
        if (_closed) return;
        if (_browserSessionRestores == 0) FlushBrowserSession();
        _browserSessionSaveTimer?.Stop();
        var generation = ++_browserInitializationGeneration;
        _browserInitialization = null;
        _browserStatusCard.Visibility = Visibility.Collapsed; _browserStartupFailed = false; SetBrowserReadyState(false);
        try
        {
            foreach (var tab in _browserTabs.ToArray()) { DisposeBrowserTab(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); }
            _browserTabs.Clear(); _activeBrowserTab = null; _browserEnvironment = null; _browserSessionLoaded = false;
            var initialization = InitializeControllerBrowserAsync(generation);
            _browserInitialization = initialization;
            await initialization.WaitAsync(BrowserStartupTimeout);
            if (_closed || generation != _browserInitializationGeneration || _browserStartupFailed) return;
            _browserToolbarMode = false; _browserLastSampleUtc = DateTime.UtcNow; EnsureBrowserPointerAtCenter();
            if (_activeBrowserTab is { IsInitialized: true } activeTab) activeTab.View.Focus();
        }
        catch (TimeoutException) when (generation == _browserInitializationGeneration)
        {
            ObserveBrowserInitialization(_browserInitialization);
            _browserInitializationGeneration++;
            _browserInitialization = null;
            ShowBrowserStartupFailure("WebView2 no respondió al iniciar en 20 segundos. Comprueba que el runtime está instalado y que Windows permite acceder a los datos del navegador.", new TimeoutException("El inicio de WebView2 superó los 20 segundos."));
        }
        catch (Exception error)
        {
            if (generation != _browserInitializationGeneration) return;
            _browserInitialization = null;
            ShowBrowserStartupFailure("No se pudo iniciar el navegador. Comprueba que WebView2 está instalado y que Windows permite acceder a los datos del navegador.", error);
        }
    }

    private void ShowBrowserStartupFailure(string message, Exception? error)
    {
        LogBrowserFailure("Startup: " + _browserInitializationStage, error);
        SetBrowserReadyState(false);
        _browserStartupFailed = true;
        _browserStatusText.Text = LocalizationService.Translate(message);
        UpdateBrowserStatus();
        FocusBrowserRetry();
        if (error is not null)
        {
            System.Diagnostics.Debug.WriteLine($"Controller browser startup failed during {_browserInitializationStage} ({error.GetType().Name}).");
            Fail(error);
        }
    }

    private void FocusBrowserRetry()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && _screen == "Navegador" && (_browserStartupFailed || _activeBrowserTab?.HasLoadError == true)
                && _browserRetryButton is { IsVisible: true, IsEnabled: true })
                _browserRetryButton.Focus();
        }));
    }

    private static void ObserveBrowserInitialization(Task? initialization)
    {
        if (initialization is null) return;
        _ = initialization.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task LoadBrowserSessionAsync(int generation)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "WebProfiles", "ControllerBrowser");
        _browserProfilePath = Path.Combine(root, "Profile"); _browserSessionPath = Path.Combine(root, "session.bin");
        Directory.CreateDirectory(root); Directory.CreateDirectory(_browserProfilePath);
        _browserInitializationStage = "crear entorno WebView2";
        var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _browserProfilePath);
        if (generation != _browserInitializationGeneration || _closed) return;
        _browserEnvironment = environment;
        _browserSessionLoaded = true;
        _browserInitializationStage = "restaurar pestañas guardadas";
        if (!File.Exists(_browserSessionPath)) return;
        ++_browserSessionRestores;
        byte[] protectedBytes = [], clearBytes = [];
        try
        {
            protectedBytes = await File.ReadAllBytesAsync(_browserSessionPath);
            if (protectedBytes.Length is 0 or > 64 * 1024) return;
            clearBytes = ProtectedData.Unprotect(protectedBytes, BrowserSessionEntropy, DataProtectionScope.CurrentUser);
            var session = JsonSerializer.Deserialize<BrowserSession>(clearBytes);
            if (session is not { Version: 1, Urls.Count: > 0 } || session.Urls.Count > BrowserTabLimit) return;
            foreach (var address in session.Urls)
            {
                Uri? uri = TryNormalizeBrowserUri(address, out var parsed) ? parsed : null;
                await CreateBrowserTabAsync(uri, false, generation);
                if (generation != _browserInitializationGeneration || _closed) return;
            }
            if (_browserTabs.Count > 0) SelectBrowserTab(_browserTabs[Math.Clamp(session.ActiveIndex, 0, _browserTabs.Count - 1)]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException) { }
        finally
        {
            --_browserSessionRestores;
            if (protectedBytes.Length > 0) CryptographicOperations.ZeroMemory(protectedBytes);
            if (clearBytes.Length > 0) CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    private void SaveBrowserSession()
    {
        if (_browserSessionRestores > 0 || _browserSessionPath.Length == 0) return;
        if (_closed) { FlushBrowserSession(); return; }
        if (_browserSessionSaveTimer is null)
        {
            _browserSessionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _browserSessionSaveTimer.Tick += (_, _) => FlushBrowserSession();
        }
        _browserSessionSaveTimer.Stop();
        _browserSessionSaveTimer.Start();
    }

    private void FlushBrowserSession()
    {
        _browserSessionSaveTimer?.Stop();
        if (_browserSessionPath.Length == 0) return;
        try
        {
            var urls = _browserTabs.Take(BrowserTabLimit).Select(tab => tab.Url).ToList();
            var activeIndex = _activeBrowserTab is null ? 0 : Math.Max(0, _browserTabs.IndexOf(_activeBrowserTab));
            var json = JsonSerializer.SerializeToUtf8Bytes(new BrowserSession(1, urls, activeIndex));
            byte[] protectedBytes;
            try { protectedBytes = ProtectedData.Protect(json, BrowserSessionEntropy, DataProtectionScope.CurrentUser); }
            finally { CryptographicOperations.ZeroMemory(json); }
            try
            {
                var temporary = _browserSessionPath + ".tmp";
                File.WriteAllBytes(temporary, protectedBytes); File.Move(temporary, _browserSessionPath, true);
            }
            finally { CryptographicOperations.ZeroMemory(protectedBytes); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException) { }
    }

    private async Task CreateBrowserTabAsync(Uri? address, bool activate, int generation = 0)
    {
        if (_closed) return;
        if (generation == 0) generation = _browserInitializationGeneration;
        if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) return;
        if (_browserTabs.Count >= BrowserTabLimit) { _notice.Text = LocalizationService.Format("El navegador admite hasta {0} pestañas.", BrowserTabLimit); return; }
        var id = Guid.NewGuid();
        var page = new Grid { Visibility = Visibility.Collapsed, ClipToBounds = true };
        var view = new WebView2CompositionControl { Focusable = true };
        page.Children.Add(view); _browserPages.Children.Add(page);
        var tab = new BrowserTab { Id = id, Url = address?.AbsoluteUri ?? "https://www.google.com/", Page = page, View = view, Selector = null! };
        var selector = new Button { Content = LocalizationService.Translate("Nueva pestaña"), MinHeight = 48, MinWidth = 120, FontSize = 16, Margin = new Thickness(0, 0, 5, 0), Padding = new Thickness(12, 6, 12, 6), Focusable = true, IsEnabled = _browserReady, Tag = id };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(selector, UsesModernConsolePresentation); selector.Click += (_, _) => SelectBrowserTab(tab);
        AutomationProperties.SetName(selector, LocalizationService.Translate("Nueva pestaña"));
        tab.Selector = selector;
        var tabContent = new DockPanel();
        var closeTab = new Button { Width = 40, Height = 40, Padding = new Thickness(10), Margin = new Thickness(10, 0, 0, 0) };
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleNavigationButton(closeTab, UsesModernConsolePresentation);
        closeTab.HorizontalContentAlignment = HorizontalAlignment.Center;
        var closeIcon = ControllerIcons.Create("Cerrar pestaña", 14);
        closeIcon.SetBinding(System.Windows.Shapes.Shape.StrokeProperty, new System.Windows.Data.Binding(nameof(System.Windows.Controls.Button.Foreground)) { Source = closeTab });
        closeTab.Content = closeIcon;
        AutomationProperties.SetName(closeTab, LocalizationService.Translate("Cerrar pestaña"));
        closeTab.Click += (_, e) => { e.Handled = true; CloseBrowserTab(tab); };
        DockPanel.SetDock(closeTab, Dock.Right); tabContent.Children.Add(closeTab);
        tab.Label.VerticalAlignment = VerticalAlignment.Center; tabContent.Children.Add(tab.Label); selector.Content = tabContent;
        _browserTabs.Add(tab); _browserTabStrip.Children.Insert(_browserTabStrip.Children.Count - 1, selector);
        _browserNewTabButton.IsEnabled = _browserReady && _browserTabs.Count < BrowserTabLimit;
        view.LostKeyboardFocus += (_, _) => { if (_browserAddressOwnsTyping) _browserAddressOwnsTyping = false; };
        if (activate) SelectBrowserTab(tab, initializeIfNeeded: false);
        try
        {
            if (_browserEnvironment is not null && activate)
            {
                tab.IsLoading = true;
                UpdateBrowserStatus();
                await InitializeBrowserTabAsync(tab, generation);
            }
            if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) return;
        }
        catch (Exception error)
        {
            if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) return;
            System.Diagnostics.Debug.WriteLine($"Controller browser tab failed during {_browserInitializationStage} ({error.GetType().Name}).");
            var wasActive = _activeBrowserTab == tab;
            _browserTabs.Remove(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); DisposeBrowserTab(tab);
            if (wasActive)
            {
                _activeBrowserTab = null;
                if (_browserTabs.Count > 0) SelectBrowserTab(_browserTabs[^1]);
            }
            ShowBrowserStartupFailure("No se pudo abrir esta pestaña. Comprueba que WebView2 está instalado y que Windows permite acceder a los datos del navegador.", error);
            return;
        }
        SaveBrowserSession();
    }

    private async Task InitializeBrowserTabAsync(BrowserTab tab, int generation = 0)
    {
        if (!IsBrowserTabLive(tab) || tab.IsInitialized || _browserEnvironment is null) return;
        var initialization = tab.Initialization ??= InitializeBrowserTabCoreAsync(tab, generation == 0 ? _browserInitializationGeneration : generation);
        try { await initialization; }
        finally { if (ReferenceEquals(tab.Initialization, initialization)) tab.Initialization = null; }
    }

    private bool IsBrowserTabLive(BrowserTab tab) => !_closed && !tab.IsDisposed && _browserTabs.Contains(tab);

    private async Task InitializeBrowserTabCoreAsync(BrowserTab tab, int generation)
    {
        tab.IsInitializing = true;
        tab.HasLoadError = false;
        UpdateBrowserStatus();
        try
        {
        var initialization = tab.View.EnsureCoreWebView2Async(_browserEnvironment);
        ObserveBrowserInitialization(initialization);
        await initialization.WaitAsync(BrowserStartupTimeout, tab.Lifetime.Token);
        if (generation != _browserInitializationGeneration || !IsBrowserTabLive(tab)) return;
        var core = tab.View.CoreWebView2;
        tab.SendMouse = BrowserMouseInputMethod?.CreateDelegate<Action<CoreWebView2MouseEventKind, CoreWebView2MouseEventVirtualKeys, uint, System.Drawing.Point>>(tab.View);
        core.ProcessFailed += (_, args) =>
        {
            if (!IsBrowserTabLive(tab)) return;
            LogBrowserFailure("ProcessFailed: " + args.ProcessFailedKind, null);
            if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                foreach (var item in _browserTabs) { item.IsInitialized = false; item.SendMouse = null; }
                BrowserRuntimeFailed(new InvalidOperationException("El proceso del navegador se ha cerrado."));
            }
            else if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                tab.IsLoading = false; tab.HasLoadError = true;
                UpdateBrowserStatus(); FocusBrowserRetry();
            }
        };
        core.Settings.AreDevToolsEnabled = false; core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.IsWebMessageEnabled = true;
        core.PermissionRequested += (_, args) => { args.State = CoreWebView2PermissionState.Deny; _notice.Text = LocalizationService.Translate("El navegador ha bloqueado un permiso de la página."); };
        core.DownloadStarting += (_, args) => { args.Cancel = true; _notice.Text = LocalizationService.Translate("Las descargas no están disponibles en el navegador del modo consola."); };
        core.NavigationStarting += (sender, args) =>
        {
            if (!IsBrowserTabLive(tab)) { args.Cancel = true; return; }
            if (!TryNormalizeBrowserUri(args.Uri, out _)) { args.Cancel = true; _notice.Text = LocalizationService.Translate("Solo se permiten páginas web HTTP y HTTPS."); }
            else { tab.NavigationId = args.NavigationId; tab.HasLoadError = false; tab.IsLoading = true; UpdateBrowserStatus(); }
        };
        core.SourceChanged += (_, _) =>
        {
            if (!IsBrowserTabLive(tab)) return;
            if (_activeBrowserTab == tab) _browserAddress.Text = core.Source;
            if (TryNormalizeBrowserUri(core.Source, out var uri)) tab.Url = uri.AbsoluteUri;
            SaveBrowserSession();
        };
        core.DocumentTitleChanged += (_, _) =>
        {
            if (!IsBrowserTabLive(tab)) return;
            tab.UsesDefaultTitle = string.IsNullOrWhiteSpace(core.DocumentTitle);
            tab.Title = tab.UsesDefaultTitle ? LocalizationService.Translate("Nueva pestaña") : core.DocumentTitle;
            UpdateBrowserTabLabel(tab);
        };
        core.NavigationCompleted += (_, args) =>
        {
            if (!IsBrowserTabLive(tab) || args.NavigationId != tab.NavigationId) return;
            tab.IsLoading = false;
            tab.HasLoadError = !args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled;
            if (_activeBrowserTab == tab) _browserAddress.Text = core.Source;
            UpdateBrowserStatus();
            if (tab.HasLoadError && _activeBrowserTab == tab) FocusBrowserRetry();
            SaveBrowserSession();
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (!IsBrowserTabLive(tab)) return;
            if (TryNormalizeBrowserUri(args.Uri, out var uri)) _ = CreateBrowserTabAsync(uri, true);
            else _notice.Text = LocalizationService.Translate("Se bloqueó la ventana emergente porque no era una dirección web.");
        };
        core.WebMessageReceived += (_, args) => HandleBrowserWebMessage(tab, args);
        core.FrameCreated += (_, args) => args.Frame.WebMessageReceived += (_, message) => HandleBrowserFrameMessage(tab, message);
        await core.AddScriptToExecuteOnDocumentCreatedAsync("(() => { let wasEditable = false; const probe = () => { const e = document.activeElement; const tag = (e?.tagName || '').toLowerCase(); const editable = !!e && !e.disabled && !e.readOnly && (tag === 'textarea' || tag === 'input' && /^(text|search|email|password|tel|url|number)$/i.test(e.type || 'text') || e.isContentEditable); if (editable !== wasEditable) { wasEditable = editable; try { chrome.webview.postMessage(JSON.stringify({ type: 'editable', value: editable })); } catch {} } }; document.addEventListener('focusin', probe, true); document.addEventListener('focusout', () => setTimeout(probe, 0), true); })();");
        if (generation != _browserInitializationGeneration || !IsBrowserTabLive(tab)) return;
        tab.IsInitialized = true;
        if (tab.Url.Length > 0 && TryNormalizeBrowserUri(tab.Url, out var uriToRestore)) core.Navigate(uriToRestore.AbsoluteUri);
        else { tab.IsLoading = false; UpdateBrowserStatus(); }
        if (_activeBrowserTab == tab) SelectBrowserTab(tab);
        }
        catch (Exception) when (!IsBrowserTabLive(tab) || generation != _browserInitializationGeneration) { }
        finally { tab.IsInitializing = false; }
    }

    private void HandleBrowserWebMessage(BrowserTab tab, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || _screen != "Navegador" || _activeBrowserTab != tab || !TryNormalizeBrowserUri(args.Source, out _)) return;
        try
        {
            using var json = JsonDocument.Parse(args.TryGetWebMessageAsString());
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.GetProperty("type").GetString() != "editable") return;
            var editable = json.RootElement.GetProperty("value").GetBoolean();
            if (editable && !_browserToolbarMode) ShowBrowserKeyboard(false);
            else if (!editable && !_browserAddressOwnsTyping) HideBrowserKeyboard();
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or COMException or ArgumentException) { }
    }

    private void HandleBrowserFrameMessage(BrowserTab tab, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_closed || _screen != "Navegador" || _activeBrowserTab != tab || !TryNormalizeBrowserUri(args.Source, out _)) return;
        try
        {
            using var json = JsonDocument.Parse(args.TryGetWebMessageAsString());
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.GetProperty("type").GetString() == "editable")
            {
                if (json.RootElement.GetProperty("value").GetBoolean() && !_browserToolbarMode) ShowBrowserKeyboard(false);
                else if (!_browserAddressOwnsTyping) HideBrowserKeyboard();
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or COMException or ArgumentException) { }
    }

    private void SelectBrowserTab(BrowserTab tab, bool initializeIfNeeded = true)
    {
        if (!_browserTabs.Contains(tab)) return;
        if (_activeBrowserTab is not null && _activeBrowserTab != tab)
        {
            ReleaseBrowserMouse();
            _activeBrowserTab.Page.Visibility = Visibility.Collapsed;
            if (_activeBrowserTab.IsInitialized) _activeBrowserTab.View.CoreWebView2.IsMuted = true;
        }
        _activeBrowserTab = tab; tab.Page.Visibility = Visibility.Visible;
        if (tab.IsInitialized) { tab.View.CoreWebView2.IsMuted = _screen != "Navegador" || !_browserReady; _browserAddress.Text = tab.View.CoreWebView2.Source; }
        else _browserAddress.Text = tab.Url;
        HideBrowserKeyboard();
        foreach (var item in _browserTabs) UpdateBrowserTabLabel(item);
        UpdateBrowserStatus();
        if (_screen == "Navegador" && _browserReady)
        {
            if (_browserToolbarMode) tab.Selector.Focus(); else tab.View.Focus();
            if (initializeIfNeeded && !tab.IsInitialized && _browserEnvironment is not null)
            {
                tab.IsLoading = true;
                UpdateBrowserStatus();
                _ = InitializeSelectedBrowserTabAsync(tab);
            }
        }
        SaveBrowserSession();
    }

    private async Task InitializeSelectedBrowserTabAsync(BrowserTab tab)
    {
        try
        {
            await InitializeBrowserTabAsync(tab);
        }
        catch (Exception error)
        {
            if (_closed || _activeBrowserTab != tab) return;
            tab.IsLoading = false;
            tab.HasLoadError = true;
            UpdateBrowserStatus();
            FocusBrowserRetry();
            Fail(error);
        }
    }

    private void UpdateBrowserTabLabel(BrowserTab tab)
    {
        var isActive = _activeBrowserTab == tab;
        if (UsesModernConsolePresentation)
        {
            tab.Selector.Background = Brushes.Transparent;
            tab.Selector.BorderThickness = new Thickness(0);
            tab.Selector.BorderBrush = Brushes.Transparent;
            tab.Selector.SetResourceReference(ForegroundProperty, isActive ? "AccentBrush" : "TextBrush");
        }
        else
        {
            tab.Selector.BorderThickness = new Thickness(2);
            tab.Selector.SetResourceReference(Border.BorderBrushProperty, isActive ? "AccentBrush" : "LineBrush");
            tab.Selector.SetResourceReference(BackgroundProperty, isActive ? "RaisedBrush" : "CanvasBrush");
        }
        var title = tab.Title.Length > 18 ? tab.Title[..17] + "…" : tab.Title;
        tab.Label.Text = title;
        AutomationProperties.SetName(tab.Selector, LocalizationService.Format("Pestaña: {0}", tab.Title));
    }

    private void CloseActiveBrowserTab()
    {
        if (_activeBrowserTab is { } tab) CloseBrowserTab(tab);
    }

    private void CloseBrowserTab(BrowserTab tab)
    {
        var index = _browserTabs.IndexOf(tab);
        if (index < 0) return;
        var wasActive = _activeBrowserTab == tab;
        if (wasActive) { ReleaseBrowserMouse(); _activeBrowserTab = null; }
        _browserTabs.Remove(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector);
        DisposeBrowserTab(tab);
        _browserNewTabButton.IsEnabled = _browserReady && _browserTabs.Count < BrowserTabLimit;
        if (_browserTabs.Count == 0) { _activeBrowserTab = null; _ = CreateBrowserTabAsync(null, true); }
        else if (wasActive) SelectBrowserTab(_browserTabs[Math.Min(index, _browserTabs.Count - 1)]);
        SaveBrowserSession();
    }

    private void BrowserBack()
    {
        if (_activeBrowserTab?.IsInitialized == true && _activeBrowserTab.View.CoreWebView2.CanGoBack) _activeBrowserTab.View.CoreWebView2.GoBack();
        else { _browserToolbarMode = true; FocusBrowserToolbar(); }
    }
    private void BrowserForward() { if (_activeBrowserTab?.IsInitialized == true && _activeBrowserTab.View.CoreWebView2.CanGoForward) _activeBrowserTab.View.CoreWebView2.GoForward(); }
    private void BrowserReload()
    {
        if (_activeBrowserTab is { IsInitialized: false, IsInitializing: false } pendingTab && _browserEnvironment is not null)
        {
            pendingTab.IsLoading = true;
            UpdateBrowserStatus();
            _ = InitializeSelectedBrowserTabAsync(pendingTab);
            return;
        }
        if (_activeBrowserTab?.IsInitialized != true) return;
        var tab = _activeBrowserTab;
        if (tab.IsLoading) tab.View.CoreWebView2.Stop(); else tab.View.CoreWebView2.Reload();
    }

    private void NavigateBrowserAddress()
    {
        var text = _browserAddress.Text.Trim(); if (text.Length == 0) return;
        if (!text.Contains(' ') && Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text, UriKind.Absolute, out var direct)
            && TryNormalizeBrowserUri(direct.AbsoluteUri, out var safe)) NavigateBrowserUri(safe);
        else NavigateBrowserUri(new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(text)));
        _browserAddressOwnsTyping = false; _browserToolbarMode = false; HideBrowserKeyboard();
        if (_activeBrowserTab?.IsInitialized == true) _activeBrowserTab.View.Focus();
    }

    private async void NavigateBrowserUri(Uri uri)
    {
        try
        {
        var tab = _activeBrowserTab;
        if (tab is null) { await CreateBrowserTabAsync(uri, true); return; }
        tab.Url = uri.AbsoluteUri;
        if (!tab.IsInitialized) await InitializeBrowserTabAsync(tab);
        else tab.View.CoreWebView2.Navigate(uri.AbsoluteUri);
        if (!IsBrowserTabLive(tab)) return;
        _browserAddress.Text = uri.AbsoluteUri; SaveBrowserSession();
        }
        catch (Exception error) { if (!_closed) BrowserRuntimeFailed(error); }
    }

    private static bool TryNormalizeBrowserUri(string? input, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 16_384 || !Uri.TryCreate(input, UriKind.Absolute, out var parsed)
            || parsed.UserInfo.Length > 0 || parsed.Scheme is not ("http" or "https") || !parsed.IsDefaultPort) return false;
        uri = parsed; return true;
    }

    private void FocusBrowserToolbar()
    {
        if (_browserTabStrip.Children.OfType<Button>().FirstOrDefault() is { IsVisible: true } tab) tab.Focus();
        else if (_browserControls.Children.OfType<Button>().FirstOrDefault() is { IsVisible: true } control) control.Focus();
        else FocusBrowserAddress();
    }

    private void FocusBrowserAddress() { if (_browserAddress.IsVisible) { _browserAddress.Focus(); _browserAddress.SelectAll(); } }

    private void UpdateBrowserAddressPlaceholder() => _browserAddressPlaceholder.Visibility = _browserAddress.Text.Length == 0
        && System.Windows.Input.Keyboard.FocusedElement != _browserAddress ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateBrowserStatus()
    {
        if (_browserStartupFailed)
        {
            _browserRetryButton!.Visibility = Visibility.Visible; _browserStatusCard.Visibility = Visibility.Visible; return;
        }
        _browserRetryButton!.Visibility = Visibility.Collapsed;
        if (!_browserReady)
        {
            _browserStatusText.Text = LocalizationService.Translate("Iniciando el navegador…");
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        if (_activeBrowserTab?.HasLoadError == true)
        {
            _browserStatusText.Text = LocalizationService.Translate("No se pudo cargar esta página. Comprueba tu conexión y vuelve a intentarlo.");
            _browserRetryButton.Visibility = Visibility.Visible;
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        if (_activeBrowserTab is { IsLoading: true })
        {
            _browserStatusText.Text = LocalizationService.Translate("Cargando página…");
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        var isEmptyTab = _activeBrowserTab is null or { Url.Length: 0, IsLoading: false };
        _browserStatusCard.Visibility = isEmptyTab ? Visibility.Visible : Visibility.Collapsed;
        if (isEmptyTab) _browserStatusText.Text = LocalizationService.Translate("Nueva pestaña. Pulsa el botón de búsqueda para escribir una dirección o buscar en Google.");
    }

    private void SetBrowserReadyState(bool ready)
    {
        _browserReady = ready; _browserAddress.IsEnabled = ready;
        _browserNewTabButton.IsEnabled = ready && _browserTabs.Count < BrowserTabLimit;
        if (!ready) ReleaseBrowserMouse();
        foreach (var button in _browserControls.Children.OfType<Button>()) button.IsEnabled = ready;
        foreach (var tab in _browserTabs)
        {
            tab.Selector.IsEnabled = ready;
            if (tab.IsInitialized)
            {
                try { tab.View.CoreWebView2.IsMuted = !ready || _screen != "Navegador" || tab != _activeBrowserTab; }
                catch (Exception error) when (error is InvalidOperationException or COMException)
                { tab.IsInitialized = false; LogBrowserFailure("Mute", error); }
            }
        }
    }

    private void EnsureBrowserPointerAtCenter()
    {
        if (_browserPointer is null && _browserViewportSize() is { X: > 0, Y: > 0 } size) _browserPointer = new Point(size.X / 2, size.Y / 2);
        try { if (_browserPointer is { } point) MoveBrowserPointer(point); }
        catch (Exception error) when (error is InvalidOperationException or COMException or NotSupportedException) { BrowserRuntimeFailed(error); }
    }

    private readonly VirtualPointer _browserChromePointer = new();
    private Point _browserViewportSize() => new(_browserRoot.ActualWidth, _browserRoot.ActualHeight);

    private void MoveBrowserPointer(Point point)
    {
        if (_closed || _screen != "Navegador" || _browserPages.ActualWidth <= 0 || _browserPages.ActualHeight <= 0) return;
        _browserPointerLayer.Visibility = Visibility.Visible;
        var x = Math.Clamp(point.X, 0, Math.Max(0, _browserRoot.ActualWidth - _browserPointerShape.Width));
        var y = Math.Clamp(point.Y, 0, Math.Max(0, _browserRoot.ActualHeight - _browserPointerShape.Height));
        _browserPointer = new Point(x, y);
        _browserPointerTransform.X = x;
        _browserPointerTransform.Y = y;
        if (_activeBrowserTab?.IsInitialized == true && _browserReady && !_browserToolbarMode && _browserKeyboard.Visibility != Visibility.Visible)
        {
            _browserPointerLayer.Visibility = Visibility.Visible;
            var keys = _browserMouseDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None;
            SendBrowserMouseInput(_activeBrowserTab.View, CoreWebView2MouseEventKind.Move, keys, 0, BrowserPointerPixel(_activeBrowserTab.View, _browserPointer.Value));
        }
    }

    private System.Drawing.Point BrowserPointerPixel(WebView2CompositionControl view, Point point)
    {
        var viewPoint = _browserRoot.TranslatePoint(point, view);
        var transform = PresentationSource.FromVisual(view)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity;
        var pixels = transform.Transform(viewPoint);
        return new System.Drawing.Point((int)Math.Round(pixels.X), (int)Math.Round(pixels.Y));
    }

    private void SendBrowserWheel(CoreWebView2MouseEventKind kind, int delta)
    {
        if (_activeBrowserTab?.IsInitialized != true || _browserPointer is not { } point) return;
        SendBrowserMouseInput(_activeBrowserTab.View, kind, _browserMouseDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None,
            unchecked((uint)delta), BrowserPointerPixel(_activeBrowserTab.View, point));
    }

    private void SendBrowserMouseInput(WebView2CompositionControl view, CoreWebView2MouseEventKind kind,
        CoreWebView2MouseEventVirtualKeys keys, uint data, System.Drawing.Point point)
    {
        if (kind != CoreWebView2MouseEventKind.LeftButtonUp)
        {
            var size = (PresentationSource.FromVisual(view)?.CompositionTarget?.TransformToDevice ?? Matrix.Identity).Transform(new Vector(view.ActualWidth, view.ActualHeight));
            if (point.X < 0 || point.Y < 0 || point.X >= size.X || point.Y >= size.Y) return;
        }
        var tab = _activeBrowserTab;
        if (tab is null || !IsBrowserTabLive(tab) || !tab.IsInitialized || tab.View != view) return;
        if (tab.SendMouse is null) throw new NotSupportedException("WebView2 no admite el puntero virtual.");
        tab.SendMouse(kind, keys, data, point);
    }

    private void ControllerBrowserSampled(ControllerSample sample)
    {
        try { ProcessBrowserSample(sample); }
        catch (Exception error) when (error is InvalidOperationException or COMException or TargetInvocationException or NotSupportedException)
        { BrowserRuntimeFailed(error); }
    }

    private void ProcessBrowserSample(ControllerSample sample)
    {
        var now = DateTime.UtcNow; var elapsed = _browserLastSampleUtc == default ? .032 : Math.Clamp((now - _browserLastSampleUtc).TotalSeconds, .001, .08);
        _browserLastSampleUtc = now;
        if (_screen != "Navegador" || !IsVisible || _closed) { _browserPointerLayer.Visibility = Visibility.Collapsed; return; }
        if (_browserPointerLayer.Visibility != Visibility.Visible || _browserPointer is null) EnsureBrowserPointerAtCenter();
        if (!_browserReady || !IsActive || _modal is not null) { _browserTriggerLeft = _browserTriggerRight = false; ReleaseBrowserMouse(); return; }
        if (sample.LeftTrigger > 16_000 && !_browserTriggerLeft) SwitchBrowserTab(-1);
        if (sample.RightTrigger > 16_000 && !_browserTriggerRight) SwitchBrowserTab(1);
        _browserTriggerLeft = sample.LeftTrigger > 16_000; _browserTriggerRight = sample.RightTrigger > 16_000;
        if (Math.Abs((int)sample.LeftX) > 6000 || Math.Abs((int)sample.LeftY) > 6000) _browserToolbarMode = false;
        if (_browserToolbarMode || _browserKeyboard.Visibility == Visibility.Visible || _browserStatusCard.Visibility == Visibility.Visible)
        { ReleaseBrowserMouse(); return; }
        var position = _browserPointer ?? new Point(_browserPages.ActualWidth / 2, _browserPages.ActualHeight / 2);
        var x = BrowserAxis(sample.LeftX); var y = BrowserAxis(sample.LeftY);
        if (x != 0 || y != 0) MoveBrowserPointer(new Point(position.X + x * 1050 * elapsed, position.Y + y * 1050 * elapsed));
        var scrollX = BrowserAxis(sample.RightX) * 2400 * (float)elapsed + _browserScrollX;
        var scrollY = BrowserAxis(sample.RightY) * 2400 * (float)elapsed + _browserScrollY;
        var wheelX = (int)(scrollX / 120) * 120; var wheelY = (int)(scrollY / 120) * 120;
        _browserScrollX = scrollX - wheelX; _browserScrollY = scrollY - wheelY;
        if (wheelX != 0) SendBrowserWheel(CoreWebView2MouseEventKind.HorizontalWheel, wheelX);
        if (wheelY != 0) SendBrowserWheel(CoreWebView2MouseEventKind.Wheel, wheelY);
        var confirm = ControllerAction.Confirm;
        if (_browserChromePointer.Update(_browserRoot, _browserPointer ?? position, sample.Actions.Contains(confirm))) { ReleaseBrowserMouse(); return; }
        var down = sample.Actions.Contains(confirm);
        if (down != _browserMouseDown && _activeBrowserTab?.IsInitialized == true)
        {
            var kind = down ? CoreWebView2MouseEventKind.LeftButtonDown : CoreWebView2MouseEventKind.LeftButtonUp;
            var keys = down ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None;
            SendBrowserMouseInput(_activeBrowserTab.View, kind, keys, 0, BrowserPointerPixel(_activeBrowserTab.View, _browserPointer ?? position));
            _browserMouseDown = down;
        }
    }

    private static float BrowserAxis(short raw)
    {
        var value = raw / 32767f; var magnitude = Math.Abs(value);
        if (magnitude <= .18f) return 0;
        var scaled = (magnitude - .18f) / .82f;
        return MathF.CopySign(scaled * scaled, value);
    }

    private void ReleaseBrowserMouse()
    {
        if (_browserMouseDown)
        {
            _browserMouseDown = false;
            try
            {
            if (_activeBrowserTab?.IsInitialized == true && _browserPointer is { } point)
                SendBrowserMouseInput(_activeBrowserTab.View, CoreWebView2MouseEventKind.LeftButtonUp, CoreWebView2MouseEventVirtualKeys.None, 0, BrowserPointerPixel(_activeBrowserTab.View, point));
            }
            catch (Exception error) when (error is InvalidOperationException or COMException or TargetInvocationException or NotSupportedException)
            { LogBrowserFailure("ReleaseMouse", error); }
        }
    }

    private void SwitchBrowserTab(int delta)
    {
        if (_activeBrowserTab is null || _browserTabs.Count < 2) return;
        var index = _browserTabs.IndexOf(_activeBrowserTab); SelectBrowserTab(_browserTabs[(index + delta + _browserTabs.Count) % _browserTabs.Count]);
    }

    private void HandleControllerBrowserAction(ControllerAction action)
    {
        try { ProcessControllerBrowserAction(action); }
        catch (Exception error) when (error is InvalidOperationException or COMException or TargetInvocationException or NotSupportedException)
        { BrowserRuntimeFailed(error); }
    }

    private void ProcessControllerBrowserAction(ControllerAction action)
    {
        if (action is ControllerAction.Previous or ControllerAction.Next)
        {
            var screens = new[] { "Inicio", "Biblioteca", "Logros", "Ofertas", "Tiendas", "Navegador", "Perfil", "Ajustes" };
            var index = Array.IndexOf(screens, _screen); Go(screens[(index + (action == ControllerAction.Next ? 1 : screens.Length - 1)) % screens.Length]); return;
        }
        if (!_browserReady)
        {
            if (action == ControllerAction.Back) { Go("Inicio"); return; }
            if (_browserStartupFailed && action == ControllerAction.Confirm && _browserRetryButton is { IsEnabled: true })
                _browserRetryButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            return;
        }
        if (_browserKeyboard.Visibility == Visibility.Visible)
        {
            if (action == ControllerAction.Back) { HideBrowserKeyboard(); return; }
            if (action == ControllerAction.Context) { SendBrowserKey(0x08); return; }
            if (action == ControllerAction.Search) { _browserShift = !_browserShift; RenderBrowserKeyboard(); return; }
            if (action == ControllerAction.Confirm) { ActivateBrowserKey(_browserKeyboardIndex); return; }
            if (action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)
            {
                MoveBrowserKeyboardSelection(action); return;
            }
            if (action == ControllerAction.Menu) { ActivateBrowserKey(_browserKeys.FindIndex(button => button.Tag is BrowserKey key && key.Action == "Enter")); }
            return;
        }
        if (action == ControllerAction.Back) { BrowserBack(); return; }
        if (action == ControllerAction.Confirm && _activeBrowserTab?.HasLoadError == true && _browserRetryButton is { IsEnabled: true })
        { _browserRetryButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return; }
        if (action == ControllerAction.Context) { _browserToolbarMode = !_browserToolbarMode; if (_browserToolbarMode) FocusBrowserToolbar(); else _activeBrowserTab?.View.Focus(); return; }
        if (action == ControllerAction.Search) { _browserToolbarMode = true; FocusBrowserAddress(); ShowBrowserKeyboard(true); return; }
        if (action == ControllerAction.Menu)
        { var selectedTab = _browserTabs.FirstOrDefault(tab => tab.Selector.IsKeyboardFocusWithin);
          if (_browserToolbarMode && selectedTab is not null) CloseBrowserTab(selectedTab); else BrowserMenu(); return; }
        if (_browserToolbarMode)
        {
            if (action == ControllerAction.Confirm && System.Windows.Input.Keyboard.FocusedElement is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            else if (action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)
            {
                var direction = action switch { ControllerAction.Up => FocusNavigationDirection.Up, ControllerAction.Down => FocusNavigationDirection.Down, ControllerAction.Left => FocusNavigationDirection.Left, _ => FocusNavigationDirection.Right };
                (System.Windows.Input.Keyboard.FocusedElement as FrameworkElement)?.MoveFocus(new TraversalRequest(direction));
            }
        }
    }

    private void BrowserMenu()
    {
        var panel = new StackPanel(); panel.Children.Add(Text("Navegador", 32));
        panel.Children.Add(Button("Nueva pestaña", () => { Dismiss(); _ = CreateBrowserTabAsync(null, true); }));
        panel.Children.Add(Button("Cerrar esta pestaña", () => { Dismiss(); CloseActiveBrowserTab(); }));
        panel.Children.Add(Button("Borrar cookies y datos de navegación", () => { Dismiss(); _ = ClearBrowserDataAsync(); }));
        panel.Children.Add(Text("Joystick izquierdo: puntero · joystick derecho: desplazamiento · A: clic · B: atrás · X: controles · Y: teclado · LT/RT: pestañas · Teclado: X borrar, Y mayúsculas, Menú intro · Ctrl+T nueva pestaña · Ctrl+W cerrar · Ctrl+Tab cambiar pestaña", 18));
        ShowModal(panel);
    }

    private async Task ClearBrowserDataAsync()
    {
        var generation = _browserInitializationGeneration;
        try
        {
            SetBrowserReadyState(false);
            if (_activeBrowserTab?.IsInitialized == true) await _activeBrowserTab.View.CoreWebView2.Profile.ClearBrowsingDataAsync();
            if (_closed || generation != _browserInitializationGeneration) return;
            ReleaseBrowserMouse();
            foreach (var tab in _browserTabs.ToArray()) { DisposeBrowserTab(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); }
            _browserTabs.Clear(); _activeBrowserTab = null;
            await CreateBrowserTabAsync(null, true);
            if (_closed || generation != _browserInitializationGeneration) return;
            SetBrowserReadyState(true); UpdateBrowserStatus();
            _notice.Text = LocalizationService.Translate("Se borraron cookies y datos del navegador.");
        }
        catch (Exception error) { if (!_closed) BrowserRuntimeFailed(error); }
    }

    private void ShowBrowserKeyboard(bool forAddress)
    {
        if (_browserKeyboard.Visibility == Visibility.Visible && _browserAddressOwnsTyping == forAddress) return;
        _browserAddressOwnsTyping = forAddress;
        _browserKeyboardLabel.Text = LocalizationService.Translate(forAddress
            ? "Dirección o búsqueda · X: borrar · Y: mayúsculas · Menú: intro"
            : "Escribir en la página · X: borrar · Y: mayúsculas · Menú: intro");
        _browserStatusCard.Visibility = Visibility.Collapsed;
        _browserKeyboard.Visibility = Visibility.Visible; _browserShift = false; _browserKeyboardIndex = 0; RenderBrowserKeyboard(); UpdateControllerHints(browser: true);
    }

    private void HideBrowserKeyboard()
    {
        _browserKeyboard.Visibility = Visibility.Collapsed; UpdateBrowserStatus(); UpdateControllerHints(browser: _screen == "Navegador");
    }

    private void RenderBrowserKeyboard()
    {
        if (_browserKeyboardLabel.Parent is Panel previous) previous.Children.Remove(_browserKeyboardLabel);
        var width = _browserPages.ActualWidth > 0 ? Math.Max(360, _browserPages.ActualWidth - 48) : 920;
        var panel = new Grid { Width = Math.Min(920, width) }; _browserKeys.Clear();
        _browserKeyboard.MaxWidth = panel.Width + _browserKeyboard.Padding.Left + _browserKeyboard.Padding.Right + _browserKeyboard.BorderThickness.Left + _browserKeyboard.BorderThickness.Right;
        for (var column = 0; column < 15; column++) panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var row = 0; row < 7; row++) panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_browserKeyboardLabel, 0); header.Children.Add(_browserKeyboardLabel);
        var closeButton = Button("Cerrar", HideBrowserKeyboard);
        closeButton.Focusable = false; closeButton.MinHeight = 28; closeButton.FontSize = 13;
        closeButton.Padding = new Thickness(9, 2, 9, 2); closeButton.Margin = new Thickness(8, 0, 0, 0);
        closeButton.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(closeButton, 1); header.Children.Add(closeButton);
        Grid.SetRow(header, 0); Grid.SetColumnSpan(header, 15); panel.Children.Add(header);

        var spanishKeyboard = LocalizationService.CurrentCode == "es-ES";
        var firstNumberKey = spanishKeyboard ? "º" : "~";
        PlaceKeyboardKey(panel, new(firstNumberKey, firstNumberKey), 1, 0);
        for (var index = 0; index < 10; index++) PlaceKeyboardKey(panel, new("1234567890"[index].ToString(), "1234567890"[index].ToString()), 1, index + 1);
        PlaceKeyboardKey(panel, new("⌫", Action: "Backspace"), 1, 11, 4);

        PlaceKeyboardKey(panel, new("Tab", Action: "Tab"), 2, 0, 2);
        for (var index = 0; index < 10; index++)
        {
            var character = (_browserShift ? "QWERTYUIOP" : "qwertyuiop")[index];
            PlaceKeyboardKey(panel, new(character.ToString(), character.ToString()), 2, index + 2);
        }
        PlaceKeyboardKey(panel, new("Enter", Action: "Enter"), 2, 12, 3, 2);

        PlaceKeyboardKey(panel, new(LocalizationService.Translate("Bloq Mayús"), Action: "Shift"), 3, 0, 2);
        var homeRow = _browserShift
            ? spanishKeyboard ? "ASDFGHJKLÑ" : "ASDFGHJKL"
            : spanishKeyboard ? "asdfghjklñ" : "asdfghjkl";
        for (var index = 0; index < homeRow.Length; index++)
        {
            var character = homeRow[index];
            PlaceKeyboardKey(panel, new(character.ToString(), character.ToString()), 3, index + 2);
        }

        PlaceKeyboardKey(panel, new(LocalizationService.Translate("Mayús"), Action: "Shift"), 4, 0, 2);
        PlaceKeyboardKey(panel, new("<", "<"), 4, 2);
        foreach (var (character, column) in (_browserShift ? "ZXCVBNM" : "zxcvbnm").Select((character, index) => (character, index + 3)))
            PlaceKeyboardKey(panel, new(character.ToString(), character.ToString()), 4, column);
        PlaceKeyboardKey(panel, new(",", ","), 4, 10);
        PlaceKeyboardKey(panel, new(".", "."), 4, 11);
        PlaceKeyboardKey(panel, new("-", "-"), 4, 12);
        PlaceKeyboardKey(panel, new(LocalizationService.Translate("Mayús"), Action: "Shift"), 4, 13, 2);

        foreach (var (label, value, column) in new[] { ("@", "@", 3), ("_", "_", 4), ("/", "/", 5), (":", ":", 6), ("?", "?", 7), ("!", "!", 8), ("&", "&", 9), ("=", "=", 10), ("+", "+", 11) })
            PlaceKeyboardKey(panel, new(label, value), 5, column);

        PlaceKeyboardKey(panel, new("Espacio", " "), 6, 2, 11);
        _browserKeyboardIndex = Math.Clamp(_browserKeyboardIndex, 0, Math.Max(0, _browserKeys.Count - 1));
        _browserKeyboard.Child = panel; UpdateBrowserKeyboardSelection(); ScheduleAccessibilityAppearance();
    }

    private void PlaceKeyboardKey(Grid grid, BrowserKey key, int row, int column, int columnSpan = 1, int rowSpan = 1)
    {
        var button = Button(key.Label, () => { });
        button.Focusable = false; button.MinHeight = 32; button.FontSize = 16; button.Margin = new Thickness(1); button.Padding = new Thickness(2);
        button.Tag = key;
        button.Click += (_, _) => ActivateBrowserKey(_browserKeys.IndexOf(button));
        Grid.SetRow(button, row); Grid.SetColumn(button, column); Grid.SetColumnSpan(button, columnSpan); Grid.SetRowSpan(button, rowSpan);
        grid.Children.Add(button); _browserKeys.Add(button);
    }

    private void UpdateBrowserKeyboardSelection()
    {
        for (var index = 0; index < _browserKeys.Count; index++)
        {
            var button = _browserKeys[index]; button.BorderThickness = new Thickness(index == _browserKeyboardIndex ? 2 : 0);
            if (index == _browserKeyboardIndex) button.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            else button.BorderBrush = Brushes.Transparent;
        }
    }

    private void MoveBrowserKeyboardSelection(ControllerAction direction)
    {
        if (_browserKeys.Count == 0 || _browserKeyboardIndex >= _browserKeys.Count) return;
        var current = _browserKeys[_browserKeyboardIndex];
        var currentRow = Grid.GetRow(current);
        var targetRow = direction switch
        {
            ControllerAction.Up => currentRow - 1,
            ControllerAction.Down => currentRow + 1,
            _ => currentRow
        };
        var currentCenter = Grid.GetColumn(current) + Grid.GetColumnSpan(current) / 2d;
        var candidates = _browserKeys.Where(button => button != current
            && Grid.GetRow(button) <= targetRow
            && Grid.GetRow(button) + Grid.GetRowSpan(button) > targetRow)
            .Where(button => direction is not (ControllerAction.Left or ControllerAction.Right)
                || Grid.GetRow(button) == currentRow)
            .ToArray();
        if (candidates.Length == 0) return;
        if (direction == ControllerAction.Left)
        {
            var left = candidates.Where(button => Grid.GetColumn(button) + Grid.GetColumnSpan(button) / 2d < currentCenter).ToArray();
            candidates = left.Length > 0 ? left : candidates;
        }
        else if (direction == ControllerAction.Right)
        {
            var right = candidates.Where(button => Grid.GetColumn(button) + Grid.GetColumnSpan(button) / 2d > currentCenter).ToArray();
            candidates = right.Length > 0 ? right : candidates;
        }
        var closest = candidates.MinBy(button => Math.Abs(Grid.GetColumn(button) + Grid.GetColumnSpan(button) / 2d - currentCenter));
        if (closest is not null) _browserKeyboardIndex = _browserKeys.IndexOf(closest);
        UpdateBrowserKeyboardSelection();
    }

    private void ActivateBrowserKey(int index)
    {
        if (index < 0 || index >= _browserKeys.Count || _browserKeys[index].Tag is not BrowserKey key) return;
        switch (key.Action)
        {
            case "Shift": _browserShift = !_browserShift; RenderBrowserKeyboard(); return;
            case "Backspace": SendBrowserKey(0x08); return;
            case "Tab": SendBrowserKey(0x09); return;
            case "Enter":
                if (_browserAddressOwnsTyping) NavigateBrowserAddress(); else SendBrowserKey(0x0D);
                return;
            case "Close": HideBrowserKeyboard(); return;
            default: SendBrowserText(_browserShift ? key.Text.ToUpperInvariant() : key.Text); return;
        }
    }

    private static void SendBrowserText(string value) => WebViewInput.SendText(value);
    private static void SendBrowserKey(ushort key, bool shift = false) => WebViewInput.SendKey(key, shift);

    private bool HandleBrowserPhysicalKey(KeyEventArgs e)
    {
        if (_modal is not null || !_browserReady) return false;
        if (e.Key == Key.F11) { Close(); e.Handled = true; return true; }
        if (e.Key == Key.F10) { BrowserMenu(); e.Handled = true; return true; }
        if (System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        { _browserToolbarMode = true; FocusBrowserAddress(); e.Handled = true; return true; }
        if (System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.T)
        { _ = CreateBrowserTabAsync(null, true); e.Handled = true; return true; }
        if (System.Windows.Input.Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.W)
        { CloseActiveBrowserTab(); e.Handled = true; return true; }
        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key == Key.Tab)
        { SwitchBrowserTab(System.Windows.Input.Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; return true; }
        if (_browserKeyboard.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.CapsLock) { _browserShift = !_browserShift; RenderBrowserKeyboard(); e.Handled = true; return true; }
            if (e.Key == Key.Escape) { HideBrowserKeyboard(); e.Handled = true; return true; }
            var direction = e.Key switch { Key.Left => ControllerAction.Left, Key.Right => ControllerAction.Right, Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, _ => (ControllerAction?)null };
            if (direction is { } action) { MoveBrowserKeyboardSelection(action); e.Handled = true; return true; }
            if (e.Key == Key.Enter) { ActivateBrowserKey(_browserKeyboardIndex); e.Handled = true; return true; }
        }
        return false;
    }

    private void DeactivateControllerBrowser()
    {
        HideBrowserKeyboard(); _browserToolbarMode = false; _browserAddressOwnsTyping = false; _browserTriggerLeft = _browserTriggerRight = false; ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed;
        if (_activeBrowserTab?.IsInitialized == true) _activeBrowserTab.View.CoreWebView2.IsMuted = true;
        SaveBrowserSession();
    }

    private void DisposeControllerBrowser()
    {
        ++_browserInitializationGeneration;
        _browserSessionSaveTimer?.Stop();
        ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed;
        SetBrowserReadyState(false);
        foreach (var tab in _browserTabs) DisposeBrowserTab(tab);
        _browserTabs.Clear(); _browserPages.Children.Clear(); _browserTabStrip.Children.Clear();
        _activeBrowserTab = null; _browserEnvironment = null;
    }

    private void DisposeBrowserTab(BrowserTab tab)
    {
        if (tab.IsDisposed) return;
        tab.IsDisposed = true; tab.IsInitialized = false; tab.SendMouse = null;
        tab.Lifetime.Cancel();
        tab.Lifetime.Dispose();
        try { tab.View.Dispose(); }
        catch (Exception error) { LogBrowserFailure("Dispose", error); }
    }

    private void BrowserRuntimeFailed(Exception error)
    {
        LogBrowserFailure("Runtime", error);
        if (_closed) return;
        ++_browserInitializationGeneration;
        _browserReady = false; _browserMouseDown = false; _browserStartupFailed = true;
        _browserAddress.IsEnabled = false;
        foreach (var control in _browserControls.Children.OfType<Button>()) control.IsEnabled = false;
        foreach (var tab in _browserTabs) tab.Selector.IsEnabled = false;
        foreach (var tab in _browserTabs) { tab.IsInitialized = false; tab.SendMouse = null; }
        _browserNewTabButton.IsEnabled = false;
        _browserStatusText.Text = LocalizationService.Translate("El navegador dejó de responder. Pulsa Reintentar para recuperarlo.");
        UpdateBrowserStatus(); FocusBrowserRetry();
    }

    private static void LogBrowserFailure(string operation, Exception? error)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "Logs");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "controller-browser.log");
            if (File.Exists(path) && new FileInfo(path).Length > 1024 * 1024) File.Move(path, path + ".previous", true);
            File.AppendAllText(path, $"{DateTime.UtcNow:O} {operation} {error?.GetType().Name} HResult={error?.HResult}\n{error?.StackTrace}\n");
        }
        catch (Exception) { }
    }

}
