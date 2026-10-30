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
    private readonly StackPanel _browserControls = new() { Orientation = Orientation.Horizontal };
    private readonly TextBox _browserAddress = new() { FontSize = 20, MinHeight = 50, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _browserAddressPlaceholder = new() { Text = "Dirección web o búsqueda en Google", FontSize = 17, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Opacity = .75 };
    private readonly Border _browserKeyboard = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(12), Padding = new Thickness(18), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(10) };
    private readonly Border _browserStatusCard = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(28), CornerRadius = new CornerRadius(10), MaxWidth = 620 };
    private readonly TextBlock _browserStatusText = new() { FontSize = 22, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 18) };
    private readonly Canvas _browserPointerLayer = new() { IsHitTestVisible = false, ClipToBounds = true, Visibility = Visibility.Collapsed };
    private readonly System.Windows.Shapes.Path _browserPointerShape = new() { Width = 22, Height = 27, Stretch = Stretch.Fill, Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z"), StrokeThickness = 1.3 };
    private Button? _browserRetryButton;
    private readonly TextBlock _browserKeyboardLabel = new() { FontSize = 17, Margin = new Thickness(4, 0, 0, 8) };
    private readonly List<BrowserTab> _browserTabs = [];
    private readonly List<Button> _browserKeys = [];
    private CoreWebView2Environment? _browserEnvironment;
    private Task? _browserInitialization;
    private int _browserInitializationGeneration;
    private string _browserInitializationStage = "preparar perfil y sesión";
    private string _browserProfilePath = "";
    private string _browserSessionPath = "";
    private BrowserTab? _activeBrowserTab;
    private bool _browserSessionLoaded, _browserReady, _browserToolbarMode, _browserAddressOwnsTyping, _browserShift, _browserTriggerLeft, _browserTriggerRight, _browserStartupFailed;
    private bool _browserMouseDown;
    private float _browserScrollX, _browserScrollY;
    private int _browserKeyboardIndex;
    private DateTime _browserLastSampleUtc;
    private Point? _browserPointer;

    private sealed class BrowserTab
    {
        public required Guid Id { get; init; }
        public required string Url { get; set; }
        public required Grid Page { get; init; }
        public required WebView2CompositionControl View { get; init; }
        public required Button Selector { get; set; }
        public string Title { get; set; } = "Nueva pestaña";
        public bool IsInitialized { get; set; }
        public bool IsInitializing { get; set; }
        public bool IsLoading { get; set; }
        public bool HasLoadError { get; set; }
    }

    private sealed record BrowserSession(int Version, List<string> Urls, int ActiveIndex);
    private sealed record BrowserKey(string Label, string Text = "", string Action = "Text");

    private void InitializeControllerBrowserSurface()
    {
        _browserRoot.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _browserRoot.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var tabsScroll = new ScrollViewer { Content = _browserTabStrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, MinHeight = 48 };
        Grid.SetRow(tabsScroll, 0); _browserRoot.Children.Add(tabsScroll);

        var toolbar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 4, 0, 8) };
        _browserControls.Children.Add(BrowserToolbarButton("←", "Atrás", () => BrowserBack()));
        _browserControls.Children.Add(BrowserToolbarButton("→", "Adelante", () => BrowserForward()));
        _browserControls.Children.Add(BrowserToolbarButton("↻", "Recargar", () => BrowserReload()));
        _browserControls.Children.Add(BrowserToolbarButton("＋", "Nueva pestaña", () => _ = CreateBrowserTabAsync(null, true)));
        DockPanel.SetDock(_browserControls, Dock.Left); toolbar.Children.Add(_browserControls);
        _browserAddress.SetResourceReference(BackgroundProperty, "RaisedBrush"); _browserAddress.SetResourceReference(ForegroundProperty, "TextBrush");
        AutomationProperties.SetName(_browserAddress, "Dirección o búsqueda web");
        _browserAddress.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NavigateBrowserAddress(); e.Handled = true; } };
        _browserAddress.TextChanged += (_, _) => UpdateBrowserAddressPlaceholder();
        _browserAddress.GotKeyboardFocus += (_, _) =>
        {
            _browserToolbarMode = true; _browserAddressOwnsTyping = true;
            UpdateBrowserAddressPlaceholder();
            if (_screen == "Navegador" && _browserKeyboard.Visibility != Visibility.Visible) ShowBrowserKeyboard(true);
        };
        _browserAddress.LostKeyboardFocus += (_, _) => { _browserAddressOwnsTyping = false; UpdateBrowserAddressPlaceholder(); };
        _browserAddressPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var addressHost = new Grid(); addressHost.Children.Add(_browserAddress); addressHost.Children.Add(_browserAddressPlaceholder);
        toolbar.Children.Add(addressHost); Grid.SetRow(toolbar, 1); _browserRoot.Children.Add(toolbar);
        _browserPages.ClipToBounds = true;
        Grid.SetRow(_browserPages, 2); _browserRoot.Children.Add(_browserPages);
        _browserPointerShape.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        _browserPointerShape.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        _browserPointerLayer.Children.Add(_browserPointerShape);
        Grid.SetRow(_browserPointerLayer, 2); Grid.SetZIndex(_browserPointerLayer, 4); _browserRoot.Children.Add(_browserPointerLayer);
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

    private Button BrowserToolbarButton(string label, string accessibleName, Action action)
    {
        var button = Button(label, action); button.MinWidth = 56; button.Margin = new Thickness(0, 0, 6, 0); button.Focusable = true;
        AutomationProperties.SetName(button, accessibleName); return button;
    }

    private async void ActivateControllerBrowser()
    {
        if (_closed || _screen != "Navegador") return;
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
        _browserStatusText.Text = "Iniciando el navegador…";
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
        var generation = ++_browserInitializationGeneration;
        _browserInitialization = null;
        _browserStatusCard.Visibility = Visibility.Collapsed; _browserStartupFailed = false; SetBrowserReadyState(false);
        try
        {
            foreach (var tab in _browserTabs.ToArray()) { tab.View.Dispose(); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); }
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
        SetBrowserReadyState(false);
        _browserStartupFailed = true;
        _browserStatusText.Text = message;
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
                await CreateBrowserTabAsync(uri, false);
                if (generation != _browserInitializationGeneration || _closed) return;
            }
            if (_browserTabs.Count > 0) SelectBrowserTab(_browserTabs[Math.Clamp(session.ActiveIndex, 0, _browserTabs.Count - 1)]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException) { }
        finally
        {
            if (protectedBytes.Length > 0) CryptographicOperations.ZeroMemory(protectedBytes);
            if (clearBytes.Length > 0) CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    private void SaveBrowserSession()
    {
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
        if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) return;
        if (_browserTabs.Count >= BrowserTabLimit) { _notice.Text = $"El navegador admite hasta {BrowserTabLimit} pestañas."; return; }
        var id = Guid.NewGuid();
        var page = new Grid { Visibility = Visibility.Collapsed, ClipToBounds = true };
        var view = new WebView2CompositionControl { Focusable = true };
        page.Children.Add(view); _browserPages.Children.Add(page);
        var tab = new BrowserTab { Id = id, Url = address?.AbsoluteUri ?? "", Page = page, View = view, Selector = null! };
        var selector = new Button { Content = "Nueva pestaña", MinHeight = 42, MinWidth = 150, Margin = new Thickness(0, 0, 5, 0), Padding = new Thickness(10, 3, 10, 3), Focusable = true, IsEnabled = _browserReady, Tag = id };
        selector.SetResourceReference(StyleProperty, "NavigationButton"); selector.Click += (_, _) => SelectBrowserTab(tab);
        AutomationProperties.SetName(selector, "Pestaña nueva");
        tab.Selector = selector;
        _browserTabs.Add(tab); _browserTabStrip.Children.Add(selector);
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
            _browserTabs.Remove(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); tab.View.Dispose();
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
        if (tab.IsInitialized || tab.IsInitializing || _browserEnvironment is null) return;
        tab.IsInitializing = true;
        tab.HasLoadError = false;
        UpdateBrowserStatus();
        try
        {
        await tab.View.EnsureCoreWebView2Async(_browserEnvironment);
        if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) { tab.View.Dispose(); return; }
        var core = tab.View.CoreWebView2;
        core.Settings.AreDevToolsEnabled = false; core.Settings.AreDefaultContextMenusEnabled = false; core.Settings.IsWebMessageEnabled = true;
        core.PermissionRequested += (_, args) => { args.State = CoreWebView2PermissionState.Deny; _notice.Text = "El navegador ha bloqueado un permiso de la página."; };
        core.DownloadStarting += (_, args) => { args.Cancel = true; _notice.Text = "Las descargas no están disponibles en el navegador del modo mando."; };
        core.NavigationStarting += (sender, args) =>
        {
            if (!TryNormalizeBrowserUri(args.Uri, out _)) { args.Cancel = true; _notice.Text = "Solo se permiten páginas web HTTP y HTTPS."; }
            else { tab.HasLoadError = false; tab.IsLoading = true; UpdateBrowserStatus(); }
        };
        core.SourceChanged += (_, _) =>
        {
            if (_activeBrowserTab == tab) _browserAddress.Text = core.Source;
            if (TryNormalizeBrowserUri(core.Source, out var uri)) tab.Url = uri.AbsoluteUri;
            SaveBrowserSession();
        };
        core.DocumentTitleChanged += (_, _) => { tab.Title = string.IsNullOrWhiteSpace(core.DocumentTitle) ? "Nueva pestaña" : core.DocumentTitle; UpdateBrowserTabLabel(tab); };
        core.NavigationCompleted += (_, args) =>
        {
            tab.IsLoading = false; tab.HasLoadError = !args.IsSuccess;
            if (_activeBrowserTab == tab) _browserAddress.Text = core.Source;
            UpdateBrowserStatus();
            if (tab.HasLoadError && _activeBrowserTab == tab) FocusBrowserRetry();
            SaveBrowserSession();
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (TryNormalizeBrowserUri(args.Uri, out var uri)) _ = CreateBrowserTabAsync(uri, true);
            else _notice.Text = "Se bloqueó la ventana emergente porque no era una dirección web.";
        };
        core.WebMessageReceived += (_, args) => HandleBrowserWebMessage(tab, args);
        core.FrameCreated += (_, args) => args.Frame.WebMessageReceived += (_, message) => HandleBrowserFrameMessage(tab, message);
        await core.AddScriptToExecuteOnDocumentCreatedAsync("(() => { let wasEditable = false; const probe = () => { const e = document.activeElement; const tag = (e?.tagName || '').toLowerCase(); const editable = !!e && !e.disabled && !e.readOnly && (tag === 'textarea' || tag === 'input' && /^(text|search|email|password|tel|url|number)$/i.test(e.type || 'text') || e.isContentEditable); if (editable !== wasEditable) { wasEditable = editable; try { chrome.webview.postMessage(JSON.stringify({ type: 'editable', value: editable })); } catch {} } }; document.addEventListener('focusin', probe, true); document.addEventListener('focusout', () => setTimeout(probe, 0), true); })();");
        if (generation != 0 && (generation != _browserInitializationGeneration || _closed)) { tab.View.Dispose(); return; }
        tab.IsInitialized = true;
        if (tab.Url.Length > 0 && TryNormalizeBrowserUri(tab.Url, out var uriToRestore)) core.Navigate(uriToRestore.AbsoluteUri);
        else { tab.IsLoading = false; UpdateBrowserStatus(); }
        if (_activeBrowserTab == tab) SelectBrowserTab(tab);
        }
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
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { }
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
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException) { }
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
        var title = tab.Title.Length > 18 ? tab.Title[..17] + "…" : tab.Title;
        tab.Selector.Content = (_activeBrowserTab == tab ? "● " : "") + title;
        AutomationProperties.SetName(tab.Selector, $"Pestaña: {tab.Title}");
    }

    private void CloseActiveBrowserTab()
    {
        if (_activeBrowserTab is not { } tab) return;
        var index = _browserTabs.IndexOf(tab);
        _browserTabs.Remove(tab); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector);
        tab.View.Dispose();
        if (_browserTabs.Count == 0) { _activeBrowserTab = null; _ = CreateBrowserTabAsync(null, true); }
        else SelectBrowserTab(_browserTabs[Math.Min(index, _browserTabs.Count - 1)]);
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
        var tab = _activeBrowserTab;
        if (tab is null) { await CreateBrowserTabAsync(uri, true); return; }
        tab.Url = uri.AbsoluteUri;
        if (!tab.IsInitialized) await InitializeBrowserTabAsync(tab);
        else tab.View.CoreWebView2.Navigate(uri.AbsoluteUri);
        _browserAddress.Text = uri.AbsoluteUri; SaveBrowserSession();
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
            _browserStatusText.Text = "Iniciando el navegador…";
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        if (_activeBrowserTab?.HasLoadError == true)
        {
            _browserStatusText.Text = "No se pudo cargar esta página. Comprueba tu conexión y vuelve a intentarlo.";
            _browserRetryButton.Visibility = Visibility.Visible;
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        if (_activeBrowserTab is { IsLoading: true })
        {
            _browserStatusText.Text = "Cargando página…";
            _browserStatusCard.Visibility = Visibility.Visible;
            return;
        }
        var isEmptyTab = _activeBrowserTab is null or { Url.Length: 0, IsLoading: false };
        _browserStatusCard.Visibility = isEmptyTab ? Visibility.Visible : Visibility.Collapsed;
        if (isEmptyTab) _browserStatusText.Text = "Nueva pestaña. Pulsa el botón de búsqueda para escribir una dirección o buscar en Google.";
    }

    private void SetBrowserReadyState(bool ready)
    {
        _browserReady = ready; _browserAddress.IsEnabled = ready;
        if (!ready) { ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed; }
        foreach (var button in _browserControls.Children.OfType<Button>()) button.IsEnabled = ready;
        foreach (var tab in _browserTabs)
        {
            tab.Selector.IsEnabled = ready;
            if (tab.IsInitialized) tab.View.CoreWebView2.IsMuted = !ready || _screen != "Navegador" || tab != _activeBrowserTab;
        }
    }

    private void EnsureBrowserPointerAtCenter()
    {
        if (_browserPointer is null && _browserViewportSize() is { X: > 0, Y: > 0 } size) _browserPointer = new Point(size.X / 2, size.Y / 2);
        if (_browserPointer is { } point) MoveBrowserPointer(point);
    }

    private Point _browserViewportSize() => new(_browserPages.ActualWidth, _browserPages.ActualHeight);

    private void MoveBrowserPointer(Point point)
    {
        if (_activeBrowserTab is null || _browserPages.ActualWidth <= 0 || _browserPages.ActualHeight <= 0) return;
        var x = Math.Clamp(point.X, 0, _browserPages.ActualWidth); var y = Math.Clamp(point.Y, 0, _browserPages.ActualHeight);
        _browserPointer = new Point(x, y);
        Canvas.SetLeft(_browserPointerShape, x);
        Canvas.SetTop(_browserPointerShape, y);
        if (_activeBrowserTab.IsInitialized && _browserReady && !_browserToolbarMode && _browserKeyboard.Visibility != Visibility.Visible)
        {
            _browserPointerLayer.Visibility = Visibility.Visible;
            var keys = _browserMouseDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None;
            SendBrowserMouseInput(_activeBrowserTab.View, CoreWebView2MouseEventKind.Move, keys, 0, BrowserPointerPixel(_activeBrowserTab.View, _browserPointer.Value));
        }
    }

    private System.Drawing.Point BrowserPointerPixel(WebView2CompositionControl view, Point point)
    {
        var viewPoint = _browserPages.TranslatePoint(point, view);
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

    private static void SendBrowserMouseInput(WebView2CompositionControl view, CoreWebView2MouseEventKind kind,
        CoreWebView2MouseEventVirtualKeys keys, uint data, System.Drawing.Point point)
    {
        if (BrowserMouseInputMethod is null)
            throw new NotSupportedException("La versión de WebView2 no permite enviar entrada al puntero virtual.");
        BrowserMouseInputMethod.Invoke(view, [kind, keys, data, point]);
    }

    private void ControllerBrowserSampled(ControllerSample sample)
    {
        var now = DateTime.UtcNow; var elapsed = _browserLastSampleUtc == default ? .032 : Math.Clamp((now - _browserLastSampleUtc).TotalSeconds, .001, .08);
        _browserLastSampleUtc = now;
        if (_screen != "Navegador" || !_browserReady || !IsActive || !IsVisible || _modal is not null) { _browserTriggerLeft = _browserTriggerRight = false; ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed; return; }
        if (sample.LeftTrigger > 16_000 && !_browserTriggerLeft) SwitchBrowserTab(-1);
        if (sample.RightTrigger > 16_000 && !_browserTriggerRight) SwitchBrowserTab(1);
        _browserTriggerLeft = sample.LeftTrigger > 16_000; _browserTriggerRight = sample.RightTrigger > 16_000;
        if (_browserToolbarMode || _browserKeyboard.Visibility == Visibility.Visible || _browserStatusCard.Visibility == Visibility.Visible)
        { ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed; return; }
        EnsureBrowserPointerAtCenter();
        var position = _browserPointer ?? new Point(_browserPages.ActualWidth / 2, _browserPages.ActualHeight / 2);
        var x = BrowserAxis(sample.LeftX); var y = BrowserAxis(sample.LeftY);
        if (x != 0 || y != 0) MoveBrowserPointer(new Point(position.X + x * 1050 * elapsed, position.Y + y * 1050 * elapsed));
        var scrollX = BrowserAxis(sample.RightX) * 2400 * (float)elapsed + _browserScrollX;
        var scrollY = BrowserAxis(sample.RightY) * 2400 * (float)elapsed + _browserScrollY;
        var wheelX = (int)(scrollX / 120) * 120; var wheelY = (int)(scrollY / 120) * 120;
        _browserScrollX = scrollX - wheelX; _browserScrollY = scrollY - wheelY;
        if (wheelX != 0) SendBrowserWheel(CoreWebView2MouseEventKind.HorizontalWheel, wheelX);
        if (wheelY != 0) SendBrowserWheel(CoreWebView2MouseEventKind.Wheel, wheelY);
        var confirm = _swap ? ControllerAction.Back : ControllerAction.Confirm;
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
            if (_activeBrowserTab?.IsInitialized == true && _browserPointer is { } point)
                SendBrowserMouseInput(_activeBrowserTab.View, CoreWebView2MouseEventKind.LeftButtonUp, CoreWebView2MouseEventVirtualKeys.None, 0, BrowserPointerPixel(_activeBrowserTab.View, point));
            _browserMouseDown = false;
        }
    }

    private void SwitchBrowserTab(int delta)
    {
        if (_activeBrowserTab is null || _browserTabs.Count < 2) return;
        var index = _browserTabs.IndexOf(_activeBrowserTab); SelectBrowserTab(_browserTabs[(index + delta + _browserTabs.Count) % _browserTabs.Count]);
    }

    private void HandleControllerBrowserAction(ControllerAction action)
    {
        if (action is ControllerAction.Previous or ControllerAction.Next)
        {
            var screens = new[] { "Inicio", "Biblioteca", "Logros", "Ofertas", "Navegador", "Perfil", "Ajustes" };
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
            if (action == ControllerAction.Search) { _browserShift = !_browserShift; RenderBrowserKeyboard(); return; }
            if (action == ControllerAction.Confirm) { ActivateBrowserKey(_browserKeyboardIndex); return; }
            if (action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)
            {
                var delta = action switch { ControllerAction.Left => -1, ControllerAction.Right => 1, ControllerAction.Up => -10, _ => 10 };
                _browserKeyboardIndex = Math.Clamp(_browserKeyboardIndex + delta, 0, _browserKeys.Count - 1); UpdateBrowserKeyboardSelection(); return;
            }
            if (action == ControllerAction.Menu) BrowserMenu();
            return;
        }
        if (action == ControllerAction.Back) { BrowserBack(); return; }
        if (action == ControllerAction.Confirm && _activeBrowserTab?.HasLoadError == true && _browserRetryButton is { IsEnabled: true })
        { _browserRetryButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return; }
        if (action == ControllerAction.Context) { _browserToolbarMode = !_browserToolbarMode; if (_browserToolbarMode) FocusBrowserToolbar(); else _activeBrowserTab?.View.Focus(); return; }
        if (action == ControllerAction.Search) { _browserToolbarMode = true; FocusBrowserAddress(); ShowBrowserKeyboard(true); return; }
        if (action == ControllerAction.Menu) { BrowserMenu(); return; }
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
        panel.Children.Add(Text("Joystick izquierdo: puntero · joystick derecho: desplazamiento · A: clic · B: atrás · X: controles · Y: teclado · LT/RT: pestañas", 18));
        ShowModal(panel);
    }

    private async Task ClearBrowserDataAsync()
    {
        try
        {
            if (_activeBrowserTab?.IsInitialized == true) await _activeBrowserTab.View.CoreWebView2.Profile.ClearBrowsingDataAsync();
            foreach (var tab in _browserTabs.ToArray()) { tab.View.Dispose(); _browserPages.Children.Remove(tab.Page); _browserTabStrip.Children.Remove(tab.Selector); }
            _browserTabs.Clear(); _activeBrowserTab = null;
            await CreateBrowserTabAsync(null, true);
            _notice.Text = "Se borraron cookies y datos del navegador.";
        }
        catch (Exception error) { Fail(error); }
    }

    private void ShowBrowserKeyboard(bool forAddress)
    {
        _browserAddressOwnsTyping = forAddress;
        _browserKeyboardLabel.Text = forAddress ? "Escribir dirección o búsqueda" : "Escribir en la página";
        _browserStatusCard.Visibility = Visibility.Collapsed;
        _browserKeyboard.Visibility = Visibility.Visible; _browserShift = false; _browserKeyboardIndex = 0; RenderBrowserKeyboard();
    }

    private void HideBrowserKeyboard()
    {
        _browserKeyboard.Visibility = Visibility.Collapsed; UpdateBrowserStatus();
    }

    private void RenderBrowserKeyboard()
    {
        var panel = new StackPanel(); _browserKeys.Clear(); panel.Children.Add(_browserKeyboardLabel);
        var rows = _browserShift
            ? new[] { "1234567890", "QWERTYUIOP", "ASDFGHJKLÑ", "ZXCVBNM" }
            : new[] { "1234567890", "qwertyuiop", "asdfghjklñ", "zxcvbnm" };
        foreach (var row in rows)
        {
            var keys = new UniformGrid { Columns = row.Length, Margin = new Thickness(0, 2, 0, 2) };
            foreach (var character in row) AddBrowserKey(keys, new(character.ToString(), character.ToString()));
            panel.Children.Add(keys);
        }
        var symbols = new UniformGrid { Columns = 11, Margin = new Thickness(0, 2, 0, 2) };
        foreach (var (label, text) in new[] { ("@", "@"), (".", "."), ("-", "-"), ("_", "_"), ("/", "/"), (":", ":"), ("?", "?"), ("!", "!"), ("&", "&"), ("=", "="), ("+", "+") }) AddBrowserKey(symbols, new(label, text));
        panel.Children.Add(symbols);
        var actions = new UniformGrid { Columns = 6, Margin = new Thickness(0, 3, 0, 0) };
        AddBrowserKey(actions, new("Mayús", Action: "Shift")); AddBrowserKey(actions, new("Espacio", " "));
        AddBrowserKey(actions, new("⌫", Action: "Backspace")); AddBrowserKey(actions, new("Tab", Action: "Tab"));
        AddBrowserKey(actions, new("Enter", Action: "Enter")); AddBrowserKey(actions, new("Cerrar", Action: "Close"));
        panel.Children.Add(actions); _browserKeyboard.Child = panel; UpdateBrowserKeyboardSelection();
    }

    private void AddBrowserKey(Panel parent, BrowserKey key)
    {
        var button = Button(key.Label, () => { });
        button.Focusable = false; button.MinHeight = 42; button.MinWidth = 42; button.FontSize = 18; button.Margin = new Thickness(2); button.Padding = new Thickness(4);
        button.Tag = key;
        button.Click += (_, _) => ActivateBrowserKey(_browserKeys.IndexOf(button));
        parent.Children.Add(button); _browserKeys.Add(button);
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

    private static void SendBrowserText(string value)
    {
        foreach (var character in value) SendUnicode(character);
    }

    private static void SendBrowserKey(ushort key, bool shift = false)
    {
        if (shift) SendVirtual(0x10, false);
        SendVirtual(key, false); SendVirtual(key, true);
        if (shift) SendVirtual(0x10, true);
    }

    private static void SendUnicode(char character)
    {
        var down = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { Scan = character, Flags = 0x0004 } } };
        var up = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { Scan = character, Flags = 0x0004 | 0x0002 } } };
        SendInput(1, [down], Marshal.SizeOf<NativeInput>()); SendInput(1, [up], Marshal.SizeOf<NativeInput>());
    }

    private static void SendVirtual(ushort key, bool up)
    {
        var input = new NativeInput { Type = 1, Union = new NativeInputUnion { Keyboard = new NativeKeyboardInput { VirtualKey = key, Flags = up ? 0x0002u : 0u } } };
        SendInput(1, [input], Marshal.SizeOf<NativeInput>());
    }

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
            if (e.Key == Key.Escape) { HideBrowserKeyboard(); e.Handled = true; return true; }
            var delta = e.Key switch { Key.Left => -1, Key.Right => 1, Key.Up => -10, Key.Down => 10, _ => 0 };
            if (delta != 0) { _browserKeyboardIndex = Math.Clamp(_browserKeyboardIndex + delta, 0, _browserKeys.Count - 1); UpdateBrowserKeyboardSelection(); e.Handled = true; return true; }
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
        ReleaseBrowserMouse(); _browserPointerLayer.Visibility = Visibility.Collapsed;
        SetBrowserReadyState(false);
        foreach (var tab in _browserTabs) tab.View.Dispose();
        _browserTabs.Clear(); _browserPages.Children.Clear(); _browserTabStrip.Children.Clear();
        _activeBrowserTab = null; _browserEnvironment = null;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeInput { public uint Type; public NativeInputUnion Union; }
    [StructLayout(LayoutKind.Explicit)] private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput Mouse;
        [FieldOffset(0)] public NativeKeyboardInput Keyboard;
        [FieldOffset(0)] public NativeHardwareInput Hardware;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMouseInput { public int Dx; public int Dy; public uint MouseData; public uint Flags; public uint Time; public nint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeKeyboardInput { public ushort VirtualKey; public ushort Scan; public uint Flags; public uint Time; public nint ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeHardwareInput { public uint Message; public ushort ParamL; public ushort ParamH; }
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [MarshalAs(UnmanagedType.LPArray), In] NativeInput[] inputs, int size);
}
