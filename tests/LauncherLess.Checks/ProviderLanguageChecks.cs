using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Achievements;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Epic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunProviderLanguageChecksAsync()
    {
        var previous = LocalizationService.CurrentCode;
        var region = LocalizationService.ProviderCulture;
        try
        {
            using var library = new TemporaryLibrary();
            await library.Store.InitializeAsync();
            await library.SqlAsync("""
                INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Language fixture','Steam','steam://run/100','2026-01-01');
                INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','100','steam://run/100');
                """);
            var account = new AchievementAccount("Steam", "76561198000000001", "Synthetic");
            await library.Store.EnsureAchievementAccountAsync(account);
            var copy = (await library.Store.GetAchievementSyncCandidatesAsync()).Single();
            var target = await library.Store.GetAchievementTargetForCopyAsync(copy);
            var initialContext = await library.Store.GetAchievementSyncContextAsync(target, locale: "es-ES");
            var now = DateTimeOffset.UtcNow;
            await library.Store.SaveAchievementSnapshotAsync(new(
                new("Steam", "100", "es-ES", [new("one", null, "Uno", "Uno", "Texto", "Texto", null, null, false, true)], true, now),
                new("Steam", "100", account, [new("one", null, AchievementState.Unlocked, null, null, now)], [], true, "Current", now),
                target, initialContext.ConnectionRevision));

            using var epicCache = new EpicCatalogCache(library.Root);
            var epicCatalogRequests = 0;
            foreach (var locale in new[] { "es-ES", "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(locale, CultureInfo.GetCultureInfo("de-DE"));
                var language = locale == "es-ES" ? "spanish" : "english";
                Check(LocalizationService.SteamLanguage == language, "Steam language follows UI independently of regional culture");
                Check(await library.Store.IsAchievementProgressFreshAsync(copy, TimeSpan.FromHours(24)) == (locale == "es-ES"),
                    "Copy achievement cache expires when its language differs");
                var context = await library.Store.GetAchievementSyncContextAsync(target, locale: locale);
                Check(await library.Store.IsAchievementProgressFreshAsync(context, TimeSpan.FromHours(24)) == (locale == "es-ES"),
                    "Target achievement cache expires when its language differs");

                using var steamHttp = new HttpClient(new FakeHandler((request, _) =>
                {
                    Check(request.RequestUri!.Query.Contains("l=" + language), "Steam requests the application language");
                    if (request.RequestUri.AbsolutePath.Contains("appdetails"))
                    {
                        Check(request.RequestUri.Query.Contains("cc=DE"), "Steam keeps the country independent of UI language");
                        return Json("""{"100":{"success":true,"data":{"type":"game","short_description":"Fixture"}}}""");
                    }
                    if (request.RequestUri.AbsolutePath.Contains("GetPlayerAchievements"))
                        return Json("""{"playerstats":{"success":false,"error":"private"}}""");
                    return Json("""{"game":{"availableGameStats":{"achievements":[{"name":"one","displayName":"Fixture","hidden":0}]}}}""");
                }));
                using var steam = new SteamWebApiClient(steamHttp);
                Check((await steam.GetAchievementSnapshotAsync("synthetic", account.ExternalAccountId, 100)).Catalog.Locale == locale,
                    "Steam stores the requested catalog language");
                var metadata = (await steam.GetStoreMetadataAsync(100))!;
                Check(metadata.Locale == locale, "Steam metadata carries its requested language");
                await library.Store.SaveSteamStoreMetadataAsync(1, metadata);
                Check(!await library.Store.IsStoreMetadataImportDueAsync(1, "Steam", "100"), "Matching metadata language uses the cache");
                LocalizationService.SetLanguage(locale == "es-ES" ? "en-US" : "es-ES");
                Check(await library.Store.IsStoreMetadataImportDueAsync(1, "Steam", "100"), "Different metadata language bypasses the cache");
                Check((await library.Store.GetStoreMetadataImportTargetsAsync("Steam")).Count == 1, "Background metadata refresh includes language changes");
                LocalizationService.SetLanguage(locale);

                using var communityHttp = new HttpClient(new FakeHandler((request, _) =>
                {
                    Check(request.RequestUri!.Query.Contains("l=" + language)
                        && request.Headers.AcceptLanguage.Single().Value == locale, "Steam Community uses the UI language in URL and headers");
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StringContent("""
                            <script id="valve-ssr-data">{"UserConfig":{"logged_in":true,"steamid":"76561198000000001"},"renderContext":{"queryData":{"queries":[{"queryKey":["achievements",100,"schema_v2"],"state":{"data":{"appid":100,"groups":[]}}},{"queryKey":["achievements",100,"user_achievements","76561198000000001"],"state":{"data":{}}}]}}}</script>
                            """)
                    };
                }));
                var community = new SteamCommunityAchievementClient(communityHttp);
                var session = new SteamWebSessionCandidate(account.ExternalAccountId, "Synthetic", "synthetic-token", "synthetic-profile",
                    [new() { Name = "steamLoginSecure", Value = "synthetic-cookie", Domain = ".steamcommunity.com" }]);
                Check((await community.GetAchievementSnapshotAsync(session, 100)).Catalog.Locale == locale, "Community stores the requested catalog language");

                using var epicHttp = new HttpClient(new FakeHandler((request, _) =>
                {
                    if (request.Content is not null)
                    {
                        using var body = JsonDocument.Parse(request.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                        Check(body.RootElement.GetProperty("variables").GetProperty("locale").GetString() == locale,
                            "Epic GraphQL requests the application language");
                        if (body.RootElement.GetProperty("query").GetString()!.Contains("productAchievementsRecordBySandbox"))
                            return Json("""{"data":{"Achievement":{"productAchievementsRecordBySandbox":null}}}""");
                        return Json("""{"data":{"Product":{"sandbox":{"configuration":{"shortDescription":"Fixture"}}}}}""");
                    }
                    epicCatalogRequests++;
                    Check(request.RequestUri!.Query.Contains("locale=" + locale), "Epic catalog requests the application language");
                    return Json("""{"item":{"title":"Fixture game","categories":[],"keyImages":[]}}""");
                }));
                using var epic = new EpicApiClient(epicHttp);
                Check((await epic.GetAchievementSnapshotAsync(TestSession(), "scope")).Catalog.Locale == locale,
                    "Epic stores the requested catalog language");
                var item = new EpicLibraryItem("scope", "item", "app", "live", "Fixture game");
                Check((await epicCache.GetCatalogAsync(epic, TestSession(), item, default))?.Description == "Fixture",
                    "Epic caches catalog metadata for the selected language");
            }
            Check(epicCatalogRequests == 2, "Epic fetches both languages and reuses the matching cache when switching back");
            await RunSavedAchievementLanguageChecksAsync(library, copy, account);
        }
        finally { LocalizationService.SetLanguage(previous, region); }
    }

    private static async Task RunSavedAchievementLanguageChecksAsync(TemporaryLibrary library, GameCopy copy, AchievementAccount account)
    {
        LocalizationService.SetLanguage("en-US", CultureInfo.GetCultureInfo("es-ES"));
        var cached = await library.Store.GetAchievementViewAsync(copy.Id);
        using var http = new HttpClient(new FakeHandler((request, _) =>
        {
            Check(request.RequestUri!.Host == "api.steampowered.com"
                && request.RequestUri.Query.Contains("language=english") && !request.Headers.Contains("Cookie"),
                "Localized Steam catalog is independent of the account's Community cookies");
            return Json("""{"response":{"achievements":[{"internal_name":"one","localized_name":"Welcome to MotorNation","localized_desc":"Complete the first episode."}]}}""");
        }));
        var now = DateTimeOffset.UtcNow;
        var spanishSnapshot = new AchievementSyncSnapshot(
            new("Steam", "100", "en-US", [new("one", null, "Bienvenido a MotorNation", "Bienvenido a MotorNation", "Completa el primer episodio.", "Completa el primer episodio.", null, null, false, true)], true, now),
            new("Steam", "100", account, [new("one", null, AchievementState.Unlocked, null, null, now)], [], true, "Current", now));
        var localized = await new SteamAchievementCatalogClient(http).LocalizeAsync(spanishSnapshot, 100, "en-US", default);
        Check(localized.Catalog.Definitions.Single().UnlockedName == "Welcome to MotorNation"
            && localized.Catalog.Definitions.Single().UnlockedDescription == "Complete the first episode."
            && localized.Progress == spanishSnapshot.Progress, "Public localized text replaces account-language text without changing unlocks");
        var provider = new SnapshotAchievementProvider(localized);
        var sync = new AchievementSyncService(library.Store, [provider]);
        var refreshed = await sync.RefreshCatalogLanguageAsync(copy, cached, default);
        Check(refreshed.Achievements.Single().Name == "Welcome to MotorNation" && refreshed.Achievements.Single().IsUnlocked,
            "Opening a saved Spanish catalog refreshes the displayed text and preserves unlocked progress");
        Check(refreshed.Achievements.Single().StateLabel == "Unlocked", "Unlocked status uses the application's English catalog");
        Check((refreshed.Achievements.Single() with { UnlockedAtUtc = new DateTimeOffset(2024, 10, 14, 12, 0, 0, TimeSpan.Zero) }).UnlockedAtLabel == "Unlocked 14 Oct 2024",
            "Achievement month names follow the application language rather than the region");
        await sync.RefreshCatalogLanguageAsync(copy, refreshed, default);
        Check(provider.ReadCount == 1, "Opening the same localized catalog again avoids another sync");
        Check((await sync.RefreshCatalogLanguageAsync(copy, cached with { IsConnected = false }, default)).Achievements.Single().Name == cached.Achievements.Single().Name,
            "Disconnected accounts preserve saved data");
        LocalizationService.SetLanguage("es-ES");
        var failingSync = new AchievementSyncService(library.Store, [new LanguageFailureProvider()]);
        var fallback = await failingSync.RefreshCatalogLanguageAsync(copy, refreshed, default);
        Check(fallback.Achievements.Single().Name == "Welcome to MotorNation" && fallback.Achievements.Single().IsUnlocked,
            "A localization network failure preserves saved names and unlocked progress");
        Check(await library.Store.GetPreferenceAsync("achievement.localized.Steam.100") == "en-US",
            "A failed localization never marks the requested language as downloaded");
        using var incompleteHttp = new HttpClient(new FakeHandler((_, _) => Json("""{"response":{"achievements":[]}}""")));
        try
        {
            await new SteamAchievementCatalogClient(incompleteHttp).LocalizeAsync(spanishSnapshot, 100, "en-US", default);
            throw new Exception("Incomplete localized catalog was accepted");
        }
        catch (InvalidOperationException) { Check(true, "Incomplete localized definitions are rejected before saving"); }
    }

    private sealed class LanguageFailureProvider : IAchievementProvider
    {
        public string Provider => "Steam";
        public bool CanHandle(GameCopy copy) => copy.Store == Provider;
        public Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct) =>
            throw new HttpRequestException("Synthetic offline fixture");
    }

    private static async Task RunPublicSteamCatalogLanguageChecksAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new AchievementSyncSnapshot(
            new("Steam", "646910", "", [new("Welcome_to_MotorNation", null, "", "", "", "", null, null, false, true)], true, now),
            new("Steam", "646910", new("Steam", "synthetic", "Synthetic"), [], [], false, "Unknown", now));
        var client = new SteamAchievementCatalogClient();
        var english = await client.LocalizeAsync(snapshot, 646910, "en-US", default);
        var spanish = await client.LocalizeAsync(snapshot, 646910, "es-ES", default);
        Check(english.Catalog.Definitions.Single().UnlockedName == "Welcome to MotorNation", "Live The Crew 2 catalog returns the English achievement title");
        Check(spanish.Catalog.Definitions.Single().UnlockedName != english.Catalog.Definitions.Single().UnlockedName
            && spanish.Catalog.Definitions.Single().UnlockedDescription != english.Catalog.Definitions.Single().UnlockedDescription,
            "Steam supplies different localized names and descriptions without an account or API key");
        Check(english.Progress == snapshot.Progress && spanish.Progress == snapshot.Progress, "Live catalog localization leaves account progress untouched");
    }
}
