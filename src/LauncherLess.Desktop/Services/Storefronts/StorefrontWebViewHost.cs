using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Services.Storefronts;

/// <summary>Common web host for both presentations. Web content has no application command bridge.</summary>
public sealed class StorefrontWebViewHost : Grid, IDisposable
{
    private readonly StorefrontSessionManager _sessions;
    private readonly List<(WebView2CompositionControl View, Window Window)> _popups = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CoreWebView2Environment? _environment;
    private bool _disposed;
    private bool _presentationActive = true;
    private Task? _initialization;
    private CoreWebView2? _readyCore;
    private readonly IDisposable _profileLease;
    public StorefrontDefinition Store { get; }
    public string ProfileId { get; }
    public WebView2CompositionControl View { get; } = new();
    public WebView2CompositionControl ActiveView => _popups.LastOrDefault().View ?? View;
    public bool HasPopup => _popups.Count > 0;
    public bool HasVisiblePopup => _popups.Any(popup => popup.Window.IsVisible);
    public event Action? Changed;
    public event Action<string>? Notice;
    public event Action? PageCompleted;
    public event Action<bool>? TextFieldFocusChanged;
    public bool Failed { get; private set; }
    public bool Loading { get; private set; }
    public bool IsDisposed => _disposed;
    public bool IsBrowserInitialized => Core is not null;
    public CoreWebView2? Core
    {
        get
        {
            if (_disposed || _readyCore is null) return null;
            try { if (View.CoreWebView2 == _readyCore) return _readyCore; }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            _readyCore = null; Failed = true; Loading = false;
            _sessions.InvalidateEnvironment(Store.Id, ProfileId);
            return null;
        }
    }
    public CoreWebView2? ActiveCore
    {
        get
        {
            if (_disposed) return null;
            var active = ActiveView;
            if (active == View) return Core;
            try { return active.CoreWebView2; }
            catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
        }
    }
    public CoreWebView2 RequireCore() => Core
        ?? throw new InvalidOperationException("El navegador de la tienda no está disponible. Pulsa Recargar para volver a abrirlo.");

    public StorefrontWebViewHost(StorefrontSessionManager sessions, string provider, string profile)
    {
        _sessions = sessions; Store = StorefrontDefinition.Get(provider); ProfileId = profile;
        _profileLease = WebProfileLifetime.AcquirePath(_sessions.GetProfilePath(provider, profile));
        Children.Add(View);
    }

    public Task InitializeAsync(Uri initial, CancellationToken ct) => _initialization ??= InitializeCoreAsync(initial, ct);

    public Task SuspendHiddenViewsAsync()
    {
        if (_disposed) return Task.CompletedTask;
        var views = _popups.Select(popup => popup.View).Prepend(View).ToArray();
        return Task.WhenAll(views.Select(WebViewPerformance.TrySuspendWhenHiddenAsync));
    }

    public void SetPresentationActive(bool active, bool preserveOpenPopups = false)
    {
        if (_disposed || _presentationActive == active) return;
        _presentationActive = active;
        foreach (var popup in _popups.ToArray())
        {
            if (active)
            {
                popup.Window.ShowActivated = false;
                if (!popup.Window.IsVisible)
                {
                    try { popup.Window.Show(); }
                    catch (InvalidOperationException) { ClosePopup(popup.View); }
                }
            }
            else if (!preserveOpenPopups && popup.Window.IsVisible)
            {
                popup.Window.Hide();
                _ = WebViewPerformance.TrySuspendWhenHiddenAsync(popup.View);
            }
        }
    }

    private async Task InitializeCoreAsync(Uri initial, CancellationToken ct)
    {
        if (!StorefrontDefinition.IsWebUri(initial)) throw new ArgumentException("Dirección no válida.", nameof(initial));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A selected tab may not have been attached to its native window yet.
            await WaitForLoadedAsync(View, linked.Token);
            _environment = await _sessions.EnvironmentAsync(Store.Id, ProfileId).WaitAsync(TimeSpan.FromSeconds(20), linked.Token);
            await View.EnsureCoreWebView2Async(_environment).WaitAsync(TimeSpan.FromSeconds(20), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            await ConfigureAsync(View);
            linked.Token.ThrowIfCancellationRequested();
            _readyCore = View.CoreWebView2 ?? throw new InvalidOperationException("WebView2 no ha creado el navegador de la tienda.");
            _readyCore.Navigate(initial.AbsoluteUri);
            if (!_presentationActive) await WebViewPerformance.TrySuspendWhenHiddenAsync(View);
        }
        catch { _readyCore = null; Failed = true; Loading = false; throw; }
    }

