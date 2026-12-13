using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia.ConsoleMode;

public sealed partial class ConsoleShellWindow
{
    private Grid _consoleLoadingOverlay = null!;
    private Grid _consoleLoadingShell = null!;
    private Grid _consoleLoadingContent = null!;
    private TextBlock _consoleLoadingLabel = null!;
    private ProgressBar _consoleLoadingProgress = null!;
    private StackPanel _consoleLoadingRecovery = null!;
    private Button _consoleLoadingRetry = null!;
    private Button _consoleLoadingReturn = null!;
    private Bitmap? _consoleLoadingLogo;
    internal bool IsConsoleLoading => _consoleLoadingOverlay is { IsVisible: true };

    private Grid BuildConsoleLoadingOverlay(Grid shell)
    {
        _consoleLoadingShell = shell;
        shell.IsEnabled = false;
        using var asset = AssetLoader.Open(new Uri("avares://LaunchLess.App.Avalonia/Assets/launchless-logo.png"));
        _consoleLoadingLogo = new Bitmap(asset);
        var logo = new Image
        {
            Source = _consoleLoadingLogo, Width = 180, Height = 180, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(logo, "LaunchLess");
        _consoleLoadingLabel = new TextBlock { FontSize = 16, Foreground = Brushes.Black, Margin = new Thickness(0, 0, 0, 12) };
        _consoleLoadingProgress = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Height = 6, Foreground = Brushes.DimGray, Background = Brushes.LightGray
        };
        AutomationProperties.SetName(_consoleLoadingProgress, LocalizationService.TranslateKey("ConsolePreparing"));
        _consoleLoadingContent = new Grid
        {
            Background = new SolidColorBrush(Color.FromRgb(240, 241, 243)),
            Children =
            {
                logo, new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(32, 0, 32, 24),
                    Children = { _consoleLoadingLabel, _consoleLoadingProgress }
                }
            }
        };

