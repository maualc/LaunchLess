using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _entryWindowed = true;
    private Forms.Screen? _presentationMonitor;
    internal event EventHandler? PresentationRevealed;
    private Grid? _loadingScreen;
    private ProgressBar _loadingProgress = null!;
    private TextBlock _loadingLabel = null!;
    private readonly TaskCompletionSource _loadingPresented = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task LoadingPresented => _loadingPresented.Task;
    private readonly TaskCompletionSource _firstHomeReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task FirstHomeReady => _firstHomeReady.Task;
    private CancellationTokenSource? _loadingCancellation;
    private long _entryRequestedAt;
    private TimeSpan LoadingElapsed => Stopwatch.GetElapsedTime(_entryRequestedAt);
    internal enum PreparationOutcome { Preparing, Complete, Partial, Failed, Canceled }
    internal PreparationOutcome EntryOutcome { get; private set; }
    internal readonly record struct PreparationProgress(string Stage, double Percent, TimeSpan Elapsed);
    internal PreparationProgress EntryProgress { get; private set; }
    private bool _loadingRecovery;
    private long _libraryRevision;
    private readonly Dictionary<string, PreparedLibrary> _preparedLibraries = new();
    private sealed record PreparedLibrary(string Profile, ControllerFilter Filter, bool Partial, bool Compatible, long Revision, IReadOnlyList<Game> Games);

    private void InitializeLoadingScreen()
    {
        _loadingRecovery = false;
        EntryOutcome = PreparationOutcome.Preparing;
        _images.LocalOnly = true;
        var surface = _loadingScreen = new Grid { Background = new SolidColorBrush(Color.FromRgb(240, 241, 243)), Tag = "console-loading" };
        if (SystemParameters.HighContrast) surface.Background = SystemColors.WindowBrush;
        var logo = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/LaunchLess;component/Assets/Brand/launchless-logo.png")),
            Width = 180, Height = 180, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(logo, "LaunchLess"); surface.Children.Add(logo);
        var footer = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(32, 0, 32, 24) };
        _loadingLabel = new TextBlock { FontSize = 16, Foreground = SystemParameters.HighContrast ? SystemColors.WindowTextBrush : Brushes.Black, Margin = new Thickness(0, 0, 0, 12) };
        _loadingProgress = new ProgressBar { Height = 6, Minimum = 0, Maximum = 100, Foreground = SystemParameters.HighContrast ? SystemColors.HighlightBrush : Brushes.DimGray, Background = SystemParameters.HighContrast ? SystemColors.ControlBrush : Brushes.LightGray };
        AutomationProperties.SetName(_loadingProgress, LocalizationService.TranslateKey("ConsolePreparing"));
        footer.Children.Add(_loadingLabel); footer.Children.Add(_loadingProgress); surface.Children.Add(footer);
        Panel.SetZIndex(surface, int.MaxValue); _root.Children.Add(surface);
        ReportLoading("ConsolePreparing", 0);
    }

    private void LoadingLibraryChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        ++_libraryRevision; _preparedLibraries.Clear();
    }

    private void ReportLoading(string stage, double progress)
    {
        if (EntryProgress.Stage != stage) Trace.WriteLine($"Console preparation {stage}: {LoadingElapsed.TotalMilliseconds:F0} ms");
        EntryProgress = new(stage, progress, LoadingElapsed);
        _loadingProgress.Value = Math.Max(_loadingProgress.Value, progress);
        _loadingLabel.Text = LocalizationService.TranslateKey(stage) + " · " + Math.Floor(_loadingProgress.Value).ToString(CultureInfo.CurrentCulture) + " %";
    }

    private async Task RunConsoleEntryAsync(bool playEntryAnimation)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _loadingCancellation = cancellation;
        var remaining = TimeSpan.FromMilliseconds(9600) - LoadingElapsed;
        if (remaining <= TimeSpan.Zero) cancellation.Cancel();
        else cancellation.CancelAfter(remaining);
        var token = cancellation.Token;
        var essentialReady = false;
        try
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            _loadingPresented.TrySetResult();
            await ConfigureConsoleEntryAsync(token);
            ReportLoading("ConsoleLoadingLibrary", 20);
            var profile = await Task.Run(() => _store.GetActiveLocalProfileIdAsync(), token).WaitAsync(token);
            var revision = _libraryRevision;
            var storeRevision = _store.ChangeRevision;
            var games = await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly).WaitAsync(token);
            token.ThrowIfCancellationRequested();
            _lastLoadedStoreChangeRevision = storeRevision;
            var prepared = new PreparedLibrary(profile, _filter, _partial, _libraryCompatibleOnly, revision, games);
            _preparedLibraries["Inicio"] = prepared; _preparedLibraries["Biblioteca"] = prepared;
            _games = games.ToList();
            await OpenQuickProfileSelectorAsync(token);
            token.ThrowIfCancellationRequested();
            if (SkipProfileSelector && _modal is Grid chosen) HideConsoleProfileChoices(chosen);
            essentialReady = true;
            ReportLoading("ConsoleLoadingImages", 45);
            await PreloadConsoleImagesAsync(games, token);
            ReportLoading("ConsoleLoadingOffers", 80);
            await _vm.PrepareConsoleOffersAsync(token).WaitAsync(token);
            await PrepareConsoleOffersSectionAsync(token);
            token.ThrowIfCancellationRequested();
            ReportLoading("ConsoleLoadingPresentation", 90);
            // Construct and lay out the first Home view beneath the opaque selector.
            _screen = "Inicio";
            var allGames = _games;
            try
            {
                _games = OrderVisibleHomeGames(games).Take(12).ToList();
                Render();
                if (_games.FirstOrDefault() is { } first) PreviewGame(first);
                _shell.UpdateLayout();
            }
            finally { _games = allGames; }
            using (var animation = new ConsoleEntryAnimation())
            {
                animation.Measure(new Size(1280, 720)); animation.Arrange(new Rect(0, 0, 1280, 720));
                var visual = new DrawingVisual();
                using var drawing = visual.RenderOpen(); animation.DrawFrame(drawing, 2);
            }
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded, token);
            EntryOutcome = PreparationOutcome.Complete;
            ReportLoading("ConsoleReady", 100);
            Trace.WriteLine($"Console preparation complete: {LoadingElapsed.TotalMilliseconds} ms");
        }
        catch (OperationCanceledException) when (_closed || _discoveryCancellation.IsCancellationRequested) { EntryOutcome = PreparationOutcome.Canceled; return; }
        catch (OperationCanceledException)
        {
            EntryOutcome = essentialReady ? PreparationOutcome.Partial : PreparationOutcome.Failed;
            Trace.WriteLine($"Console preparation partial: {LoadingElapsed.TotalMilliseconds} ms");
            if (!essentialReady) { ShowLoadingRecovery(playEntryAnimation); return; }
        }
        catch (Exception error)
        {
            EntryOutcome = PreparationOutcome.Failed;
            Trace.WriteLine($"Console preparation failed: {error.GetType().Name}");
            ShowLoadingRecovery(playEntryAnimation); return;
        }
        finally
        {
            cancellation.Cancel();
            if (ReferenceEquals(_loadingCancellation, cancellation)) _loadingCancellation = null;
        }
        if (_closed) return;
        try
        {
            // Replace the compact white splash with the full-screen entry surface
            // in the same dispatcher turn, without painting the splash at full size.
            // The ambient music starts with the entry animation, never during the white loading splash.
            _vm.Audio.StartAmbientWhenReady();
            var entry = playEntryAnimation ? PlayEntryAnimationAsync() : Task.CompletedTask;
            _entryWindowed = false;
            SetMonitor(_presentationMonitor ?? Forms.Screen.PrimaryScreen!);
            if (_screen == "Inicio" && _games.Count > 0)
            {
                var fullGames = _games;
                try
                {
                    _games = OrderVisibleHomeGames(fullGames).Take(12).ToList();
                    Render();
                    if (_games.FirstOrDefault() is { } firstFull) PreviewGame(firstFull);
                }
                finally { _games = fullGames; }
            }
            RemoveLoadingScreen();
            await entry;
            if (_closed) return;
            _shell.Visibility = Visibility.Visible;
            _root.UpdateLayout();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (_closed) return;
            FinishEntryAnimation();
            PresentationRevealed?.Invoke(this, EventArgs.Empty);
            _images.LocalOnly = false;
            _shell.Visibility = Visibility.Visible;
            if (SkipProfileSelector && _modal is Grid)
            {
                SkipProfileSelector = false;
                var profile = await _store.GetActiveLocalProfileIdAsync();
                _ = Safe(() => EnterConsoleProfileAsync(profile, preselected: true));
            }
            else if (_modal is { } selector) FocusFirst(selector);
            _refresh.Start();
            _ = ContinueConsolePreloadAsync();
        }
        catch (Exception error) { FinishEntryAnimation(); if (!_closed) Fail(error); }
    }

    private void RemoveLoadingScreen()
    {
        if (_loadingScreen is not null) _root.Children.Remove(_loadingScreen);
        _loadingScreen = null; _loadingRecovery = false;
    }

    private void ShowLoadingRecovery(bool playEntryAnimation)
    {
        if (_closed) return;
        RemoveLoadingScreen();
        _images.LocalOnly = false;
        _loadingRecovery = true;
        Dismiss();
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 640 };
        panel.Children.Add(RawText(LocalizationService.TranslateKey("ConsolePreparationFailed")));
        panel.Children.Add(Button(LocalizationService.TranslateKey("ConsoleRetry"), () =>
        {
            RemoveLoadingScreen(); _preparedLibraries.Clear(); _entryRequestedAt = Stopwatch.GetTimestamp();
            InitializeLoadingScreen(); _ = RunConsoleEntryAsync(playEntryAnimation);
        }, translate: false));
        panel.Children.Add(Button(LocalizationService.TranslateKey("ConsoleReturnDesktop"), Close, translate: false));
        var recovery = _loadingScreen = new Grid(); recovery.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        recovery.Children.Add(panel); Panel.SetZIndex(recovery, int.MaxValue); _root.Children.Add(recovery);
        FocusFirst(panel);
    }

    private async Task ContinueConsolePreloadAsync()
    {
        try
        {
            await FirstHomeReady.WaitAsync(_discoveryCancellation.Token);
            await Task.Delay(1800, _discoveryCancellation.Token);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
            budget.CancelAfter(TimeSpan.FromSeconds(4));
            await PreloadConsoleImagesAsync(_games.ToArray(), budget.Token);
            // whatever of the first offers the loading did not finish
            await PreloadStoreOfferMediaAsync(budget.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Trace.WriteLine($"Deferred Console artwork: {error.GetType().Name}"); }
    }

    private async Task PreloadConsoleImagesAsync(IReadOnlyList<Game> games, CancellationToken token)
    {
        var home = OrderVisibleHomeGames(games);
        var library = games.OrderByDescending(game => game.PlaytimeSeconds).Take(LibraryPageSize);
        var candidates = _screen == "Biblioteca" ? library.Concat(home.Take(12)) : home.Take(12).Concat(library);
        var visible = candidates.DistinctBy(game => game.Id).Take(32).ToArray();
        var images = visible.Select(game => (game.ArtworkSource, 320)).ToList();
        if (home.FirstOrDefault() is { } first)
        {
            images.Add((first.HeroArtworkSource, 1600)); images.Add((first.LogoSource, 700));
        }
        // Avatars have already been materialized by the profile selector. Network media is deliberately excluded.
        var completed = 0;
        var requests = images.Distinct().ToArray();
        await Task.WhenAll(requests.Select(async request =>
        {
            await PreparedImageCache.PreloadAsync(request.Item1, request.Item2, token);
            token.ThrowIfCancellationRequested();
            if (_loadingScreen is not null && !token.IsCancellationRequested) ReportLoading("ConsoleLoadingImages", 45 + 35.0 * ++completed / Math.Max(1, requests.Length));
        })).WaitAsync(token);
    }

    private async Task<IReadOnlyList<Game>> LoadPreparedLibraryAsync()
    {
        var storeRevision = _store.ChangeRevision;
        var profile = await _store.GetActiveLocalProfileIdAsync();
        IReadOnlyList<Game> games;
        if (_preparedLibraries.Remove(_screen, out var prepared) && prepared.Profile == profile && prepared.Filter == _filter
            && prepared.Partial == _partial && prepared.Compatible == _libraryCompatibleOnly && prepared.Revision == _libraryRevision)
            games = prepared.Games;
        else
            games = await _library.LoadForConsoleAsync(_partial, _filter, _libraryCompatibleOnly);
        _lastLoadedStoreChangeRevision = storeRevision;
        return games;
    }

    private async Task ConfigureConsoleEntryAsync(CancellationToken token)
    {
        var preferences = await Task.Run(() => _store.GetControllerPreferencesAsync(token), token).WaitAsync(token);
        Task<string?> ReadPreferenceAsync(string key)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(preferences.TryGetValue(key, out var value) ? value : null);
        }
        _partial = await ReadPreferenceAsync("controller.partial") != "false";
        _libraryCompatibleOnly = await ReadPreferenceAsync(LibraryCompatibleOnlyPreferenceKey) == "true";
        _startInConsole = await ReadPreferenceAsync("controller.startup") == "true";
        _returnShortcutEnabled = await ReadPreferenceAsync("controller.returnShortcutEnabled") != "false";
        _input.BackgroundReturnEnabled = _returnShortcutEnabled;
        _reducedMotion = await ReadPreferenceAsync("controller.reducedMotion") == "true";
        await LoadNotificationPreferencesAsync();
        _launchAudioReadiness = await _store.GetPreferenceAsync(GameLaunchService.AudioReadinessPreference) != "false";
        _idleMonitor.Minutes = ConsoleIdleMonitor.NormalizeMinutes(await ReadPreferenceAsync(ConsoleIdleMonitor.PreferenceKey));
        _idleMonitor.Touch();
        _accessibilitySettings = await Task.Run(() => ConsoleAccessibilitySettings.LoadAsync(_store), token).WaitAsync(token);
        _mediaPolicySettings = await Task.Run(() => _vm.MediaPolicy.LoadAsync(), token).WaitAsync(token);
        _vm.MediaJobs.SetPauseHeavyWorkWhileGameRuns(_mediaPolicySettings.PauseHeavyWorkWhileGameRuns);
        // Storage inventory is loaded on demand from Media settings.
        _consolePaletteLinked = await ReadPreferenceAsync("controller.appearance.linked") != "false";
        _consoleSurfacePalette = AppearancePaletteService.NormalizeSurface(await ReadPreferenceAsync("controller.appearance.surface"));
        _consoleAccentPalette = AppearancePaletteService.NormalizeAccent(await ReadPreferenceAsync("controller.appearance.accent"));
        _consoleIconColor = NormalizeConsoleIconColor(await ReadPreferenceAsync("controller.appearance.iconColor"));
        _consoleGridSize = NormalizeConsoleGrid(await ReadPreferenceAsync("controller.library.gridSize"));
        ApplyHomeTilePreferences(preferences);
        _ambientStyle = ConsoleAmbientBackground.NormalizeStyle(await ReadPreferenceAsync(ConsoleAmbientBackground.PreferenceKey));
        _ambientVisual.StyleId = _ambientStyle;
        var savedAmbientMode = await ReadPreferenceAsync("controller.background.mode");
        _ambientMode = NormalizeConsoleBackgroundMode(savedAmbientMode, allowLocal: true);
        var savedHomeBackground = await ReadPreferenceAsync(HomeBackgroundPreferenceKey);
        _homeBackgroundMode = NormalizeConsoleBackgroundMode(savedHomeBackground, allowLocal: true, fallback: _ambientMode);
        var savedIntensity = await ReadPreferenceAsync("controller.background.intensity");
        _ambientIntensity = savedIntensity is "subtle" or "intense" ? savedIntensity : "normal";
        _backgroundShading = NormalizeBackgroundShading(await ReadPreferenceAsync("controller.background.shading"));
        _localBackgroundPath = await ReadPreferenceAsync("controller.background.localImage") ?? "";
        _localBackgroundVideoPath = await ReadPreferenceAsync(ProfileLook.LocalVideoPreferenceKey) ?? "";
        _localBackgroundZoom = NormalizeBackgroundZoom(await ReadPreferenceAsync("controller.background.localZoom"));
        _localBackgroundX = NormalizeBackgroundOffset(await ReadPreferenceAsync("controller.background.localX"));
        _localBackgroundY = NormalizeBackgroundOffset(await ReadPreferenceAsync("controller.background.localY"));
        _localBackgroundImage = await LoadConsoleBackgroundImageAsync(_localBackgroundPath).WaitAsync(token);
        _localBackground.Source = _localBackgroundImage;
        _navigationOrder = ControllerNavigationOrder.Normalize(await ReadPreferenceAsync(ControllerAppearancePreferences.NavigationOrderPreference), NavigationSections);
        ApplyNavigationOrder(_navigationOrder);
        var savedParticles = await ReadPreferenceAsync("controller.background.particles");
        _ambientVisual.ParticleDensity = savedParticles switch { "none" => 0, "reduced" => .5, _ => 1 };
        ApplyConsolePalette();
        ApplyAccessibilityAppearance();
        _input.NavigationRepeat = _accessibilitySettings.NavigationRepeat;
        _labels = NormalizeControllerLabels(await ReadPreferenceAsync("controller.labels"));
        var last = await ReadPreferenceAsync("controller.lastPreset");
        _filter = (await Task.Run(() => _library.PresetsAsync(), token).WaitAsync(token)).FirstOrDefault(p => p.Id == last) ?? _filter;
        _screenFilters["Inicio"] = _filter;
        _screenFilters["Biblioteca"] = _filter;
        var monitor = await ReadPreferenceAsync("controller.monitor");
        SetMonitor(Forms.Screen.AllScreens.FirstOrDefault(s => s.DeviceName == monitor) ?? Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle));
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }
}
