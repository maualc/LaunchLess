using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LauncherLess.Desktop;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;

internal static partial class Program
{
    private static int RunConsoleTrophyChecks(bool languageOnly = false, bool loadingOnly = false)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        try
        {
            LocalizationService.SetLanguage("es-ES");
            var xaml = File.ReadAllText("src/LauncherLess.Desktop/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = loadingOnly ? RunAchievementPreparationChecksAsync() : languageOnly ? RunAchievementLanguageUiChecksAsync() : RunConsoleTrophyChecksAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} console trophy checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app.Shutdown(); }
    }

    private static async Task RunConsoleTrophyChecksAsync()
    {
        var sample = new GameAchievement("a", "Achievement", "Description", null, true, DateTimeOffset.UtcNow, false, Tier: "Gold");
        foreach (var (rarity, expected) in new (double?, string)[] { (0, "Gold"), (4.999, "Gold"), (5, "Silver"), (24.999, "Silver"), (25, "Bronze"), (100, "Bronze"), (null, ""), (-1, ""), (101, ""), (double.NaN, "") })
            Check(ConsoleTrophies.Grade(sample with { RarityPercent = rarity }) == expected, $"Percentage classification: {rarity} -> {expected}");
        Check(ConsoleTrophies.GradeSummary(sample with { RarityPercent = 4.5 }) == $"{ConsoleTrophies.GradeLabel("Gold")} · {4.5:0.#}%",
            "GradeSummary combines grade and rarity percentage");
        Check(ConsoleTrophies.GradeSummary(sample with { RarityPercent = null }) == "",
            "GradeSummary omits missing grade and rarity without dangling separators");
        Check(ConsoleTrophies.GradeSummary(sample with { Provider = "Epic", Tier = "Gold", RarityPercent = null }) == ConsoleTrophies.GradeLabel("Gold"),
            "GradeSummary keeps Epic official tier when rarity percentage is missing");
        foreach (var count in new[] { 0, 1, 8, 9, 20, 21, 32, 33 })
        {
            var pages = Enumerable.Range(0, ConsoleTrophies.PageCount(count)).SelectMany(page => Enumerable.Range(0, count).Skip(ConsoleTrophies.PageOffset(page)).Take(ConsoleTrophies.PageSize(page))).ToArray();
            Check(pages.SequenceEqual(Enumerable.Range(0, count)), $"Pagination covers {count} games without omissions or repeats");
        }
        var raritySnapshot = new AchievementSyncSnapshot(
            new("Steam", "100", "en-US", [new("a", null, "A", "A", "", "", null, null, false, true), new("b", null, "B", "B", "", "", null, null, false, true)], true, DateTimeOffset.UtcNow),
            new("Steam", "100", new("Steam", "fixture", "Fixture"), [], [], true, "Current", DateTimeOffset.UtcNow));
        var publicRequest = false;
        using (var rarityHttp = new System.Net.Http.HttpClient(new FakeHandler((request, _) =>
        {
            publicRequest = request.RequestUri!.AbsolutePath.Contains("GetGlobalAchievementPercentagesForApp") && request.RequestUri.Query == "?gameid=100";
            return Json("""{"achievementpercentages":{"achievements":[{"name":"a","percent":"4.5"},{"name":"b","percent":101}]}}""");
        })))
        {
            var enriched = await LauncherLess.Desktop.Services.Achievements.SteamAchievementRarity.EnrichAsync(raritySnapshot, 100, client: rarityHttp);
            Check(publicRequest && enriched.Catalog.Definitions[0].RarityPercent == 4.5 && enriched.Catalog.Definitions[1].RarityPercent is null,
                "Steam reads public percentages by achievement ID and rejects values outside 0–100");
            Check(ReferenceEquals(enriched.Progress, raritySnapshot.Progress), "Rarity enrichment preserves authoritative player progress");
        }
        using (var unavailableHttp = new System.Net.Http.HttpClient(new FakeHandler((_, _) => new(System.Net.HttpStatusCode.ServiceUnavailable))))
            Check(ReferenceEquals(await LauncherLess.Desktop.Services.Achievements.SteamAchievementRarity.EnrichAsync(raritySnapshot, 100, client: unavailableHttp), raritySnapshot), "Unavailable rarity does not block achievement synchronization");
        using var library = new TemporaryLibrary(); await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("console.entryAnimation", "false");
        await library.Store.SetPreferenceAsync("ui.language", "es-ES");
        await library.SqlAsync("""
            WITH RECURSIVE n(Id) AS (SELECT 1 UNION ALL SELECT Id+1 FROM n WHERE Id<23)
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) SELECT Id,'Juego de prueba '||printf('%02d',Id),'Windows','','2026-01-01' FROM n;
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) SELECT Id,Id,'Steam',CAST(Id AS TEXT),'' FROM Games;
            INSERT INTO Preferences(Key,Value) SELECT 'controller.override.Steam.'||Id,'Full' FROM Games;
            """);
        var account = new AchievementAccount("Steam", "console-fixture", "Fixture");
        await library.Store.EnsureAchievementAccountAsync(account);
        var now = DateTimeOffset.UtcNow;
        for (var game = 1; game <= 23; game++)
        {
            var definitions = Enumerable.Range(0, 16).Select(i => new AchievementDefinition(i.ToString(), null,
                "Logro " + i, "Logro " + i, "Descripción del desafío para comprobar el espacio disponible.", "Descripción del desafío para comprobar el espacio disponible.",
                null, null, i == 15, true, Tier: "Gold", RarityPercent: i == 14 ? null : i * 6d)).ToArray();
            var states = definitions.Select((definition, i) => new AchievementPlayerState(definition.ExternalId, null,
                i < Math.Max(1, 17 - game) ? AchievementState.Unlocked : AchievementState.Locked, null, null, i < Math.Max(1, 17 - game) ? now.AddDays(-i) : null)).ToArray();
            var snapshot = new AchievementSyncSnapshot(new("Steam", game.ToString(), "es-ES", definitions, true, now),
                new("Steam", game.ToString(), account, states, [], true, "Current", now));
            await library.Store.SaveAchievementSnapshotAsync(snapshot);
            if (game == 1)
            {
                await library.Store.SaveAchievementSnapshotAsync(snapshot with { Catalog = snapshot.Catalog with { Definitions = definitions.Select(item => item with { RarityPercent = null }).ToArray() } });
                Check((await library.Store.GetAchievementViewAsync(1)).Achievements.Single(item => item.ExternalId == "0").RarityPercent == 0,
                    "A later missing rarity response retains a cached zero-percent achievement");
            }
        }
        var data = await library.Store.GetConsoleTrophiesAsync();
        Check(data.Count == 23 * 16 && data.All(entry => entry.Achievement.IsVerified), "Bulk overview loads the current catalog");
        Check(data.Any(entry => entry.Achievement.Name == "Logro oculto" && entry.Achievement.IconUrl is null), "Locked secrets remain concealed");
        var other = account with { ExternalAccountId = "second-fixture" };
        await library.Store.EnsureAchievementAccountAsync(other);
        Check((await library.Store.GetConsoleTrophiesAsync()).All(entry => !entry.Achievement.IsUnlocked), "Account selection excludes another player's unlocks");
        await library.Store.EnsureAchievementAccountAsync(account);

        using var http = new System.Net.Http.HttpClient(new FakeHandler((_, _) => Json("{}")));
        using var steam = new SteamWebApiClient(http);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store), new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new LauncherLess.Desktop.Services.Offers.OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));
        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { },
            offersMediaHandler: new FakeHandler((_, _) => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)))
            { ShowInTaskbar = false };
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        // This UI fixture uses synthetic app IDs. Public metadata is tested below
        // with an injected HTTP client, never against Steam's live service.
        typeof(ControllerWindow).GetField("_steamRarityLastAttemptUtc", flags)!.SetValue(window, DateTimeOffset.UtcNow);
        var output = Path.Combine(library.Root, "console-trophies"); Directory.CreateDirectory(output);
        void Call(string method, params object[] args) => typeof(ControllerWindow).GetMethods(flags).Single(info => info.Name == method && info.GetParameters().Length == args.Length).Invoke(window, args);
        IEnumerable<T> Find<T>() => ControllerDescendants(window).OfType<T>();
        UniformGrid GameGrid() => Find<UniformGrid>().Single(grid => grid.Rows == 4);
        void Capture(string name)
        {
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(output, name + ".png")); encoder.Save(file);
        }
        try
        {
            window.Show(); await Task.Delay(400);
            var profileId = await library.Store.GetActiveLocalProfileIdAsync();
            await (Task)typeof(ControllerWindow).GetMethod("EnterConsoleProfileAsync", flags)!.Invoke(window, [profileId, false])!;
            window.WindowState = WindowState.Normal; window.Width = 1920; window.Height = 1080;
            Call("Go", "Logros");
            await WaitUntilAsync(() => Task.FromResult(Find<UniformGrid>().Any(grid => grid.Rows == 4 && grid.Children.Count == 8)), TimeSpan.FromSeconds(15));
            await Task.Delay(200);
            window.UpdateLayout();
            Check(GameGrid().Columns == 2 && Find<FrameworkElement>().Any(e => Equals(e.Tag, "trophy-overview")), "First page reserves a summary column and eight games");
            var rare = Find<Button>().Where(button => button.Tag is string tag && tag.StartsWith("rare-trophy-")).ToArray();
            Check(rare.Length == 12, "Rarest earned achievements expose twelve selectable buttons");
            var overview = Find<FrameworkElement>().Single(e => Equals(e.Tag, "trophy-overview"));
            Check(overview.ActualHeight > 300 && rare.All(button => button.ActualHeight > 48), "Overview icons retain usable controller targets");
            Capture("overview-1920");
            rare[0].Focus(); rare[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(Find<FrameworkElement>().Any(e => Equals(e.Tag, "rare-trophy-detail")), "Selecting a rare achievement opens its detail");
            if ((bool)typeof(ControllerWindow).GetProperty("MotionEnabled", flags)!.GetValue(window)!)
            {
                await Task.Delay(30);
                var animatedOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                Check(System.Windows.DependencyPropertyHelper.GetValueSource(animatedOverlay, UIElement.OpacityProperty).IsAnimated,
                    "Opening an achievement starts its fade transition");
            }
            await Task.Delay(350); Capture("rare-detail-1920");
            Call("Back");
            await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
            Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, rare[0]), "Closing the detail restores the originating icon focus");
            foreach (var faceButton in new[] { ControllerAction.Confirm, ControllerAction.Back, ControllerAction.Context, ControllerAction.Search })
            {
                rare[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(35);
                var detailOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                var consoleFocus = (Border)typeof(ControllerWindow).GetField("_consoleFocus", flags)!.GetValue(window)!;
                Check(detailOverlay.FocusVisualStyle is null && consoleFocus.Visibility != Visibility.Visible,
                    "Achievement details do not show an outer WPF or Console focus rectangle");
                Check(!ControllerDescendants(detailOverlay).OfType<Button>().Any(), "Achievement details do not contain a Close button");
                var backHint = ControllerDescendants(detailOverlay).OfType<StackPanel>().Single(panel => Equals(panel.Tag, "rare-trophy-back-hint"));
                Check(backHint.HorizontalAlignment == HorizontalAlignment.Right && backHint.VerticalAlignment == VerticalAlignment.Bottom
                    && ControllerDescendants(backHint).OfType<System.Windows.Shapes.Path>().Any()
                    && ControllerDescendants(backHint).OfType<TextBlock>().Any(text => text.Text == LocalizationService.Translate("Volver")),
                    "Achievement details display the circle and localized Back hint at bottom right");
                Call("Input", faceButton);
                await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
                Check(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))
                    && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, rare[0]),
                    "Every face button closes achievement details and restores focus: " + faceButton);
            }

            foreach (var expected in new[] { 12, 3 })
            {
                Find<Button>().Single(button => Equals(button.Tag, "trophy-next")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(120); window.UpdateLayout();
                Check(GameGrid().Columns == 3 && GameGrid().Children.Count == expected, "Subsequent pages hold twelve games and the final remainder");
            }
            Check(!Find<Button>().Single(button => Equals(button.Tag, "trophy-next")).IsEnabled, "Last page disables the next arrow");
            Capture("page-three-1920");
            typeof(ControllerWindow).GetField("_page", flags)!.SetValue(window, 0); Call("Render"); await Task.Delay(120);
            window.Width = 1280; window.Height = 720; window.UpdateLayout(); await Task.Delay(120); Capture("overview-1280");
            var smallRare = Find<Button>().Where(button => button.Tag is string tag && tag.StartsWith("rare-trophy-")).ToArray();
            Check(smallRare.Length == 12 && smallRare.All(button => button.ActualWidth > 40 && button.ActualHeight > 32), "720p retains all twelve selectable rare icons");
            var viewport = (FrameworkElement)typeof(ControllerWindow).GetField("_bodyScroll", flags)!.GetValue(window)!;
            Check(smallRare.All(button => button.TransformToAncestor(viewport).TransformBounds(new Rect(button.RenderSize)).Bottom <= viewport.ActualHeight + 1),
                "All twelve rare icons fit inside the 720p viewport without clipping");
            Check(GameGrid().Children.OfType<Button>().All(button => ControllerDescendants(button).OfType<TextBlock>()
                .Any(text => text.Text.StartsWith("Juego de prueba") && text.ActualHeight >= 18 && text.TransformToAncestor(button).TransformBounds(new Rect(text.RenderSize)).Top >= 0)),
                "All eight 720p cards retain a visible game title");
            window.Width = 1920; window.Height = 1080;
            window.UpdateLayout(); await Task.Delay(160);
            var firstGame = GameGrid().Children.OfType<Button>().First(); firstGame.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if ((bool)typeof(ControllerWindow).GetProperty("MotionEnabled", flags)!.GetValue(window)!)
            {
                await Task.Delay(30);
                var surface = (UIElement)typeof(ControllerWindow).GetField("_contentHost", flags)!.GetValue(window)!;
                await WaitUntilAsync(() => Task.FromResult(System.Windows.DependencyPropertyHelper.GetValueSource(surface, UIElement.OpacityProperty).IsAnimated), TimeSpan.FromSeconds(2));
                Check(System.Windows.DependencyPropertyHelper.GetValueSource(surface, UIElement.OpacityProperty).IsAnimated,
                    "Entering a game's achievements starts its page transition");
            }
            await Task.Delay(500);
            var titleArtwork = new DrawingVisual();
            using (var drawing = titleArtwork.RenderOpen())
                drawing.DrawText(new FormattedText("FIXTURE GAME", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), 42, Brushes.White, 1), new Point(0, 0));
            var titleBitmap = new RenderTargetBitmap(340, 64, 96, 96, PixelFormats.Pbgra32); titleBitmap.Render(titleArtwork);
            var titleEncoder = new PngBitmapEncoder(); titleEncoder.Frames.Add(BitmapFrame.Create(titleBitmap));
            var titlePath = Path.Combine(library.Root, "fixture-logo.png");
            using (var titleFile = File.Create(titlePath)) titleEncoder.Save(titleFile);
            var wallpaperPath = Path.Combine(library.Root, "fixture-wallpaper.png");
            WriteSolidPng(wallpaperPath, 640, 360, 24, 82, 168);
            var detail = (Game)typeof(ControllerWindow).GetField("_detail", flags)!.GetValue(window)!;
            typeof(ControllerWindow).GetField("_detail", flags)!.SetValue(window,
                detail with { MetadataLogoPath = titlePath, MetadataBackgroundPath = wallpaperPath });
            typeof(ControllerWindow).GetField("_ambientMode", flags)!.SetValue(window, "solid");
            Call("RenderGameAchievements");
            await Task.Delay(500); window.UpdateLayout(); Capture("game-achievements-1920");
            var wallpaper = HomeRailField<Image>(window, "_background");
            Check(wallpaper.IsVisible && wallpaper.Source is BitmapImage bitmap && bitmap.UriSource.LocalPath == wallpaperPath,
                "Game achievements display the selected game's wallpaper over the general Console background");
            var titleHost = Find<Grid>().Single(grid => Equals(grid.Tag, "achievement-game-title"));
            Check(titleHost.Children.OfType<Image>().Single().IsVisible
                && titleHost.Children.OfType<TextBlock>().Single().Visibility == Visibility.Collapsed,
                "Game achievements show the title artwork instead of fallback text");
            var list = Find<ListBox>().Single(box => box.ItemsSource == vm.VisibleAchievements);
            Check(list.Items.Count == 16, "Game detail reads the selected game's achievement list");
            var row = ControllerDescendants(list).OfType<Grid>().First(grid => Equals(grid.Tag, "achievement-row"));
            Check(row.ActualHeight < 120 && ControllerDescendants(row).OfType<TextBlock>().Any(text => Grid.GetColumn(text) == 2 && text.Text.Contains("Descripción")), "Compact rows place the description beside the title and state");
            var utilities = (Panel)typeof(ControllerWindow).GetField("_utilities", flags)!.GetValue(window)!;
            var menu = (Button)typeof(ControllerWindow).GetField("_quickMenuButton", flags)!.GetValue(window)!;
            Check(utilities.Children.OfType<UIElement>().Where(item => item.IsVisible).SequenceEqual(new UIElement[] { menu })
                && !((FrameworkElement)typeof(ControllerWindow).GetField("_headerNavigationBar", flags)!.GetValue(window)!).IsVisible,
                "Game achievements expose only the sidebar button in the top bar");
            var backButton = Find<Button>().Single(button => Equals(button.Tag, "achievement-back"));
            var header = (FrameworkElement)typeof(ControllerWindow).GetField("_headerOverlayHost", flags)!.GetValue(window)!;
            var backBounds = backButton.TransformToAncestor(header).TransformBounds(new Rect(backButton.RenderSize));
            var menuBounds = menu.TransformToAncestor(header).TransformBounds(new Rect(menu.RenderSize));
            Check(backButton.IsVisible && backBounds.Left < menuBounds.Left && Math.Abs(backBounds.Top - menuBounds.Top) < 1
                && backBounds.Width is >= 88 and <= 110 && Math.Abs(backBounds.Height - menuBounds.Height) < 1,
                "The compact back button shares the top row with the sidebar menu");
            Check(!((Panel)titleHost.Parent).Children.OfType<Button>().Any(),
                "The achievements content starts with the title without allocating a back-button row");
            Check(row.ColumnDefinitions.Count == 4 && ControllerDescendants(row).OfType<StackPanel>()
                .Any(item => Equals(item.Tag, "achievement-grade") && Grid.GetColumn(item) == 3
                    && ControllerDescendants(item).OfType<System.Windows.Shapes.Path>().Any()),
                "The grade and its trophy icon occupy the trailing column");
            foreach (var size in new[] { new Size(1920, 1080), new Size(1280, 720) })
            {
                window.Width = size.Width; window.Height = size.Height; window.UpdateLayout();
                await Task.Delay(450); window.UpdateLayout();
                list = Find<ListBox>().Single(box => box.ItemsSource == vm.VisibleAchievements);
                var toolbarButtons = ((Button[])typeof(ControllerWindow).GetField("_achievementToolbarButtons", flags)!.GetValue(window)!)
                    .Where(button => button.IsEnabled && button.IsVisible).ToArray();
                backButton.Focus(); Call("Input", ControllerAction.Right);
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, menu), "Right connects Back to the sidebar menu");
                Call("Input", ControllerAction.Left);
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, backButton), "Left connects the sidebar menu to Back");
                Call("Input", ControllerAction.Down);
                Check(list.SelectedIndex == 0 && System.Windows.Input.Keyboard.FocusedElement is ListBoxItem,
                    "Down from Back enters the first achievement");
                Call("Input", ControllerAction.Up);
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, toolbarButtons[0]),
                    "Up from the first achievement returns to Search");
                Call("Input", ControllerAction.Left);
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, backButton), "Left from Search reaches Back");
                Call("Input", ControllerAction.Down); Call("Input", ControllerAction.Up);
                foreach (var toolbarButton in toolbarButtons)
                {
                    Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, toolbarButton), "Toolbar navigation skips disabled buttons");
                    Call("Input", ControllerAction.Up);
                    Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, menu), "Up from every toolbar button reaches the sidebar menu");
                    Call("Input", ControllerAction.Down);
                    Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, toolbarButton), "Down from the menu restores the toolbar position");
                    Call("Input", ControllerAction.Right);
                }
                Call("Input", ControllerAction.Down); Call("Input", ControllerAction.Left);
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, backButton), "Left from the first achievement returns to Back");
                Call("Input", ControllerAction.Down); Call("Input", ControllerAction.Down); Call("Input", ControllerAction.Up);
                Check(list.SelectedIndex == 0, "Achievement navigation moves down and back up without trapping focus");
                var source = System.Windows.PresentationSource.FromVisual(window)!;
                var up = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Up)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                typeof(ControllerWindow).GetMethod("KeyInput", flags)!.Invoke(window, [window, up]);
                Check(up.Handled && ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, toolbarButtons[0]),
                    "Physical keyboard arrows use the same exit from the achievement list");
                var scroll = (ScrollViewer)typeof(ControllerWindow).GetField("_achievementListScroll", flags)!.GetValue(window)!;
                scroll.ScrollToTop(); await Task.Delay(60);
                var mask = (LinearGradientBrush)scroll.OpacityMask;
                Check(mask is not null && mask.GradientStops[0].Color.A == 255 && mask.GradientStops[3].Color.A == 0,
                    "The top of the list fades only its overflowing bottom edge");
                scroll.ScrollToVerticalOffset(scroll.ScrollableHeight / 2); await Task.Delay(60);
                Check(((LinearGradientBrush)scroll.OpacityMask).GradientStops[0].Color.A == 0
                    && ((LinearGradientBrush)scroll.OpacityMask).GradientStops[3].Color.A == 0,
                    "Scrolling through achievements fades both clipped edges");
                scroll.ScrollToBottom(); await Task.Delay(60);
                Check(((LinearGradientBrush)scroll.OpacityMask).GradientStops[3].Color.A == 255,
                    "The end of the list keeps its last achievement fully visible");
                var fixedTitle = Find<Grid>().Single(grid => Equals(grid.Tag, "achievement-game-title"));
                var titlePosition = fixedTitle.TransformToAncestor(window).Transform(new Point());
                foreach (var index in new[] { 0, 7, 15 })
                {
                    list.SelectedIndex = index;
                    list.UpdateLayout();
                    var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(index);
                    item.Focus(); item.BringIntoView();
                    await Task.Delay(230); window.UpdateLayout();
                    Check((fixedTitle.TransformToAncestor(window).Transform(new Point()) - titlePosition).Length < .75,
                        "Scrolling achievements leaves the game header fixed");
                    var root = (FrameworkElement)typeof(ControllerWindow).GetField("_root", flags)!.GetValue(window)!;
                    var expected = item.TransformToAncestor(root).TransformBounds(new Rect(item.RenderSize)); expected.Inflate(3, 3);
                    var visible = (Rect)typeof(ControllerWindow).GetMethod("GetVisibleFocusOutlineBounds", flags)!.Invoke(window, [item, expected])!;
                    Check(!visible.IsEmpty && Math.Abs(visible.Width - expected.Width) < .75 && Math.Abs(visible.Height - expected.Height) < .75,
                        $"The achievement outline fits all viewport edges at {size.Width} for row {index}: expected={expected}, visible={visible}");
                }
                Capture($"game-achievements-focus-{size.Width}");
            }
            {
                list = Find<ListBox>().Single(box => box.ItemsSource == vm.VisibleAchievements);
                var unlockedIndex = Enumerable.Range(0, list.Items.Count).First(i => ((GameAchievement)list.Items[i]).RarityPercent is >= 0 and <= 100);
                list.SelectedIndex = unlockedIndex;
                list.UpdateLayout();
                var unlockedItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(unlockedIndex);
                var unlockedAchievement = (GameAchievement)list.Items[unlockedIndex];
                unlockedItem.Focus();
                Call("Input", ControllerAction.Confirm);
                var gameDetailOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                var overlayTexts = ControllerDescendants(gameDetailOverlay).OfType<TextBlock>().Select(text => text.Text).ToArray();
                var expectedGrade = ConsoleTrophies.Grade(unlockedAchievement);
                var expectedRarity = $"{unlockedAchievement.RarityPercent!.Value:0.#}%";
                var hasGradeIcon = ControllerDescendants(gameDetailOverlay).OfType<FrameworkElement>()
                    .Any(element => Equals(element.Tag, "trophy-grade-icon:" + expectedGrade));
                Check(overlayTexts.Contains(unlockedAchievement.Name)
                    && overlayTexts.Any(text => text.Contains(unlockedAchievement.Description))
                    && hasGradeIcon
                    && overlayTexts.Contains(expectedRarity)
                    && !overlayTexts.Any(text => text.Contains(ConsoleTrophies.GradeLabel(expectedGrade), StringComparison.OrdinalIgnoreCase)),
                    "Confirming an achievement in the game list opens its detail overlay with the trophy icon instead of grade text");
                Call("Input", ControllerAction.Back);
                await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, unlockedItem),
                    "Closing a game achievement detail restores focus to that achievement row");

                var noRarityIndex = Enumerable.Range(0, list.Items.Count).First(i => ((GameAchievement)list.Items[i]).RarityPercent is null);
                list.SelectedIndex = noRarityIndex;
                list.UpdateLayout();
                var noRarityItem = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(noRarityIndex);
                var noRarityAchievement = (GameAchievement)list.Items[noRarityIndex];
                noRarityItem.Focus();
                var keySource = System.Windows.PresentationSource.FromVisual(window)!;
                var enterKey = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Return)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                typeof(ControllerWindow).GetMethod("KeyInput", flags)!.Invoke(window, [window, enterKey]);
                var noRarityOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                var noRarityTexts = ControllerDescendants(noRarityOverlay).OfType<TextBlock>().Select(text => text.Text).ToArray();
                Check(enterKey.Handled && noRarityTexts.Contains(noRarityAchievement.Name) && noRarityTexts.All(text => !text.Contains("· %")),
                    "Pressing Enter on an achievement without rarity opens its detail cleanly");
                var escKey = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, keySource, 0, System.Windows.Input.Key.Escape)
                { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                typeof(ControllerWindow).GetMethod("KeyInput", flags)!.Invoke(window, [window, escKey]);
                await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, noRarityItem),
                    "Closing with Escape restores focus to the achievement row");

                var mouseTarget = unlockedItem;
                mouseTarget.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseDownEvent });
                mouseTarget.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseUpEvent });
                var clickedOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                Check(ControllerDescendants(clickedOverlay).OfType<TextBlock>().Any(text => text.Text == unlockedAchievement.Name),
                    "Clicking an achievement row with the mouse opens its detail overlay");
                clickedOverlay.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent });
                clickedOverlay.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                { RoutedEvent = System.Windows.Input.Mouse.MouseUpEvent });
                await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
                Check(ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, mouseTarget),
                    "Clicking the detail overlay closes it and restores row focus");
            }
            var transitionSurface = (UIElement)typeof(ControllerWindow).GetField("_contentHost", flags)!.GetValue(window)!;
            Call("Back");
            await Task.Delay(35);
            var outgoingTransition = (Image)typeof(ControllerWindow).GetField("_screenTransitionGhost", flags)!.GetValue(window)!;
            Check(outgoingTransition.HasAnimatedProperties && transitionSurface.Opacity == 0,
                "Returning from achievements finishes the outgoing page before showing its destination");
            Capture("transition-back");
            await Task.Delay(600);
            var transitionGeneration = (int)typeof(ControllerWindow).GetField("_screenTransitionGeneration", flags)!.GetValue(window)!;
            Call("Render");
            await Task.Delay(50);
            Check((int)typeof(ControllerWindow).GetField("_screenTransitionGeneration", flags)!.GetValue(window)! == transitionGeneration
                && !transitionSurface.HasAnimatedProperties && transitionSurface.Opacity == 1,
                "Refreshing the same screen does not restart its transition or flash");
            GameGrid().Children.OfType<Button>().Skip(1).First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(600);
            {
                var lockedList = Find<ListBox>().Single(box => box.ItemsSource == vm.VisibleAchievements);
                var lockedIndex = Enumerable.Range(0, lockedList.Items.Count).First(i => !((GameAchievement)lockedList.Items[i]).IsUnlocked);
                lockedList.SelectedIndex = lockedIndex;
                lockedList.UpdateLayout();
                var lockedItem = (ListBoxItem)lockedList.ItemContainerGenerator.ContainerFromIndex(lockedIndex);
                var lockedAchievement = (GameAchievement)lockedList.Items[lockedIndex];
                lockedItem.Focus();
                Call("Input", ControllerAction.Confirm);
                var lockedOverlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
                var lockedTexts = ControllerDescendants(lockedOverlay).OfType<TextBlock>().Select(text => text.Text).ToArray();
                Check(lockedTexts.Contains(lockedAchievement.Name) && lockedTexts.Contains(lockedAchievement.StateLabel),
                    "Locked achievements also open details and display their locked state");
                Call("Back");
                await WaitUntilAsync(() => Task.FromResult(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail"))), TimeSpan.FromSeconds(2));
            }
            typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
            Call("Back"); await Task.Delay(150);
            Check(((FrameworkElement)typeof(ControllerWindow).GetField("_headerNavigationBar", flags)!.GetValue(window)!).IsVisible
                && ((TextBlock)typeof(ControllerWindow).GetField("_clock", flags)!.GetValue(window)!).IsVisible,
                "Leaving game achievements restores the navigation and clock");
            Check(!backButton.IsVisible, "Leaving achievements hides its dedicated back button");
            var noMotionRare = Find<Button>().First(button => button.Tag is string tag && tag.StartsWith("rare-trophy-"));
            noMotionRare.Focus(); noMotionRare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var overlay = Find<Grid>().Single(grid => Equals(grid.Tag, "rare-trophy-detail"));
            Check(!System.Windows.DependencyPropertyHelper.GetValueSource(overlay, UIElement.OpacityProperty).IsAnimated, "Reduced motion opens achievements without animation clocks");
            Call("Back"); Check(!Find<Grid>().Any(grid => Equals(grid.Tag, "rare-trophy-detail")), "Reduced motion closes the detail immediately");
            typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, false);
            foreach (var destination in new[] { "Biblioteca", "Perfil", "Ajustes", "Logros" })
            {
                var navigation = (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(window, [destination, false])!;
                await Task.Delay(35);
                Check(outgoingTransition.HasAnimatedProperties && transitionSurface.Opacity == 0,
                    "Screen navigation hides the destination during exit: " + destination);
                await navigation;
                var entranceDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
                while ((outgoingTransition.Source is not null || transitionSurface.Opacity <= 0) && DateTimeOffset.UtcNow < entranceDeadline)
                    await Task.Delay(20);
                Check(outgoingTransition.Source is null && transitionSurface.HasAnimatedProperties && transitionSurface.Opacity > 0,
                    "Screen entrance starts after releasing the outgoing page: " + destination);
                await WaitUntilAsync(() => Task.FromResult(!transitionSurface.HasAnimatedProperties && transitionSurface.Opacity == 1), TimeSpan.FromSeconds(2));
                Check(!transitionSurface.HasAnimatedProperties && transitionSurface.Opacity == 1,
                    "Screen navigation settles without residual opacity clocks: " + destination);
                var outgoingFrame = (Image)typeof(ControllerWindow).GetField("_screenTransitionGhost", flags)!.GetValue(window)!;
                Check(outgoingFrame.Source is null && outgoingFrame.Visibility == Visibility.Collapsed,
                    "Screen navigation releases the outgoing frame: " + destination);
            }

            foreach (var destination in new[] { "Biblioteca", "Perfil", "Ajustes" })
            {
                await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(window, [destination, false])!;
                await Task.Delay(45);
            }
            await WaitUntilAsync(() => Task.FromResult(transitionSurface.Opacity == 1 && !transitionSurface.HasAnimatedProperties), TimeSpan.FromSeconds(2));
            Check(transitionSurface.Opacity == 1 && !transitionSurface.HasAnimatedProperties
                && outgoingTransition.Source is null && outgoingTransition.Visibility == Visibility.Collapsed,
                "Rapid navigation cancels stale exits and leaves the latest page fully visible");
            typeof(ControllerWindow).GetField("_reducedMotion", flags)!.SetValue(window, true);
            await (Task)typeof(ControllerWindow).GetMethod("GoCoreAsync", flags)!.Invoke(window, ["Perfil", false])!;
            Check(transitionSurface.Opacity == 1 && !transitionSurface.HasAnimatedProperties && outgoingTransition.Source is null,
                "Reduced motion switches pages immediately without retaining an outgoing frame");
        }
        catch
        {
            Console.Error.WriteLine("Screen=" + typeof(ControllerWindow).GetField("_screen", flags)!.GetValue(window));
            Console.Error.WriteLine(string.Join(" | ", Find<TextBlock>().Select(text => text.Text).TakeLast(35)));
            Capture("failure");
            throw;
        }
        finally { window.Close(); vm.Dispose(); }
    }
}
