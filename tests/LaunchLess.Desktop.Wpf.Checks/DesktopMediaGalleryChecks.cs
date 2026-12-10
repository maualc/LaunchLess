using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.ViewModels;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunDesktopMediaGalleryChecks()
    {
        Application? app = null;
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = RunDesktopMediaGalleryChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} desktop media gallery checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunDesktopMediaGalleryChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");
        await library.SqlAsync("INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Gallery fixture','Windows','','2026-01-01T00:00:00Z');");
        var imagePath = Path.Combine(library.Root, "desktop-gallery.png");
        await WritePngAsync(imagePath);
        await library.Store.SetMediaSourceAsync(1, "Manual", "local-files");
        var context = await library.Store.CaptureMediaQueryAsync(1, null, "Manual");
        var storage = await MediaStorageSettings.CreateStoreAsync(library.Store);
        var asset = await storage.ImportLocalAsync(imagePath, GameMediaKind.PromotionalScreenshot, MediaStorageKind.ExternalReference);
        await library.Store.SaveMediaAsync(context, asset,
            new MediaCandidate(GameMediaKind.PromotionalScreenshot, "Manual", context.ExternalProductId, null, null, 0), true);

        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var vm = (MainViewModel)window.DataContext;
            await WaitUntilAsync(() => Task.FromResult(!vm.IsLoading && vm.Games.Count == 1), TimeSpan.FromSeconds(20));
            vm.SelectLibraryGameCommand.Execute(vm.Games.Single());
            window.UpdateLayout();
            var content = (ContentControl)window.FindName("SelectedGameContent");
            var expanders = VisualDescendants<Expander>(content).ToArray();
            Check(expanders.Any(expander => Equals(expander.Header, LocalizationService.TranslateKey("DesktopGameDetails")))
                && expanders.All(expander => expander.Name != "DesktopGameRecommendationsExpander"
                    && !Equals(expander.Header, LocalizationService.TranslateKey("DesktopGameRecommendations"))),
                "Desktop game details retain the Details expander without Recommendations");
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                var picture = VisualDescendants<Image>(content).FirstOrDefault(image => image.Name == "DesktopMediaPicture");
                return Task.FromResult(picture is { Visibility: Visibility.Visible, Source: BitmapSource });
            }, TimeSpan.FromSeconds(12));
            Check(!VisualDescendants<TabControl>(content).Any()
                && !VisualDescendants<FrameworkElement>(content).Any(element => element.Name is "MediaGalleryStrip"
                    or "MediaGalleryStatus" or "MediaGallerySearchButton" or "MediaGalleryTrailerButton"
                    or "MediaGalleryTrailerCacheButton" or "MediaGalleryAddFilesButton"),
                "La ficha usa el visor Media sin los controles de la galeria antigua");
            var description = VisualDescendants<StackPanel>(content).Single(panel => panel.Name == "DesktopGameDescription");
            var descriptionFallback = description.Children.OfType<TextBlock>().Single();
            Check(description.Margin.Left >= 32 && description.Margin.Right >= 32
                && descriptionFallback.TextAlignment == TextAlignment.Justify,
                "La descripción mantiene márgenes laterales amplios y texto justificado");

            var mediaStage = VisualDescendants<Border>(content).Single(border => border.Name == "DesktopMediaStage");
            var mediaPicture = VisualDescendants<Image>(mediaStage).Single(img => img.Name == "DesktopMediaPicture");
            Check(mediaPicture.Visibility == Visibility.Visible && mediaPicture.Source is BitmapSource,
                "La sección Media muestra el visor interactivo con la captura cargada");

            var newsScroll = VisualDescendants<ScrollViewer>(content).Single(sv => sv.Name == "DesktopGameNewsScroll");
            Check(newsScroll.MaxHeight <= 210 && newsScroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto,
                "Las notas de parche se muestran en un contenedor vertical desplazable para 2 tarjetas a la vez");

            var seeAllButton = VisualDescendants<Button>(content).Single(btn => btn.Name == "DesktopGameSeeAllAchievementsButton");
            var achievementsTiles = VisualDescendants<Grid>(content).Single(g => g.Name == "DesktopAchievementTilesRow");
            var achievementsProgress = VisualDescendants<StackPanel>(content).Single(sp => sp.Name == "DesktopAchievementProgressBlock");
            var achievementsStack = (StackPanel)achievementsTiles.Parent;
            Check(achievementsStack.Children.IndexOf(achievementsTiles) < achievementsStack.Children.IndexOf(achievementsProgress),
                "La barra de progreso de logros aparece debajo de la fila de iconos y Ver todos");
            Check(!VisualDescendants<Expander>(content).Any(exp => exp.Name == "DesktopGameAllAchievementsExpander"),
                "See all replaces the inline achievements expander");
            var achievementsTitle = VisualDescendants<TextBlock>(content).Single(tb => tb.Name == "DesktopGameAchievementsTitle");
            var achievementsCount = VisualDescendants<TextBlock>(content).Single(tb => tb.Name == "DesktopGameAchievementsCount");
            var achievementsEmptyStatus = VisualDescendants<TextBlock>(content).Single(tb => tb.Name == "DesktopGameAchievementsEmptyStatus");
            Check(!vm.HasSelectedAchievements
                && achievementsTitle.Visibility == Visibility.Visible
                && achievementsCount.Visibility == Visibility.Collapsed
                && achievementsEmptyStatus.Visibility == Visibility.Visible
                && achievementsEmptyStatus.TextWrapping == TextWrapping.Wrap
                && achievementsEmptyStatus.TranslatePoint(new Point(0, 0), achievementsStack).Y
                    > achievementsTitle.TranslatePoint(new Point(0, 0), achievementsStack).Y,
                "Cuando un juego no devuelve logros, el título de logros queda arriba y el aviso aparece debajo sin recortarlo");
            var achievement = new LaunchLess.Desktop.Models.GameAchievement("test-achievement", "Achievement fixture", "", null,
                true, null, false, RarityPercent: 19.5);
            vm.VisibleAchievements.Add(achievement);
            var achievementsOpened = false;
            var rarityToggleWorked = false;
            var backgroundBlurred = false;
            var tabSkipsAchievementsScroll = false;
            var closeAchievements = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            closeAchievements.Tick += (_, _) =>
            {
                closeAchievements.Stop();
                var dialog = Application.Current.Windows.OfType<DesktopAchievementsWindow>()
                    .SingleOrDefault(candidate => ReferenceEquals(candidate.Owner, window));
                if (dialog is null) return;
                try
                {
                    var scroll = VisualDescendants<ScrollViewer>(dialog).FirstOrDefault();
                    achievementsOpened = scroll is not null;
                    var close = (Button)dialog.FindName("CloseButton");
                    close.Focus();
                    tabSkipsAchievementsScroll = scroll is { IsTabStop: false }
                        && close.MoveFocus(new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next))
                        && System.Windows.Input.Keyboard.FocusedElement is Control next && next is not ScrollViewer
                        && !ReferenceEquals(next, close);
                    backgroundBlurred = (window.Content as UIElement)?.Effect is System.Windows.Media.Effects.BlurEffect;
                    var label = VisualDescendants<TextBlock>(dialog).FirstOrDefault(element => element.Text == achievement.GlobalUnlockPercentageLabel);
                    var hiddenInitially = label is { IsVisible: false };
                    dialog.GlobalStatsToggle.IsChecked = true;
                    dialog.UpdateLayout();
                    var shown = label is { IsVisible: true };
                    dialog.GlobalStatsToggle.IsChecked = false;
                    dialog.UpdateLayout();
                    rarityToggleWorked = hiddenInitially && shown && label is { IsVisible: false };
                }
                finally { dialog.Close(); }
            };
            var originalEffect = (window.Content as UIElement)?.Effect;
            closeAchievements.Start();
            seeAllButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, seeAllButton));
            vm.VisibleAchievements.Remove(achievement);
            Check(achievementsOpened, "See all opens the scrollable achievements dialog");
            Check(tabSkipsAchievementsScroll, "Tab skips the achievements scroll container and focuses a control");
            Check(rarityToggleWorked, "The switch shows and hides the global unlock percentage");
            Check(backgroundBlurred && ReferenceEquals((window.Content as UIElement)?.Effect, originalEffect),
                "The game details are blurred only while the dialog is open");

            var stickyBar = (Border)window.FindName("DesktopGameStickyBar");
            var detailScroll = (ScrollViewer)window.FindName("SelectedGameScroll");
            var mainPages = (TabControl)window.FindName("MainPages");
            Check(!detailScroll.IsTabStop && !detailScroll.Focusable && detailScroll.FocusVisualStyle is null
                && !mainPages.IsTabStop && !mainPages.Focusable && mainPages.FocusVisualStyle is null,
                "Tab and focus skip the Desktop page containers without drawing a focus box");
            byte[] sampleCoverPng;
            {
                var wb = new WriteableBitmap(64, 96, 96, 96, PixelFormats.Bgra32, null);
                var pixels = new byte[64 * 96 * 4];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 40; pixels[i + 1] = 90; pixels[i + 2] = 200; pixels[i + 3] = 255; }
                wb.WritePixels(new Int32Rect(0, 0, 64, 96), pixels, 64 * 4, 0);
                var pngEncoder = new PngBitmapEncoder();
                pngEncoder.Frames.Add(BitmapFrame.Create(wb));
                using var ms = new MemoryStream();
                pngEncoder.Save(ms);
                sampleCoverPng = ms.ToArray();
            }
            byte[] staleLandscapePng;
            {
                var wb = new WriteableBitmap(120, 48, 96, 96, PixelFormats.Bgra32, null);
                var pixels = new byte[120 * 48 * 4];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 180; pixels[i + 1] = 40; pixels[i + 2] = 40; pixels[i + 3] = 255; }
                wb.WritePixels(new Int32Rect(0, 0, 120, 48), pixels, 120 * 4, 0);
                var pngEncoder = new PngBitmapEncoder();
                pngEncoder.Frames.Add(BitmapFrame.Create(wb));
                using var ms = new MemoryStream();
                pngEncoder.Save(ms);
                staleLandscapePng = ms.ToArray();
            }
            byte[] sampleHeroPng;
            {
                var wb = new WriteableBitmap(160, 64, 96, 96, PixelFormats.Bgra32, null);
                var pixels = new byte[160 * 64 * 4];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 30; pixels[i + 1] = 120; pixels[i + 2] = 70; pixels[i + 3] = 255; }
                wb.WritePixels(new Int32Rect(0, 0, 160, 64), pixels, 160 * 4, 0);
                var pngEncoder = new PngBitmapEncoder();
                pngEncoder.Frames.Add(BitmapFrame.Create(wb));
                using var ms = new MemoryStream();
                pngEncoder.Save(ms);
                sampleHeroPng = ms.ToArray();
            }
            byte[] sampleLogoPng;
            {
                var wb = new WriteableBitmap(128, 48, 96, 96, PixelFormats.Bgra32, null);
                var pixels = new byte[128 * 48 * 4];
                for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = 240; pixels[i + 1] = 240; pixels[i + 2] = 255; pixels[i + 3] = 255; }
                wb.WritePixels(new Int32Rect(0, 0, 128, 48), pixels, 128 * 4, 0);
                var pngEncoder = new PngBitmapEncoder();
                pngEncoder.Frames.Add(BitmapFrame.Create(wb));
                using var ms = new MemoryStream();
                pngEncoder.Save(ms);
                sampleLogoPng = ms.ToArray();
            }
            var coversDir = Path.Combine(library.Root, "Media", "Covers");
            Directory.CreateDirectory(coversDir);
            await File.WriteAllBytesAsync(Path.Combine(coversDir, "steam-367520.png"), staleLandscapePng);

            var requestedHashedPortrait = false;
            var requestedHashedHero = false;
            var requestedSteamCmdLogoLookup = false;
            var requestedHashedLogo = false;
            var requestedGamesOnlyFilter = false;
            using var fakeSteamHttp = new HttpClient(new FakeHandler((request, _) =>
            {
                var uri = request.RequestUri!;
                if (uri.AbsolutePath.Contains("/IStoreQueryService/SearchSuggestions/v1", StringComparison.Ordinal))
                {
                    var decodedQuery = Uri.UnescapeDataString(uri.Query);
                    requestedGamesOnlyFilter = decodedQuery.Contains("\"include_games\":true", StringComparison.Ordinal)
                        && decodedQuery.Contains("\"include_dlc\":false", StringComparison.Ordinal)
                        && decodedQuery.Contains("\"include_soundtracks\":false", StringComparison.Ordinal);
                    var response = Json("""
                    {
                      "response": {
                        "store_items": [
                          {
                            "item_type": 0,
                            "type": 0,
                            "appid": 367520,
                            "name": "Hollow Knight",
                            "assets": {
                              "asset_url_format": "steam/apps/367520/${FILENAME}?t=1700000000",
                              "library_capsule": "1eebc7e077ee345f126df35cd99c124273c4e4e3/library_capsule.jpg",
                              "library_hero_2x": "136e92ac58ef98f53885421391c0f1c08c899cdf/library_hero_2x.jpg",
                              "library_hero": "136e92ac58ef98f53885421391c0f1c08c899cdf/library_hero.jpg",
                              "header": "3c3489495136b26b34f8a9543c7f5645b99d388c/header.jpg"
                            }
                          },
                          {
                            "item_type": 0,
                            "type": 4,
                            "appid": 367521,
                            "name": "Hollow Knight - Extra DLC",
                            "assets": {
                              "asset_url_format": "steam/apps/367521/${FILENAME}",
                              "library_capsule": "library_600x900.jpg"
                            }
                          },
                          {
                            "item_type": 0,
                            "type": 11,
                            "appid": 367522,
                            "name": "Hollow Knight - Official Soundtrack",
                            "assets": {
                              "asset_url_format": "steam/apps/367522/${FILENAME}",
                              "library_capsule": "library_600x900.jpg"
                            }
                          },
                          {
                            "item_type": 0,
                            "type": 1,
                            "appid": 367523,
                            "name": "Hollow Knight Demo"
                          },
                          {
                            "item_type": 2,
                            "type": 0,
                            "appid": 367524,
                            "name": "Hollow Knight Bundle"
                          },
                          {
                            "item_type": 0,
                            "type": 0,
                            "appid": 1030300,
                            "name": "Hollow Knight: Silksong",
                            "assets": {
                              "asset_url_format": "steam/apps/1030300/${FILENAME}?t=1700000001",
                              "library_capsule": "93637c34351160eaa7d7ff0cce69cb4312abb819/library_capsule.jpg"
                            }
                          }
                        ]
                      }
                    }
                    """);
                    response.RequestMessage = request;
                    return response;
                }
                if (uri.AbsolutePath.Contains("/api/appdetails", StringComparison.Ordinal))
                {
                    var response = Json("""
                    {
                      "367520": {
                        "success": true,
                        "data": {
                          "type": "game",
                          "name": "Hollow Knight",
                          "short_description": "Forge your own path in Hallownest.",
                          "release_date": { "date": "24 Feb, 2017" },
                          "genres": [ { "description": "Action" }, { "description": "Adventure" }, { "description": "Indie" } ],
                          "developers": [ "Team Cherry" ],
                          "publishers": [ "Team Cherry" ],
                          "metacritic": { "score": 87 },
                          "categories": [ { "id": 28 } ]
                        }
                      }
                    }
                    """);
                    response.RequestMessage = request;
                    return response;
                }
                if (uri.IdnHost.Equals("api.steamcmd.net", StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.Equals("/v1/info/367520", StringComparison.OrdinalIgnoreCase))
                {
                    requestedSteamCmdLogoLookup = true;
                    var response = Json("""
                    {
                      "status": "success",
                      "data": {
                        "367520": {
                          "common": {
                            "library_assets_full": {
                              "library_logo": {
                                "image2x": {
                                  "english": "1732e84de3c1dd757c550ba64dcba98e03c8b0e1/logo_2x.png"
                                }
                              }
                            }
                          }
                        }
                      }
                    }
                    """);
                    response.RequestMessage = request;
                    return response;
                }
                if (uri.IdnHost.Equals("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.Contains("/library_capsule.jpg", StringComparison.OrdinalIgnoreCase))
                {
                    requestedHashedPortrait = true;
                    var imageResponse = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(sampleCoverPng),
                        RequestMessage = request
                    };
                    imageResponse.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                    return imageResponse;
                }
                if (uri.IdnHost.Equals("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.Contains("/136e92ac58ef98f53885421391c0f1c08c899cdf/library_hero_2x.jpg", StringComparison.OrdinalIgnoreCase))
                {
                    requestedHashedHero = true;
                    var imageResponse = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(sampleHeroPng),
                        RequestMessage = request
                    };
                    imageResponse.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                    return imageResponse;
                }
                if (uri.IdnHost.Equals("shared.fastly.steamstatic.com", StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.Equals("/store_item_assets/steam/apps/367520/1732e84de3c1dd757c550ba64dcba98e03c8b0e1/logo_2x.png", StringComparison.OrdinalIgnoreCase))
                {
                    requestedHashedLogo = true;
                    var imageResponse = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(sampleLogoPng),
                        RequestMessage = request
                    };
                    imageResponse.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                    return imageResponse;
                }
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) { RequestMessage = request };
            }));
            using var steamLookup = new SteamAddGameLookupService(library.Root, fakeSteamHttp);
            var addGameDialog = new AddGameWindow(dataRoot: library.Root, steamLookup: steamLookup)
            {
                Owner = window,
                Left = -10000,
                Top = -10000,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            addGameDialog.Show();
            try
            {
                addGameDialog.UpdateLayout();
                DesktopAccessibilityService.Apply(addGameDialog, 100, bold: false, strongFocus: true);
                var addGameScrolls = VisualDescendants<ScrollViewer>(addGameDialog).ToArray();
                var addGameTexts = VisualDescendants<TextBlock>(addGameDialog).Select(text => text.Text).ToArray();
                var subtitleKey = LocalizationService.Translate("Añade un juego de Windows o configura un emulador y su ROM. LaunchLess guardará la ruta y registrará las sesiones localmente.");
                Check(!addGameTexts.Contains(subtitleKey),
                    "Add a game omits the introductory subtitle");
                Check(addGameScrolls.Length >= 2 && addGameScrolls.All(scroll => !scroll.Focusable && !scroll.IsTabStop && scroll.FocusVisualStyle is null && !scroll.Focus()),
                    "Add a game ScrollViewers cannot take focus or draw a focus rectangle");

                var searchBox = (TextBox)addGameDialog.FindName("SteamSearchInput");
                var searchButton = (Button)addGameDialog.FindName("SteamSearchButton");
                var resultsPanel = (Border)addGameDialog.FindName("SteamResultsPanel");
                var resultsList = (ItemsControl)addGameDialog.FindName("SteamResultsList");
                var titleInput = (TextBox)addGameDialog.FindName("TitleInput");
                var coverInput = (TextBox)addGameDialog.FindName("CoverInput");
                var tagsInput = (TextBox)addGameDialog.FindName("TagsInput");
                Check(resultsPanel.Visibility == Visibility.Collapsed,
                    "Add a game hides the Steam matches strip until the user searches");

                searchBox.Text = "Hollow";
                searchButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, searchButton));
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline && resultsList.Items.Count < 2)
                    await addGameDialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                addGameDialog.UpdateLayout();
                Check(requestedGamesOnlyFilter && resultsPanel.Visibility == Visibility.Visible && resultsList.Items.Count == 2,
                    "Searching on Steam filters out DLCs, soundtracks, demos, and bundles and shows only games");

                var firstCard = VisualDescendants<Button>(resultsList).First();
                firstCard.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, firstCard));
                deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline && (string.IsNullOrWhiteSpace(coverInput.Text)
                    || addGameDialog.SelectedSteamMetadata is null
                    || addGameDialog.SelectedSteamMedia is not { LocalBackgroundPath: not null, LocalLogoPath: not null }))
                    await addGameDialog.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                var savedCoverInfo = File.Exists(coverInput.Text)
                    ? LaunchLess.Desktop.Services.Media.MediaImageValidator.Validate(coverInput.Text, CancellationToken.None)
                    : default;
                var savedHeroPath = addGameDialog.SelectedSteamMedia?.LocalBackgroundPath;
                var savedLogoPath = addGameDialog.SelectedSteamMedia?.LocalLogoPath;
                var savedHeroInfo = !string.IsNullOrWhiteSpace(savedHeroPath) && File.Exists(savedHeroPath)
                    ? LaunchLess.Desktop.Services.Media.MediaImageValidator.Validate(savedHeroPath, CancellationToken.None)
                    : default;
                var savedLogoInfo = !string.IsNullOrWhiteSpace(savedLogoPath) && File.Exists(savedLogoPath)
                    ? LaunchLess.Desktop.Services.Media.MediaImageValidator.Validate(savedLogoPath, CancellationToken.None)
                    : default;
                Check(requestedHashedPortrait
                    && requestedHashedHero
                    && requestedSteamCmdLogoLookup
                    && requestedHashedLogo
                    && titleInput.Text == "Hollow Knight"
                    && File.Exists(coverInput.Text)
                    && savedCoverInfo.Width == 64 && savedCoverInfo.Height == 96
                    && !string.IsNullOrWhiteSpace(savedHeroPath) && File.Exists(savedHeroPath)
                    && savedHeroInfo.Width == 160 && savedHeroInfo.Height == 64
                    && !string.IsNullOrWhiteSpace(savedLogoPath) && File.Exists(savedLogoPath)
                    && savedLogoInfo.Width == 128 && savedLogoInfo.Height == 48
                    && tagsInput.Text == "Action, Adventure, Indie"
                    && addGameDialog.SelectedSteamMetadata is { AppId: 367520, ControllerSupport: ControllerSupport.Full },
                    "Selecting a Steam match downloads the hashed portrait cover, hero banner, hashed title logo, tags, and Steam store metadata");

                var dummyExePath = Path.Combine(library.Root, "hollow-knight-fixture.exe");
                await File.WriteAllBytesAsync(dummyExePath, [0x4D, 0x5A]);
                await vm.SaveGameAsync(
                    new LaunchLess.Desktop.Models.GameDraft(titleInput.Text, "Windows", dummyExePath, string.Empty, library.Root, coverInput.Text, tagsInput.Text, string.Empty),
                    null,
                    CancellationToken.None,
                    addGameDialog.SelectedSteamMetadata,
                    addGameDialog.SelectedSteamMedia);
                var addedGame = vm.Games.Single(game => game.Title == "Hollow Knight");
                vm.SelectLibraryGameCommand.Execute(addedGame);
                window.UpdateLayout();
                var addedHeroLogo = VisualDescendants<Image>(content).Single(image => image.Name == "SelectedGameLogoImage");
                var addedHeroTitle = VisualDescendants<TextBlock>(content).Single(text => text.Name == "SelectedGameTitleText");
                var addedMediaSources = await library.Store.GetMediaSourcesAsync(addedGame.Id);
                Check(string.Equals(addedGame.MetadataBackgroundPath, savedHeroPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(addedGame.MetadataLogoPath, savedLogoPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(vm.SelectedHeroArtwork, savedHeroPath, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(vm.SelectedGameLogoSource, savedLogoPath, StringComparison.OrdinalIgnoreCase)
                    && vm.HasSelectedGameLogo
                    && addedHeroLogo.Visibility == Visibility.Visible && addedHeroLogo.Source is BitmapSource
                    && addedHeroTitle.Visibility == Visibility.Collapsed
                    && addedMediaSources.Any(source => source.Provider == "Steam" && source.ExternalProductId == "367520"),
                    "Saving a Steam-matched user-added game persists its hero banner, title logo, and Steam media binding for the detail view");
                await vm.DeleteUserAddedGameAsync(addedGame);
                vm.SelectLibraryGameCommand.Execute(vm.Games.Single(game => game.Id == 1));
                window.UpdateLayout();

                var clearButton = (Button)addGameDialog.FindName("SteamSearchClearButton");
                clearButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, clearButton));
                addGameDialog.UpdateLayout();
                Check(string.IsNullOrEmpty(searchBox.Text) && resultsPanel.Visibility == Visibility.Collapsed,
                    "Clearing the Steam search hides the results strip");
            }
            finally { addGameDialog.Close(); }
            var scrollTopButton = (Button)window.FindName("DesktopGameScrollTopButton");
            Check(stickyBar.Visibility == Visibility.Collapsed, "La barra superior fija está oculta al inicio de la ficha");
            descriptionFallback.Text = string.Join("\n\n", Enumerable.Repeat("Lorem ipsum dolor sit amet, consectetur adipiscing elit. Sed do eiusmod tempor incididunt ut labore et dolore magna aliqua.", 40));
            window.UpdateLayout();
            detailScroll.ScrollToVerticalOffset(500);
            window.UpdateLayout();
            Check(stickyBar.Visibility == Visibility.Visible, "Al bajar más allá de la cabecera aparece la barra superior compacta fija");
            scrollTopButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, scrollTopButton));
            window.UpdateLayout();
            Check(detailScroll.VerticalOffset < 1 && stickyBar.Visibility == Visibility.Collapsed,
                "El botón de subir al inicio devuelve la ficha arriba y oculta la barra fija");

            var layout = (Grid)((StackPanel)description.Parent).Parent;
            var sidebar = (FrameworkElement)layout.Children[1];
            layout.Width = 700;
            window.UpdateLayout();
            Check(Grid.GetRow(sidebar) == 1 && Grid.GetColumn(sidebar) == 0,
                "La columna lateral baja cuando la ficha es estrecha");
            layout.Width = 800;
            window.UpdateLayout();
            Check(Grid.GetRow(sidebar) == 0 && Grid.GetColumn(sidebar) == 1,
                "La columna lateral vuelve a la derecha cuando hay espacio");
            layout.ClearValue(FrameworkElement.WidthProperty);
            window.UpdateLayout();

            var opener = mediaStage;
            Check(opener.Focus(), "El visor Media recibe foco antes de abrir la captura");
            Exception? viewerError = null;
            var closeViewer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            closeViewer.Tick += (_, _) =>
            {
                closeViewer.Stop();
                var viewer = Application.Current.Windows.OfType<Window>().SingleOrDefault(candidate =>
                    ReferenceEquals(candidate.Owner, window) && candidate.Title == LocalizationService.Translate("MediaGalleryTab"));
                try
                {
                    Check(viewer is not null && viewer.WindowState == WindowState.Maximized,
                        "El visor de escritorio se abre maximizado dentro del tema de LaunchLess");
                    var images = viewer is null ? [] : VisualDescendants<Image>(viewer).ToArray();
                    var buttons = viewer is null ? [] : VisualDescendants<Button>(viewer).ToArray();
                    Check(images.Length == 1 && images[0].Source is BitmapSource
                        && buttons.Any(button => button.Content?.ToString() == LocalizationService.Translate("MediaGalleryPrevious") && !button.IsEnabled)
                        && buttons.Any(button => button.Content?.ToString() == LocalizationService.Translate("MediaGalleryNext") && !button.IsEnabled),
                        "El visor muestra la imagen y desactiva anterior/siguiente cuando solo hay una");
                }
                catch (Exception error) { viewerError = error; }
                finally { viewer?.Close(); }
            };
            closeViewer.Start();
            opener.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(opener), 0, System.Windows.Input.Key.Enter)
                { RoutedEvent = System.Windows.Input.Keyboard.KeyDownEvent });
            if (viewerError is not null) throw viewerError;
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, opener),
                "Al cerrar el visor de escritorio se restaura el foco en el visor Media que lo abrió");

            // Non-Steam (Epic) game details should resolve and render a title logo without clobbering bindings on failure.
            await library.SqlAsync(
                "INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(2,'Epic Logo Fixture','Windows','','2026-01-02T00:00:00Z');" +
                "INSERT INTO GameCopies(GameId,Store,ExternalId,LaunchTarget,Arguments,WorkingDirectory,InstallState,PlaytimeSeconds,SourceTitle,IsRetired) " +
                "VALUES(2,'Epic','epic-logo-fixture','','','','NotInstalled',0,'Epic Logo Fixture',0);");
            var logoPng = await File.ReadAllBytesAsync(imagePath);
            var logoSearchCount = 0;
            using var offlineHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)));
            var testGallery = new MediaGalleryService(library.Store, vm.MediaPolicy, vm.MediaJobs,
                new SteamStoreScreenshotProvider(offlineHttp),
                new LaunchLess.Desktop.Services.Metadata.IgdbMetadataProvider(new LaunchLess.Desktop.Services.Metadata.IgdbCredentialStore(library.Store), offlineHttp),
                null,
                (title, _) =>
                {
                    if (title == "Epic Logo Fixture") { logoSearchCount++; return Task.FromResult<uint?>(320140); }
                    return Task.FromResult<uint?>(null);
                },
                () => new FakeHandler((request, _) => request.RequestUri?.AbsolutePath == "/steam/apps/320140/logo.png"
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(logoPng) }
                    : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)));
            window.SetMediaGalleryServiceForTests(testGallery);
            await vm.RefreshAsync();
            var epicGame = vm.Games.Single(game => game.Id == 2);
            var firstGame = vm.Games.Single(game => game.Id == 1);
            Check(epicGame.LogoSource is null, "El juego de Epic no trae un logo directo en el modelo");
            vm.SelectLibraryGameCommand.Execute(epicGame);
            await WaitUntilAsync(() =>
            {
                window.UpdateLayout();
                var logoImg = VisualDescendants<Image>(content).FirstOrDefault(image => image.Name == "SelectedGameLogoImage");
                return Task.FromResult(vm.HasSelectedGameLogo && logoImg is { Visibility: Visibility.Visible, Source: BitmapSource });
            }, TimeSpan.FromSeconds(10));
            var heroLogo = VisualDescendants<Image>(content).Single(image => image.Name == "SelectedGameLogoImage");
            var heroTitle = VisualDescendants<TextBlock>(content).Single(text => text.Name == "SelectedGameTitleText");
            Check(heroLogo.Visibility == Visibility.Visible && heroLogo.Source is BitmapSource && heroTitle.Visibility == Visibility.Collapsed && logoSearchCount == 1,
                "Los detalles de un juego no-Steam resuelven y muestran la imagen del título");

            vm.MarkSelectedGameLogoFailed();
            window.UpdateLayout();
            Check(heroLogo.Visibility == Visibility.Collapsed && heroTitle.Visibility == Visibility.Visible,
                "Si el logo falla se vuelve al título en texto sin romper los enlaces");

            vm.SelectLibraryGameCommand.Execute(firstGame);
            vm.SelectLibraryGameCommand.Execute(epicGame);
            window.UpdateLayout();
            Check(vm.HasSelectedGameLogo && heroLogo.Visibility == Visibility.Visible && heroTitle.Visibility == Visibility.Collapsed && logoSearchCount == 1,
                "Al volver al juego no-Steam el logo en caché se muestra al instante y los enlaces siguen intactos");
        }
        finally { window.Close(); }
    }

    private static IEnumerable<T> VisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) yield return match;
            foreach (var nested in VisualDescendants<T>(child)) yield return nested;
        }
    }
}
