using System.Windows.Documents;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Storefronts;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

/// <summary>The same instance moves between desktop and controller shells, preserving carts and popup state.</summary>
public sealed class StorefrontBrowserView : Grid, IDisposable
{
    private readonly StorefrontSessionManager _sessions;
    private readonly StorefrontAccountService _accounts;
    private readonly LibraryStore _store;
    private readonly Func<StorefrontValidation, Task> _activate;
    private readonly Func<string, Task> _disconnect;
    private readonly Func<string, Task> _sync;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _sessionTimer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly Dictionary<string, StorefrontWebViewHost> _pages = [];
    private readonly Dictionary<string, StorefrontWebViewHost> _candidates = [];
    private readonly StackPanel _selectors = new() { Orientation = Orientation.Horizontal };
    private readonly WrapPanel _controls = new();
    private readonly Dictionary<Button, FrameworkElement> _navigationButtons = [];
    private readonly Grid _viewport = new() { ClipToBounds = true };
    private readonly TextBox _address = new() { MinWidth = 200, Margin = new Thickness(8, 0, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _account = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 4, 8, 8) };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4, 8, 8) };
    private readonly Border _keyboard = new() { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Padding = new Thickness(10), Margin = new Thickness(10), BorderThickness = new Thickness(1) };
    private readonly Canvas _pointerLayer = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly System.Windows.Shapes.Path _pointerShape = new() { Width = 22, Height = 27, Stretch = Stretch.Fill, Fill = Brushes.White, Stroke = Brushes.Black, StrokeThickness = 2, Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z") };
    private readonly List<Button> _keys = [];
    private readonly Button _activation;
    private readonly Button _cancel;
    private readonly Button _verify;
    private readonly Button _change;
    private readonly Button _disconnectButton;
    private readonly Button _syncButton;
    private StorefrontWebViewHost? _current;
    private StorefrontValidation? _pending;
    private string? _validatedFingerprint;
    private bool _disposed, _validating, _connecting, _operating, _observing, _toolbar = true, _shift, _mouseDown, _leftTrigger, _rightTrigger;
    private bool _controller, _addressTyping;
    private long _selectionGeneration;
    private int _keyIndex;
    private Point _pointer;
    private DateTime _sampleUtc;
    private double _scrollX, _scrollY;
    public event Action? ReturnToOffers;
    public event Action? FocusNavigation;
    public bool ControllerToolbar => _toolbar;
    public bool KeyboardVisible => _keyboard.Visibility == Visibility.Visible;
    public string SelectedProvider => _current?.Store.Id ?? "Steam";

    public StorefrontBrowserView(LibraryStore store, StorefrontSessionManager sessions, StorefrontAccountService accounts,
        Func<StorefrontValidation, Task> activate, Func<string, Task> disconnect, Func<string, Task> sync)
    {
        _store = store; _sessions = sessions; _accounts = accounts; _activate = activate; _disconnect = disconnect; _sync = sync;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new() { Height = GridLength.Auto });
        RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new()); RowDefinitions.Add(new() { Height = GridLength.Auto });
        Margin = new Thickness(16, 8, 16, 8);
        _selectors.Children.Add(MakeButton("Volver a ofertas", () => ReturnToOffers?.Invoke()));
        foreach (var storeDefinition in StorefrontDefinition.All)
        {
            var selector = MakeButton(storeDefinition.Name, () => Run(() => OpenAsync(storeDefinition.Id)));
            selector.Tag = storeDefinition.Id; _selectors.Children.Add(selector);
        }
        Children.Add(_selectors);
        _controls.Children.Add(MakeNavigationButton("Atrás", "M19,12 H5 M12,5 L5,12 L12,19", Back));
        _controls.Children.Add(MakeNavigationButton("Adelante", "M5,12 H19 M12,5 L19,12 L12,19", () => { if (Core is { CanGoForward: true } c) c.GoForward(); }));
        _controls.Children.Add(MakeNavigationButton("Recargar / detener", "M20,7 A9,9 0 1 0 21,15 M15,7 H21 V1", () => { if (_current?.Failed == true || Core is null) Run(RecoverAsync); else if (Core is { } c) { if (_current?.Loading == true) c.Stop(); else c.Reload(); } }));
        _controls.Children.Add(MakeNavigationButton("Inicio", "M2,11 L12,2 L22,11 M5,9 V22 H10 V15 H14 V22 H19 V9", () => Run(RecoverAsync)));
        _controls.Children.Add(MakeNavigationButton("Abrir fuera", "M10,4 H4 V20 H20 V14 M14,2 H22 V10 M22,2 L11,13", OpenExternal));
        var navigation = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(_controls, Dock.Left); navigation.Children.Add(_controls); navigation.Children.Add(_address);
        SetRow(navigation, 1); Children.Add(navigation);
        AutomationProperties.SetName(_address, LocalizationService.Translate("Dirección de la tienda"));
        _address.KeyDown += (_, e) => { if (e.Key == Key.Enter) { NavigateAddress(); e.Handled = true; } };
        var accountsBar = new WrapPanel();
        _verify = MakeButton("Conectar / validar sesión", () => Run(() => ValidateAsync(true)));
        _activation = MakeButton("Activar esta cuenta", () => Run(ActivateAsync)); _activation.Visibility = Visibility.Collapsed;
        _change = MakeButton("Cambiar cuenta", () => Run(ChangeAccountAsync));
        _cancel = MakeButton("Cancelar cambio", () => Run(CancelCandidateAsync)); _cancel.Visibility = Visibility.Collapsed;
        _syncButton = MakeButton("Sincronizar biblioteca", () => Run(SyncAsync));
        _disconnectButton = MakeButton("Desconectar", () => Run(DisconnectAsync));
        foreach (var item in new UIElement[] { _verify, _activation, _change, _cancel, _syncButton, _disconnectButton, _account }) accountsBar.Children.Add(item);
        SetRow(accountsBar, 2); Children.Add(accountsBar);
        SetRow(_viewport, 3); Children.Add(_viewport);
        _pointerLayer.Children.Add(_pointerShape); _viewport.Children.Add(_pointerLayer);
        _keyboard.SetResourceReference(BackgroundProperty, "SurfaceBrush"); _keyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _viewport.Children.Add(_keyboard);
        SetRow(_notice, 4); Children.Add(_notice);
        IsVisibleChanged += (_, _) => { if (!IsVisible) Deactivate(); };
        PreviewKeyDown += OnKey;
        _sessions.Changed += SessionChanged;
        _sessionTimer.Tick += (_, _) => { if (IsVisible && _current is { } host) Run(() => PageCompletedAsync(host)); };
        _sessionTimer.Start();
    }

    private CoreWebView2? Core => _current?.ActiveCore;
    private Button MakeButton(string label, Action action)
    {
        var localizedLabel = LocalizationService.Translate(label);
        var button = new Button { Content = localizedLabel, Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 0, 6, 6), MinHeight = 38 };
        button.SetResourceReference(StyleProperty, "SecondaryButton"); AutomationProperties.SetName(button, localizedLabel);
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

    public void SetControllerMode(bool controller)
    {
        Deactivate(); _controller = controller; TextElement.SetFontSize(this, controller ? 18 : 14);
        foreach (var (button, icon) in _navigationButtons)
        {
            button.Width = controller ? 48 : 38;
            button.MinHeight = controller ? 48 : 38;
            icon.Width = icon.Height = controller ? 24 : 18;
            button.Padding = new Thickness(8);
            var symbol = button.Tag switch { "Atrás" => "←", "Adelante" => "→", "Recargar / detener" => "↻", _ => null };
            button.Content = controller && symbol is not null ? new TextBlock { Text = symbol, FontSize = 22, VerticalAlignment = VerticalAlignment.Center } : icon;
            button.ToolTip = controller ? null : AutomationProperties.GetName(button);
        }
        _toolbar = true; _sampleUtc = default;
    }

    public async Task OpenAsync(string provider, Uri? destination = null, bool signIn = false)
    {
        try { await OpenCoreAsync(provider, destination, signIn); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (!_disposed && (_current is null || _current.Store.Id.Equals(provider, StringComparison.OrdinalIgnoreCase))) _notice.Text = StorefrontDiagnostics.Report(provider, "open", error); }
    }

    private async Task OpenCoreAsync(string provider, Uri? destination, bool signIn)
    {
        if (_disposed) return;
        provider = StorefrontDefinition.Get(provider).Id;
        if (destination is not null && StorefrontNavigationService.Resolve(destination)?.Id != provider) throw new ArgumentException("La dirección no pertenece a esta tienda.");
        var generation = ++_selectionGeneration;
        var session = await _sessions.GetAsync(provider, _lifetime.Token);
        if (_disposed || generation != _selectionGeneration) return;
        if (!_pages.TryGetValue(provider, out var page))
        {
            page = CreateHost(provider, session.ProfileId);
            _pages[provider] = page;
        }
        var host = _candidates.GetValueOrDefault(provider) ?? page;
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
        if (signIn)
        {
            _connecting = true;
            if (!_candidates.ContainsKey(provider)) await _sessions.RequireVerificationAsync(provider, _lifetime.Token);
        }
        await UpdateAccountAsync();
    }

    private StorefrontWebViewHost ReplaceHost(StorefrontWebViewHost host)
    {
        var replacement = CreateHost(host.Store.Id, host.ProfileId);
        if (_candidates.GetValueOrDefault(host.Store.Id) == host) _candidates[host.Store.Id] = replacement;
        else _pages[host.Store.Id] = replacement;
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
        host.Changed += () => { if (_current == host) UpdateAddress(); };
        host.Notice += text => { if (_current == host) _notice.Text = LocalizationService.Translate(text); };
        host.PageCompleted += () => { if (!_disposed && _current == host) Run(() => PageCompletedAsync(host)); };
        host.EditableChanged += editable =>
        {
            if (_controller && _current == host && !_toolbar && editable) ShowKeyboard(false);
        };
        return host;
    }

    private void Select(StorefrontWebViewHost host)
    {
        ReleaseMouse(); HideKeyboard(); _pending = null; _connecting = false; _activation.Visibility = Visibility.Collapsed;
        foreach (var page in _pages.Values.Concat(_candidates.Values))
        {
            page.Visibility = page == host ? Visibility.Visible : Visibility.Collapsed;
            if (page.Core is { } core) core.IsMuted = page != host;
        }
        _current = host; host.Visibility = Visibility.Visible;
        _cancel.Visibility = _candidates.ContainsKey(host.Store.Id) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in _selectors.Children.OfType<Button>())
            button.SetResourceReference(Border.BorderBrushProperty, Equals(button.Tag, host.Store.Id) ? "AccentBrush" : "LineBrush");
        _toolbar = true; _pointer = new(Math.Max(0, _viewport.ActualWidth / 2), Math.Max(0, _viewport.ActualHeight / 2));
        UpdateAddress(); _notice.Text = "";
    }

    private void UpdateAddress()
    {
        if (!_address.IsKeyboardFocused && _current is { } host)
            _address.Text = Core is { } core && Uri.TryCreate(core.Source, UriKind.Absolute, out var uri) && StorefrontDefinition.IsWebUri(uri)
                ? core.Source : host.Store.Home.AbsoluteUri;
        if (_current?.Loading == true) _notice.Text = LocalizationService.Translate("Cargando página…");
        else if (_notice.Text == "Cargando página…") _notice.Text = "";
    }

    private async Task PageCompletedAsync(StorefrontWebViewHost host)
    {
        if (_disposed || _current != host || _observing || _validating || _operating || host.Core is not { } core) return;
        _observing = true;
        try
        {
            if (!_candidates.ContainsKey(host.Store.Id)) await _sessions.ObserveAsync(host.Store.Id, core, _lifetime.Token);
            if (_current != host || _disposed) return;
            await UpdateAccountAsync();
        }
        finally { _observing = false; }
        if (_connecting && _current == host) await ValidateAsync(false);
    }

    private async Task UpdateAccountAsync()
    {
        if (_current is not { } host || _disposed) return;
        var session = await _sessions.GetAsync(host.Store.Id, _lifetime.Token);
        if (_current != host || _disposed) return;
        _account.Text = _candidates.ContainsKey(host.Store.Id) && _pending is null
            ? LocalizationService.Translate("Nueva cuenta pendiente de validar · la conexión anterior se conserva")
            : _pending is { } pending
                ? session.AccountId is not null && pending.AccountId != session.AccountId
                    ? LocalizationService.Format("Cuenta verificada: {0} · sustituirá a {1}", SafeName(pending.DisplayName), SafeName(session.DisplayName ?? session.AccountId))
                    : LocalizationService.Format("Cuenta verificada: {0}", SafeName(pending.DisplayName))
                : !_sessions.CanSynchronize(host.Store.Id)
                    ? LocalizationService.Translate("Sesión web pendiente de validar · sincronización suspendida")
                    : session.AccountId is not null
                        ? LocalizationService.Format("Cuenta: {0}", SafeName(session.DisplayName ?? session.AccountId))
                        : LocalizationService.Translate("Sin cuenta web verificada");
        _syncButton.IsEnabled = !_operating && _pending is null && !_candidates.ContainsKey(host.Store.Id) && _sessions.CanSynchronize(host.Store.Id);
        if (!_operating && !_validating) _disconnectButton.IsEnabled = _change.IsEnabled = !_candidates.ContainsKey(host.Store.Id);
    }

    private async Task ValidateAsync(bool begin)
    {
        if (_current is not { } host || !host.IsBrowserInitialized || _validating || _operating) return;
        _validating = true; _connecting = true; _pending = null;
        _activation.Visibility = Visibility.Collapsed; SetBusy(true); _notice.Text = LocalizationService.Translate("Verificando la identidad y el acceso a la biblioteca…");
        try
        {
            if (!_candidates.ContainsKey(host.Store.Id)) await _sessions.RequireVerificationAsync(host.Store.Id, _lifetime.Token);
            // Steam may establish Community cookies while checking that second official origin.
            // Compare the store session during validation; bind the full, verified cookie set afterward.
            var fingerprint = await StorefrontSessionManager.FingerprintAsync(host.Store.Id, host.RequireCore(), includeRelated: host.Store.Id != "Steam");
            var validation = await _accounts.ValidateAsync(host, begin, _lifetime.Token);
            if (_disposed || _current != host) return;
            if (fingerprint != await StorefrontSessionManager.FingerprintAsync(host.Store.Id, host.RequireCore(), includeRelated: host.Store.Id != "Steam"))
                throw new InvalidOperationException("La sesión cambió durante la comprobación. Vuelve a validar la cuenta.");
            _connecting = false; _pending = validation;
            _validatedFingerprint = await StorefrontSessionManager.FingerprintAsync(host.Store.Id, host.RequireCore());
            _activation.Visibility = Visibility.Visible;
            _notice.Text = LocalizationService.Translate("Revisa la cuenta verificada y pulsa Activar esta cuenta para usarla en Conexiones.");
            await UpdateAccountAsync();
        }
        catch (StorefrontSignInRequiredException)
        {
            if (_disposed || _current != host) return;
            _notice.Text = LocalizationService.Translate("Completa el acceso en la página oficial. Después pulsa Conectar / validar sesión.");
            if (begin && host.Core is { } readyCore) readyCore.Navigate(host.Store.Login.AbsoluteUri);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _connecting = false;
            if (!_disposed && _current == host) _notice.Text = error is InvalidOperationException
                ? LocalizationService.Translate(error.Message)
                : LocalizationService.Translate("No se pudo validar la cuenta. Reintenta el acceso; la biblioteca guardada se conserva.");
        }
        finally { _validating = false; if (!_disposed) SetBusy(false); }
    }

    private async Task ActivateAsync()
    {
        if (_pending is not { } validation || _current is not { } host || _operating || _validating) return;
        SetBusy(true); _operating = true;
        try
        {
            if (_validatedFingerprint != await StorefrontSessionManager.FingerprintAsync(host.Store.Id, host.RequireCore()))
                throw new InvalidOperationException("La sesión cambió después de validarla. Vuelve a validar la cuenta.");
            await _activate(validation);
            if (_validatedFingerprint != await StorefrontSessionManager.FingerprintAsync(host.Store.Id, host.RequireCore()))
            {
                await _sessions.RequireVerificationAsync(host.Store.Id, _lifetime.Token);
                throw new InvalidOperationException("La sesión web cambió al guardar la conexión. Vuelve a validarla antes de sincronizar.");
            }
            await _sessions.BindAsync(host.Store.Id, host.ProfileId, validation.AccountId, validation.DisplayName, host.RequireCore(), _lifetime.Token);
            var replacing = _candidates.Remove(host.Store.Id);
            var previous = _pages.GetValueOrDefault(host.Store.Id);
            _pages[host.Store.Id] = host;
            if (replacing && previous is not null && previous != host)
            {
                try { if (previous.Core is { } oldCore) await oldCore.Profile.ClearBrowsingDataAsync(); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
                RemoveHost(previous); WebProfileLifetime.Retire(previous.Store.Id, previous.ProfileId);
            }
            _pending = null; _activation.Visibility = _cancel.Visibility = Visibility.Collapsed;
            _notice.Text = LocalizationService.Translate("Cuenta activada en Tiendas y Conexiones. Biblioteca actualizada.");
            host.RequireCore().Navigate(host.Store.Home.AbsoluteUri);
            await UpdateAccountAsync();
        }
        finally { _operating = false; SetBusy(false); }
    }

    private async Task ChangeAccountAsync()
    {
        if (_current is not { } previous || _operating || _validating) return;
        var provider = previous.Store.Id;
        if (_candidates.ContainsKey(provider)) return;
        _operating = true; SetBusy(true);
        try
        {
            var candidate = CreateHost(provider, "candidate-" + Guid.NewGuid().ToString("N"));
            _candidates[provider] = candidate; Select(candidate);
            await candidate.InitializeAsync(candidate.Store.Login, _lifetime.Token);
            if (_disposed || _current != candidate) return;
            _connecting = true; _notice.Text = LocalizationService.Translate("Inicia sesión con la nueva cuenta. La conexión anterior se conserva hasta activarla.");
            await UpdateAccountAsync();
        }
        finally { _operating = false; if (!_disposed) SetBusy(false); }
    }

    private async Task CancelCandidateAsync()
    {
        if (_current is not { } host || _operating || _validating || !_candidates.Remove(host.Store.Id)) return;
        try { if (host.Core is { } core) await core.Profile.ClearBrowsingDataAsync(); }
        finally { RemoveHost(host); WebProfileLifetime.Retire(host.Store.Id, host.ProfileId); Select(_pages[host.Store.Id]); }
        _notice.Text = LocalizationService.Translate("Cambio cancelado. Se conserva la conexión anterior.");
        await UpdateAccountAsync();
    }

    private async Task SyncAsync()
    {
        if (_current is not { } host || !_sessions.CanSynchronize(host.Store.Id) || _operating || _candidates.ContainsKey(host.Store.Id)) return;
        _operating = true; SetBusy(true);
        try { await _sync(host.Store.Id); _notice.Text = LocalizationService.Translate("Biblioteca actualizada."); }
        finally { _operating = false; SetBusy(false); }
    }

    private async Task DisconnectAsync()
    {
        if (_current is not { } host || _operating || _validating) return;
        _operating = true; SetBusy(true);
        try
        {
            await _sessions.RequireVerificationAsync(host.Store.Id, _lifetime.Token);
            await _disconnect(host.Store.Id);
            var cleanupFailed = false;
            foreach (var page in _pages.Values.Concat(_candidates.Values).Where(p => p.Store.Id == host.Store.Id).ToArray())
            {
                try { if (page.Core is { } core) await core.Profile.ClearBrowsingDataAsync(); }
                catch (Exception error) when (error is not OutOfMemoryException) { cleanupFailed = true; }
                finally { RemoveHost(page); WebProfileLifetime.Retire(page.Store.Id, page.ProfileId); }
            }
            _pages.Remove(host.Store.Id); _candidates.Remove(host.Store.Id); _current = null;
            await _sessions.ForgetAsync(host.Store.Id, _lifetime.Token, resetProfile: true);
            await OpenAsync(host.Store.Id);
            _notice.Text = LocalizationService.Translate(cleanupFailed
                ? "Cuenta desconectada y perfil nuevo. No se pudo completar la limpieza del perfil anterior."
                : "Cuenta desconectada. Los juegos y el historial se conservan.");
        }
        finally { _operating = false; SetBusy(false); }
    }

    public async Task DisconnectProviderAsync(string provider)
    {
        await OpenAsync(provider);
        await DisconnectAsync();
    }

    public async Task<Models.AccountLibrarySnapshot> ReadGogSnapshotAsync()
    {
        if (_current is not { Store.Id: "GOG" } host) throw new InvalidOperationException("Abre GOG antes de sincronizar.");
        var session = await _sessions.GetAsync("GOG", _lifetime.Token);
        var validation = await _accounts.ValidateAsync(host, false, _lifetime.Token);
        if (validation.AccountId != session.AccountId)
        {
            await _sessions.RequireVerificationAsync("GOG", _lifetime.Token);
            throw new InvalidOperationException("GOG ha cambiado de cuenta. Valida y activa la nueva cuenta antes de importar.");
        }
        return validation.Gog!;
    }

    private async Task RecoverAsync()
    {
        if (_disposed || _validating || _operating) return;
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

    private void SetBusy(bool busy)
    {
        _viewport.IsEnabled = !busy;
        foreach (var button in new[] { _verify, _activation, _cancel, _change, _disconnectButton, _syncButton }) button.IsEnabled = !busy;
        foreach (var button in _selectors.Children.OfType<Button>()) button.IsEnabled = !busy;
        if (!busy && _current is { } host)
        {
            var candidate = _candidates.ContainsKey(host.Store.Id);
            _syncButton.IsEnabled = _pending is null && !candidate && _sessions.CanSynchronize(host.Store.Id);
            _disconnectButton.IsEnabled = _change.IsEnabled = !candidate;
        }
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
    private void SessionChanged(string provider) { if (!_disposed && _current?.Store.Id == provider) Run(UpdateAccountAsync); }
    private void Run(Func<Task> action) => _ = RunAsync(action);
    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (_disposed) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (!_disposed) _notice.Text = StorefrontDiagnostics.Report(_current?.Store.Id ?? SelectedProvider, "operation", error); }
    }
    private static string SafeName(string name) => new(name.Where(c => !char.IsControl(c)).Take(100).ToArray());
    private void RemoveHost(StorefrontWebViewHost host) { if (_current == host) ReleaseMouse(); _viewport.Children.Remove(host); host.Dispose(); }

    public void Deactivate()
    {
        ReleaseMouse(); HideKeyboard(); _pointerLayer.Visibility = Visibility.Collapsed; _sampleUtc = default;
        foreach (var host in _pages.Values.Concat(_candidates.Values)) if (host.Core is { } core) core.IsMuted = true;
    }
    public void ActivatePresentation() { if (Core is { } core) core.IsMuted = false; _toolbar = true; }

    public async Task EnsureInitialPageAsync()
    {
        // Wait for tab selection/layout and let an explicit store/product request take priority.
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!_disposed && IsVisible && _selectionGeneration == 0) await OpenAsync(SelectedProvider);
    }

    public void HandleAction(ControllerAction action)
    {
        if (!_controller || _disposed) return;
        if (KeyboardVisible)
        {
            if (action == ControllerAction.Back) { HideKeyboard(); return; }
            if (action == ControllerAction.Context) { SendKey(0x08); return; }
            if (action == ControllerAction.Search) { _shift = !_shift; RenderKeyboard(); return; }
            if (action == ControllerAction.Menu) { SendKey(0x0D); HideKeyboard(); return; }
            if (action == ControllerAction.Confirm) { if (_keys.Count > 0) _keys[_keyIndex].RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); return; }
            _keyIndex = Math.Clamp(_keyIndex + (action switch { ControllerAction.Left => -1, ControllerAction.Right => 1, ControllerAction.Up => -10, ControllerAction.Down => 10, _ => 0 }), 0, Math.Max(0, _keys.Count - 1));
            HighlightKey(); return;
        }
        if (action == ControllerAction.Back) { Back(); return; }
        if (action == ControllerAction.Context) { _toolbar = !_toolbar; ReleaseMouse(); if (_toolbar) _selectors.Children.OfType<Button>().First().Focus(); else _current?.ActiveView.Focus(); return; }
        if (action == ControllerAction.Search) { ShowKeyboard(false); return; }
        if (action == ControllerAction.Menu) { _toolbar = true; _verify.Focus(); return; }
        if (!_toolbar) return; // Directional samples are consumed by the virtual pointer.
        if (action == ControllerAction.Up && Keyboard.FocusedElement is Button selected && _selectors.Children.Contains(selected)) { FocusNavigation?.Invoke(); return; }
        if (action == ControllerAction.Confirm && Keyboard.FocusedElement is Button button && button.IsEnabled) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        else if (action is ControllerAction.Left or ControllerAction.Right or ControllerAction.Up or ControllerAction.Down)
            (Keyboard.FocusedElement as FrameworkElement)?.MoveFocus(new TraversalRequest(action switch { ControllerAction.Left => FocusNavigationDirection.Left, ControllerAction.Right => FocusNavigationDirection.Right, ControllerAction.Up => FocusNavigationDirection.Up, _ => FocusNavigationDirection.Down }));
    }

    public void HandleSample(ControllerSample sample, bool swap)
    {
        if (!_controller || !IsVisible || _disposed || Window.GetWindow(this) is not { IsActive: true } || Core is null) { ReleaseMouse(); return; }
        var now = DateTime.UtcNow; var seconds = _sampleUtc == default ? .032 : Math.Clamp((now - _sampleUtc).TotalSeconds, .001, .08); _sampleUtc = now;
        if (!_validating && !_operating)
        {
            if (sample.LeftTrigger > 16000 && !_leftTrigger) SwitchStore(-1);
            if (sample.RightTrigger > 16000 && !_rightTrigger) SwitchStore(1);
        }
        _leftTrigger = sample.LeftTrigger > 16000; _rightTrigger = sample.RightTrigger > 16000;
        if (_toolbar || KeyboardVisible || _operating) { ReleaseMouse(); _pointerLayer.Visibility = Visibility.Collapsed; return; }
        _pointer = new(Math.Clamp(_pointer.X + WebViewInput.Axis(sample.LeftX) * 1050 * seconds, 0, Math.Max(0, _viewport.ActualWidth - 22)), Math.Clamp(_pointer.Y + WebViewInput.Axis(sample.LeftY) * 1050 * seconds, 0, Math.Max(0, _viewport.ActualHeight - 27)));
        _pointerLayer.Visibility = Visibility.Visible; Canvas.SetLeft(_pointerShape, _pointer.X); Canvas.SetTop(_pointerShape, _pointer.Y);
        try
        {
            SendMouse(CoreWebView2MouseEventKind.Move);
            _scrollX += WebViewInput.Axis(sample.RightX) * 2400 * seconds; _scrollY += WebViewInput.Axis(sample.RightY) * 2400 * seconds;
            var x = (int)(_scrollX / 120) * 120; var y = (int)(_scrollY / 120) * 120;
            if (x != 0) { SendMouse(CoreWebView2MouseEventKind.HorizontalWheel, unchecked((uint)x)); _scrollX -= x; }
            if (y != 0) { SendMouse(CoreWebView2MouseEventKind.Wheel, unchecked((uint)y)); _scrollY -= y; }
            var down = sample.Actions.Contains(swap ? ControllerAction.Back : ControllerAction.Confirm);
            if (down != _mouseDown) { _mouseDown = down; SendMouse(down ? CoreWebView2MouseEventKind.LeftButtonDown : CoreWebView2MouseEventKind.LeftButtonUp); }
        }
        catch { ReleaseMouse(); _toolbar = true; _notice.Text = LocalizationService.Translate("El puntero no está disponible. Usa los controles o un ratón."); }
    }
    private void SendMouse(CoreWebView2MouseEventKind kind, uint data = 0)
    {
        if (_current?.ActiveView is not { } view || view.CoreWebView2 is null) return;
        var point = _viewport.TranslatePoint(_pointer, view);
        if (kind == CoreWebView2MouseEventKind.LeftButtonUp) point = new(Math.Clamp(point.X, 0, Math.Max(0, view.ActualWidth - 1)), Math.Clamp(point.Y, 0, Math.Max(0, view.ActualHeight - 1)));
        else if (point.X < 0 || point.Y < 0 || point.X >= view.ActualWidth || point.Y >= view.ActualHeight) return;
        WebViewInput.Mouse(view, kind, _mouseDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None, data, point);
    }
    private void ReleaseMouse() { if (!_mouseDown) return; _mouseDown = false; try { SendMouse(CoreWebView2MouseEventKind.LeftButtonUp); } catch { } }
    private void SwitchStore(int delta)
    {
        var stores = StorefrontDefinition.All; var index = stores.ToList().FindIndex(s => s.Id == _current?.Store.Id);
        Run(() => OpenAsync(stores[(index + delta + stores.Count) % stores.Count].Id));
    }

    private void ShowKeyboard(bool address)
    {
        ReleaseMouse(); _addressTyping = address; _keyboard.Visibility = Visibility.Visible; _keyIndex = 0; RenderKeyboard();
    }
    private void HideKeyboard() { _keyboard.Visibility = Visibility.Collapsed; _addressTyping = false; }
    private void RenderKeyboard()
    {
        var panel = new StackPanel();
        var label = new TextBlock
        {
            Text = LocalizationService.Translate(_addressTyping
                ? "Dirección o búsqueda · X: borrar · Y: mayúsculas · Menú: intro"
                : "Escribir en la página · X: borrar · Y: mayúsculas · Menú: intro"),
            Margin = new Thickness(4, 0, 4, 8)
        };
        panel.Children.Add(label);
        var keys = new UniformGrid { Columns = 10 }; _keys.Clear();
        foreach (var character in "1234567890qwertyuiopasdfghjklñzxcvbnm@.-_/:?&=+!()")
        {
            var text = _shift ? character.ToString().ToUpperInvariant() : character.ToString();
            var key = MakeButton(text, () => SendText(text)); key.MinWidth = 42; _keys.Add(key); keys.Children.Add(key);
        }
        foreach (var entry in new (string Label, Action Action)[] { ("Espacio", () => SendText(" ")), ("Borrar", () => SendKey(0x08)), ("Mayús", () => { _shift = !_shift; RenderKeyboard(); }), ("Intro", () => { SendKey(0x0D); HideKeyboard(); }), ("Cerrar", HideKeyboard) })
        { var key = MakeButton(entry.Label, entry.Action); _keys.Add(key); keys.Children.Add(key); }
        panel.Children.Add(keys); _keyboard.Child = panel; HighlightKey();
    }
    private void HighlightKey()
    {
        for (var i = 0; i < _keys.Count; i++) _keys[i].SetResourceReference(Border.BorderBrushProperty, i == _keyIndex ? "AccentBrush" : "LineBrush");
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
        if (_addressTyping) { if (key == 0x0D) NavigateAddress(); else if (key == 0x08 && _address.Text.Length > 0) _address.Text = _address.Text[..^1]; return; }
        _current?.ActiveView.Focus(); WebViewInput.SendKey(key);
    }
    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Back(); e.Handled = true; }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control) { _address.Focus(); _address.SelectAll(); if (_controller) ShowKeyboard(true); e.Handled = true; }
        else if (e.Key == Key.F5) { if (Core is { } core && _current?.Failed != true) core.Reload(); else Run(RecoverAsync); e.Handled = true; }
    }
    public void Dispose()
    {
        if (_disposed) return;
        Deactivate(); _disposed = true; _lifetime.Cancel(); _sessionTimer.Stop(); _sessions.Changed -= SessionChanged;
        foreach (var page in _pages.Values.Concat(_candidates.Values)) page.Dispose();
        _pages.Clear(); _candidates.Clear(); _lifetime.Dispose();
    }
}
