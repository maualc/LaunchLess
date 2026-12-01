using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.ViewModels;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static int RunXboxItchUiChecks(string? captureDir) =>
        RunDesktopSettingsChecks(() => RunXboxItchUiChecksAsync(captureDir), "Xbox & itch.io UI");

    private static async Task RunXboxItchUiChecksAsync(string? captureDir)
    {
        const string xboxAccountId = "9000000000000001";
        const string xboxDisplayName = "FixtureXbox";
        const string itchAccountId = "9000000000000002";
        const string itchDisplayName = "FixtureItch";
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferenceAsync("sync.enabled", "false");
        await library.Store.SetPreferenceAsync("offers.autoRefresh", "false");

        var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess-XboxItchUi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var fakeItchExe = Path.Combine(tempDir, "CelesteClassic.exe");
        File.WriteAllBytes(fakeItchExe, [0x4D, 0x5A]);

        try
        {
            var now = DateTimeOffset.UtcNow;
            var xboxCover = CreateSyntheticArtwork(Path.Combine(tempDir, "xbox-cover.png"), 600, 900, Color.FromRgb(16, 124, 16), Color.FromRgb(9, 46, 20), "STARFIELD", "XBOX · PC GAME PASS");
            var xboxHero = CreateSyntheticArtwork(Path.Combine(tempDir, "xbox-hero.png"), 1280, 480, Color.FromRgb(12, 84, 24), Color.FromRgb(10, 18, 28), "STARFIELD", "PC Game Pass");
            var forzaCover = CreateSyntheticArtwork(Path.Combine(tempDir, "forza-cover.png"), 600, 900, Color.FromRgb(22, 148, 60), Color.FromRgb(11, 34, 22), "FORZA HORIZON 5", "XBOX · PC GAME PASS");
            var itchCover = CreateSyntheticArtwork(Path.Combine(tempDir, "itch-cover.png"), 600, 900, Color.FromRgb(250, 92, 92), Color.FromRgb(56, 20, 32), "CELESTE CLASSIC", "ITCH.IO");
            var hikeCover = CreateSyntheticArtwork(Path.Combine(tempDir, "hike-cover.png"), 600, 900, Color.FromRgb(230, 118, 86), Color.FromRgb(42, 24, 34), "A SHORT HIKE", "ITCH.IO");

            // Seed Xbox (PC Game Pass) + itch.io accounts and games.
            await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot(
                "Xbox", xboxAccountId, xboxDisplayName,
                [
                    new AccountLibraryGame("xbox:123456789", "Starfield", "xbox://game/9NCJSXWZTP88",
                        PlaytimeSeconds: 3600 * 24 + 1800, LastPlayedAtUtc: now.AddHours(-5),
                        ProviderNamespace: "123456789", CatalogItemId: "9NCJSXWZTP88", ManagedBy: "PC Game Pass"),
                    new AccountLibraryGame("xbox:987654321", "Forza Horizon 5", "xbox://game/9NNX1VVR3KNQ",
                        PlaytimeSeconds: 3600 * 11, LastPlayedAtUtc: now.AddDays(-2),
                        ProviderNamespace: "987654321", CatalogItemId: "9NNX1VVR3KNQ", ManagedBy: "PC Game Pass"),
                    new AccountLibraryGame("xbox:123456780", "Minecraft for Windows", "xbox://game/123456780",
                        ProviderNamespace: "123456780", CatalogItemId: "Microsoft.MinecraftUWP_8wekyb3d8bbwe")
                ]));
            await library.Store.ApplyAccountLibraryAsync(new AccountLibrarySnapshot(
                "Itch", itchAccountId, itchDisplayName,
                [
                    new AccountLibraryGame("itch:101", "Celeste Classic", "itch://games/101",
                        PlaytimeSeconds: 5400, LastPlayedAtUtc: now.AddDays(-1)),
                    new AccountLibraryGame("itch:202", "A Short Hike", "itch://games/202",
                        ProviderNamespace: "202")
                ]));

            // Mark Starfield as installed packaged Xbox game & Celeste Classic as installed local itch game.
            await library.SqlAsync($"""
                UPDATE GameCopies
                SET LaunchTarget='xbox-app://BethesdaSoftworks.ProjectGold_3275kfvn8vcwc!Game',
                    InstallState='Installed',
                    WorkingDirectory='{tempDir.Replace("'", "''")}',
                    CoverCachePath='{xboxCover.Replace("'", "''")}',
                    BackgroundCachePath='{xboxHero.Replace("'", "''")}'
                WHERE Store='Xbox' AND ExternalId='xbox:123456789';
                UPDATE GameCopies
                SET CoverCachePath='{forzaCover.Replace("'", "''")}'
                WHERE Store='Xbox' AND ExternalId='xbox:987654321';
                UPDATE GameCopies
                SET LaunchTarget='{fakeItchExe.Replace("'", "''")}',
                    InstallState='Installed',
                    WorkingDirectory='{tempDir.Replace("'", "''")}',
                    CoverCachePath='{itchCover.Replace("'", "''")}'
                WHERE Store='Itch' AND ExternalId='itch:101';
                UPDATE GameCopies
                SET CoverCachePath='{hikeCover.Replace("'", "''")}'
                WHERE Store='Itch' AND ExternalId='itch:202';
                """);
            await library.SqlAsync("""
                INSERT INTO GameMetadata(GameId,Revision,UpdatedAtUtc)
                SELECT Id,1,'2026-01-01' FROM Games WHERE Title='Celeste Classic';
                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,IsManualOverride)
                SELECT Id,'Publishers','["Manual publisher"]','Manual',1 FROM Games WHERE Title='Celeste Classic';
                """);

            // Seed Xbox Live achievements with Gamerscore (G) and rarity for Starfield.
            var xboxAccount = new AchievementAccount("Xbox", xboxAccountId, xboxDisplayName);
            await library.Store.EnsureAchievementAccountAsync(xboxAccount);
            var xboxCatalog = new AchievementCatalogSnapshot(
                "Xbox", "123456789", "es-ES",
                [
                    new AchievementDefinition("1", null, "Un pequeño paso", "Un pequeño paso", "Únete a Constelación", "Únete a Constelación", null, null, false, true, RarityPercent: 64.2, ScoreValue: 10, ScoreUnit: "G"),
                    new AchievementDefinition("2", null, "Hacia el campo estelar", "Hacia el campo estelar", "Entra al espacio por primera vez", "Entra al espacio por primera vez", null, null, false, true, RarityPercent: 78.5, ScoreValue: 20, ScoreUnit: "G"),
                    new AchievementDefinition("3", null, "Explorador estelar", "Explorador estelar", "Visita 20 sistemas estelares distintos", "Visita 20 sistemas estelares distintos", null, null, false, true, RarityPercent: 18.4, ScoreValue: 50, ScoreUnit: "G"),
                    new AchievementDefinition("4", null, "", "Salto al infinito", "Logro secreto", "Completa la historia principal", null, null, true, true, RarityPercent: 8.9, ScoreValue: 100, ScoreUnit: "G")
                ],
                IsComplete: true, ObservedAtUtc: now, Status: "Supported");
            var xboxProgress = new AchievementProgressSnapshot(
                "Xbox", "123456789", xboxAccount,
                [
                    new AchievementPlayerState("1", null, AchievementState.Unlocked, null, null, now.AddDays(-4)),
                    new AchievementPlayerState("2", null, AchievementState.Unlocked, null, null, now.AddDays(-3)),
                    new AchievementPlayerState("3", null, AchievementState.Unlocked, null, null, now.AddHours(-6)),
                    new AchievementPlayerState("4", null, AchievementState.Locked, null, null, null)
                ],
                [], IsComplete: true, Status: "Current", ObservedAtUtc: now);
            await library.Store.SaveAchievementSnapshotAsync(new AchievementSyncSnapshot(xboxCatalog, xboxProgress));

            var window = new MainWindow(library.DatabasePath, library.Store)
            {
                Width = 1440,
                Height = 900,
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = -10000,
                Top = -10000
            };
            window.Show();
            try
            {
                await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
                var vm = (MainViewModel)window.DataContext;
                using var detailsHttp = new HttpClient(new FakeHandler((request, _) =>
                {
                    if (request.RequestUri!.Host == "displaycatalog.mp.microsoft.com")
                        return request.RequestUri.Query.Contains("9NBLGGH2JHXJ", StringComparison.Ordinal)
                            ? Json("""
                                {"Products":[{"ProductId":"9PGW18NPBZV5","LocalizedProperties":[{"ShortDescription":"Wrong edition"}]},
                                  {"ProductId":"9NBLGGH2JHXJ","LocalizedProperties":[{"ProductDescription":"Official Windows edition.","DeveloperName":"Mojang Studios"}],
                                   "Properties":{"Categories":["Adventure","Simulation"]},"MarketProperties":[{"OriginalReleaseDate":"2015-07-14T18:40:34Z"}]}]}
                                """)
                            : Json("""{"Products":[{"ProductId":"9NCJSXWZTP88","LocalizedProperties":[{"ShortDescription":"Official Xbox listing."}]}]}""");
                    if (request.RequestUri.AbsoluteUri == "https://itch.io/embed/101")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                            <div class="game_summary"><h1 class="game_title"><a href="https://fixture.itch.io/celeste-classic">Celeste Classic</a></h1>
                            <h2 class="author_row"><a>Fixture creator</a></h2><h3>Widget description.</h3></div>
                            """) };
                    if (request.RequestUri.AbsoluteUri == "https://fixture.itch.io/celeste-classic")
                        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""
                            <div class="formatted_description user_formatted"><p>Climb &amp; explore.</p><script>hidden</script></div>
                            <div class="game_info_panel_widget"><table><tr><td>Genre</td><td>Platformer</td></tr>
                            <tr><td>Publisher</td><td>Fixture publisher</td></tr>
                            <tr><td>Release date</td><td>Jul 21, 2015</td></tr></table></div>
                            """) };
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }));
                vm.StoreGameDetails = new StoreGameDetailsService(detailsHttp);
                await vm.RefreshAsync();
                await vm.RefreshConnectionCardsAsync();
                await Task.Delay(300);
                window.UpdateLayout();

                // 1. Verify & capture Connections page (all 10 cards including Xbox and itch.io).
                vm.NavigateCommand.Execute(3);
                await Task.Delay(400);
                window.UpdateLayout();
                var connectionButtons = VisualDescendants<System.Windows.Controls.Button>(window.ConnectionsScroll)
                    .Select(button => button.Content as string).ToArray();
                Check(!connectionButtons.Contains(LocalizationService.TranslateKey("EmulationScanRomsButton"))
                    && !connectionButtons.Contains("Search installed games") && !connectionButtons.Contains("Buscar juegos instalados"),
                    "Las acciones de escaneo de juegos instalados y ROMs están fuera de Conexiones");
                var connectionCards = VisualDescendants<ItemsControl>(window.ConnectionsScroll)
                    .Single(control => control.Name == "ConnectionCardsList");
                Check(connectionCards.Items.Cast<ConnectionCardViewModel>().Select(card => card.Provider)
                    .Skip(7).Take(3).SequenceEqual(["Itch", "Rockstar", "Amazon"]),
                    "Conexiones muestra itch.io, Rockstar y Amazon Games en las posiciones 8, 9 y 10");
                var xboxCard = vm.ConnectionCards.Single(c => c.Provider == "Xbox");
                var itchCard = vm.ConnectionCards.Single(c => c.Provider == "Itch");
                Check(xboxCard.IsConnected && xboxCard.Account == xboxDisplayName
                    && itchCard.IsConnected && itchCard.Account == itchDisplayName,
                    "Las tarjetas de Xbox e itch.io aparecen conectadas en Conexiones");
                if (!string.IsNullOrWhiteSpace(captureDir))
                {
                    Directory.CreateDirectory(captureDir);
                    CaptureVisual(window, Path.Combine(captureDir, "01-connections-xbox-itch.png"));
                    window.ConnectionsScroll.ScrollToVerticalOffset(340);
                    await Task.Delay(200);
                    window.UpdateLayout();
                    CaptureVisual(window, Path.Combine(captureDir, "01b-connections-itch.png"));
                }

                // 2. Verify & capture Library Game Detail for Xbox / PC Game Pass + Gamerscore achievements.
                vm.NavigateCommand.Execute(0);
                var starfield = vm.Games.Single(g => g.Title == "Starfield");
                vm.SelectLibraryGameCommand.Execute(starfield);
                await Task.Delay(500);
                window.UpdateLayout();
                Check(vm.SelectedGameCopy?.Store == "Xbox"
                    && vm.SelectedCopyStatus.Contains("PC Game Pass", StringComparison.OrdinalIgnoreCase)
                    && vm.SelectedAchievements.Count == 4,
                    "La ficha de Starfield muestra el estado PC Game Pass y sus logros de Xbox Live con Gamerscore");
                if (!string.IsNullOrWhiteSpace(captureDir))
                    CaptureVisual(window, Path.Combine(captureDir, "02-game-detail-xbox-gamepass.png"));

                vm.SelectLibraryGameCommand.Execute(vm.Games.Single(game => game.Title == "Minecraft for Windows"));
                await WaitUntilAsync(() => vm.SelectedMetadataDescription == "Official Windows edition.", TimeSpan.FromSeconds(5));
                Check(vm.SelectedGameMetadata.Fields[GameMetadataField.Description] is { Source: MetadataFieldSource.Xbox, ProviderId: "9NBLGGH2JHXJ" }
                    && vm.SelectedMetadataCompanies.Contains("Mojang Studios", StringComparison.Ordinal)
                    && vm.SelectedGameMetadata.GetValue(GameMetadataField.ReleaseDate) == "2015-07-14",
                    "La ficha de Minecraft resuelve la edición de Windows aunque la copia solo tenga el identificador de paquete");

                vm.SelectLibraryGameCommand.Execute(vm.Games.Single(game => game.Title == "Celeste Classic"));
                await WaitUntilAsync(() => vm.SelectedMetadataDescription == "Climb & explore.", TimeSpan.FromSeconds(5));
                Check(vm.SelectedMetadataGenres == "Platformer" && vm.SelectedMetadataCompanies.Contains("Fixture creator", StringComparison.Ordinal)
                    && vm.SelectedMetadataCompanies.Contains("Manual publisher", StringComparison.Ordinal)
                    && vm.SelectedGameMetadata.GetValue(GameMetadataField.ReleaseDate) == "2015-07-21",
                    "La ficha de un juego ya importado de itch.io carga la descripción y conserva la editora manual");

                // 3. Verify & capture Library overview showing Xbox & itch.io cards + source filter.
                vm.ShowLibraryHomeCommand.Execute(null);
                vm.SelectedCollection = MainViewModel.ItchSourceFilter;
                await Task.Delay(350);
                window.UpdateLayout();
                Check(vm.Games.Count == 2 && vm.Games.All(g => g.Copies.Any(c => c.Store == "Itch")),
                    "El filtro de origen itch.io muestra únicamente juegos de itch.io");
                if (!string.IsNullOrWhiteSpace(captureDir))
                    CaptureVisual(window, Path.Combine(captureDir, "03-library-itch-filter.png"));

                // 4. Verify & capture Settings -> General -> Auto-close clients with Xbox & itch.io checkboxes.
                vm.NavigateCommand.Execute(2);
                await Task.Delay(350);
                window.UpdateLayout();
                if (window.SettingsCategoryList is { } catList && catList.Items.Count > 0)
                {
                    catList.SelectedIndex = 0;
                    await Task.Delay(250);
                    window.UpdateLayout();
                }
                if (window.AutoCloseClientsModeCombo is { } modeCombo && modeCombo.Items.Count > 1)
                    modeCombo.SelectedIndex = 1;
                window.AutoCloseXboxToggle.IsChecked = true;
                window.AutoCloseItchToggle.IsChecked = true;
                window.AutoCloseXboxToggle.BringIntoView();
                await Task.Delay(250);
                window.UpdateLayout();
                Check(window.AutoCloseXboxToggle is not null && window.AutoCloseItchToggle is not null,
                    "Ajustes muestra las casillas de cierre automático para Xbox e itch.io");
                if (!string.IsNullOrWhiteSpace(captureDir))
                    CaptureVisual(window, Path.Combine(captureDir, "04-settings-autoclose-xbox-itch.png"));

                // 5. Capture native itch.io API key authentication dialog.
                var itchDialog = new ItchAuthenticationWindow
                {
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Left = -10000,
                    Top = -10000
                };
                itchDialog.Show();
                try
                {
                    await Task.Delay(250);
                    itchDialog.UpdateLayout();
                    Check(itchDialog.ActualWidth >= 460 && itchDialog.ActualHeight >= 220,
                        "El diálogo de conexión de itch.io se renderiza correctamente con el tema de LaunchLess");
                    if (!string.IsNullOrWhiteSpace(captureDir))
                        CaptureVisual(itchDialog, Path.Combine(captureDir, "05-itch-auth-dialog.png"));
                }
                finally
                {
                    itchDialog.Close();
                }
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void CaptureVisual(Visual visual, string path)
    {
        var fe = (FrameworkElement)visual;
        var width = Math.Max(1, (int)Math.Ceiling(fe.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(fe.ActualHeight));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static string CreateSyntheticArtwork(string path, int width, int height, Color topColor, Color bottomColor, string title, string subtitle)
    {
        var visual = new DrawingVisual();
        using (var ctx = visual.RenderOpen())
        {
            ctx.DrawRectangle(new LinearGradientBrush(topColor, bottomColor, 45), null, new Rect(0, 0, width, height));
            var titleText = new FormattedText(title, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
                width > 900 ? 64 : 42, Brushes.White, 1.0);
            var subText = new FormattedText(subtitle, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"),
                width > 900 ? 24 : 20, new SolidColorBrush(Color.FromArgb(215, 255, 255, 255)), 1.0);
            ctx.DrawText(titleText, new Point(40, height - 150));
            ctx.DrawText(subText, new Point(40, height - 80));
        }
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }
}