        _consoleLoadingRetry = ConsoleThemeHelper.MakeConsoleButton(LocalizationService.TranslateKey("ConsoleRetry"),
            () => _ = PrepareConsoleEntryAsync(), primary: true);
        _consoleLoadingReturn = ConsoleThemeHelper.MakeConsoleButton(LocalizationService.TranslateKey("ConsoleReturnDesktop"), RequestExitToDesktop);
        _consoleLoadingRecovery = new StackPanel
        {
            IsVisible = false, Margin = new Thickness(32), Spacing = 16,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = LocalizationService.TranslateKey("ConsolePreparationFailed"),
                    Foreground = ConsoleThemeHelper.TextBrush, TextWrapping = TextWrapping.Wrap, FontSize = 18 },
                _consoleLoadingRetry, _consoleLoadingReturn
            }
        };
        _consoleLoadingOverlay = new Grid
        {
            Background = ConsoleThemeHelper.CanvasBrush,
            Children = { _consoleLoadingContent, _consoleLoadingRecovery }
        };
        ReportConsoleLoading("ConsolePreparing", 0);
        return _consoleLoadingOverlay;
    }

    private void ReportConsoleLoading(string stage, int percent)
    {
        _consoleLoadingProgress.Value = percent;
        _consoleLoadingLabel.Text = LocalizationService.TranslateKey(stage) + " · " + percent.ToString(CultureInfo.CurrentCulture) + " %";
    }

    private void HandleConsoleLoadingInput(GamepadNavigationAction action)
    {
        if (action == GamepadNavigationAction.Back)
        {
            RequestExitToDesktop();
            return;
        }
        if (!_consoleLoadingRecovery.IsVisible) return;
        if (action == GamepadNavigationAction.Up) _consoleLoadingRetry.Focus();
        if (action == GamepadNavigationAction.Down) _consoleLoadingReturn.Focus();
        if (action == GamepadNavigationAction.Play)
        {
            if (_consoleLoadingReturn.IsFocused) RequestExitToDesktop();
            else _ = PrepareConsoleEntryAsync();
        }
    }

    private async Task PrepareConsoleEntryAsync()
    {
        if (_closed) return;
        var ct = _lifetime.Token;
        _consoleLoadingRecovery.IsVisible = false;
        _consoleLoadingContent.IsVisible = true;
        ReportConsoleLoading("ConsolePreparing", 0);
        try
        {
            // Give the compact window a frame before starting database and artwork preparation.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background, ct);
            await LoadShellPreferencesAndMediaAsync();
            ct.ThrowIfCancellationRequested();
            ReportConsoleLoading("ConsoleLoadingLibrary", 20);
            await ReloadLibraryAsync(prepareOnly: true);
            ct.ThrowIfCancellationRequested();

            var news = LoadNewsHeadlinesAsync();
            ReportConsoleLoading("ConsoleLoadingImages", 45);
            using (var budget = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                budget.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await PreloadConsoleArtworkAsync(budget.Token).WaitAsync(budget.Token);
                    if (_coreServices?.CachedOffersState is { } offers)
                    {
                        ReportConsoleLoading("ConsoleLoadingOffers", 75);
                        var artwork = AvaloniaCoreServices.CollectInitialOfferArtworkBatch(offers, catalogPageSize: 24);
                        await AvaloniaArtworkCache.PreloadBatchAsync(artwork, allowNetwork: false, budget.Token).WaitAsync(budget.Token);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    AppDiagnosticsLog.Warning("Console startup", "Could not prepare cached artwork.", error);
                }
            }
            // The first headlines can be ready before Home. Slow feeds continue after entry.
            try { await news.WaitAsync(TimeSpan.FromSeconds(1), ct); }
            catch (TimeoutException) { }

            ReportConsoleLoading("ConsoleLoadingPresentation", 90);
            NavigateToSection(0);
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Loaded, ct);
            ReportConsoleLoading("ConsoleReady", 100);
            CanResize = true;
            Width = double.NaN;
            Height = double.NaN;
            WindowState = WindowState.FullScreen;
            _consoleLoadingOverlay.IsVisible = false;
            _consoleLoadingShell.IsEnabled = true;
            ApplyConsoleMusic();
            PlayConsoleEntryAnimation();
            StartBackgroundSteamArtworkLookup();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_closed) return;
            AppDiagnosticsLog.Warning("Console startup", "Could not prepare Console.", error);
            _consoleLoadingContent.IsVisible = false;
            _consoleLoadingRecovery.IsVisible = true;
            _consoleLoadingRetry.Focus();
        }
    }

    private Task PreloadConsoleArtworkAsync(CancellationToken ct)
    {
        var artwork = _homeCarouselGames.Take(16).Concat(_games.OrderByDescending(game => game.PlaytimeSeconds))
            .DistinctBy(game => game.Id).Take(32)
            .Select(game => (AvaloniaArtworkCache.GetCoverCandidates(game), AvaloniaArtworkCache.ConsoleCoverDecodeWidth, false)).ToList();
        if (_selectedGame is { } first)
        {
            artwork.Insert(0, (HomePreviewArtwork(first), AvaloniaArtworkCache.ConsoleHeroDecodeWidth, false));
            var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(first);
            artwork.Insert(1, (AvaloniaArtworkCache.GetLogoCandidates(first, cachedLogoPath: cachedLogo), AvaloniaArtworkCache.ConsoleLogoDecodeWidth, true));
        }
        // Also warm the next 2 carousel neighbors' hero & logo from local cache for instant initial left/right navigation.
        foreach (var neighbor in _homeCarouselGames.Where(g => _selectedGame is null || g.Id != _selectedGame.Id).Take(2))
        {
            artwork.Add((HomePreviewArtwork(neighbor), AvaloniaArtworkCache.ConsoleHeroDecodeWidth, false));
            var cachedLogo = _coreServices?.MediaGallery.GetCachedTitleLogoPath(neighbor);
            artwork.Add((AvaloniaArtworkCache.GetLogoCandidates(neighbor, cachedLogoPath: cachedLogo), AvaloniaArtworkCache.ConsoleLogoDecodeWidth, true));
        }
        return AvaloniaArtworkCache.PreloadBatchAsync(artwork, allowNetwork: false, ct, ArtworkLoadPriority.High);
    }
}
