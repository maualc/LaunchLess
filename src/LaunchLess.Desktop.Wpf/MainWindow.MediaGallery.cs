using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private MediaGalleryService? _mediaGalleryService;
    private readonly DispatcherTimer _mediaGalleryDebounce = new() { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _steamArtworkTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly HashSet<(long Id, string? StableId, string Title)> _searchedSteamArtwork = [];
    private bool _loadingSteamArtwork;
    private readonly MediaGallerySelectionGate _mediaGallerySelectionGate = new();
    private CancellationTokenSource? _selectedTitleLogoCancellation;
    private IReadOnlyList<GameMediaEntry> _desktopGalleryEntries = Array.Empty<GameMediaEntry>();

    private void InitializeMediaGallery()
    {
        _mediaGalleryService = new MediaGalleryService(_store, _viewModel.MediaPolicy, _viewModel.MediaJobs,
            new SteamStoreScreenshotProvider(), new IgdbMetadataProvider(new IgdbCredentialStore(_store)));
        _viewModel.PropertyChanged += MediaGalleryViewModel_PropertyChanged;
        _viewModel.Games.CollectionChanged += SteamArtworkLibraryChanged;
        _viewModel.DesktopSidebarGames.CollectionChanged += SteamArtworkLibraryChanged;
        _steamArtworkTimer.Tick += SteamArtworkTimer_Tick;
        _mediaGalleryDebounce.Tick += MediaGalleryDebounce_Tick;
        if (_viewModel.SelectedGame is not null)
        {
            ScheduleMediaGalleryLoad();
            ScheduleSelectedGameTitleLogoLoad();
        }
        InitializePersonalCaptures();
    }

    internal void SetMediaGalleryServiceForTests(MediaGalleryService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        CancelSelectedGameTitleLogoLoad();
        _mediaGalleryService?.Dispose();
        _mediaGalleryService = service;
        ScheduleSelectedGameTitleLogoLoad();
    }

    private void StartSteamArtworkTimer()
    {
        if (_desktopLoaded.Task.IsCompletedSuccessfully && !_exitCancellation.IsCancellationRequested) _steamArtworkTimer.Start();
    }

    private void DisposeMediaGallery()
    {
        StopDesktopMediaStageTrailer();
        CancelSelectedGameTitleLogoLoad();
        _viewModel.PropertyChanged -= MediaGalleryViewModel_PropertyChanged;
        _viewModel.Games.CollectionChanged -= SteamArtworkLibraryChanged;
        _viewModel.DesktopSidebarGames.CollectionChanged -= SteamArtworkLibraryChanged;
        _steamArtworkTimer.Stop();
        _steamArtworkTimer.Tick -= SteamArtworkTimer_Tick;
        _mediaGalleryDebounce.Stop();
        _mediaGalleryDebounce.Tick -= MediaGalleryDebounce_Tick;
        _mediaGallerySelectionGate.Dispose();
        _mediaGalleryService?.Dispose();
        _mediaGalleryService = null;
        DisposePersonalCaptures();
        _desktopGalleryEntries = Array.Empty<GameMediaEntry>();
    }

    private void MediaGalleryViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is "SelectedGame" or "SelectedGameCopy")
            ScheduleMediaGalleryLoad();
        if (e.PropertyName is "SelectedGame" or "IsLibraryHome")
            ScheduleSelectedGameTitleLogoLoad();
    }

    private void CancelSelectedGameTitleLogoLoad()
    {
        var previous = _selectedTitleLogoCancellation;
        _selectedTitleLogoCancellation = null;
        if (previous is null) return;
        try { previous.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void ScheduleSelectedGameTitleLogoLoad()
    {
        CancelSelectedGameTitleLogoLoad();
        if (_viewModel.IsLibraryHome || _viewModel.SelectedGame is not { } game
            || _controllerWindow is not null || _mediaGalleryService is not { } service)
            return;
        if (game.IsUserAdded)
        {
            if (!MediaGalleryService.NeedsUserAddedSteamArtwork(game)) return;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(game.LogoSource)) return;
            if (service.GetCachedTitleLogoPath(game) is { } cachedPath)
            {
                _viewModel.SetSelectedGameResolvedLogo(game.Id, cachedPath);
                return;
            }
            if (service.IsTitleLogoKnownAbsent(game)) return;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _selectedTitleLogoCancellation = cts;
        _ = LoadSelectedGameTitleLogoAsync(game, cts);
    }

    private async Task LoadSelectedGameTitleLogoAsync(Game game, CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            await Task.Delay(150, token);
            if (token.IsCancellationRequested || _viewModel.IsLibraryHome || _viewModel.SelectedGame?.Id != game.Id
                || _mediaGalleryService is not { } service) return;
            if (game.IsUserAdded)
            {
                var updated = await service.EnsureUserAddedSteamArtworkAsync(game, _viewModel.SelectedGameCopy, token);
                if (!token.IsCancellationRequested && _viewModel.SelectedGame?.Id == game.Id && !ReferenceEquals(updated, game))
                    await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
                return;
            }
            var logoPath = await service.FindTitleLogoAsync(game, token);
            if (token.IsCancellationRequested || _viewModel.IsLibraryHome || _viewModel.SelectedGame?.Id != game.Id
                || string.IsNullOrWhiteSpace(logoPath)) return;
            _viewModel.SetSelectedGameResolvedLogo(game.Id, logoPath);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MainWindow.MediaGallery", "MainWindow.MediaGallery suppressed exception", diagnosticError); }
        finally
        {
            if (ReferenceEquals(_selectedTitleLogoCancellation, cts)) _selectedTitleLogoCancellation = null;
            cts.Dispose();
        }
    }

    private void OpenMediaSettings()
    {
        MainPages.SelectedItem = SettingsTab;
        SettingsCategoryList.SelectedItem = SettingsCategoryList.Items.OfType<ListBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, "media", StringComparison.Ordinal));
    }

    private void ScheduleMediaGalleryLoad()
    {
        _mediaGalleryDebounce.Stop();
        _mediaGallerySelectionGate.Cancel();
        _desktopGalleryEntries = Array.Empty<GameMediaEntry>();
        ClearDesktopMediaStageScreenshots();
        if (_viewModel.SelectedGame is not null) _mediaGalleryDebounce.Start();
    }

    private async void MediaGalleryDebounce_Tick(object? sender, EventArgs e)
    {
        _mediaGalleryDebounce.Stop();
        var game = _viewModel.SelectedGame;
        if (game is null || _mediaGalleryService is null) return;
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var cancellation = BeginMediaGalleryRequest(game.Id);
            try { await LoadDesktopGalleryAsync(game, _viewModel.SelectedGameCopy, cancellation, tryNetwork: true); }
            finally { EndMediaGalleryRequest(cancellation); }
        }, "MediaGallery");
    }

    private CancellationToken BeginMediaGalleryRequest(long gameId) => _mediaGallerySelectionGate.Begin(gameId, _exitCancellation.Token);

    private void EndMediaGalleryRequest(CancellationToken cancellation) => _mediaGallerySelectionGate.Complete(cancellation);

    private async Task LoadDesktopGalleryAsync(Game game, GameCopy? copy, CancellationToken cancellationToken, bool tryNetwork)
    {
        var service = _mediaGalleryService;
        if (service is null) return;
        try
        {
            var result = await service.GetCachedAsync(game.Id, cancellationToken);
            if (!IsCurrentGallerySelection(game.Id, cancellationToken)) return;
            var settings = tryNetwork ? await _viewModel.MediaPolicy.LoadAsync(cancellationToken) : null;
            if (!IsCurrentGallerySelection(game.Id, cancellationToken)) return;
            var willFetchOnline = tryNetwork && settings?.Images.NetworkMode == MediaNetworkMode.OnSelection;
            await RenderDesktopGalleryAsync(game.Id, result, cancellationToken, loaded: !willFetchOnline);

            if (!willFetchOnline) return;

            var online = await service.LoadAsync(game, copy, MediaRequestTrigger.Selection, cancellationToken, preferSteam: true);
            if (!IsCurrentGallerySelection(game.Id, cancellationToken)) return;
            await RenderDesktopGalleryAsync(game.Id, online, cancellationToken, loaded: true);
            if (online.UpdatedArtworkGame is not null && IsCurrentGallerySelection(game.Id, cancellationToken))
                await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
            else
                await RefreshSelectedSteamArtworkAsync(game, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrentGallerySelection(game.Id, cancellationToken) && _desktopGalleryEntries.Count == 0)
                UpdateDesktopMediaStageScreenshots(game.Id, [], [], loaded: true);
        }
    }

    private bool IsCurrentGallerySelection(long gameId, CancellationToken cancellationToken) =>
        _mediaGallerySelectionGate.IsCurrent(gameId, cancellationToken) && !_exitCancellation.IsCancellationRequested
        && _viewModel.SelectedGame?.Id == gameId;

    private async Task RenderDesktopGalleryAsync(long gameId, MediaGalleryLoadResult result, CancellationToken cancellationToken, bool loaded = true)
    {
        var service = _mediaGalleryService;
        if (service is null || _viewModel.SelectedGame?.Id != gameId || cancellationToken.IsCancellationRequested) return;
        var visible = new List<GameMediaEntry>();
        var thumbnails = new List<BitmapSource>();
        foreach (var entry in result.Entries)
        {
            if (entry.Asset.Kind != GameMediaKind.PromotionalScreenshot
                || entry.Asset.Availability != MediaAvailability.LocalReady || string.IsNullOrWhiteSpace(entry.Asset.LocalPath)
                || !File.Exists(entry.Asset.LocalPath)) continue;
            try
            {
                var path = await service.GetThumbnailPathAsync(entry.Asset, 360, cancellationToken);
                if (!IsCurrentGallerySelection(gameId, cancellationToken)) return;
                var bitmap = LoadGalleryBitmap(path, 360);
                if (bitmap is null) continue;
                visible.Add(entry);
                thumbnails.Add(bitmap);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }

        if (!IsCurrentGallerySelection(gameId, cancellationToken)) return;
        _desktopGalleryEntries = visible;
        UpdateDesktopMediaStageScreenshots(gameId, visible, thumbnails, loaded);
    }

    private static BitmapSource? LoadGalleryBitmap(string path, int decodeWidth)
    {
        if (!File.Exists(path)) return null;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache;
        bitmap.DecodePixelWidth = decodeWidth;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private async Task RefreshSelectedSteamArtworkAsync(Game game, CancellationToken cancellationToken)
    {
        if (game.MediaSteamAppId is not null || game.HasSteamCopy || !game.CanUseSteamArtworkFallback
            || MediaGalleryService.NeedsUserAddedSteamArtwork(game) || !IsCurrentGallerySelection(game.Id, cancellationToken)) return;
        var sources = await _store.GetMediaSourcesAsync(game.Id, cancellationToken);
        if (sources.Any(source => source.Provider == "Steam") && IsCurrentGallerySelection(game.Id, cancellationToken))
            await _viewModel.RefreshAsync(_exitCancellation.Token, preserveGallery: true);
    }

    private void SteamArtworkLibraryChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        StartSteamArtworkTimer();

    private static bool NeedsBackgroundArtworkLookup(Game game) =>
        (game.ArtworkSource is null || game.HeroArtworkSource is null)
        && ((game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
            || game.Copies.Any(copy => copy is { Store: "GOG", IsRetired: false }
                && (GameArtworkResolver.StoreCover(copy) is null || GameArtworkResolver.StoreBackground(copy) is null)));

    private async void SteamArtworkTimer_Tick(object? sender, EventArgs e)
    {
        _steamArtworkTimer.Stop();
        if (_loadingSteamArtwork || _exitCancellation.IsCancellationRequested || _mediaGalleryService is not { } gallery) return;
        const int batchSize = 8;
        var games = _viewModel.Games.Concat(_viewModel.DesktopSidebarGames)
            .DistinctBy(game => game.Id)
            .Where(game => NeedsBackgroundArtworkLookup(game)
                && !_searchedSteamArtwork.Contains((game.Id, game.StableId, game.Title)))
            .Take(batchSize).ToArray();
        if (games.Length == 0) return;

        var token = _exitCancellation.Token;
        var matched = false;
        _loadingSteamArtwork = true;
        try
        {
            var continueSearch = true;
            foreach (var game in games)
            {
                try
                {
                    var found = false;
                    if (game.CanUseSteamArtworkFallback && !game.HasSteamCopy && game.MediaSteamAppId is null)
                    {
                        var copy = game.Copies.FirstOrDefault(copy => !copy.IsRetired && !string.IsNullOrWhiteSpace(copy.SourceTitle));
                        found = await gallery.ResolveSteamArtworkAsync(game, copy, token) is not null;
                    }
                    if (!found && game.Copies.FirstOrDefault(copy => copy is { Store: "GOG", IsRetired: false }
                        && (GameArtworkResolver.StoreCover(copy) is null || GameArtworkResolver.StoreBackground(copy) is null)) is { } gogCopy)
                        found = await gallery.ResolveGogArtworkAsync(gogCopy, token) is not null;
                    matched |= found;
                }
                catch (Exception error) when (error is MediaPolicyDeniedException
                    || error is OperationCanceledException and not { InnerException: TimeoutException })
                {
                    continueSearch = false;
                    break;
                }
                catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                    or InvalidOperationException or SqliteException or OperationCanceledException) { }
                _searchedSteamArtwork.Add((game.Id, game.StableId, game.Title));
            }
            if (matched && !token.IsCancellationRequested)
            {
                if (_hoverCard is not null) _hoverRefreshArtworkOnClose = true;
                else await _viewModel.RefreshAsync(token, preserveGallery: true);
            }
            if (continueSearch && !token.IsCancellationRequested)
                _steamArtworkTimer.Start();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _loadingSteamArtwork = false;
        }
    }

    private void OpenDesktopGalleryViewer(IReadOnlyList<GameMediaEntry> entries, int initialIndex, IInputElement opener)
    {
        if (entries.Count == 0 || initialIndex < 0 || initialIndex >= entries.Count) return;
        MuteDesktopMediaStageAudio();
        var viewer = new Window
        {
            Owner = this,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            WindowState = WindowState.Maximized,
            ShowInTaskbar = false,
            Title = LocalizationService.Translate("MediaGalleryTab"),
            FontFamily = FontFamily,
            FontSize = 18
        };
        viewer.SetResourceReference(Window.BackgroundProperty, "CanvasBrush");
        viewer.SetResourceReference(Window.ForegroundProperty, "TextBrush");

        var layout = new Grid { Margin = new Thickness(28) };
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var counter = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        header.Children.Add(counter);
        layout.Children.Add(header);

        var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch };
        Grid.SetRow(image, 1); layout.Children.Add(image);
        var controls = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controls.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var previous = CreateGalleryViewerButton("MediaGalleryPrevious");
        var next = CreateGalleryViewerButton("MediaGalleryNext");
        controls.Children.Add(previous);
        Grid.SetColumn(next, 2); controls.Children.Add(next);
        Grid.SetRow(controls, 2); layout.Children.Add(controls);
        viewer.Content = layout;
        DialogWindowAppearance.UseTitleBar(viewer);

        var navigation = new MediaGalleryNavigation(entries.Count, initialIndex);
        void ShowCurrent()
        {
            image.Source = null;
            var item = entries[navigation.Index];
            counter.Text = LocalizationService.FormatKey("MediaGalleryCounter", navigation.Index + 1, entries.Count);
            previous.IsEnabled = navigation.CanMovePrevious;
            next.IsEnabled = navigation.CanMoveNext;
            var path = item.Asset.LocalPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try { image.Source = LoadGalleryBitmap(path, Math.Clamp((int)(viewer.ActualWidth * 1.8), 1000, 3200)); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
                { counter.Text = LocalizationService.Translate("MediaGalleryUnavailable"); }
            }
            else counter.Text = LocalizationService.Translate("MediaGalleryUnavailable");
        }
        previous.Click += (_, _) => { if (navigation.MovePrevious()) ShowCurrent(); };
        next.Click += (_, _) => { if (navigation.MoveNext()) ShowCurrent(); };
        viewer.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Left) { navigation.MovePrevious(); ShowCurrent(); args.Handled = true; }
            else if (args.Key == Key.Right) { navigation.MoveNext(); ShowCurrent(); args.Handled = true; }
            else if (args.Key is Key.Escape or Key.Back) { viewer.Close(); args.Handled = true; }
        };
        viewer.Closed += (_, _) =>
        {
            image.Source = null;
            if (opener is FrameworkElement element && element.IsVisible && element.IsEnabled)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => element.Focus()));
            else Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => FindMediaGalleryControl<Button>("DesktopGameReturnButton")?.Focus()));
        };
        viewer.Loaded += (_, _) =>
        {
            ShowCurrent();
            (viewer.Template.FindName("DialogCloseButton", viewer) as Button)?.Focus();
        };
        viewer.ShowDialog();
    }

    private Button CreateGalleryViewerButton(string resourceKey)
    {
        var button = new Button { Content = LocalizationService.Translate(resourceKey), MinWidth = 130, MinHeight = 48,
            Margin = new Thickness(6, 0, 6, 0), Padding = new Thickness(14, 8, 14, 8) };
        button.SetResourceReference(Control.StyleProperty, "SecondaryButton");
        return button;
    }

    private T? FindMediaGalleryControl<T>(string name) where T : FrameworkElement
    {
        if (SelectedGameContent is null || !SelectedGameContent.IsLoaded || SelectedGameContent.ContentTemplate is not { } template) return null;
        SelectedGameContent.ApplyTemplate();
        var presenter = FindGalleryTemplatePresenter(SelectedGameContent, template);
        return presenter is null ? null : template.FindName(name, presenter) as T;
    }

    private static ContentPresenter? FindGalleryTemplatePresenter(DependencyObject root, DataTemplate template)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ContentPresenter presenter && ReferenceEquals(presenter.ContentTemplate, template)) return presenter;
            var nested = FindGalleryTemplatePresenter(child, template);
            if (nested is not null) return nested;
        }
        return null;
    }
}
