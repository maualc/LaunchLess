using System.Windows.Documents;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

/// <summary>The same instance moves between desktop and controller shells, preserving carts and popup state.</summary>
public sealed class StorefrontBrowserView : Grid, IDisposable
{
    private static readonly string[] DesktopStoreIds = ["Steam", "Epic", "GOG", "Ubisoft", "Xbox"];
    private static readonly string[] MoreStoreIds = ["Amazon", "BattleNet", "Rockstar", "EA", "PlayStation"];

    private readonly StorefrontSessionManager _sessions;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, StorefrontWebViewHost> _pages = [];
    private readonly StackPanel _selectors = new() { Orientation = Orientation.Horizontal };
    private readonly Dictionary<string, Button> _storeButtons = [];
    private readonly Button _moreStoresButton;
    private readonly ContextMenu _moreStoresMenu = new() { Placement = PlacementMode.Bottom };
    private readonly ConnectionLogoGeometryConverter _logoConverter = new();
    private readonly WrapPanel _controls = new();
    private readonly Dictionary<Button, FrameworkElement> _navigationButtons = [];
    private readonly Grid _viewport = new() { ClipToBounds = true };
    private readonly TextBox _address = new() { MinWidth = 200, Margin = new Thickness(8, 0, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4, 8, 8) };
    private readonly ConsoleAddressBar _addressBar;
    private readonly ConsoleVirtualKeyboard _keyboard = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(10) };
    private readonly Canvas _pointerLayer = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly System.Windows.Shapes.Path _pointerShape = new() { Width = 22, Height = 27, Stretch = Stretch.Fill, Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 2, Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z") };
    private StorefrontWebViewHost? _current;
    private string _selectedProvider = "Steam";
    private bool _presentationActive = true;
    private bool _disposed, _browserViewsReleased, _releasePending, _toolbar = true, _mouseDown, _leftTrigger, _rightTrigger;
    private bool _controller, _addressTyping;
    private long _selectionGeneration;
    private Point _pointer;
    private readonly VirtualPointer _chromePointer = new();
    private DateTime _sampleUtc;
    private double _scrollX, _scrollY;
    public event Action? FocusNavigation;
    public event Action? ControllerContentChanged;
    public bool ControllerToolbar => _toolbar;
    public bool KeyboardVisible => _keyboard.Visibility == Visibility.Visible;
    public string SelectedProvider
    {
        get
        {
            var selected = _current?.Store.Id ?? _selectedProvider;
            return _controller && !StorefrontDefinition.All.Any(store => store.Id == selected) ? "Steam" : selected;
        }
    }
    internal bool AllowInactiveWindowInput { get; set; }

    public StorefrontBrowserView(StorefrontSessionManager sessions)
    {
        _sessions = sessions;
        // Console mode turns it on: there the bar is selected first and pressed to type.
        _addressBar = new ConsoleAddressBar(_address) { Active = false };
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new()); RowDefinitions.Add(new() { Height = GridLength.Auto });
        Margin = new Thickness(16, 8, 16, 8);
        foreach (var storeDefinition in StorefrontDefinition.All.Append(StorefrontDefinition.Get("Ubisoft")))
        {
            var selector = MakeButton(storeDefinition.Name, () => Run(() => OpenAsync(storeDefinition.Id)));
            selector.Tag = storeDefinition.Id;
            selector.Width = selector.MinWidth = 42;
            selector.Padding = new Thickness(6);
            selector.Content = CreateStoreLogo(storeDefinition.Id, selector);
            _storeButtons.Add(storeDefinition.Id, selector);
        }
        _moreStoresButton = MakeButton("", () => _moreStoresMenu.IsOpen = true);
        _moreStoresButton.Width = _moreStoresButton.MinWidth = 42;
        _moreStoresButton.Padding = new Thickness(6);
        _moreStoresButton.Content = new TextBlock { Text = "\uE712", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 18 };
        _moreStoresButton.ContextMenu = _moreStoresMenu;
        _moreStoresMenu.PlacementTarget = _moreStoresButton;
        foreach (var storeId in MoreStoreIds)
        {
            var store = StorefrontDefinition.Get(storeId);
            var item = new MenuItem { Header = store.Name };
            item.SetResourceReference(StyleProperty, "CompactContextMenuItem");
            item.Icon = CreateStoreLogo(store.Id, item, size: 18);
            item.Click += (_, _) => Run(() => OpenAsync(store.Id));
            _moreStoresMenu.Items.Add(item);
        }
        RefreshStoreSelectors();
        RefreshStoreSelectorAccessibility();
        _controls.Children.Add(MakeNavigationButton("Atrás", "M19,12 H5 M12,5 L5,12 L12,19", Back));
        _controls.Children.Add(MakeNavigationButton("Adelante", "M5,12 H19 M12,5 L19,12 L12,19", () => { if (Core is { CanGoForward: true } c) c.GoForward(); }));
        _controls.Children.Add(MakeNavigationButton("Recargar / detener", "M20,7 A9,9 0 1 0 21,15 M15,7 H21 V1", () => { if (_current?.Failed == true || Core is null) Run(RecoverAsync); else if (Core is { } c) { if (_current?.Loading == true) c.Stop(); else c.Reload(); } }));
        _controls.Children.Add(MakeNavigationButton("Inicio", "M2,11 L12,2 L22,11 M5,9 V22 H10 V15 H14 V22 H19 V9", () => Run(RecoverAsync)));
        _controls.Children.Add(MakeNavigationButton("Abrir fuera", "M10,4 H4 V20 H20 V14 M14,2 H22 V10 M22,2 L11,13", OpenExternal));
        var navigation = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_controls, Dock.Left); navigation.Children.Add(_controls);
        DockPanel.SetDock(_selectors, Dock.Right); navigation.Children.Add(_selectors);
        navigation.Children.Add(_address);
        SetRow(navigation, 0); Children.Add(navigation);
        AutomationProperties.SetName(_address, LocalizationService.Translate("Dirección de la tienda"));
        _address.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NavigateAddress(); e.Handled = true; } };
        _keyboard.TrackPhysicalTyping(_address);
        _addressBar.EditingStarted += () => { if (_controller) ShowKeyboard(true); };
        _viewport.SizeChanged += (_, _) => UpdateKeyboardWidth();
        SetRow(_viewport, 1); Children.Add(_viewport);
        _pointerLayer.Children.Add(_pointerShape); SetRowSpan(_pointerLayer, 3); SetZIndex(_pointerLayer, 50); Children.Add(_pointerLayer);
        _keyboard.SetResourceReference(BackgroundProperty, "SurfaceBrush"); _keyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _keyboard.TextEntered += SendText;
        _keyboard.BackspaceRequested += () => SendKey(0x08);
        _keyboard.CursorLeftRequested += () => SendKey(0x25);
        _keyboard.CursorRightRequested += () => SendKey(0x27);
        _keyboard.ClearRequested += ClearFocusedText;
        _keyboard.SubmitRequested += SubmitKeyboardText;
        _keyboard.DismissRequested += HideKeyboard;
        _keyboard.LayoutChanged += () => ControllerContentChanged?.Invoke();
        _viewport.Children.Add(_keyboard);
        var noticeStyle = new Style(typeof(TextBlock));
        noticeStyle.Triggers.Add(new Trigger { Property = TextBlock.TextProperty, Value = "", Setters = { new Setter(VisibilityProperty, Visibility.Collapsed) } });
        _notice.Style = noticeStyle;
        SetRow(_notice, 2); Children.Add(_notice);
        IsVisibleChanged += (_, _) => { if (IsVisible) ActivatePresentation(); else Deactivate(); };
        PreviewKeyDown += OnKey;

    }

    private CoreWebView2? Core => _current?.ActiveCore;

    public void SetControllerLabels(bool playStation, bool showBadges = true, Brush? focusBrush = null)
    {
        _keyboard.PlayStation = playStation; _keyboard.ShowBadges = showBadges;
        if (focusBrush is not null) _keyboard.SetFocusBrush(focusBrush);
    }
    private Button MakeButton(string label, Action action)
    {
        var localizedLabel = LocalizationService.Translate(label);
        var button = new Button { Content = localizedLabel, Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 0, 6, 6), MinHeight = 38 };
        ConsoleComponents.StyleButton(button, _controller); AutomationProperties.SetName(button, localizedLabel);
        button.Click += (_, _) => { try { action(); } catch { _notice.Text = LocalizationService.Translate("No se pudo completar la acción. Vuelve a intentarlo."); } };
        return button;
    }

    private Button MakeNavigationButton(string label, string geometry, Action action)
    {
        var button = MakeButton(label, action);
        var localizedLabel = AutomationProperties.GetName(button);
        button.Tag = label;
        button.Width = 38;
        button.Padding = new Thickness(8);
        button.ToolTip = localizedLabel;
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry), StrokeThickness = 1.8,
            StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, IsHitTestVisible = false
        };
        path.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
            new System.Windows.Data.Binding(nameof(Button.Foreground)) { Source = button });
        var canvas = new Grid { Width = 24, Height = 24 };
        canvas.Children.Add(path);
        var icon = new Viewbox { Width = 18, Height = 18, Child = canvas, IsHitTestVisible = false };
        _navigationButtons.Add(button, icon);
        button.Content = icon;
        return button;
    }

    public void RefreshLocalization()
    {
        AutomationProperties.SetName(_address, LocalizationService.Translate("Dirección de la tienda"));
        foreach (var (button, _) in _navigationButtons)
        {
            var label = button.Tag as string;
            if (string.IsNullOrEmpty(label)) continue;
            var localizedLabel = LocalizationService.Translate(label);
            AutomationProperties.SetName(button, localizedLabel);
            button.ToolTip = _controller ? null : localizedLabel;
        }
        RefreshStoreSelectorAccessibility();

        if (_keyboard.Visibility == Visibility.Visible) _keyboard.Refresh();
        if (_current?.Loading == true) _notice.Text = LocalizationService.Translate("Cargando página…");
        else _notice.Text = "";
    }

    public void SetControllerMode(bool controller)
    {
        Deactivate();
        if (_controller != controller)
        {
            _controller = controller;
            RefreshStoreSelectors();
        }
        TextElement.SetFontSize(this, controller ? 15 : 14);
        foreach (var button in _selectors.Children.OfType<Button>().Concat(_controls.Children.OfType<Button>()))
            ConsoleComponents.StyleButton(button, controller);
        foreach (var button in _storeButtons.Values)
        {
            button.Width = button.MinWidth = controller ? 48 : 42;
            button.MinHeight = controller ? 48 : 38;
            button.Padding = new Thickness(controller ? 8 : 6);
            var logo = (Viewbox)button.Content;
            logo.Width = logo.Height = controller ? 28 : 22;
        }
        foreach (var button in _navigationButtons.Keys) ConsoleComponents.StyleButton(button, controller);
        ConsoleComponents.StyleTextBox(_address, controller);
        _addressBar.Active = controller;
        RefreshProviderSelection();
        if (controller)
        {
            _keyboard.CornerRadius = new CornerRadius(0);
            _keyboard.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDialogSurface");
        }
        else
        {
            _keyboard.ClearValue(FrameworkElement.StyleProperty);
            _keyboard.CornerRadius = new CornerRadius(10);
        }
        foreach (var (button, icon) in _navigationButtons)
        {
            button.Width = controller ? 48 : 38;
            button.MinHeight = controller ? 48 : 38;
            icon.Width = icon.Height = controller ? 20 : 18;
            button.Padding = new Thickness(controller ? 12 : 8);
            button.Content = icon;
            button.ToolTip = controller ? null : AutomationProperties.GetName(button);
        }
        _address.Padding = controller ? new Thickness(8, 3, 8, 3) : new Thickness(12, 9, 12, 9);
        _address.MinHeight = controller ? 48 : 38;
        Margin = controller ? new Thickness(0) : new Thickness(16, 8, 16, 8);
        RefreshStoreSelectorAccessibility();
        _toolbar = false; _sampleUtc = default;
        if (IsVisible) ActivatePresentation();
    }

    private void RefreshStoreSelectors()
    {
        _selectors.Children.Clear();
        var storeIds = _controller ? StorefrontDefinition.All.Select(store => store.Id) : DesktopStoreIds;
        foreach (var storeId in storeIds) _selectors.Children.Add(_storeButtons[storeId]);
        if (!_controller) _selectors.Children.Add(_moreStoresButton);
    }

    private Viewbox CreateStoreLogo(string provider, Control owner, double size = 22)
    {
        var logoAsset = ConnectionProviderRegistry.All
            .FirstOrDefault(definition => definition.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))?.LogoAsset
            ?? provider.ToLowerInvariant();
        FrameworkElement mark;
        if (logoAsset.Equals("amazon", StringComparison.OrdinalIgnoreCase))
        {
            // Code-created images have no XAML base URI; resolve the embedded resource explicitly.
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri("pack://application:,,,/LaunchLess;component/Assets/Connections/amazon-games.png", UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            var mask = new ImageBrush(image) { Stretch = Stretch.Uniform };
            var amazonMark = new Border { Width = 24, Height = 24, OpacityMask = mask, IsHitTestVisible = false };
            amazonMark.SetBinding(Border.BackgroundProperty,
                new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = owner });
            mark = amazonMark;
        }
        else
        {
            var geometry = _logoConverter.Convert(logoAsset, typeof(Geometry), null!, System.Globalization.CultureInfo.InvariantCulture) as Geometry;
            var vectorMark = new System.Windows.Shapes.Path
            {
                Data = geometry ?? Geometry.Empty,
                Width = 24,
                Height = 24,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false
            };
            vectorMark.SetBinding(System.Windows.Shapes.Shape.FillProperty,
                new System.Windows.Data.Binding(nameof(Control.Foreground)) { Source = owner });
            mark = vectorMark;
        }

        return new Viewbox { Width = size, Height = size, Stretch = Stretch.Uniform, Child = mark, IsHitTestVisible = false };
    }

    private void RefreshStoreSelectorAccessibility()
    {
        foreach (var (provider, button) in _storeButtons)
        {
            var name = LocalizationService.Translate(StorefrontDefinition.Get(provider).Name);
            AutomationProperties.SetName(button, name);
            button.ToolTip = _controller ? null : name;
        }
        var moreStoresLabel = LocalizationService.TranslateKey("StorefrontMoreStores");
        AutomationProperties.SetName(_moreStoresButton, moreStoresLabel);
        AutomationProperties.SetName(_moreStoresMenu, moreStoresLabel);
        _moreStoresButton.ToolTip = moreStoresLabel;
    }

    public async Task OpenAsync(string provider, Uri? destination = null, bool signIn = false)
    {
        try { await OpenCoreAsync(provider, destination, signIn); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (!_disposed && (_current is null || _current.Store.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))) _notice.Text = StorefrontDiagnostics.Report(provider, "open", error); }
    }

    private async Task OpenCoreAsync(string provider, Uri? destination, bool signIn)
    {
        if (_disposed) return;
        var definition = StorefrontDefinition.Get(provider);
        provider = definition.Id;
        _selectedProvider = provider;
        _browserViewsReleased = false;
        _releasePending = false;
        if (destination is not null && !definition.Owns(destination)) throw new ArgumentException("La dirección no pertenece a esta tienda.");
        var generation = ++_selectionGeneration;
        var session = await _sessions.GetAsync(provider, _lifetime.Token);
        if (_disposed || generation != _selectionGeneration) return;
        if (!_pages.TryGetValue(provider, out var page))
        {
            page = CreateHost(provider, session.ProfileId);
            _pages[provider] = page;
        }
        var host = page;
        if (host.IsDisposed || host.Failed) host = ReplaceHost(host);
        Select(host);
        _notice.Text = LocalizationService.Format("Abriendo {0}…", host.Store.Name);
        await host.InitializeAsync(destination ?? (signIn ? host.Store.Login : host.Store.Home), _lifetime.Token);
        // A different selection/recovery can finish while WebView2 is starting.
        if (_disposed || host.IsDisposed || generation != _selectionGeneration || _current != host) return;
        if (!host.IsBrowserInitialized) host = await ReopenHostAsync(host);
        if (_disposed || host.IsDisposed || generation != _selectionGeneration || _current != host) return;
        var core = host.RequireCore();
        if (destination is not null && core.Source != destination.AbsoluteUri) core.Navigate(destination.AbsoluteUri);
        else if (signIn && core.Source != host.Store.Login.AbsoluteUri) core.Navigate(host.Store.Login.AbsoluteUri);
        else if (!host.HasPopup && !host.Loading
            && (!Uri.TryCreate(core.Source, UriKind.Absolute, out var currentUri) || !StorefrontDefinition.IsWebUri(currentUri)))
            core.Navigate(host.Store.Home.AbsoluteUri);
        UpdateAddress();
    }

    private StorefrontWebViewHost ReplaceHost(StorefrontWebViewHost host)
    {
        var replacement = CreateHost(host.Store.Id, host.ProfileId);
        _pages[host.Store.Id] = replacement;
        if (_current == host) { ReleaseMouse(); _current = null; }
        RemoveHost(host);
        return replacement;
    }

    private async Task<StorefrontWebViewHost> ReopenHostAsync(StorefrontWebViewHost host)
    {
        var replacement = ReplaceHost(host);
        Select(replacement);
        await replacement.InitializeAsync(replacement.Store.Home, _lifetime.Token);
        return replacement;
    }

    private StorefrontWebViewHost CreateHost(string provider, string profile)
    {
        var host = new StorefrontWebViewHost(_sessions, provider, profile) { Visibility = Visibility.Collapsed };
        _viewport.Children.Insert(0, host);
        host.Changed += () =>
        {
            if (_current == host) UpdateAddress();
            if (_releasePending && !_pages.Values.Any(page => page.HasVisiblePopup)) ReleaseBrowserViewsCore();
        };
        host.Notice += text => { if (_current == host) _notice.Text = LocalizationService.Translate(text); };
        host.TextFieldFocusChanged += textFieldFocused =>
        {
            if (_controller && _current == host && !_toolbar && textFieldFocused) ShowKeyboard(false);
        };
        host.TextFieldTyping += () =>
        {
            if (_current == host && KeyboardVisible && !_addressTyping) _keyboard.UsePhysicalTyping();
        };
        return host;
    }

    private void Select(StorefrontWebViewHost host)
    {
        ReleaseMouse(); HideKeyboard();
        foreach (var page in _pages.Values)
        {
            var selected = page == host && _presentationActive;
            page.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            page.SetPresentationActive(selected);
            if (page.Core is { } core) core.IsMuted = !selected;
            if (!selected) _ = page.SuspendHiddenViewsAsync();
        }
        _current = host; host.Visibility = _presentationActive ? Visibility.Visible : Visibility.Collapsed;
        RefreshProviderSelection();
        _toolbar = false; _pointer = new(Math.Max(0, ActualWidth / 2), Math.Max(0, ActualHeight / 2));
        UpdateAddress(); _notice.Text = "";
    }

    private void RefreshProviderSelection()
    {
        foreach (var button in _selectors.Children.OfType<Button>())
        {
            var selected = Equals(button.Tag, SelectedProvider);
            if (_controller)
            {
                button.Background = Brushes.Transparent;
                button.BorderThickness = new Thickness(0);
                button.BorderBrush = Brushes.Transparent;
                button.SetResourceReference(Control.ForegroundProperty, selected ? "AccentBrush" : "TextBrush");
            }
            else
            {
                button.ClearValue(BackgroundProperty);
                button.ClearValue(Border.BorderBrushProperty);
                button.ClearValue(Border.BorderThicknessProperty);
                button.ClearValue(Control.ForegroundProperty);
            }
        }
    }

    private void UpdateAddress()
    {
        if (!_address.IsKeyboardFocused && _current is { } host)
            _address.Text = Core is { } core && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) && StorefrontDefinition.IsWebUri(uri)
                ? core.Source : host.Store.Home.AbsoluteUri;
        else if (!_address.IsKeyboardFocused) _address.Text = "";
        if (_current?.Loading == true) _notice.Text = LocalizationService.Translate("Cargando página…");
        else if (_notice.Text == LocalizationService.Translate("Cargando página…")
            || _current is { } current && _notice.Text == LocalizationService.Format("Abriendo {0}…", current.Store.Name)) _notice.Text = "";
    }

    private async Task RecoverAsync()
    {
        if (_disposed) return;
        if (_current is not { } host) { await OpenAsync(SelectedProvider); return; }
        // Invalidate older open requests before replacing their control.
        ++_selectionGeneration;
        if (host.IsBrowserInitialized)
        {
            while (host.HasPopup) host.ClosePopup();
            host.RequireCore().Navigate(host.Store.Home.AbsoluteUri);
            return;
        }
        await ReopenHostAsync(host);
    }

    private void NavigateAddress()
    {
        if (!Uri.TryCreate(_address.Text.Contains("://", StringComparison.Ordinal) ? _address.Text.Trim() : "https://" + _address.Text.Trim(), UriKind.Absolute, out var uri)
            || !StorefrontDefinition.IsWebUri(uri)) { _notice.Text = LocalizationService.Translate("Escribe una dirección HTTPS válida."); return; }
        Core?.Navigate(uri.AbsoluteUri); HideKeyboard();
    }
    private void OpenExternal()
    {
        if (Core is { } core && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) && StorefrontDefinition.IsWebUri(uri))
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
    private void Back()
    {
        if (KeyboardVisible) { HideKeyboard(); return; }
        if (_current?.HasPopup == true) { ReleaseMouse(); _current.ClosePopup(); return; }
        if (Core is { CanGoBack: true } core) { core.GoBack(); return; }
        _toolbar = true; _selectors.Children.OfType<Button>().FirstOrDefault(b => Equals(b.Tag, _current?.Store.Id))?.Focus();
    }
    private void Run(Func<Task> action) => _ = RunAsync(action);
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (!_disposed) _notice.Text = StorefrontDiagnostics.Report(_current?.Store.Id ?? SelectedProvider, "operation", error); }
    }
    private void RemoveHost(StorefrontWebViewHost host) { if (_current == host) ReleaseMouse(); _viewport.Children.Remove(host); host.Dispose(); }

    public void Deactivate(bool preserveOpenPopups = false)
    {
        _presentationActive = false;
        _moreStoresMenu.IsOpen = false;
        ReleaseMouse(); HideKeyboard(); _pointerLayer.Visibility = Visibility.Collapsed; _sampleUtc = default;
        foreach (var host in _pages.Values)
        {
            host.Visibility = Visibility.Collapsed;
            host.SetPresentationActive(false, preserveOpenPopups);
            if (host.Core is { } core) core.IsMuted = true;
            _ = host.SuspendHiddenViewsAsync();
        }
    }
    public void ActivatePresentation()
    {
        if (_disposed) return;
        _releasePending = false;
        if (_current is not null) _browserViewsReleased = false;
        _presentationActive = true;
        foreach (var host in _pages.Values)
        {
            var selected = host == _current;
            host.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            host.SetPresentationActive(selected);
            if (host.Core is { } core) core.IsMuted = !selected;
            if (!selected) _ = host.SuspendHiddenViewsAsync();
        }
        _toolbar = false;
    }

    /// <summary>Releases hidden storefront browser controls while keeping the selected provider and its profile.</summary>
    public void ReleaseBrowserViews()
    {
        if (_disposed) return;
        ++_selectionGeneration; // Ignore opens that finish after leaving the storefront screen.
        var hasVisiblePopup = _pages.Values.Any(page => page.HasVisiblePopup);
        _browserViewsReleased = true;
        Deactivate(preserveOpenPopups: hasVisiblePopup);
        if (hasVisiblePopup)
        {
            // Keep an active sign-in or checkout popup alive until it closes.
            _releasePending = true;
            return;
        }
        ReleaseBrowserViewsCore();
    }

    private void ReleaseBrowserViewsCore()
    {
        if (_disposed) return;
        _releasePending = false;
        if (_pages.Count == 0)
        {
            _current = null;
            _notice.Text = "";
            _address.Text = "";
            RefreshProviderSelection();
            return;
        }
        foreach (var host in _pages.Values.ToArray())
        {
            host.Visibility = Visibility.Collapsed;
            host.SetPresentationActive(false);
            RemoveHost(host);
        }
        _pages.Clear();
        _current = null;
        _notice.Text = "";
        RefreshProviderSelection();
        _address.Text = "";
    }

    public async Task EnsureInitialPageAsync()
    {
        // Wait for tab selection/layout and let an explicit store/product request take priority.
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!_disposed && IsVisible && (_selectionGeneration == 0 || _browserViewsReleased)) await OpenAsync(SelectedProvider);
    }

    public void HandleAction(ControllerAction action, bool leftTriggerHeld = false, bool searchButtonHeld = false)
    {
        if (!_controller || _disposed) return;
        if (KeyboardVisible)
        {
            _keyboard.HandleAction(action, leftTriggerHeld, searchButtonHeld);
            return;
        }
        if (action == ControllerAction.Back) { Back(); return; }
        if (action == ControllerAction.Context) { _toolbar = !_toolbar; ReleaseMouse(); if (_toolbar) _selectors.Children.OfType<Button>().First().Focus(); else _current?.ActiveView.Focus(); return; }
        if (action == ControllerAction.Search) { ShowKeyboard(false); return; }
        if (action == ControllerAction.Menu) { _toolbar = true; _selectors.Children.OfType<Button>().First().Focus(); return; }
        if (!_toolbar) return; // Directional samples are consumed by the virtual pointer.
        if (action == ControllerAction.Up && Keyboard.FocusedElement is Button selected && _selectors.Children.Contains(selected)) { FocusNavigation?.Invoke(); return; }
        if (action == ControllerAction.Confirm && Keyboard.FocusedElement is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        else if (action == ControllerAction.Confirm && ReferenceEquals(Keyboard.FocusedElement, _address)) _addressBar.BeginEditing();
        else if (action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)
            (Keyboard.FocusedElement as FrameworkElement)?.MoveFocus(new TraversalRequest(action switch { ControllerAction.Left => FocusNavigationDirection.Left, ControllerAction.Right => FocusNavigationDirection.Right, ControllerAction.Up => FocusNavigationDirection.Up, _ => FocusNavigationDirection.Down }));
    }

    public void HandleSample(ControllerSample sample)
    {
        if (!_controller || !IsVisible || _disposed || Window.GetWindow(this) is not { } hostWindow || (!hostWindow.IsActive && !AllowInactiveWindowInput) || Core is null) { ReleaseMouse(); return; }
        var now = DateTime.UtcNow; var seconds = _sampleUtc == default ? .032 : Math.Clamp((now - _sampleUtc).TotalSeconds, .001, .08); _sampleUtc = now;
        if (!KeyboardVisible && sample.LeftTrigger > 16000 && !_leftTrigger) SwitchStore(-1);
        if (!KeyboardVisible && sample.RightTrigger > 16000 && !_rightTrigger) SwitchStore(1);
        _leftTrigger = sample.LeftTrigger > 16000; _rightTrigger = sample.RightTrigger > 16000;
        if (Math.Abs((int)sample.LeftX) > 6000 || Math.Abs((int)sample.LeftY) > 6000) _toolbar = false;
        if (_toolbar || KeyboardVisible) { ReleaseMouse(); _pointerLayer.Visibility = Visibility.Collapsed; return; }
        _pointer = new(Math.Clamp(_pointer.X + WebViewInput.Axis(sample.LeftX) * 1050 * seconds, 0, Math.Max(0, ActualWidth - 22)), Math.Clamp(_pointer.Y + WebViewInput.Axis(sample.LeftY) * 1050 * seconds, 0, Math.Max(0, ActualHeight - 27)));
        _pointerLayer.Visibility = Visibility.Visible; Canvas.SetLeft(_pointerShape, _pointer.X); Canvas.SetTop(_pointerShape, _pointer.Y);
        try
        {
            if (_chromePointer.Update(this, _pointer, sample.Actions.Contains(ControllerAction.Confirm))) { ReleaseMouse(); return; }
            SendMouse(CoreWebView2MouseEventKind.Move);
            _scrollX += WebViewInput.Axis(sample.RightX) * 2400 * seconds; _scrollY -= WebViewInput.Axis(sample.RightY) * 2400 * seconds;
            var x = (int)(_scrollX / 120) * 120; var y = (int)(_scrollY / 120) * 120;
            if (x != 0) { SendMouse(CoreWebView2MouseEventKind.HorizontalWheel, unchecked((uint)x)); _scrollX -= x; }
            if (y != 0) { SendMouse(CoreWebView2MouseEventKind.Wheel, unchecked((uint)y)); _scrollY -= y; }
            var down = sample.Actions.Contains(ControllerAction.Confirm);
            if (down != _mouseDown) { _mouseDown = down; SendMouse(down ? CoreWebView2MouseEventKind.LeftButtonDown : CoreWebView2MouseEventKind.LeftButtonUp); }
        }
        catch { ReleaseMouse(); _toolbar = true; _notice.Text = LocalizationService.Translate("El puntero no está disponible. Usa los controles o un ratón."); }
    }
    private void SendMouse(CoreWebView2MouseEventKind kind, uint data = 0)
    {
        if (_current?.ActiveView is not { } view || view.CoreWebView2 is null) return;
        var point = TranslatePoint(_pointer, view);
        if (kind == CoreWebView2MouseEventKind.LeftButtonUp) point = new(Math.Clamp(point.X, 0, Math.Max(0, view.ActualWidth - 1)), Math.Clamp(point.Y, 0, Math.Max(0, view.ActualHeight - 1)));
        else if (point.X < 0 || point.Y < 0 || point.X >= view.ActualWidth || point.Y >= view.ActualHeight) return;
        WebViewInput.Mouse(view, kind, _mouseDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None, data, point);
    }
    private void ReleaseMouse() { if (!_mouseDown) return; _mouseDown = false; try { SendMouse(CoreWebView2MouseEventKind.LeftButtonUp); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("StorefrontBrowserView", "StorefrontBrowserView suppressed exception", diagnosticError); } }
    private void SwitchStore(int delta)
    {
        var stores = StorefrontDefinition.All; var index = stores.ToList().FindIndex(s => s.Id == SelectedProvider);
        Run(() => OpenAsync(stores[(index + delta + stores.Count) % stores.Count].Id));
    }

    private void ShowKeyboard(bool address)
    {
        ReleaseMouse(); _addressTyping = address;
        UpdateKeyboardWidth();
        _keyboard.Open(address ? "Store address" : "Type on this page",
            address ? "Go" : "Enter", _keyboard.PlayStation);
    }

    private void UpdateKeyboardWidth()
    {
        if (_viewport.ActualWidth > 1) _keyboard.FitToViewport(_viewport.ActualWidth);
    }

    private void HideKeyboard() { _keyboard.Visibility = Visibility.Collapsed; _addressTyping = false; _addressBar.EndEditing(); }
    private void SubmitKeyboardText()
    {
        if (_addressTyping) NavigateAddress();
        else { SendKey(0x0D); HideKeyboard(); }
    }

    private void ClearFocusedText()
    {
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        if (_addressTyping) { _address.Clear(); _address.CaretIndex = 0; return; }
        _current?.ActiveView.Focus();
        WebViewInput.SendKey(0x41, control: true);
        WebViewInput.SendKey(0x08);
    }
    private void SendText(string text)
    {
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        if (_addressTyping) { var start = _address.SelectionStart; _address.SelectedText = text; _address.CaretIndex = start + text.Length; _address.SelectionLength = 0; return; }
        _current?.ActiveView.Focus(); WebViewInput.SendText(text);
    }
    private void SendKey(ushort key)
    {
        if (Window.GetWindow(this) is not { IsActive: true }) return;
        if (_addressTyping)
        {
            if (key == 0x0D) { NavigateAddress(); return; }
            if (key is 0x25 or 0x27) { _address.CaretIndex = Math.Clamp(_address.CaretIndex + (key == 0x25 ? -1 : 1), 0, _address.Text.Length); _address.SelectionLength = 0; return; }
            if (key == 0x08)
            {
                if (_address.SelectionLength > 0) _address.SelectedText = "";
                else if (_address.CaretIndex > 0) { var caret = _address.CaretIndex - 1; _address.Text = _address.Text.Remove(caret, 1); _address.CaretIndex = caret; }
                return;
            }
            return;
        }
        _current?.ActiveView.Focus(); WebViewInput.SendKey(key);
    }
    private void OnKey(object sender, KeyEventArgs e)
    {
        if (KeyboardVisible && _keyboard.HandleNavigationKey(e, submitInHost: _addressTyping)) return;
        if (e.Key == Key.Escape) { Back(); e.Handled = true; }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control) { _address.Focus(); if (_controller) _addressBar.BeginEditing(); else _address.SelectAll(); e.Handled = true; }
        else if (e.Key == Key.F5) { if (Core is { } core && _current?.Failed != true) core.Reload(); else Run(RecoverAsync); e.Handled = true; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        Deactivate(); _disposed = true; _lifetime.Cancel();
        foreach (var page in _pages.Values) page.Dispose();
        _pages.Clear(); _lifetime.Dispose();
    }
}