    private static async Task WaitForLoadedAsync(FrameworkElement element, CancellationToken ct)
    {
        if (element.IsLoaded) return;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RoutedEventHandler handler = (_, _) => loaded.TrySetResult();
        element.Loaded += handler;
        try
        {
            if (element.IsLoaded) return;
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
        }
        finally { element.Loaded -= handler; }
    }

    private async Task ConfigureAsync(WebView2CompositionControl view)
    {
        var core = view.CoreWebView2 ?? throw new InvalidOperationException("WebView2 no ha creado el navegador de la tienda.");
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsWebMessageEnabled = true;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, e) => { e.Cancel = true; Notice?.Invoke("Las descargas se completan desde el navegador externo o el cliente de la tienda."); };
        core.NavigationStarting += (_, e) =>
        {
            if (_disposed || !Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !StorefrontDefinition.IsWebUri(uri))
            {
                // Chromium creates an empty initial document for window.open before its real destination.
                if (!_disposed && e.Uri == "about:blank" && view != View) return;
                e.Cancel = true; Notice?.Invoke("Se bloqueó una dirección que no es una página HTTPS."); return;
            }
            Failed = false; Loading = true; Changed?.Invoke();
        };
        core.SourceChanged += (_, _) => { if (!_disposed) Changed?.Invoke(); };
        core.HistoryChanged += (_, _) => { if (!_disposed) Changed?.Invoke(); };
        core.NavigationCompleted += (_, e) =>
        {
            if (_disposed) return;
            Loading = false;
            if (!e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            { Failed = true; Notice?.Invoke("No se pudo cargar la página. Puedes volver a la portada o abrir el navegador externo."); }
            Changed?.Invoke();
            if (e.IsSuccess) PageCompleted?.Invoke();
        };
        core.ProcessFailed += (_, _) =>
        {
            if (_disposed) return;
            _readyCore = null; Failed = true; Loading = false;
            _sessions.InvalidateEnvironment(Store.Id, ProfileId);
            Notice?.Invoke("El navegador dejó de responder. Vuelve a la portada para recuperarlo; no se reenviará ningún formulario.");
            Changed?.Invoke();
        };
        core.NewWindowRequested += (_, e) => OpenPopup(view, e);
        core.WindowCloseRequested += (_, _) =>
        {
            // WebView2 must finish its callback before its control is removed/disposed.
            if (view != View) Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) ClosePopup(view); }));
        };
        core.WebMessageReceived += (_, e) => ReadTextFieldFocus(view, e);
        core.FrameCreated += (_, e) => e.Frame.WebMessageReceived += (_, message) => ReadTextFieldFocus(view, message);
        await core.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldFocusScript);
    }

    private void ReadTextFieldFocus(WebView2CompositionControl view, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || view != ActiveView || !Uri.TryCreate(e.Source, UriKind.Absolute, out var uri) || !StorefrontDefinition.IsWebUri(uri)) return;
        try
        {
            var value = e.TryGetWebMessageAsString();
            if (value.Length > 128) return;
            using var json = JsonDocument.Parse(value);
            if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "textFieldFocus"
                && json.RootElement.TryGetProperty("value", out var editable) && editable.ValueKind is JsonValueKind.True or JsonValueKind.False)
                TextFieldFocusChanged?.Invoke(editable.GetBoolean());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { }
    }

    private async void OpenPopup(WebView2CompositionControl opener, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || !_presentationActive || _popups.Count >= 4 || _environment is null ||
            (e.Uri != "about:blank" && (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !StorefrontDefinition.IsWebUri(uri))))
        { Notice?.Invoke("No se pudo abrir la ventana emergente."); return; }
        var deferral = e.GetDeferral();
        WebView2CompositionControl? view = null;
        try
        {
            view = new WebView2CompositionControl();
            var popup = view;
            var panel = new Grid(); panel.SetResourceReference(BackgroundProperty, "CanvasBrush");
            panel.RowDefinitions.Add(new() { Height = GridLength.Auto }); panel.RowDefinitions.Add(new());
            var bar = new DockPanel { Margin = new Thickness(8) };
            var close = new Button { Content = LocalizationService.Translate("Cerrar ventana"), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12, 0, 0, 0) };
            close.SetResourceReference(StyleProperty, "SecondaryButton");
            AutomationProperties.SetName(close, LocalizationService.Translate("Cerrar ventana de acceso o pago"));
            close.Click += (_, _) => ClosePopup(popup);
            DockPanel.SetDock(close, Dock.Right); bar.Children.Add(close);
            var address = new TextBox { IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center, Text = e.Uri };
            AutomationProperties.SetName(address, LocalizationService.Translate("Dirección de la ventana emergente"));
            bar.Children.Add(address); panel.Children.Add(bar); Grid.SetRow(view, 1); panel.Children.Add(view);
            // The WPF WebView2 control closes its containing Window on window.close().
            // A popup must therefore own a separate window, never the application shell.
            var popupWindow = new Window
            {
                Owner = Window.GetWindow(this), Title = Store.Name,
                Content = panel, Width = 1000, Height = 760, MinWidth = 480, MinHeight = 360,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            DialogWindowAppearance.Apply(popupWindow);
            popupWindow.Closed += (_, _) => Dispatcher.BeginInvoke(new Action(() => { if (!_disposed) ClosePopup(popup); }));
            _popups.Add((view, popupWindow)); popupWindow.Show();
            // Preserve window.opener and the original profile for federated sign-in.
            await view.EnsureCoreWebView2Async(_environment).WaitAsync(TimeSpan.FromSeconds(20), _lifetime.Token);
            if (_disposed || !_popups.Any(p => p.View == popup)) return;
            await ConfigureAsync(view);
            if (_disposed || !_popups.Any(p => p.View == popup)) return;
            var core = view.CoreWebView2;
            core.SourceChanged += (_, _) =>
            {
                if (!_disposed && _popups.Any(p => p.View == popup)) address.Text = core.Source;
            };
            e.NewWindow = core;
            view.Focus(); Changed?.Invoke();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (view is not null && !_disposed) ClosePopup(view);
            ReportPopupFailure(error);
        }
        finally
        {
            try { deferral.Dispose(); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException)
            { ReportPopupFailure(error); }
        }
    }

    private void ReportPopupFailure(Exception error)
    {
        if (_disposed) return;
        // Do not persist OAuth addresses, cookies, or exception messages containing them.
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "Logs", "storefront-popup-error.log");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, $"{DateTimeOffset.UtcNow:O} {Store.Id} {error.GetType().Name} 0x{error.HResult:X8}");
        }
        catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
        Notice?.Invoke("No se pudo abrir la ventana. Prueba en el navegador externo.");
    }

    public void ClosePopup() { if (_popups.Count > 0) ClosePopup(_popups[^1].View); }
    private void ClosePopup(WebView2CompositionControl view)
    {
        var index = _popups.FindIndex(p => p.View == view);
        if (index < 0) return;
        for (var i = _popups.Count - 1; i >= index; i--)
        {
            var popup = _popups[i]; _popups.RemoveAt(i);
            popup.Window.Close();
            try { popup.View.Dispose(); }
            catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException) { ReportPopupFailure(error); }
        }
        if (_disposed) return;
        ActiveView.Focus(); Changed?.Invoke(); PageCompleted?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _readyCore = null; _lifetime.Cancel();
        foreach (var popup in _popups) { popup.Window.Close(); popup.View.Dispose(); }
        _popups.Clear(); View.Dispose(); Children.Clear(); _profileLease.Dispose(); _lifetime.Dispose();
        Changed = null; Notice = null; PageCompleted = null; TextFieldFocusChanged = null;
    }
}
