using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.Services.SaveGames;
using LauncherLess.Desktop.ViewModels;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;

internal static partial class Program
{
    private static int RunGameSaveUiChecks(bool trailerOnly = false)
    {
        Application? app = null;
        try
        {
            LocalizationService.SetLanguage("es-ES");
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>", StringComparison.Ordinal)
                + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" "
                + "xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" "
                + "xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" "
                + "xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>", StringComparison.Ordinal)]
                + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = trailerOnly ? RunConsoleTrailerUiChecksAsync() : RunGameSaveUiChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} {(trailerOnly ? "console trailer" : "game save")} UI checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { app?.Shutdown(); }
    }

    private static async Task RunGameSaveUiChecksAsync()
    {
        using var library = new TemporaryLibrary();
        using var saveRoot = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Save UI fixture", "Windows", SessionFixtureExecutable, "",
            AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Save UI fixture", "all", LibraryStore.AllCollectionsId)).Single();
        await File.WriteAllTextAsync(Path.Combine(saveRoot.Root, "slot.dat"), "synthetic-save");
        await library.Store.AddGameSaveTargetAsync(game.Id, saveRoot.Root);
        var snapshots = new GameSaveSnapshotService(library.Store, _ => false);
        _ = await snapshots.CreateAsync(game.Id);
        using var ludusavi = new LudusaviToolService(library.Root, processRunner: new FixtureLudusaviProcessRunner());
        var desktopOwner = new Window
        {
            Width = 940,
            Height = 690,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        desktopOwner.Show();
        DesktopAccessibilityService.Apply(desktopOwner, 125, bold: true, strongFocus: true);

        AppearancePaletteService.Apply(Application.Current!.Resources, false, "charcoal", "blue");
        var spanish = new GameSaveManagerWindow(desktopOwner, library.Store, snapshots, ludusavi, game, () => false)
        {
            Width = 690,
            Height = 540,
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        spanish.Show();
        string? previewPath = null;
        try
        {
            await WaitForUiAsync(() => spanish.IsLoaded
                && VisualDescendants<ListBox>(spanish).Count() == 2
                && VisualDescendants<ListBox>(spanish).All(list => list.Items.Count > 0), TimeSpan.FromSeconds(10));
            spanish.UpdateLayout();
            var text = VisualDescendants<TextBlock>(spanish).Select(item => item.Text).ToArray();
            Check(spanish.Title == "Guardados · Save UI fixture"
                && text.Any(value => value == "Carpetas de guardado revisadas")
                && text.Any(value => value == "Instantáneas locales"),
                "The save manager renders its Spanish title and section headings");
            Check(VisualDescendants<TextBlock>(spanish).Any(item => item.Text == "Carpetas de guardado revisadas"
                    && Math.Abs(item.FontSize - 21.25) < .1)
                && VisualDescendants<Button>(spanish).Where(button => button.Content is string)
                    .All(button => button.FocusVisualStyle is not null),
                "The desktop manager inherits enlarged text, bold appearance, and strong keyboard focus");
            Check(text.Any(value => value == saveRoot.Root)
                && text.Any(value => value.Contains("Disponible para revisar", StringComparison.Ordinal)),
                "Reviewed folders and snapshot status are visibly readable on the dark save manager");

            var lists = VisualDescendants<ListBox>(spanish).ToArray();
            var listNames = lists.Select(AutomationProperties.GetName).ToArray();
            Check(listNames.Contains("Carpetas de guardado revisadas")
                && listNames.Contains("Instantáneas locales")
                && lists.All(list => list.IsKeyboardFocusWithin || list.Focusable),
                "Save folder and snapshot lists expose localized keyboard-accessible names");

            var buttons = VisualDescendants<Button>(spanish).Where(button => button.IsVisible).ToArray();
            var names = buttons.Select(AutomationProperties.GetName).ToArray();
            Check(names.Contains("Cerrar") && names.Contains("Crear copia ahora")
                && names.Contains("Restaurar instantánea") && buttons.All(button => button.Focusable && button.Style is not null),
                "Save manager actions have localized accessible names and themed keyboard focus targets");
            var criticalButtons = buttons.Where(button => AutomationProperties.GetName(button) is "Crear copia ahora" or "Restaurar instantánea").ToArray();
            Check(criticalButtons.Length == 2 && criticalButtons.All(button =>
            {
                var bounds = button.TransformToAncestor(spanish).TransformBounds(new Rect(new Point(), button.RenderSize));
                return bounds.Top >= 0 && bounds.Bottom <= spanish.ActualHeight - 8;
            }), "Backup and restore actions remain fully inside the minimum-size window with enlarged text");

            previewPath = Path.Combine(Path.GetTempPath(), "LauncherLess-GameSave-UI-" + Guid.NewGuid().ToString("N") + ".png");
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(spanish.ActualWidth),
                (int)Math.Ceiling(spanish.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(spanish);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using (var output = File.Create(previewPath)) encoder.Save(output);
            Console.WriteLine("PREVIEW: " + previewPath);
            Check(bitmap.PixelWidth >= 690 && bitmap.PixelHeight >= 540,
                "The minimum-size save manager renders a complete desktop preview");
        }
        finally
        {
            spanish.Close();
            if (previewPath is not null) { try { File.Delete(previewPath); } catch { } }
        }

        LocalizationService.SetLanguage("en");
        var english = new GameSaveManagerWindow(desktopOwner, library.Store, snapshots, ludusavi, game, () => false)
        {
            Left = -10000,
            Top = -10000,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        english.Show();
        string? englishPreviewPath = null;
        try
        {
            await WaitForUiAsync(() => english.IsLoaded
                && VisualDescendants<ListBox>(english).Count() == 2
                && VisualDescendants<ListBox>(english).All(list => list.Items.Count > 0), TimeSpan.FromSeconds(10));
            english.UpdateLayout();
            var englishLists = VisualDescendants<ListBox>(english).ToArray();
            var englishButtons = VisualDescendants<Button>(english).Where(button => button.IsVisible).ToArray();
            Check(english.Title == "Save data · Save UI fixture"
                && englishButtons.Select(AutomationProperties.GetName).Contains("Close")
                && englishLists.Select(AutomationProperties.GetName).Contains("Local snapshots")
                && VisualDescendants<TextBlock>(english).Any(item => item.Text.Contains("Available for review", StringComparison.Ordinal)),
                "The English save manager localizes its window and accessibility labels");
            Check(englishLists[1].ActualHeight >= 170,
                "The snapshot list expands to use available space in the normal-size window");
            englishPreviewPath = Path.Combine(Path.GetTempPath(), "LauncherLess-GameSave-UI-Normal-"
                + Guid.NewGuid().ToString("N") + ".png");
            var englishBitmap = new RenderTargetBitmap((int)Math.Ceiling(english.ActualWidth),
                (int)Math.Ceiling(english.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            englishBitmap.Render(english);
            var englishEncoder = new PngBitmapEncoder();
            englishEncoder.Frames.Add(BitmapFrame.Create(englishBitmap));
            await using (var output = File.Create(englishPreviewPath)) englishEncoder.Save(output);
            Console.WriteLine("NORMAL PREVIEW: " + englishPreviewPath);
        }
        finally
        {
            english.Close();
            desktopOwner.Close();
            if (englishPreviewPath is not null) { try { File.Delete(englishPreviewPath); } catch { } }
        }

        LocalizationService.SetLanguage("es-ES");
        await RunGameSaveConsoleUiCheckAsync(library, game);
    }

    private static async Task RunGameSaveConsoleUiCheckAsync(TemporaryLibrary library, LauncherLess.Desktop.Models.Game game)
    {
        await library.Store.SetPreferenceAsync("controller.reducedMotion", "true");
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steamApi = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steamApi), new SteamCredentialStore(library.Store), library.DatabasePath);
        await vm.LoadForStartupAsync(CancellationToken.None);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var console = new ControllerWindow(library.Store, vm, _ => { }, _ => {},
            offersMediaHandler: new FakeHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
            playEntryAnimation: false)
        {
            SkipProfileSelector = true,
            Width = 1280,
            Height = 720,
            Left = -10000,
            Top = -10000,
            ShowActivated = true,
            ShowInTaskbar = false
        };
        string? consolePreviewPath = null;
        try
        {
            console.Show();
            await console.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(20));
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(console, ["Biblioteca", false])!;
            typeof(ControllerWindow).GetMethod("OpenGameDetails", flags)!.Invoke(console, [game]);
            await WaitForUiAsync(() => VisualDescendants<Button>(console).Any(button =>
                Equals(button.Tag, "console-game-options")), TimeSpan.FromSeconds(10));
            console.UpdateLayout();

            var input = typeof(ControllerWindow).GetMethod("Input", flags)!;
            input.Invoke(console, [ControllerAction.Menu]);
            await WaitForUiAsync(() => VisualDescendants<Button>(console).Any(button =>
                Equals(button.Tag, "game-option-saves")), TimeSpan.FromSeconds(10));
            console.UpdateLayout();
            var saveButton = VisualDescendants<Button>(console).Single(button =>
                Equals(button.Tag, "game-option-saves"));
            Check(saveButton.IsVisible && saveButton.ActualWidth > 0 && saveButton.MinHeight >= 56
                && AutomationProperties.GetName(saveButton) == "Guardados",
                "Console exposes save management as a Spanish-named detail option with a large focus target");

            consolePreviewPath = Path.Combine(Path.GetTempPath(), "LauncherLess-Console-GameSave-UI-"
                + Guid.NewGuid().ToString("N") + ".png");
            var consoleBitmap = new RenderTargetBitmap((int)Math.Ceiling(console.ActualWidth),
                (int)Math.Ceiling(console.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            consoleBitmap.Render(console);
            var consoleEncoder = new PngBitmapEncoder();
            consoleEncoder.Frames.Add(BitmapFrame.Create(consoleBitmap));
            await using (var output = File.Create(consolePreviewPath)) consoleEncoder.Save(output);
            Console.WriteLine("CONSOLE PREVIEW: " + consolePreviewPath);

            var managerOpened = false;
            var consolePaletteInherited = false;
            Exception? inputError = null;
            var backTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            backTimer.Tick += (_, _) =>
            {
                var manager = Application.Current!.Windows.OfType<GameSaveManagerWindow>().SingleOrDefault(window => window.IsVisible);
                if (manager is null) return;
                var lists = VisualDescendants<ListBox>(manager).ToArray();
                if (lists.Length != 2 || lists.Any(list => list.Items.Count == 0)) return;
                try
                {
                    managerOpened = true;
                    consolePaletteInherited = ReferenceEquals(manager.Resources["CanvasBrush"], console.Resources["CanvasBrush"])
                        && ReferenceEquals(manager.Resources["AccentBrush"], console.Resources["AccentBrush"]);
                    backTimer.Stop();
                    input.Invoke(console, [ControllerAction.Back]);
                }
                catch (Exception error)
                {
                    inputError = error;
                    manager.Close();
                    backTimer.Stop();
                }
            };
            backTimer.Start();
            console.Activate();
            saveButton.Focus();
            Keyboard.Focus(saveButton);
            input.Invoke(console, [ControllerAction.Confirm]);
            await WaitForUiAsync(() => typeof(ControllerWindow).GetField("_gameSaveWindow", flags)!.GetValue(console) is null && managerOpened,
                TimeSpan.FromSeconds(10));
            backTimer.Stop();
            Check(managerOpened && inputError is null && console.IsVisible,
                "The Console detail action opens save management and controller Back closes the modal");
            Check(typeof(ControllerWindow).GetField("_gameSaveWindow", flags)!.GetValue(console) is null,
                "Console clears the save modal reference after returning to the game details");
            Check(consolePaletteInherited, "The Console save manager inherits its current palette");
        }
        finally
        {
            console.Close();
            vm.Dispose();
            if (consolePreviewPath is not null) { try { File.Delete(consolePreviewPath); } catch { } }
        }
    }

    private static async Task RunConsoleTrailerUiChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SaveGameAsync(new("Trailer UI fixture", "Windows", SessionFixtureExecutable, "",
            AppContext.BaseDirectory, null, "", ""));
        var game = (await library.Store.GetGamesAsync("Trailer UI fixture", "all", LibraryStore.AllCollectionsId)).Single();
        await library.SqlAsync($"""
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,PlaytimeSeconds) VALUES(50,{game.Id},'Steam','620','steam://rungameid/620',0);
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive) VALUES(1,'Steam','fixture-account','Fixture',1);
            INSERT INTO Preferences(Key,Value) VALUES('achievement.profile.Steam','fixture-account');
            INSERT INTO AchievementCatalogs(Id,Provider,ScopeId,CatalogState,UniqueDefinitionCount) VALUES(1,'Steam','620','Supported',2);
            INSERT INTO AchievementCatalogCopies VALUES(50,1);
            INSERT INTO AchievementDefinitions(Id,CatalogId,ExternalId,LockedName,UnlockedName,LockedDescription,UnlockedDescription,IsSecret) VALUES
              (1,1,'one','First','First','First','First',0),(2,1,'two','Second','Second','Second','Second',0);
            INSERT INTO AchievementPlayerStates(ProviderAccountId,DefinitionId,State,UnlockedAtUtc,ObservedAtUtc) VALUES
              (1,1,'Unlocked','2026-10-26T12:00:00Z','2026-10-27T12:00:00Z'),(1,2,'Locked',NULL,'2026-10-27T12:00:00Z');
            INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,ProgressReadState) VALUES(1,1,'Current');
            """);
        game = (await library.Store.GetGamesAsync("Trailer UI fixture", "all", LibraryStore.AllCollectionsId)).Single();
        await library.Store.SetPreferenceAsync("controller.reducedMotion", "true");
        using var steamHttp = new HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steamApi = new SteamWebApiClient(steamHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steamApi), new SteamCredentialStore(library.Store), library.DatabasePath);
        await vm.LoadForStartupAsync(CancellationToken.None);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var trailerRequests = 0;
        using var trailerHttp = new HttpClient(new FakeHandler((_, _) =>
        {
            Interlocked.Increment(ref trailerRequests);
            return Json("{\"620\":{\"success\":true,\"data\":{\"movies\":[]}}}");
        }));
        using var trailerPlayback = new VideoPlaybackService();
        using var trailerService = new SteamTrailerPlaybackService(library.Store, vm.MediaPolicy, vm.MediaJobs,
            trailerPlayback, new SteamStoreTrailerProvider(trailerHttp));
        var console = new ControllerWindow(library.Store, vm, _ => { }, _ => { }, steamTrailerPlayback: trailerService,
            offersMediaHandler: new FakeHandler((_, _) => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)),
            playEntryAnimation: false)
        {
            SkipProfileSelector = true, Width = 1280, Height = 720, Left = -10000, Top = -10000, ShowInTaskbar = false
        };
        try
        {
            console.Show();
            await console.FirstHomeReady.WaitAsync(TimeSpan.FromSeconds(20));
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(console, ["Biblioteca", false])!;
            typeof(ControllerWindow).GetMethod("OpenGameDetails", flags)!.Invoke(console, [game]);
            await WaitForUiAsync(() => VisualDescendants<Button>(console).Any(button =>
                Equals(button.Tag, "console-game-options")), TimeSpan.FromSeconds(10));
            console.UpdateLayout();
            var options = VisualDescendants<Button>(console).Single(button => Equals(button.Tag, "console-game-options"));
            var favorite = VisualDescendants<Button>(console).Single(item => Equals(item.Tag, "console-home-favorite"));
            Check(ReferenceEquals(options.Parent, favorite.Parent) && options.MinHeight >= 56 && favorite.Width == 58 && favorite.Height == 58,
                "Game options and round favorite button share the hero actions row in the game details");
            var body = (Panel)typeof(ControllerWindow).GetField("_body", flags)!.GetValue(console)!;
            Check(!VisualDescendants<TextBlock>(body).Any(item => item.Text == LocalizationService.TranslateKey("YouTubeTrailerTitle")
                || item.Text == LocalizationService.TranslateKey("MediaGalleryTab") || item.Text == LocalizationService.TranslateKey("SimilarGamesHeading")
                || item.Text == LocalizationService.Translate("Actividad de este perfil")),
                "Game details omit the desktop YouTube, screenshot gallery, similar games and profile activity headings");
            await WaitForUiAsync(() => VisualDescendants<TextBlock>(body).Any(item => item.Text == "First"), TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            await CheckEmbeddedTrailerAsync(library, console);
            await library.Store.SetMediaSourceAsync(game.Id, "Steam", "620");
            await vm.MediaPolicy.SetCategoryAsync(MediaContentCategory.Trailers,
                new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: false));
            game = (await library.Store.GetGamesAsync("Trailer UI fixture", "all", LibraryStore.AllCollectionsId)).Single();
            var steamCopy = game.Copies.Single(copy => copy.Store == "Steam");
            typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(console, game);
            typeof(ControllerWindow).GetField("_detailPlayCopyId", flags)!.SetValue(console, steamCopy.Id);
            var schedule = typeof(ControllerWindow).GetMethod("ScheduleSteamTrailerPreview", flags)!;
            schedule.Invoke(console, [game, steamCopy]);
            await WaitForUiAsync(() => Volatile.Read(ref trailerRequests) > 0, TimeSpan.FromSeconds(2));
            Check(trailerRequests > 0, "The detail view starts requesting the trailer without the three-second selection delay");
            typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(console, null);
            typeof(ControllerWindow).GetField("_screen", flags)!.SetValue(console, "Inicio");
            typeof(ControllerWindow).GetField("_focusedGame", flags)!.SetValue(console, game.Id);
            var previousRequests = trailerRequests;
            schedule.Invoke(console, [game, steamCopy]);
            await Task.Delay(500);
            Check(trailerRequests == previousRequests, "The home selection still waits before requesting a trailer");
            typeof(ControllerWindow).GetMethod("CancelSteamTrailerPreview", flags)!.Invoke(console, [true]);
        }
        finally { console.Close(); vm.Dispose(); }
    }

    private static async Task CheckEmbeddedTrailerAsync(TemporaryLibrary library, ControllerWindow console)
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Video", "h264-aac.mp4.b64");
        var path = Path.Combine(library.Root, "preview.mp4");
        await File.WriteAllBytesAsync(path, Convert.FromBase64String(await File.ReadAllTextAsync(fixture)));
        var asset = CreateRuntimeAsset("preview", path);
        var playlist = VideoPlaybackMediaResolver.CreatePlaylist(asset, [asset], out _, out _);
        using var playback = new VideoPlaybackService();
        string? previewPath = null;
        try
        {
            var task = playback.PlayTrailerStreamAsync(playlist, console, preview: true, muted: true, CancellationToken.None);
            await WaitForUiAsync(() => playback.ActiveWindow is not null, TimeSpan.FromSeconds(10));
            var player = playback.ActiveWindow!;
            await WaitForUiAsync(() => player.HasDisplayedFirstFrame || player.PlaybackState == VideoPlaybackState.Disposed,
                TimeSpan.FromSeconds(30));
            Check(player.HasDisplayedFirstFrame && !player.IsVisible && playback.IsTrailerPreviewActive,
                "Console trailer preview renders its first frame without opening a player window");
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var host = (Border)typeof(ControllerWindow).GetField("_detailTrailerHost", flags)!.GetValue(console)!;
            typeof(ControllerWindow).GetField("_gameTrailerDelayElapsed", flags)!.SetValue(console, true);
            typeof(ControllerWindow).GetMethod("NoteGameTrailerReady", flags)!.Invoke(console, [true]);
            console.UpdateLayout();
            Check(host.Child is not null && host.Child.IsVisible && host.Opacity == 1,
                "The trailer replaces the hero identity slot in the game details");
            var bounds = host.TransformToAncestor(console).TransformBounds(new Rect(new Point(), host.RenderSize));
            Check(bounds.Bottom <= console.ActualHeight - 50, "The trailer fits inside the hero slot without scrolling");
            previewPath = Path.Combine(Path.GetTempPath(), "LauncherLess-Console-Trailer-" + Guid.NewGuid().ToString("N") + ".png");
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(console.ActualWidth),
                (int)Math.Ceiling(console.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(console);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using (var output = File.Create(previewPath)) encoder.Save(output);
            Console.WriteLine("TRAILER PREVIEW: " + previewPath);
            Check(!playback.HandleControllerAction(ControllerAction.Confirm),
                "Background trailer preview does not intercept Console controls");
            playback.StopTrailerStream(previewOnly: true);
            await task;
            Check(player.PlaybackState == VideoPlaybackState.Disposed && !playback.IsTrailerPreviewActive && host.Child is null,
                "Stopping the background preview disposes the player and restores Console");
        }
        finally
        {
            if (previewPath is not null) { try { File.Delete(previewPath); } catch { } }
        }
    }

    private static async Task WaitForUiAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!condition())
        {
            if (DateTimeOffset.UtcNow >= deadline) throw new TimeoutException("The save management window did not finish loading.");
            await Task.Delay(25);
        }
    }
}
