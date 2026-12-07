using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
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

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private StackPanel? _desktopDescriptionHost;
    private CancellationTokenSource? _desktopDescriptionRequest;
    private WebView2CompositionControl? _desktopDescriptionView;
    private (long GameId, uint AppId, string Language, string Country, bool Videos)? _desktopDescriptionRenderedKey;
    private Task<CoreWebView2Environment>? _desktopDescriptionEnvironment;
    private readonly Dictionary<(uint AppId, string Language, string Country), (DateTimeOffset At, string Html)> _desktopDescriptions = [];

    private async Task PreloadFavoriteGameDetailsAsync(CancellationToken token)
    {
        try
        {
            var favorites = _viewModel.Games.Where(game => game.IsFavorite && !game.IsHidden).ToArray();
            if (favorites.Length == 0) return;

            var policy = await _viewModel.MediaPolicy.LoadAsync(token);
            var canLoadImages = policy.Images is { NetworkMode: MediaNetworkMode.OnSelection, AllowPersistentDownloads: true };
            var canStreamImages = policy.Images is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true };
            var canStreamTrailers = policy.Trailers is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true };
            if (!canLoadImages && !canStreamImages && !canStreamTrailers) return;

            var language = LocalizationService.SteamLanguage;
            var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;

            foreach (var game in favorites)
            {
                token.ThrowIfCancellationRequested();
                var copy = game.SourceCopies.FirstOrDefault(item => item.Store == "Steam" && !item.IsRetired)
                    ?? game.SourceCopies.FirstOrDefault(item => !item.IsRetired);

                if (canLoadImages && _mediaGalleryService is { } gallery)
                {
                    try { await gallery.LoadAsync(game, copy, MediaRequestTrigger.Selection, token, includeEpicStore: true, preferSteam: true); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch (MediaPolicyDeniedException) { }
                    catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.GameDescription", "MainWindow.GameDescription suppressed exception", diagnosticError); }
                }

                if (canStreamImages && ResolveDesktopSteamAppId(game, copy, null!, null) is { } appId)
                {
                    var key = (appId, language, country);
                    if (!_desktopDescriptions.TryGetValue(key, out var existing) || DateTimeOffset.UtcNow - existing.At > TimeSpan.FromMinutes(45))
                    {
                        try
                        {
                            var data = await _steamApi.GetStoreMetadataAsync(appId, token);
                            if (data?.DescriptionHtml is { Length: > 0 and <= 150_000 } html)
                            {
                                if (_desktopDescriptions.Count >= 64)
                                    _desktopDescriptions.Remove(_desktopDescriptions.MinBy(pair => pair.Value.At).Key);
                                _desktopDescriptions[key] = (DateTimeOffset.UtcNow, html);
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.GameDescription", "MainWindow.GameDescription suppressed exception", diagnosticError); }
                    }
                }

                if (canStreamTrailers && _steamTrailerPlaybackService is { } trailers)
                {
                    await trailers.PreloadTrailerCatalogAsync(game, copy, token);
                }

                await Task.Delay(120, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.GameDescription", "MainWindow.GameDescription suppressed exception", diagnosticError); }
    }

    private void DesktopGameDescription_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel host || ReferenceEquals(_desktopDescriptionHost, host)) return;
        _desktopDescriptionHost = host;
        host.IsVisibleChanged += DesktopDescription_IsVisibleChanged;
        _viewModel.PropertyChanged += DesktopDescription_PropertyChanged;
        _viewModel.MediaPolicy.Changed += DesktopDescription_PolicyChanged;
        SyncDesktopDescriptionVisibility();
    }

    private void DesktopGameDescription_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _desktopDescriptionHost)) return;
        _desktopDescriptionHost.IsVisibleChanged -= DesktopDescription_IsVisibleChanged;
        _viewModel.PropertyChanged -= DesktopDescription_PropertyChanged;
        _viewModel.MediaPolicy.Changed -= DesktopDescription_PolicyChanged;
        ClearDesktopDescription();
        _desktopDescriptionHost = null;
    }

    private void DesktopDescription_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        SyncDesktopDescriptionVisibility();

    private void DesktopDescription_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsLibraryHome) or nameof(MainViewModel.SelectedPageIndex))
        {
            SyncDesktopDescriptionVisibility();
            return;
        }
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameMetadata)
            or nameof(MainViewModel.SelectedGameCopy) or nameof(MainViewModel.SelectedMetadataDescription)
            or nameof(MainViewModel.SelectedGameSteamAppId))
            QueueDesktopDescription();
    }

    private void DesktopDescription_PolicyChanged(MediaSettingsSnapshot _) => QueueDesktopDescription();

    private bool ShouldShowDesktopDescription() =>
        _desktopDescriptionHost is { IsLoaded: true, IsVisible: true }
        && IsVisible && WindowState != WindowState.Minimized
        && _controllerWindow is null
        && !_viewModel.IsLibraryHome && _viewModel.SelectedPageIndex == 0;

    private void SyncDesktopDescriptionVisibility()
    {
        if (!ShouldShowDesktopDescription()) ClearDesktopDescription();
        else QueueDesktopDescription();
    }

    private void QueueDesktopDescription()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!ShouldShowDesktopDescription()) { ClearDesktopDescription(); return; }
            if (_desktopDescriptionHost is { IsLoaded: true } host) RefreshDesktopDescription(host);
        }));
    }

    private uint? DesktopSteamAppId(Game game) =>
        ResolveDesktopSteamAppId(
            game,
            _viewModel.SelectedGameCopy,
            _viewModel.SelectedGameMetadata,
            _viewModel.SelectedGame?.Id == game.Id ? _viewModel.SelectedGameSteamAppId : null);

    internal static uint? ResolveDesktopSteamAppId(
        Game game,
        GameCopy? selectedCopy,
        GameMetadataSnapshot metadata,
        uint? resolvedAppId = null)
    {
        static bool TryParseAppId(string? value, out uint id)
        {
            id = 0;
            return !string.IsNullOrWhiteSpace(value)
                && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id)
                && id > 0;
        }

        if (selectedCopy is { Store: "Steam", IsRetired: false } && selectedCopy.GameId == game.Id && TryParseAppId(selectedCopy.ExternalId, out var selectedId))
            return selectedId;
        var ids = game.SourceCopies.Where(copy => copy.Store == "Steam" && !copy.IsRetired)
            .Select(copy => copy.ExternalId).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (ids.Length == 1 && TryParseAppId(ids[0], out var appId)) return appId;
        if (metadata.GameId == game.Id && metadata.AssociatedProvider == "Steam"
            && metadata.AssociationApprovedAtUtc is not null
            && TryParseAppId(metadata.AssociatedExternalId, out var associated))
            return associated;
        if (resolvedAppId is > 0)
            return resolvedAppId;
        if (metadata.GameId == game.Id)
        {
            foreach (var field in metadata.Fields.Values)
            {
                if (field.Source == MetadataFieldSource.Steam && TryParseAppId(field.ProviderId, out var fieldAppId))
                    return fieldAppId;
            }
        }
        return TryParseAppId(game.MediaSteamAppId, out var mediaAppId) ? mediaAppId : null;
    }

    private void ClearDesktopDescription()
    {
        _desktopDescriptionRequest?.Cancel();
        _desktopDescriptionRequest = null;
        _desktopDescriptionRenderedKey = null;
        if (_desktopDescriptionView is not { } view) return;
        _desktopDescriptionView = null;
        _desktopDescriptionHost?.Children.Remove(view);
        view.Dispose();
        if (_desktopDescriptionHost is { Children.Count: > 0 } && _desktopDescriptionHost.Children[0] is FrameworkElement fallback)
            fallback.Visibility = Visibility.Visible;
    }

    internal static bool ShouldAllowDescriptionNavigation(bool allowInitialDocument, bool isUserInitiated, bool isRedirected, string? uri) =>
        allowInitialDocument && !isUserInitiated && !isRedirected && !string.IsNullOrEmpty(uri)
        && (string.Equals(uri, "about:blank", StringComparison.OrdinalIgnoreCase)
            || uri.StartsWith("data:text/html;", StringComparison.OrdinalIgnoreCase));

    internal static bool IsTrustedDescriptionMessageSource(string? source) =>
        !string.IsNullOrEmpty(source)
        && (string.Equals(source, "about:blank", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("data:text/html;", StringComparison.OrdinalIgnoreCase));

    private async void RefreshDesktopDescription(StackPanel host)
    {
        if (!ShouldShowDesktopDescription() || _viewModel.SelectedGame is not { } game || DesktopSteamAppId(game) is not { } appId)
        {
            ClearDesktopDescription();
            return;
        }
        var metadata = _viewModel.SelectedGameMetadata;
        if (metadata.GameId == game.Id && metadata.Fields.TryGetValue(GameMetadataField.Description, out var field)
            && (field.IsManualOverride || field.Source is MetadataFieldSource.Manual or MetadataFieldSource.Igdb or MetadataFieldSource.Itch or MetadataFieldSource.Xbox))
        {
            ClearDesktopDescription();
            return;
        }

        var language = LocalizationService.SteamLanguage;
        var country = LocalizationService.ProviderRegion.TwoLetterISORegionName;
        var existingRendered = _desktopDescriptionRenderedKey;
        if (_desktopDescriptionView is not null
            && existingRendered is { } rendered
            && rendered.GameId == game.Id && rendered.AppId == appId
            && rendered.Language == language && rendered.Country == country)
        {
            try
            {
                var currentPolicy = await _viewModel.MediaPolicy.LoadAsync(_exitCancellation.Token);
                if (!ReferenceEquals(host, _desktopDescriptionHost) || !ShouldShowDesktopDescription() || _viewModel.SelectedGame?.Id != game.Id) return;
                var currentVideos = currentPolicy.Trailers is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true };
                if (currentPolicy.Images is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true }
                    && rendered.Videos == currentVideos)
                    return;
            }
            catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { return; }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or Microsoft.Data.Sqlite.SqliteException) { }
        }

        ClearDesktopDescription();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _desktopDescriptionRequest = request;
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(host, _desktopDescriptionHost)
            && ShouldShowDesktopDescription() && _viewModel.SelectedGame?.Id == game.Id;
        try
        {
            await Task.Delay(100, token);
            var policy = await _viewModel.MediaPolicy.LoadAsync(token);
            if (!Current() || policy.Images is not { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true }) return;
            var allowVideos = policy.Trailers is { NetworkMode: MediaNetworkMode.OnSelection, AllowStreaming: true };
            var key = (appId, language, country);
            if (!_desktopDescriptions.TryGetValue(key, out var cached) || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromMinutes(45))
            {
                var data = await _steamApi.GetStoreMetadataAsync(appId, token);
                if (!Current() || data?.DescriptionHtml is not { Length: > 0 and <= 150_000 } html) return;
                cached = (DateTimeOffset.UtcNow, html);
                if (_desktopDescriptions.Count >= 64) _desktopDescriptions.Remove(_desktopDescriptions.MinBy(pair => pair.Value.At).Key);
                _desktopDescriptions[key] = cached;
            }
            var fragment = SteamDescriptionMarkup.Build(cached.Html, allowVideos);
            if (!Current() || string.IsNullOrWhiteSpace(fragment)) return;

            var view = new WebView2CompositionControl
            {
                Height = 1,
                Margin = new Thickness(0, 10, 0, 0),
                DefaultBackgroundColor = System.Drawing.Color.Transparent
            };
            view.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
            _desktopDescriptionView = view;
            _desktopDescriptionRenderedKey = (game.Id, appId, language, country, allowVideos);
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
            var allowInitialDocument = true;
            core.NavigationStarting += (_, args) =>
            {
                var allow = ShouldAllowDescriptionNavigation(allowInitialDocument, args.IsUserInitiated, args.IsRedirected, args.Uri);
                if (allow && args.Uri.StartsWith("data:text/html;", StringComparison.OrdinalIgnoreCase))
                    allowInitialDocument = false;
                args.Cancel = !allow;
            };
            core.NavigationCompleted += (_, _) => allowInitialDocument = false;
            core.WebMessageReceived += (_, args) =>
            {
                if (!ReferenceEquals(view, _desktopDescriptionView) || !IsTrustedDescriptionMessageSource(args.Source)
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
            main { display:flow-root; overflow-wrap:anywhere; text-align:justify; text-justify:inter-word; }
            main > :first-child { margin-top:0; }
            main > :last-child { margin-bottom:0; }
            p { margin:0 0 10px 0; text-align:justify; text-justify:inter-word; }
            li,blockquote { text-align:justify; text-justify:inter-word; }
            img[hidden] { display:none; }
            img,video { display:block; max-width:100%; height:auto; margin:12px auto; border-radius:4px; }
            video { pointer-events:none; user-select:none; }
            video::-webkit-media-controls { display:none !important; }
            p > img:first-child, p > video:first-child { margin-top:0; }
            h1,h2,h3,h4 { color:{{accent}}; margin:14px 0 8px 0; text-align:left; } pre { white-space:pre-wrap; text-align:left; }
            </style></head><body><main>{{fragment}}</main>
            <script nonce="{{nonce}}">
            const content = document.querySelector('main');
            const reportHeight = () => chrome.webview.postMessage(Math.max(content.getBoundingClientRect().height, content.scrollHeight));
            const ensureLooping = video => {
              video.muted = true;
              video.defaultMuted = true;
              video.loop = true;
              video.controls = false;
              video.play().catch(() => {});
            };
            const startVideos = () => {
              for (const video of content.querySelectorAll('video')) ensureLooping(video);
            };
            content.addEventListener('error', event => {
              if (event.target.tagName === 'IMG') { event.target.hidden = true; reportHeight(); }
            }, true);
            content.addEventListener('loadedmetadata', event => {
              if (event.target.tagName === 'VIDEO') { ensureLooping(event.target); reportHeight(); }
            }, true);
            content.addEventListener('canplay', event => {
              if (event.target.tagName === 'VIDEO') ensureLooping(event.target);
            }, true);
            content.addEventListener('load', reportHeight, true);
            window.addEventListener('load', () => { startVideos(); reportHeight(); });
            new ResizeObserver(reportHeight).observe(content);
            startVideos();
            </script></body></html>
            """;
    }
}
