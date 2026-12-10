using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task CheckLibrarySessionFeaturesAsync()
    {
        await CheckSavedLibraryViewAsync();
        await CheckPortableCopyAndMoveAsync();
        await CheckDiscordPipeLifecycleAsync();

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            Check(!WindowsGameSuspension.IsSupported, "Systems without recoverable suspension do not offer Quick Resume.");
    }

    private static async Task CheckSavedLibraryViewAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            ["sync.enabled"] = "false", ["offers.autoRefresh"] = "false",
            ["library.viewMode"] = "table", ["library.viewOnOpen"] = "table"
        });
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES
                (1,'Fixture Zeta','Windows','','2026-01-01'),(2,'Fixture Alpha','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget,SourceTitle) VALUES
                (1,1,'Equipo','fixture-zeta','','fixture-zeta.exe'),(2,2,'Epic','fixture-alpha','','Fixture™ Alpha'),
                (3,2,'Steam','fixture-alpha-steam','','Fixture Alpha');
            INSERT INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES(2,1,'2026-01-01');
            INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ObservedAtUtc,IsManualOverride) VALUES
                (2,'Developers','Saved Studio','Epic','2026-01-01',0),
                (2,'Publishers',NULL,'Manual','2026-01-01',1);
            """);
        var window = new MainWindow(library.DatabasePath) { ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000 };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var discordToggle = window.DesktopSettingsViewHost.DiscordPresenceToggle;
            Check(discordToggle.IsChecked == true, "Discord presence is enabled when the profile has no saved preference.");
            discordToggle.IsChecked = false;
            await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync(DiscordPresenceService.EnabledPreference) == "false",
                TimeSpan.FromSeconds(5));

            var vm = (MainViewModel)window.DataContext;
            await WaitUntilAsync(() => Task.FromResult(vm.Games.Count == 2), TimeSpan.FromSeconds(10));
            Check(vm.IsLibraryGridView && !vm.IsLibraryListView,
                "A saved table view opens in the cover grid.");
            Check(window.LibraryViewOnOpenCombo.Items.OfType<ComboBoxItem>().Select(item => item.Tag)
                .SequenceEqual(new object[] { "remember", "grid", "list" }),
                "The startup setting offers the grid, list and remembered layout.");
            vm.SearchText = "Zeta";
            await WaitUntilAsync(() => Task.FromResult(vm.Games.Count == 1), TimeSpan.FromSeconds(8));
            vm.SelectLibraryGameCommand.Execute(vm.Games.Single());
            Check(!vm.IsLibraryHome && vm.SelectedGame?.Title == "Fixture Zeta",
                "The cover grid opens the filtered game detail.");
            vm.ShowLibraryHomeCommand.Execute(null);
            vm.IsLibraryListView = true;
            Check(vm.IsLibraryListView && !vm.IsLibraryGridView, "The list view remains selectable from the cover grid.");
            vm.IsLibraryGridView = true;
            Check(vm.IsLibraryGridView && !vm.IsLibraryListView, "The cover grid remains selectable from the list.");
            await CheckPcGamingWikiDetailsAsync(window, vm);
            await CheckConnectionFriendCountAsync(library, vm);
        }
        finally { await window.CloseForProfileSwitchAsync(); }
    }

    private static async Task CheckPcGamingWikiDetailsAsync(MainWindow window, MainViewModel vm)
    {
        const string markup = """
            <table id="infobox-game"><tbody>
              <tr><th class="template-infobox-header">Developers</th></tr>
              <tr><td class="template-infobox-info">Wiki Studio<sup class="reference">[1]</sup></td></tr>
              <tr><th class="template-infobox-header">Publishers</th></tr>
              <tr><td class="template-infobox-info">Wiki Publisher</td></tr>
              <tr><th class="template-infobox-header">Release dates</th></tr>
              <tr><td class="template-infobox-type">Windows</td><td class="template-infobox-info">May 1, 2025</td></tr>
              <tr><th class="template-infobox-header">Taxonomy</th></tr>
              <tr><td class="template-infobox-type">Genres</td><td class="template-infobox-info">Action, Racing</td></tr>
            </tbody></table>
            <table id="table-gamedata"><tr><th>Windows</th><td><span class="template-infotable-monospace">Config\</span></td></tr></table>
            <h3><span id="Save_game_data_location">Save game data location</span></h3>
            <div><table id="table-gamedata">
              <tr><th>Windows</th><td><span class="template-infotable-monospace">Generic\</span></td></tr>
              <tr><th>Steam</th><td><span class="template-infotable-monospace">Steam\</span></td></tr>
              <tr><th>Epic Games Store</th><td><span class="template-infotable-monospace">%LOCALAPPDATA%\Fixture\Epic\</span></td></tr>
              <tr><th>GOG Galaxy</th><td><span class="template-infotable-monospace">GOG\</span></td></tr>
              <tr><th>Ubisoft Connect</th><td><span class="template-infotable-monospace">Ubisoft\</span></td></tr>
            </table></div>
            <table id="table-settings-video">
              <tr><th>Ultra-widescreen</th><td class="table-settings-video-body-rating"><div class="tickcross-hackable"></div></td></tr>
              <tr><th>High dynamic range display (HDR)</th><td class="table-settings-video-body-rating"><div class="tickcross-unknown"></div></td></tr>
            </table>
            <table id="table-l10n">
              <tr><th>Spanish</th><td class="table-l10n-body-rating-audio"><div class="tickcross-false"></div></td>
                <td class="table-l10n-body-rating-sub"><div class="tickcross-true"></div></td></tr>
              <tr><th>English</th><td class="table-l10n-body-rating-audio"><div class="tickcross-true"></div></td></tr>
            </table>
            """;
        var details = PcGamingWikiService.ParseDetails("Fixture Alpha", markup)!;
        Check(PcGamingWikiService.ParseDetails("Fixture Alpha", "<div>Ambiguous page</div>") is null
            && details.Article.AbsoluteUri == "https://www.pcgamingwiki.com/wiki/Fixture_Alpha"
            && details.Fields[GameMetadataField.Developers] == "Wiki Studio"
            && details.Fields[GameMetadataField.ReleaseDate] == "2025-05-01",
            "The Wiki reads an actual game infobox and returns metadata with a canonical source.");
        Check(details.Technical.Any(detail => detail is { LabelKey: "PcGamingWikiAudio", Value: "English" })
            && details.Technical.Any(detail => detail is { LabelKey: "PcGamingWikiSubtitles", Value: "Spanish" })
            && details.Technical.Any(detail => detail is { LabelKey: "PcGamingWikiUltrawide", Value: "PcGamingWikiWorkaround" })
            && !details.Technical.Any(detail => detail.LabelKey == "PcGamingWikiHdr"),
            "The Wiki distinguishes audio and subtitle support and omits unknown video states.");
        Check(details.GetSavePaths("Epic") == @"%LOCALAPPDATA%\Fixture\Epic\" && details.GetSavePaths("Steam") == @"Steam\"
            && details.GetSavePaths("GOG") == @"GOG\" && details.GetSavePaths("Ubisoft") == @"Ubisoft\"
            && details.GetSavePaths("Equipo") == @"Generic\" && details.GetSavePaths("Amazon") == @"Generic\",
            "The Wiki prefers the selected store's save paths and falls back to Windows for local and unlisted stores.");

        var pending = new TaskCompletionSource<PcGamingWikiService.Details?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var localDetails = PcGamingWikiService.ParseDetails("Fixture Zeta", markup)!;
        var lookups = 0;
        var localLookups = 0;
        CancellationToken firstToken = default;
        window.PcGamingWikiLookup = (title, token) =>
        {
            if (title == "Fixture Zeta")
            {
                localLookups++;
                return Task.FromResult<PcGamingWikiService.Details?>(localDetails);
            }
            if (title != "Fixture Alpha") throw new InvalidOperationException("Unexpected title sent to the Wiki.");
            if (++lookups != 1) return Task.FromResult<PcGamingWikiService.Details?>(details);
            firstToken = token;
            return pending.Task;
        };

        vm.SearchText = "";
        await WaitUntilAsync(() => Task.FromResult(vm.Games.Count == 2), TimeSpan.FromSeconds(8));
        var game = vm.Games.Single(game => game.Id == 2);
        var localGame = vm.Games.Single(game => game.Id == 1);
        vm.SelectLibraryGameCommand.Execute(game);
        var epic = game.Copies.Single(copy => copy.Store == "Epic");
        var steam = game.Copies.Single(copy => copy.Store == "Steam");
        vm.SelectedGameCopy = epic;
        await WaitUntilAsync(() => Task.FromResult(vm.SelectedGameMetadata.GetValue(GameMetadataField.Developers) == "Saved Studio"), TimeSpan.FromSeconds(8));
        var expander = Descendants(window).OfType<Expander>().Single(expander => expander.Name == "DesktopGameDetailsExpander");
        Check(!expander.IsExpanded && lookups == 0, "Opening an Epic game page leaves the Wiki request deferred.");
        expander.IsExpanded = true;
        Check(lookups == 1, "Expanding details retrieves the Wiki data for the original Epic title.");

        vm.SelectedGameCopy = steam;
        Check(!firstToken.IsCancellationRequested && lookups == 1, "Copies with the same title share a pending Wiki lookup.");
        vm.SelectLibraryGameCommand.Execute(localGame);
        Check(firstToken.IsCancellationRequested && localLookups == 1 && vm.DesktopWikiArticle == localDetails.Article
            && vm.DesktopWikiTechnicalDetails.Any(detail => detail.Value == @"Generic\"),
            "Selecting a local game cancels the previous title and loads the Wiki using its library name and Windows save path.");
        pending.SetResult(details);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
        Check(vm.DesktopWikiArticle == localDetails.Article, "A late Wiki response cannot update the local game's details.");

        vm.SelectLibraryGameCommand.Execute(game);
        vm.SelectedGameCopy = epic;
        await WaitUntilAsync(() => Task.FromResult(vm.SelectedGameMetadata.GetValue(GameMetadataField.Developers) == "Saved Studio"), TimeSpan.FromSeconds(8));
        Check(vm.DesktopWikiArticle == details.Article && vm.SelectedMetadataGenres.Contains("Racing", StringComparison.Ordinal)
            && vm.SelectedMetadataCompanies.Contains("Saved Studio", StringComparison.Ordinal)
            && !vm.SelectedMetadataCompanies.Contains("Wiki Studio", StringComparison.Ordinal)
            && !vm.SelectedMetadataCompanies.Contains("Wiki Publisher", StringComparison.Ordinal)
            && vm.SelectedGameMetadata.GetValue(GameMetadataField.Genres) is null,
            "Wiki data fills gaps in the expander and respects stored fields and manual clears.");
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
        var visibleDetails = Descendants(expander).OfType<TextBlock>().Where(block => block.IsVisible).ToArray();
        Check(visibleDetails.Any(block => block.Text == @"%LOCALAPPDATA%\Fixture\Epic\")
            && visibleDetails.SelectMany(block => block.Inlines.OfType<System.Windows.Documents.Hyperlink>())
                .Any(link => link.NavigateUri == details.Article),
            "The expander renders the extracted path and the article attribution.");
        vm.SelectedGameCopy = steam;
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
        var steamDetails = Descendants(expander).OfType<TextBlock>().Where(block => block.IsVisible).ToArray();
        Check(lookups == 2 && steamDetails.Any(block => block.Text == @"Steam\")
            && !steamDetails.Any(block => block.Text == @"%LOCALAPPDATA%\Fixture\Epic\"),
            "Changing copies refreshes the displayed save path without reloading the Wiki article.");
        expander.IsExpanded = false;
        Check(!vm.HasDesktopWikiArticle, "Collapsing the details hides Wiki data.");
        expander.IsExpanded = true;
        Check(lookups == 2 && vm.HasDesktopWikiArticle, "Reopening the expander reuses the cached article.");
    }

    private static async Task CheckConnectionFriendCountAsync(TemporaryLibrary library, MainViewModel vm)
    {
        await library.SqlAsync("""
            INSERT INTO ProviderAccounts(Id,Provider,ExternalAccountId,DisplayName,IsActive,LastSuccessfulSyncUtc)
            VALUES(1,'Steam','fixture-owner','Fixture Steam',1,'2026-01-01');
            INSERT INTO GameCopyOwnership(AccountId,GameCopyId,IsPresent,LastSeenAtUtc,LastCompleteSyncId)
            VALUES(1,1,1,'2026-01-01','fixture');
            """);
        vm.Friends.AddSource(new FakeFriendSource("Steam", mode => new FriendSourceResult("Steam", "fixture-owner",
            FriendListState.Complete, [new("Steam", FriendA, "First friend"), new("Steam", FriendB, "Second friend")],
            [], mode == FriendReadMode.Full)));
        await vm.RefreshConnectionCardsAsync();
        await vm.Friends.RefreshAsync();
        var card = vm.ConnectionCards.Single(card => card.Provider == "Steam");
        card.Update(connected: true, needsReconnect: false, await library.Store.GetAccountLibrarySummaryAsync("Steam"));
        var summary = LocalizationService.FormatKey("ConnectionFriendsImported", 2) + " · "
            + LocalizationService.Format("{0} games imported", 1);
        Check(card.Summary == summary, "The Connections card displays the imported friends before the imported games.");

        await vm.Friends.ForgetAsync("Steam");
        Check(card.Summary.StartsWith(LocalizationService.FormatKey("ConnectionFriendsImported", 0) + " · ", StringComparison.Ordinal),
            "Removing saved friends updates the card without refreshing its game library.");

        await vm.Friends.RefreshAsync();
        await library.SqlAsync("UPDATE ProviderAccounts SET ExternalAccountId='other-owner' WHERE Id=1;");
        await vm.RefreshConnectionCardsAsync();
        Check(card.Summary.StartsWith(LocalizationService.FormatKey("ConnectionFriendsImported", 0) + " · ", StringComparison.Ordinal),
            "Friends imported for a different account do not count toward the current connection.");
    }

    private static async Task CheckPortableCopyAndMoveAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LaunchLessPortableCheck-" + Guid.NewGuid().ToString("N"));
        var source = new ProfileDirectory(Path.Combine(root, "Installed"), pooling: false);
        var program = AppContext.BaseDirectory;
        Directory.CreateDirectory(root);
        try
        {
            await source.InitializeAsync();
            var first = (await source.GetProfilesAsync()).Single();
            var second = await source.CreateProfileAsync("Second");
            var firstStore = await source.OpenStoreAsync(first.Id, CancellationToken.None);
            var secondStore = await source.OpenStoreAsync(second.Id, CancellationToken.None);
            var originalCover = Path.Combine(source.DataRootFor(first.Id), "Media", "Covers", "cover.png");
            Directory.CreateDirectory(Path.GetDirectoryName(originalCover)!);
            await File.WriteAllTextAsync(originalCover, "synthetic cover");
            await firstStore.SaveGameAsync(new GameDraft("Portable fixture", "Windows", SessionFixtureExecutable, "",
                AppContext.BaseDirectory, originalCover, "", ""));
            await firstStore.SetPreferenceAsync("steam.apiKey.protected", "synthetic-protected-fixture");
            await secondStore.SetPreferenceAsync("library.viewMode", "list");
            Directory.CreateDirectory(Path.Combine(source.DataRootFor(first.Id), "WebProfiles"));
            await File.WriteAllTextAsync(Path.Combine(source.DataRootFor(first.Id), "WebProfiles", "cookies.txt"), "synthetic session");

            using var canceled = new CancellationTokenSource();
            var canceledProgress = new List<int>();
            try
            {
                await PortableLibraryCopy.CreateAsync(program, root, source, archive: false, canceled.Token,
                    new SynchronousProgress<int>(percent =>
                    {
                        canceledProgress.Add(percent);
                        if (percent > 0) canceled.Cancel();
                    }));
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
            Check(canceledProgress.Any(percent => percent > 0) && !canceledProgress.Contains(100)
                && !Directory.EnumerateFileSystemEntries(root, "LaunchLess-Portable*").Any(),
                "Canceling an in-progress portable copy leaves no published destination or completed progress.");
            var folderProgress = new List<int>();
            var kit = await PortableLibraryCopy.CreateAsync(program, root, source, archive: false, CancellationToken.None,
                new SynchronousProgress<int>(folderProgress.Add));
            Check(folderProgress.First() == 0 && folderProgress.Last() == 100
                && folderProgress.SequenceEqual(folderProgress.Distinct().Order())
                && folderProgress.Any(percent => percent is > 10 and < 80),
                "A portable folder reports steadily increasing progress while copying files.");
            Check(File.Exists(Path.Combine(kit, "LaunchLess.exe"))
                && File.Exists(Path.Combine(kit, AppDataPaths.PortableMarker))
                && File.Exists(Path.Combine(kit, "Assets", "VideoPlayer", "player.js"))
                && File.Exists(Path.Combine(kit, "engines", "legendary.exe"))
                && !File.Exists(Path.Combine(kit, "LaunchLess.Desktop.Wpf.Checks.dll")),
                "A portable folder copies the application and its runtime assets from the current installation.");

            var zipProgress = new List<int>();
            var zip = await PortableLibraryCopy.CreateAsync(program, root, null, archive: true, CancellationToken.None,
                new SynchronousProgress<int>(zipProgress.Add));
            Check(zipProgress.First() == 0 && zipProgress.Last() == 100
                && zipProgress.SequenceEqual(zipProgress.Distinct().Order())
                && zipProgress.Any(percent => percent is > 0 and < 50)
                && zipProgress.Any(percent => percent is > 50 and < 99),
                "A portable ZIP reports intermediate progress during both copying and compression.");
            using (var package = ZipFile.OpenRead(zip))
            {
                Check(zip != kit + ".zip" && Directory.Exists(kit)
                    && package.GetEntry("LaunchLess.exe") is not null
                    && package.GetEntry(AppDataPaths.PortableMarker) is not null
                    && !package.Entries.Any(entry => entry.FullName.StartsWith("Data/", StringComparison.Ordinal)),
                    "Saving a clean ZIP leaves the earlier copy intact and includes only the programme files.");
            }

            var zipWithData = await PortableLibraryCopy.CreateAsync(program, root, source, archive: true, CancellationToken.None);
            using (var package = ZipFile.OpenRead(zipWithData))
                Check(package.GetEntry("Data/profiles.db") is not null
                    && package.GetEntry($"Data/profiles/{first.Id}/Media/Covers/cover.png") is not null
                    && !package.Entries.Any(entry => entry.FullName.Contains("WebProfiles", StringComparison.Ordinal)),
                    "The ZIP can include library profiles and artwork on request, with browser sessions excluded.");
            var movedKit = Path.Combine(root, "Moved kit");
            Directory.Move(kit, movedKit);
            var copy = new ProfileDirectory(Path.Combine(movedKit, "Data"), pooling: false);
            await ProfileDirectory.InitializePortablePathsAsync(copy.RegistryPath, movedKit, CancellationToken.None);
            await ProfileDirectory.InitializePortablePathsAsync(copy.DatabasePathFor(first.Id), movedKit, CancellationToken.None);
            await ProfileDirectory.InitializePortablePathsAsync(copy.DatabasePathFor(second.Id), movedKit, CancellationToken.None);
            var copiedStore = await copy.OpenStoreAsync(first.Id, CancellationToken.None);
            var copiedSecondStore = await copy.OpenStoreAsync(second.Id, CancellationToken.None);
            var games = await copiedStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            Check((await copy.GetProfilesAsync()).Count == 2 && games.Single().Title == "Portable fixture"
                && await copiedSecondStore.GetPreferenceAsync("library.viewMode") == "list",
                "The portable copy preserves both profiles, library and settings.");
            var cover = games.Single().CoverPath;
            Check(cover is not null && cover.StartsWith(movedKit, StringComparison.OrdinalIgnoreCase) && File.Exists(cover),
                "The copied artwork follows the portable package after a move.");
            Check(await copiedStore.GetPreferenceAsync("steam.apiKey.protected") is null
                && !Directory.Exists(Path.Combine(copy.DataRootFor(first.Id), "WebProfiles"))
                && await firstStore.GetPreferenceAsync("steam.apiKey.protected") == "synthetic-protected-fixture",
                "Credentials and browser sessions stay out of the copy and the source is intact.");

            AppDataPaths.SelectStartupRoot(movedKit);
            using (AppDataPaths.LockPortableRoot(Path.Combine(root, "First device")))
            {
                await copiedStore.SetPreferencesAsync(new Dictionary<string, string>
                {
                    ["steam.apiKey.protected"] = "synthetic-device-secret",
                    ["library.viewMode"] = "grid"
                });
                await copiedStore.SaveDownloadEngineProfileAsync("Legendary", [1, 2, 3], "synthetic-account");
                Check(await copiedStore.GetPreferenceAsync("steam.apiKey.protected") == "synthetic-device-secret"
                    && (await copiedStore.GetDownloadEngineProfileAsync("Legendary"))?.SequenceEqual(new byte[] { 1, 2, 3 }) == true,
                    "Credentials are usable from the machine that saved them.");
            }
            AppDataPaths.SelectStartupRoot(movedKit);
            using (AppDataPaths.LockPortableRoot(Path.Combine(root, "Second device")))
            {
                Check(await copiedStore.GetPreferenceAsync("steam.apiKey.protected") is null
                    && await copiedStore.GetDownloadEngineProfileAsync("Legendary") is null
                    && await copiedStore.GetPreferenceAsync("library.viewMode") == "grid",
                    "A different device sees the portable settings and starts with clean store authentication.");
            }
        }
        finally
        {
            AppDataPaths.SelectStartupRoot();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task CheckDiscordPipeLifecycleAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var launcher = new GameLaunchService(library.Store);
        using var process = Process.GetCurrentProcess();
        var now = DateTimeOffset.UtcNow;
        var launch = new GameLaunchSnapshot("discord-check", 1, 1, "profile", "Fixture game",
            GameLaunchState.Running, now, Process: new(process.Id, process.StartTime.ToUniversalTime().Ticks, Environment.ProcessPath!, 0, false));
        launcher.SetLaunchForTesting(launch with { Store = "Steam" });
        var pipePrefix = "LaunchLess.Check.Discord." + Guid.NewGuid().ToString("N") + ".";
        await using var server = new NamedPipeServerStream(pipePrefix + "0", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using var discord = new DiscordPresenceService(launcher, pipePrefix);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = deadline.Token;
        discord.Configure(true);
        await server.WaitForConnectionAsync(ct);
        using var handshake = await ReadDiscordFixturePacketAsync(server, 0, ct);
        Check(handshake.RootElement.GetProperty("client_id").GetString() == "1576912222263709868",
            "Discord performs a local handshake using the bundled LaunchLess Application ID.");
        await WriteDiscordFixturePacketAsync(server, """{"cmd":"DISPATCH","evt":"READY"}""", ct);
        using var presence = await ReadDiscordFixturePacketAsync(server, 1, ct);
        var activity = presence.RootElement.GetProperty("args").GetProperty("activity");
        Check(presence.RootElement.GetProperty("cmd").GetString() == "SET_ACTIVITY"
            && activity.GetProperty("details").GetString() == "Fixture game " + LocalizationService.TranslateKey("DiscordPresenceVia")
            && activity.GetProperty("status_display_type").GetInt32() == 2
            && activity.GetProperty("state").GetString() == "Steam",
            "Discord uses the title and LaunchLess attribution in the status, with the store on the activity card.");
        var assets = activity.GetProperty("assets");
        var buttons = activity.GetProperty("buttons");
        Check(buttons.GetArrayLength() == 1
            && buttons[0].GetProperty("label").GetString() == LocalizationService.TranslateKey("DiscordPresenceGitHub")
            && buttons[0].GetProperty("url").GetString() == "https://github.com/maualc/LaunchLess",
            "Discord activity includes one localized button linking to the LaunchLess repository.");
        Check(assets.GetProperty("large_image").GetString() == "launchless_logo"
            && assets.GetProperty("small_image").GetString() == "store_steam",
            "Discord shows LaunchLess as the main image and Steam as the badge for a Steam copy.");
        await WriteDiscordFixturePacketAsync(server, """{"cmd":"SET_ACTIVITY","evt":null}""", ct);
        foreach (var (store, key, name) in new[] { ("Epic", "store_epic", "Epic Games"), ("GOG", "store_gog", "GOG") })
        {
            launcher.SetLaunchForTesting(launch with { Store = store });
            using var changed = await ReadDiscordFixturePacketAsync(server, 1, ct);
            var changedAssets = changed.RootElement.GetProperty("args").GetProperty("activity").GetProperty("assets");
            Check(changedAssets.GetProperty("small_image").GetString() == key && changedAssets.GetProperty("small_text").GetString() == name,
                "Discord uses the badge for the copy being played even if the game title is unchanged.");
        }
        launcher.SetLaunchForTesting(launch with { Store = "Equipo" });
        using var local = await ReadDiscordFixturePacketAsync(server, 1, ct);
        Check(!local.RootElement.GetProperty("args").GetProperty("activity").GetProperty("assets").TryGetProperty("small_image", out _),
            "Discord omits the store badge for a local game.");
        discord.Configure(false);
        using var clear = await ReadDiscordFixturePacketAsync(server, 1, ct);
        Check(clear.RootElement.GetProperty("args").GetProperty("activity").ValueKind == JsonValueKind.Null,
            "Disabling Discord presence clears the activity on the same connection.");
    }

    private static async Task<JsonDocument> ReadDiscordFixturePacketAsync(Stream stream, int expectedOp, CancellationToken ct)
    {
        var header = new byte[8];
        await stream.ReadExactlyAsync(header, ct);
        Check(BinaryPrimitives.ReadInt32LittleEndian(header) == expectedOp, "Discord packet uses the expected operation.");
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4))];
        await stream.ReadExactlyAsync(body, ct);
        return JsonDocument.Parse(body);
    }

    private static async Task WriteDiscordFixturePacketAsync(Stream stream, string payload, CancellationToken ct)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(payload);
        var packet = new byte[bytes.Length + 8];
        BinaryPrimitives.WriteInt32LittleEndian(packet, 1);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(4), bytes.Length);
        bytes.CopyTo(packet, 8);
        await stream.WriteAsync(packet, ct);
    }
}
