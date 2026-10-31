using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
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
    private readonly List<(WebView2CompositionControl View, Grid Panel)> _popups = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CoreWebView2Environment? _environment;
    private bool _disposed;
    private Task? _initialization;
    private readonly IDisposable _profileLease;
    public StorefrontDefinition Store { get; }
    public string ProfileId { get; }
    public WebView2CompositionControl View { get; } = new();
    public WebView2CompositionControl ActiveView => _popups.LastOrDefault().View ?? View;
    public bool HasPopup => _popups.Count > 0;
    public event Action? Changed;
    public event Action<string>? Notice;
    public event Action? PageCompleted;
    public event Action<bool>? EditableChanged;
    public bool Failed { get; private set; }
    public bool Loading { get; private set; }
    public bool IsBrowserInitialized => _initialization?.IsCompletedSuccessfully == true;

    public StorefrontWebViewHost(StorefrontSessionManager sessions, string provider, string profile)
    {
        _sessions = sessions; Store = StorefrontDefinition.Get(provider); ProfileId = profile;
        _profileLease = WebProfileLifetime.Acquire(provider, profile);
        Children.Add(View);
    }

    public Task InitializeAsync(Uri initial, CancellationToken ct) => _initialization ??= InitializeCoreAsync(initial, ct);

    private async Task InitializeCoreAsync(Uri initial, CancellationToken ct)
    {
        if (!StorefrontDefinition.IsWebUri(initial)) throw new ArgumentException("Dirección no válida.", nameof(initial));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        try
        {
            _environment = await _sessions.EnvironmentAsync(Store.Id, ProfileId).WaitAsync(TimeSpan.FromSeconds(20), linked.Token);
            await View.EnsureCoreWebView2Async(_environment).WaitAsync(TimeSpan.FromSeconds(20), linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            await ConfigureAsync(View);
            linked.Token.ThrowIfCancellationRequested();
            View.CoreWebView2.Navigate(initial.AbsoluteUri);
        }
        catch { Failed = true; Loading = false; throw; }
    }

    private async Task ConfigureAsync(WebView2CompositionControl view)
    {
        var core = view.CoreWebView2;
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
            Failed = true; Loading = false;
            _sessions.InvalidateEnvironment(Store.Id, ProfileId);
            Notice?.Invoke("El navegador dejó de responder. Vuelve a la portada para recuperarlo; no se reenviará ningún formulario.");
            Changed?.Invoke();
        };
        core.NewWindowRequested += (_, e) => OpenPopup(view, e);
        core.WindowCloseRequested += (_, _) => { if (view != View) ClosePopup(view); };
        core.WebMessageReceived += (_, e) => ReadEditable(view, e);
        core.FrameCreated += (_, e) => e.Frame.WebMessageReceived += (_, message) => ReadEditable(view, message);
        await core.AddScriptToExecuteOnDocumentCreatedAsync("(() => { let previous=false; const probe=()=>{ const e=document.activeElement; const tag=(e?.tagName||'').toLowerCase(); const value=!!e&&!e.disabled&&!e.readOnly&&(tag==='textarea'||tag==='input'&&/^(text|search|email|password|tel|url|number)$/i.test(e.type||'text')||e.isContentEditable); if(value!==previous){previous=value;chrome.webview.postMessage(JSON.stringify({type:'editable',value}));}};document.addEventListener('focusin',probe,true);document.addEventListener('focusout',()=>setTimeout(probe,0),true);})();");
    }

    private void ReadEditable(WebView2CompositionControl view, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_disposed || view != ActiveView || !Uri.TryCreate(e.Source, UriKind.Absolute, out var uri) || !StorefrontDefinition.IsWebUri(uri)) return;
        try
        {
            var value = e.TryGetWebMessageAsString();
            if (value.Length > 128) return;
            using var json = JsonDocument.Parse(value);
            if (json.RootElement.TryGetProperty("type", out var type) && type.GetString() == "editable"
                && json.RootElement.TryGetProperty("value", out var editable) && editable.ValueKind is JsonValueKind.True or JsonValueKind.False)
                EditableChanged?.Invoke(editable.GetBoolean());
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException) { }
    }

    private async void OpenPopup(WebView2CompositionControl opener, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (_disposed || _popups.Count >= 4 || _environment is null ||
            (e.Uri != "about:blank" && (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || !StorefrontDefinition.IsWebUri(uri))))
        { Notice?.Invoke("No se pudo abrir la ventana emergente."); return; }
        var deferral = e.GetDeferral();
        var view = new WebView2CompositionControl();
        var panel = new Grid(); panel.SetResourceReference(BackgroundProperty, "CanvasBrush");
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto }); panel.RowDefinitions.Add(new());
        var bar = new DockPanel { Margin = new Thickness(8) };
        var close = new Button { Content = LocalizationService.Translate("Cerrar ventana"), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(12, 0, 0, 0) };
        close.SetResourceReference(StyleProperty, "SecondaryButton");
        AutomationProperties.SetName(close, "Cerrar ventana de acceso o pago");
        close.Click += (_, _) => ClosePopup(view);
        DockPanel.SetDock(close, Dock.Right); bar.Children.Add(close);
        var address = new TextBox { IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center, Text = e.Uri };
        AutomationProperties.SetName(address, "Dirección de la ventana emergente");
        bar.Children.Add(address); panel.Children.Add(bar); Grid.SetRow(view, 1); panel.Children.Add(view);
        _popups.Add((view, panel)); Children.Add(panel);
        try
        {
            // Do not Navigate: NewWindow must receive a fresh core on exactly the opener's environment.
            await view.EnsureCoreWebView2Async(_environment).WaitAsync(TimeSpan.FromSeconds(20), _lifetime.Token);
            if (_disposed || !_popups.Any(p => p.View == view)) return;
            await ConfigureAsync(view);
            view.CoreWebView2.SourceChanged += (_, _) => address.Text = view.CoreWebView2.Source;
            e.NewWindow = view.CoreWebView2;
            view.Focus(); Changed?.Invoke();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        { ClosePopup(view); if (!_disposed) Notice?.Invoke("No se pudo abrir la ventana. Prueba en el navegador externo."); }
        finally
        {
            // Dispose completes the deferral; calling Complete as well completes it twice.
            try { deferral.Dispose(); }
            catch (System.Runtime.InteropServices.COMException) when (_disposed) { }
        }
    }

    public void ClosePopup() { if (_popups.Count > 0) ClosePopup(_popups[^1].View); }
    private void ClosePopup(WebView2CompositionControl view)
    {
        var index = _popups.FindIndex(p => p.View == view);
        if (index < 0) return;
        for (var i = _popups.Count - 1; i >= index; i--)
        { var popup = _popups[i]; _popups.RemoveAt(i); Children.Remove(popup.Panel); popup.View.Dispose(); }
        ActiveView.Focus(); Changed?.Invoke(); PageCompleted?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true; _lifetime.Cancel();
        foreach (var popup in _popups) popup.View.Dispose();
        _popups.Clear(); View.Dispose(); Children.Clear(); _profileLease.Dispose(); _lifetime.Dispose();
        Changed = null; Notice = null; PageCompleted = null; EditableChanged = null;
    }
}
