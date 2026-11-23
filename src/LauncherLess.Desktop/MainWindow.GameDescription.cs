using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Web.WebView2.Wpf;
using Microsoft.Web.WebView2.Core;
using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private StackPanel? _desktopDescriptionHost;
    private CancellationTokenSource? _desktopDescriptionRequest;
    private WebView2CompositionControl? _desktopDescriptionView;
    private Task<CoreWebView2Environment>? _desktopDescriptionEnvironment;
    private readonly Dictionary<(uint AppId, string Language, string Country), (DateTimeOffset At, string Html)> _desktopDescriptions = [];

    private void DesktopGameDescription_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel host || ReferenceEquals(_desktopDescriptionHost, host)) return;
        _desktopDescriptionHost = host;
        _viewModel.PropertyChanged += DesktopDescription_PropertyChanged;
        _viewModel.MediaPolicy.Changed += DesktopDescription_PolicyChanged;
        QueueDesktopDescription();
    }

    private void DesktopGameDescription_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _desktopDescriptionHost)) return;
        _viewModel.PropertyChanged -= DesktopDescription_PropertyChanged;
        _viewModel.MediaPolicy.Changed -= DesktopDescription_PolicyChanged;
        ClearDesktopDescription();
        _desktopDescriptionHost = null;
    }

    private void DesktopDescription_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameMetadata)
            or nameof(MainViewModel.SelectedGameCopy) or nameof(MainViewModel.SelectedMetadataDescription))
            QueueDesktopDescription();
    }

    private void DesktopDescription_PolicyChanged(MediaSettingsSnapshot _) => QueueDesktopDescription();

    private void QueueDesktopDescription()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_desktopDescriptionHost is { IsLoaded: true } host) RefreshDesktopDescription(host);
        }));
    }

    private uint? DesktopSteamAppId(Game game)
    {
        var selectedCopy = _viewModel.SelectedGameCopy;
        if (selectedCopy is { Store: "Steam", IsRetired: false } && selectedCopy.GameId == game.Id && uint.TryParse(selectedCopy.ExternalId, out var selectedId))
            return selectedId;
        var ids = game.SourceCopies.Where(copy => copy.Store == "Steam" && !copy.IsRetired)
            .Select(copy => copy.ExternalId).Distinct().Take(2).ToArray();
        if (ids.Length == 1 && uint.TryParse(ids[0], out var appId)) return appId;
        var metadata = _viewModel.SelectedGameMetadata;
        return metadata.GameId == game.Id && metadata.AssociatedProvider == "Steam"
            && metadata.AssociationApprovedAtUtc is not null
            && uint.TryParse(metadata.AssociatedExternalId, out var associated) ? associated : null;
    }

    private void ClearDesktopDescription()
    {
        _desktopDescriptionRequest?.Cancel();
        _desktopDescriptionRequest = null;
        if (_desktopDescriptionView is not { } view) return;
        _desktopDescriptionView = null;
        _desktopDescriptionHost?.Children.Remove(view);
        view.Dispose();
        if (_desktopDescriptionHost?.Children[0] is FrameworkElement fallback) fallback.Visibility = Visibility.Visible;
    }

    private async void RefreshDesktopDescription(StackPanel host)
    {
        ClearDesktopDescription();
        if (_viewModel.SelectedGame is not { } game || DesktopSteamAppId(game) is not { } appId) return;
        var metadata = _viewModel.SelectedGameMetadata;
        if (metadata.GameId == game.Id && metadata.Fields.TryGetValue(GameMetadataField.Description, out var field)
            && (field.IsManualOverride || field.Source == MetadataFieldSource.Manual)) return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _desktopDescriptionRequest = request;
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(host, _desktopDescriptionHost)
            && _viewModel.SelectedGame?.Id == game.Id;
        try
        {
            await Task.Delay(100, token);
            var policy = await _viewModel.MediaPolicy.LoadAsync(token);
            if (!Current() || policy.Images is not { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true }) return;
            var key = (appId, LocalizationService.SteamLanguage, LocalizationService.ProviderRegion.TwoLetterISORegionName);
            if (!_desktopDescriptions.TryGetValue(key, out var cached) || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromMinutes(45))
            {
                var data = await _steamApi.GetStoreMetadataAsync(appId, token);
                if (!Current() || data?.DescriptionHtml is not { Length: > 0 and <= 150_000 } html) return;
                cached = (DateTimeOffset.UtcNow, html);
                if (_desktopDescriptions.Count >= 32) _desktopDescriptions.Remove(_desktopDescriptions.MinBy(pair => pair.Value.At).Key);
                _desktopDescriptions[key] = cached;
            }
            var fragment = SteamDescriptionMarkup.Build(cached.Html,
                policy.Trailers is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true });
            if (!Current() || string.IsNullOrWhiteSpace(fragment)) return;

            var view = new WebView2CompositionControl
            {
                Height = 1,
                Margin = new Thickness(0, 10, 0, 0),
                DefaultBackgroundColor = System.Drawing.Color.Transparent
            };
            _desktopDescriptionView = view;
            host.Children.Add(view);
            if (_desktopDescriptionEnvironment is null || _desktopDescriptionEnvironment.IsFaulted)
            {
                var profile = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!, "WebView2", "GameDescription");
                _desktopDescriptionEnvironment = CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            }
            var environment = await _desktopDescriptionEnvironment.WaitAsync(TimeSpan.FromSeconds(15), token);
            if (!Current()) return;
            await view.EnsureCoreWebView2Async(environment).WaitAsync(TimeSpan.FromSeconds(15), token);
            if (!Current()) return;
            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.PermissionRequested += (_, args) => args.State = Microsoft.Web.WebView2.Core.CoreWebView2PermissionState.Deny;
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != "about:blank";
            core.WebMessageReceived += (_, args) =>
            {
                if (!ReferenceEquals(view, _desktopDescriptionView) || args.Source != "about:blank"
                    || !double.TryParse(args.WebMessageAsJson, NumberStyles.Float, CultureInfo.InvariantCulture, out var height)
                    || !double.IsFinite(height) || height is < 1 or > 30_000) return;
                view.Height = Math.Ceiling(height);
                host.Children[0].Visibility = Visibility.Collapsed;
            };
            core.NavigateToString(DesktopDescriptionDocument(fragment, host));
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException or JsonException
            or InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException or System.IO.IOException
            or Microsoft.Web.WebView2.Core.WebView2RuntimeNotFoundException)
        {
            if (Current()) ClearDesktopDescription();
        }
        finally
        {
            if (ReferenceEquals(_desktopDescriptionRequest, request)) _desktopDescriptionRequest = null;
        }
    }

    private static string DesktopDescriptionDocument(string fragment, FrameworkElement host)
    {
        static string ColorValue(object? brush, string fallback) => brush is SolidColorBrush solid
            ? $"#{solid.Color.R:X2}{solid.Color.G:X2}{solid.Color.B:X2}" : fallback;
        var foreground = ColorValue(host.TryFindResource("TextBrush"), "#dedede");
        var accent = ColorValue(host.TryFindResource("AccentBrush"), "#dedede");
        var nonce = Guid.NewGuid().ToString("N");
        var sources = SteamDescriptionMarkup.ContentSources;
        return $$"""
            <!doctype html><html><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src {{sources}}; media-src {{sources}}; style-src 'nonce-{{nonce}}'; script-src 'nonce-{{nonce}}'; base-uri 'none'; form-action 'none'">
            <style nonce="{{nonce}}">
            html,body { margin:0; overflow:hidden; background:transparent; color:{{foreground}}; font:14px/1.55 'Segoe UI',sans-serif; }
            main { display:flow-root; overflow-wrap:anywhere; }
            img[hidden] { display:none; }
            img,video { display:block; max-width:100%; height:auto; margin:12px 0; }
            h1,h2,h3,h4 { color:{{accent}}; } pre { white-space:pre-wrap; }
            </style></head><body><main>{{fragment}}</main>
            <script nonce="{{nonce}}">
            const content = document.querySelector('main');
            content.addEventListener('error', event => {
              if (event.target.tagName === 'IMG') event.target.hidden = true;
            }, true);
            new ResizeObserver(() => chrome.webview.postMessage(content.getBoundingClientRect().height)).observe(content);
            </script></body></html>
            """;
    }
}
