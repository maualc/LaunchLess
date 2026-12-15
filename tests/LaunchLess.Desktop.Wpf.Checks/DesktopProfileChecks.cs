using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static int RunDesktopProfileUiChecks() =>
        RunDesktopSettingsChecks(CheckDesktopProfileUiAsync, "desktop profile UI");

    private static async Task CheckDesktopProfileUiAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LaunchLessDesktopProfileChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profiles = new ProfileDirectory(root);
            await profiles.InitializeAsync();
            var activeProfile = (await profiles.GetProfilesAsync())[0];

            var avatarPath = CreateSyntheticImage(Path.Combine(root, "avatar.png"), 256, 256, Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0x9A, 0x34, 0x12), "AV");
            var heroPath = CreateSyntheticImage(Path.Combine(root, "hero.png"), 1280, 420, Color.FromRgb(0x1E, 0x3A, 0x5F), Color.FromRgb(0x88, 0x29, 0x2F), "");
            var cover1 = CreateSyntheticImage(Path.Combine(root, "cover1.png"), 300, 450, Color.FromRgb(0x25, 0x63, 0xEB), Color.FromRgb(0x0F, 0x17, 0x2A), "ER");
            var cover2 = CreateSyntheticImage(Path.Combine(root, "cover2.png"), 300, 450, Color.FromRgb(0xDC, 0x26, 0x26), Color.FromRgb(0x45, 0x0A, 0x0A), "H2");
            var cover3 = CreateSyntheticImage(Path.Combine(root, "cover3.png"), 300, 450, Color.FromRgb(0x05, 0x96, 0x69), Color.FromRgb(0x06, 0x4E, 0x3B), "HK");
            var cover4 = CreateSyntheticImage(Path.Combine(root, "cover4.png"), 300, 450, Color.FromRgb(0x7C, 0x3A, 0xED), Color.FromRgb(0x2E, 0x10, 0x65), "BG");
            var cover5 = CreateSyntheticImage(Path.Combine(root, "cover5.png"), 300, 450, Color.FromRgb(0xEA, 0x58, 0x0C), Color.FromRgb(0x43, 0x14, 0x07), "RL");
            var iconGold = CreateSyntheticImage(Path.Combine(root, "ach_gold.png"), 64, 64, Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0x78, 0x35, 0x0F), "★");
            var iconCyan = CreateSyntheticImage(Path.Combine(root, "ach_cyan.png"), 64, 64, Color.FromRgb(0x06, 0xB6, 0xD4), Color.FromRgb(0x16, 0x4E, 0x63), "◆");

            await profiles.SetActiveProfileAsync(activeProfile.Id);
            var store = await profiles.OpenStoreAsync(activeProfile.Id);
            var dbPath = profiles.DatabasePathFor(activeProfile.Id);
            var avatarRelative = $"profiles/{activeProfile.Id}/avatar.png";
            var avatarFullPath = Path.Combine(store.AppDataRoot, avatarRelative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(avatarFullPath)!);
            File.Copy(avatarPath, avatarFullPath, overwrite: true);
            await profiles.UpdateProfileIdentityAsync(activeProfile.Id, "PlayerOne", avatarRelative);
            await store.SetPreferenceAsync("sync.enabled", "false");
            await store.SetPreferenceAsync("offers.autoRefresh", "false");
            await store.SetPreferenceAsync("desktop.surfacePalette", "espresso");
            await store.SetPreferenceAsync("desktop.accentPalette", "amber");

            var now = DateTimeOffset.UtcNow;
            var pid = Esc(activeProfile.Id);
            var noon = new DateTimeOffset(now.UtcDateTime.Date.AddHours(12), TimeSpan.Zero);
            var sql = $"""
                INSERT INTO Games(Id,Title,Platform,ExecutablePath,CoverPath,Tags,AddedAtUtc) VALUES
                (1,'Elden Ring','Steam','','{Esc(cover1)}','Souls, Favorito','2024-01-01'),
                (2,'Hades II','Steam','','{Esc(cover2)}','Roguelike, Indie','2024-05-01'),
                (3,'Hollow Knight','Steam','','{Esc(cover3)}','Metroidvania, Indie','2023-09-01'),
                (4,'Baldur''s Gate 3','Steam','','{Esc(cover4)}','RPG, Cooperativo','2023-08-01'),
                (5,'Rocket League','Epic','','{Esc(cover5)}','Competitivo, Deportes','2023-01-01'),
                (6,'Cyberpunk 2077','GOG','','','RPG, Mundo abierto','2023-02-01'),
                (7,'Celeste','Epic','','','Plataformas, Indie','2025-01-01'),
                (8,'Factorio','GOG','','','Estrategia, Gestión','2025-02-01');

                INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,InstallState,PlaytimeSeconds,LastPlayedAtUtc) VALUES
                (1,1,'Steam','1245620','steam://rungameid/1245620','Installed',1490000,'{now.AddDays(-1):O}'),
                (2,2,'Steam','1145350','steam://rungameid/1145350','Installed',635000,'{now.AddDays(-2):O}'),
                (3,3,'Steam','367520','steam://rungameid/367520','Installed',420000,'{now.AddDays(-6):O}'),
                (4,4,'Steam','1086940','steam://rungameid/1086940','NotInstalled',380000,'{now.AddDays(-120):O}'),
                (5,5,'Epic','Sugar','','Installed',280000,'{now.AddDays(-3):O}'),
                (6,6,'GOG','1423049311','','NotInstalled',198000,'{now.AddDays(-40):O}'),
                (7,7,'Epic','Celeste','','Installed',0,NULL),
                (8,8,'GOG','1452699180','','NotInstalled',0,NULL);

                INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,IsManual,UpdatedAtUtc) VALUES
                (1,'Background','{Esc(heroPath)}','Steam',0,'2025-01-01');

                INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ObservedAtUtc,IsManualOverride) VALUES
                (1,'Genres','["Action","RPG"]','Manual','2025-01-01',1),
                (2,'Genres','["Action","Roguelike","Indie"]','Steam','2025-01-01',0),
                (3,'Genres','Action, Metroidvania, Indie','Steam','2025-01-01',0),
                (4,'Genres','["RPG","Strategy"]','Steam','2025-01-01',0),
                (5,'Genres','Racing, Sports, Action','Epic','2025-01-01',0),
                (6,'Genres','RPG, Action','Manual','2025-01-01',0);

                INSERT OR REPLACE INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden) VALUES
                ('{pid}',1,'Souls',1,0),
                ('{pid}',2,'Roguelike',1,0),
                ('{pid}',3,'Metroidvania',1,0);

                INSERT INTO ProfileCollections(ProfileId,Name) VALUES
                ('{pid}','RPG'),
                ('{pid}','Indies'),
                ('{pid}','Multijugador');

                INSERT INTO PlaySessions(ProfileId,GameId,StartedAtUtc,EndedAtUtc,DurationSeconds,State) VALUES
                ('{pid}',1,'{noon.AddDays(-1).AddHours(-3):O}','{noon.AddDays(-1):O}',10800,'Finished'),
                ('{pid}',2,'{noon.AddDays(-2).AddHours(-2):O}','{noon.AddDays(-2):O}',7200,'Finished'),
                ('{pid}',5,'{noon.AddDays(-3).AddHours(-1):O}','{noon.AddDays(-3):O}',3600,'Finished'),
                ('{pid}',1,'{noon.AddDays(-4).AddHours(-4):O}','{noon.AddDays(-4):O}',14400,'Finished'),
                ('{pid}',3,'{noon.AddDays(-6).AddHours(-2):O}','{noon.AddDays(-6):O}',5400,'Finished'),
                ('{pid}',4,'{noon.AddDays(-120).AddHours(-5):O}','{noon.AddDays(-120):O}',18000,'Finished');

                INSERT INTO MediaAssets(Id,Kind,StorageKind,LocalPath,CreatedAtUtc,Availability) VALUES
                ('cap-1','PersonalScreenshot','Managed','{Esc(heroPath)}','{now.AddDays(-1):O}','LocalReady'),
                ('cap-2','PersonalScreenshot','Managed','{Esc(cover2)}','{now.AddDays(-2):O}','LocalReady');
                """;

            await using (var connection = new SqliteConnection($"Data Source={dbPath}"))
            {
                await connection.OpenAsync();
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }

            // Seed real verified achievements via LibraryStore's official snapshot APIs
            var steamAccount = new AchievementAccount("Steam", "76561198000000042", "PlayerOne");
            var epicAccount = new AchievementAccount("Epic", "epic-player-042", "PlayerOne");
            await store.EnsureAchievementAccountAsync(steamAccount);
            await store.EnsureAchievementAccountAsync(epicAccount);

            async Task SeedGameAchievementsAsync(AchievementAccount account, string extId, long gameId, int total, int unlocked, double minRarity, string icon, int epicXp = 0)
            {
                var defs = new List<AchievementDefinition>(total);
                var states = new List<AchievementPlayerState>(total);
                for (var i = 1; i <= total; i++)
                {
                    var key = $"ach_{gameId}_{i}";
                    var name = i switch
                    {
                        1 when gameId == 1 => "Elden Lord",
                        2 when gameId == 1 => "Shardbearer Malenia",
                        1 when gameId == 2 => "Death to Chronos",
                        1 when gameId == 3 => "Embrace the Void",
                        1 when gameId == 5 => "Supersonic Legend",
                        _ => $"Logro #{i}"
                    };
                    var rarity = Math.Min(95.0, Math.Round(minRarity + (i - 1) * 1.9, 1));
                    defs.Add(new AchievementDefinition(key, null, name, name, "", "", icon, icon, false, true, ExperiencePoints: epicXp > 0 ? 50 : null, RarityPercent: rarity));
                    var isUnlocked = i <= unlocked;
                    states.Add(new AchievementPlayerState(
                        key,
                        null,
                        isUnlocked ? AchievementState.Unlocked : AchievementState.Locked,
                        null,
                        null,
                        isUnlocked ? now.AddHours(-(i * 5 + gameId)) : null));
                }
                var catalog = new AchievementCatalogSnapshot(account.Provider, extId, "es-ES", defs, true, now);
                var progress = new AchievementProgressSnapshot(account.Provider, extId, account, states, [], true, "Current", now);
                await store.SaveAchievementSnapshotAsync(new AchievementSyncSnapshot(catalog, progress));
            }

            await SeedGameAchievementsAsync(steamAccount, "1245620", 1, 42, 42, 1.8, iconGold); // 100%
            await SeedGameAchievementsAsync(steamAccount, "1145350", 2, 30, 27, 0.9, iconCyan); // 90%
            await SeedGameAchievementsAsync(steamAccount, "367520", 3, 25, 19, 1.3, iconGold);  // 76%
            await SeedGameAchievementsAsync(epicAccount, "Sugar", 5, 18, 12, 2.4, iconCyan, epicXp: 600); // 67%

            // Verify data layer insights
            var profileData = await store.GetProfileAsync();
            Check(profileData.MostPlayedOverall.Count >= 5 && profileData.MostPlayedOverall[0].Game.Id == 1,
                "MostPlayedOverall ranks Elden Ring #1 by combined playtime");
            Check(profileData.TopAchievementGames.Count == 4 && profileData.TopAchievementGames[0].UnlockedCount == 42,
                "TopAchievementGames lists games ordered by unlocked count");
            Check(profileData.CompletedAchievementGames.Count == 1 && profileData.CompletedAchievementGames[0].Game.Id == 1,
                "CompletedAchievementGames finds 100% completed games");
            Check(profileData.ClosestToCompletionGames.Count >= 1 && profileData.ClosestToCompletionGames[0].Game.Id == 2,
                "ClosestToCompletionGames prioritizes 90% Hades II");
            Check(profileData.RarestAchievements.Count >= 4 && Math.Abs((profileData.RarestAchievements[0].RarityPercent ?? 99) - 0.9) < 0.05,
                "RarestAchievements sorts unlocked achievements by lowest global rarity");
            Check(profileData.StoreBreakdown.Count == 3, "StoreBreakdown groups games across Steam, GOG, and Epic");
            Check(profileData.TopGenres.Count >= 4 && !profileData.TopGenresFromTags
                  && profileData.TopGenres.All(g => !g.Name.Contains('[') && !g.Name.Contains(']') && !g.Name.Contains('"'))
                  && profileData.TopGenres[0].Name == "Action" && profileData.TopGenres[0].GameCount == 5,
                "TopGenres decodes JSON-array and CSV metadata genres cleanly without stray brackets or quotes");
            Check(profileData.InstalledGamesCount == 5 && profileData.FavoriteGamesCount == 3 && profileData.CollectionsCount == 3 && profileData.CapturesCount == 2,
                "Library health counts installed games, favorites, collections, and captures");
            Check(profileData.LongestSessionSeconds == 18000 && profileData.BestPlayStreakDays >= 4,
                "Play habits compute longest session and multi-day play streak");

            // Render actual MainWindow Profile tab and inspect visuals + contrast
            var window = new MainWindow(dbPath, store)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = -10000,
                Top = -10000,
                Width = 1440,
                Height = 960
            };
            window.Show();
            try
            {
                await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
                var vm = (MainViewModel)window.DataContext;
                vm.NavigateCommand.Execute(1);
                await Task.Delay(700);
                window.UpdateLayout();

                Check(vm.ActiveProfileName == "PlayerOne", "Profile tab binds the active profile display name");
                var headerAvatar = (Grid)window.FindName("DesktopProfileIcon");
                Check(headerAvatar.Children.OfType<Image>().Any() && VisualTreeHelper.GetClip(headerAvatar) is null,
                    "The desktop header shows the full avatar inside the profile button.");
                var avatarHost = (Grid)window.FindName("ProfileHeroAvatarHost");
                Check(avatarHost is not null && avatarHost.Children.Count > 0, "Profile hero renders the profile avatar");
                var heroCard = (Border)window.FindName("ProfileHeroCard");
                Check(heroCard is not null && heroCard.ActualHeight > 140 && heroCard.ActualHeight < 260,
                    $"Profile hero card hugs its content height without backdrop inflation ({heroCard?.ActualHeight:F0}px)");

                // Verify all ProfileRowButtons inherit TextBrush instead of unreadable black ControlText
                var textBrush = (SolidColorBrush)Application.Current.Resources["TextBrush"];
                var rowButtons = Descendants(window).OfType<Button>()
                    .Where(b => ReferenceEquals(b.Style, window.Resources["ProfileRowButton"]) && b.IsVisible)
                    .ToArray();
                Check(rowButtons.Length >= 8, "Profile renders interactive game and achievement row buttons");
                Check(rowButtons.All(b => b.Foreground is SolidColorBrush brush && brush.Color == textBrush.Color),
                    "All ProfileRowButton controls inherit light TextBrush instead of unreadable black ControlText");

                // Verify mode toggles
                vm.SetAchievementGamesModeCommand.Execute("closest");
                Check(vm.IsAchievementModeClosest && vm.VisibleAchievementGames.First().Game.Id == 2, "Closest to 100% tab switches properly");
                vm.SetAchievementGamesModeCommand.Execute("completed");
                Check(vm.IsAchievementModeCompleted && vm.VisibleAchievementGames.First().Game.Id == 1, "100% tab switches properly");
                vm.SetAchievementGamesModeCommand.Execute("most");
                Check(vm.IsAchievementModeMost && vm.VisibleAchievementGames.First().UnlockedCount == 42, "Most unlocked tab restores properly");

                vm.SetMostPlayedModeCommand.Execute("local");
                Check(vm.IsMostPlayedLocal, "Most played toggles to LaunchLess mode");
                vm.SetMostPlayedModeCommand.Execute("overall");

                await Task.Delay(300);
                window.UpdateLayout();

                Directory.CreateDirectory("work/desktop-profile");
                CaptureWindowPng(window, "work/desktop-profile/profile-top.png");

                var pages = (TabControl)window.FindName("MainPages");
                var profileTab = (TabItem)pages.Items[1];
                if (profileTab.Content is ScrollViewer scroller)
                {
                    scroller.ScrollToVerticalOffset(720);
                    await Task.Delay(250);
                    CaptureWindowPng(window, "work/desktop-profile/profile-mid.png");

                    scroller.ScrollToVerticalOffset(1380);
                    await Task.Delay(250);
                    CaptureWindowPng(window, "work/desktop-profile/profile-insights.png");

                    scroller.ScrollToBottom();
                    await Task.Delay(250);
                    CaptureWindowPng(window, "work/desktop-profile/profile-bottom.png");
                }


            }
            finally
            {
                window.Close();
            }

            // End-to-end GIF avatar check across real StartupProfileWindow, DesktopProfileIcon (top-right), and ProfileHeroAvatarHost.
            var gifRelative = LocalProfileAvatarStorage.AnimatedRelativePathFor(activeProfile.Id);
            var gifFullPath = Path.Combine(store.AppDataRoot, gifRelative.Replace('/', Path.DirectorySeparatorChar));
            await File.WriteAllBytesAsync(gifFullPath, BuildGif(16, 16,
                new GifFrame(0, 0, 0, 16, 16, 5, 1),
                new GifFrame(1, 0, 0, 16, 16, 5, 1),
                new GifFrame(2, 0, 0, 16, 16, 5, 1)));
            await profiles.UpdateProfileIdentityAsync(activeProfile.Id, "PlayerOne", gifRelative);
            LocalProfileAvatarStorage.DeleteOtherFormat(store.AppDataRoot, activeProfile, gifRelative);

            static async Task<bool> WaitBrushAdvanceAsync(ImageBrush brush)
            {
                if (!brush.HasAnimatedProperties) return false;
                var initial = brush.ImageSource;
                var deadline = DateTime.UtcNow.AddMilliseconds(900);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(30);
                    if (!ReferenceEquals(brush.ImageSource, initial)) return true;
                }
                return false;
            }

            var picker = new StartupProfileWindow(store)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = -10000,
                Top = -10000,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            picker.Show();
            try
            {
                await WaitUntilAsync(() => Task.FromResult(
                    Descendants(picker).OfType<System.Windows.Shapes.Ellipse>()
                        .Any(ellipse => ellipse.Fill is ImageBrush { HasAnimatedProperties: true })), TimeSpan.FromSeconds(10));
                var pickerBrush = Descendants(picker).OfType<System.Windows.Shapes.Ellipse>()
                    .Select(ellipse => ellipse.Fill as ImageBrush)
                    .First(brush => brush is { HasAnimatedProperties: true })!;
                Check(await WaitBrushAdvanceAsync(pickerBrush),
                    "StartupProfileWindow anima el avatar GIF con ObjectAnimationUsingKeyFrames");
            }
            finally
            {
                picker.Close();
            }

            var gifWindow = new MainWindow(dbPath, store)
            {
                ShowActivated = false,
                ShowInTaskbar = false,
                Left = -10000,
                Top = -10000,
                Width = 1440,
                Height = 960
            };
            gifWindow.Show();
            try
            {
                await gifWindow.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
                var topIconHost = (Grid)gifWindow.FindName("DesktopProfileIcon");
                Check(topIconHost.Children.Count == 1 && topIconHost.Children[0] is System.Windows.Shapes.Ellipse { Fill: ImageBrush topBrush }
                    && await WaitBrushAdvanceAsync(topBrush),
                    "DesktopProfileIcon (arriba a la derecha) anima el avatar GIF en MainWindow real");

                ((MainViewModel)gifWindow.DataContext).NavigateCommand.Execute(1);
                await Task.Delay(400);
                gifWindow.UpdateLayout();

                var heroHost = (Grid)gifWindow.FindName("ProfileHeroAvatarHost");
                Check(heroHost.Children.Count == 1 && heroHost.Children[0] is System.Windows.Shapes.Ellipse { Fill: ImageBrush heroBrush }
                    && await WaitBrushAdvanceAsync(heroBrush),
                    "ProfileHeroAvatarHost (pestaña Perfil de escritorio) anima el avatar GIF en MainWindow real");
            }
            finally
            {
                typeof(MainWindow).GetField("_allowExit", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(gifWindow, true);
                typeof(MainWindow).GetField("_sessionsStopped", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(gifWindow, true);
                gifWindow.Close();
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static string Esc(string path) => path.Replace("'", "''");

    private static string CreateSyntheticImage(string path, int width, int height, Color c1, Color c2, string label)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var gradient = new LinearGradientBrush(c1, c2, 45);
            dc.DrawRectangle(gradient, null, new Rect(0, 0, width, height));
            if (!string.IsNullOrEmpty(label))
            {
                var formatted = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Segoe UI"), Math.Min(width, height) * 0.36,
                    Brushes.White, 1.0);
                dc.DrawText(formatted, new Point((width - formatted.Width) / 2, (height - formatted.Height) / 2));
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    private static void CaptureWindowPng(Window window, string outputPath)
    {
        window.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(outputPath);
        encoder.Save(output);
    }
}
