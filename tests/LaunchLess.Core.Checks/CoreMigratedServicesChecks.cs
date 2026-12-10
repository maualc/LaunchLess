using LaunchLess.Core.Services.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.AccountLibraries;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Epic;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins.Host;
using SkiaSharp;

internal static partial class Program
{
    private static async Task RunMigratedCoreServicesChecksAsync()
    {
        var playableTrailers = SteamStoreTrailerProvider.ParsePlayableTrailers("""
            {"570":{"success":true,"data":{"movies":[
              null,
              {"id":256692021,"hls_h264":"https://example.com/trailer.m3u8"},
              {"id":256692021,"name":"Launch trailer","hls_h264":"https://video.akamai.steamstatic.com/store_trailers/570/1/abcd/2/hls_264_master.m3u8",
               "thumbnail":"https://shared.steamstatic.com/store_item_assets/steam/apps/256692021/movie.jpg"}
            ]}}}
            """u8.ToArray(), "570");
        Check(playableTrailers is [{ Format: "hls", DisplayName: "Launch trailer", ThumbnailUri: not null }],
            "Steam trailer import handles HLS and approved artwork after an invalid trailer entry.");
        const string trailerDirectory = "https://video.akamai.steamstatic.com/store_trailers/570/1/0123456789abcdef0123456789abcdef01234567/2/";
        Check(SteamStoreTrailerProvider.GetDashFallbackUri(trailerDirectory + "hls_264_master.m3u8?t=123")?.AbsoluteUri
                == trailerDirectory + "dash_h264.mpd?t=123"
            && SteamStoreTrailerProvider.GetDashFallbackUri("https://example.com/hls_264_master.m3u8") is null,
            "Official Steam HLS trailers can retry the DASH manifest from the same trailer directory.");

        // Non-Steam background artwork resolution (Steam title fallback + GOG catalog fallback)
        var artworkRoot = Directory.CreateTempSubdirectory("launchless-core-artwork-");
        try
        {
            var artworkStore = new LibraryStore(Path.Combine(artworkRoot.FullName, "library.db"));
            await artworkStore.InitializeAsync();
            await artworkStore.ApplyAccountLibraryAsync(new AccountLibrarySnapshot(
                "Ubisoft", "ubi-acct-1", "UbiUser",
                [new AccountLibraryGame("ubi-ac2", "Assassin's Creed II", "uplay://launch/4/0")]));
            await artworkStore.ApplyAccountLibraryAsync(new AccountLibrarySnapshot(
                "GOG", "gog-acct-1", "GogUser",
                [new AccountLibraryGame("1440163901", "Unlisted GOG Exclusive", "goggalaxy://openGameView/1440163901")]));
            await artworkStore.ApplyAccountLibraryAsync(new AccountLibrarySnapshot(
                "Amazon", "amz-acct-1", "AmzUser",
                [new AccountLibraryGame("amz-1", "20XX", "nile://launch/amz-1", CoverUrl: "https://images.example.com/20xx-cover.jpg")]));
            await artworkStore.SaveEpicSessionAsync(
                new EpicSession { AccountId = "epic-acct-1", DisplayName = "EpicUser", AccessToken = "tok", RefreshToken = "ref", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) },
                [1, 2, 3]);
            var epicItem = new EpicLibraryItem("ns-112", "cat-112", "app-112", "LIVE", "112 Operator");
            await artworkStore.ApplyEpicSnapshotAsync(new EpicLibrarySnapshot(
                "epic-acct-1",
                [epicItem],
                [new EpicOwnedGame(epicItem, "112 Operator", null, new EpicCatalogItem("112 Operator", ["applications"], false, null, []))],
                new EpicInstalledScan([], false),
                0,
                0));

            var before = await artworkStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            var ubiBefore = before.Single(g => g.Title == "Assassin's Creed II");
            var gogBefore = before.Single(g => g.Title == "Unlisted GOG Exclusive");
            var epicBefore = before.Single(g => g.Title == "112 Operator");
            var amzBefore = before.Single(g => g.Title == "20XX");
            Check(CoreMediaGalleryService.NeedsBackgroundArtworkLookup(ubiBefore)
                && CoreMediaGalleryService.NeedsBackgroundArtworkLookup(gogBefore)
                && CoreMediaGalleryService.NeedsBackgroundArtworkLookup(epicBefore)
                && CoreMediaGalleryService.NeedsBackgroundArtworkLookup(amzBefore),
                "Imported Ubisoft, GOG, Epic (no artwork), and Amazon (missing hero banner) games are queued for background Steam/GOG lookup.");

            using var gallery = new CoreMediaGalleryService(
                artworkStore,
                artworkRoot.FullName,
                steamTitleSearch: (title, _) => Task.FromResult<uint?>(
                    string.Equals(title, "Assassin's Creed II", StringComparison.OrdinalIgnoreCase) ? 33230u
                    : string.Equals(title, "112 Operator", StringComparison.OrdinalIgnoreCase) ? 793460u
                    : string.Equals(title, "20XX", StringComparison.OrdinalIgnoreCase) ? 322110u
                    : null),
                gogArtworkLookup: (externalId, _) => Task.FromResult<GogProductArtwork?>(
                    externalId == "1440163901"
                        ? new GogProductArtwork("https://images.gog-statics.com/cover.jpg", "https://images.gog-statics.com/bg.jpg")
                        : null));

            var resolvedUbi = await gallery.ResolveSteamArtworkAsync(ubiBefore, ubiBefore.Copies.FirstOrDefault());
            Check(resolvedUbi == "33230", "ResolveSteamArtworkAsync resolves and persists Steam AppID for non-Steam Ubisoft games.");

            var resolvedEpic = await gallery.ResolveSteamArtworkAsync(epicBefore, epicBefore.Copies.FirstOrDefault());
            var resolvedAmz = await gallery.ResolveSteamArtworkAsync(amzBefore, amzBefore.Copies.FirstOrDefault());
            Check(resolvedEpic == "793460" && resolvedAmz == "322110",
                "ResolveSteamArtworkAsync resolves and persists Steam AppID for Epic and banner-missing non-Steam games.");

            var resolvedGogSteam = await gallery.ResolveSteamArtworkAsync(gogBefore, gogBefore.Copies.FirstOrDefault());
            var resolvedGogCatalog = await gallery.ResolveGogArtworkAsync(gogBefore.Copies.Single());
            Check(resolvedGogSteam is null && resolvedGogCatalog == "https://images.gog-statics.com/cover.jpg",
                "ResolveGogArtworkAsync falls back to GOG catalog artwork when Steam has no match.");

            var after = await artworkStore.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            var ubiAfter = after.Single(g => g.Title == "Assassin's Creed II");
            var gogAfter = after.Single(g => g.Title == "Unlisted GOG Exclusive");
            var epicAfter = after.Single(g => g.Title == "112 Operator");
            var amzAfter = after.Single(g => g.Title == "20XX");
            Check(ubiAfter.MediaSteamAppId == "33230"
                && ubiAfter.ArtworkSource is not null
                && ubiAfter.HeroArtworkSource is not null
                && ubiAfter.LogoSource is not null
                && !CoreMediaGalleryService.NeedsBackgroundArtworkLookup(ubiAfter),
                "Persisted Steam AppID populates cover, hero, and logo artwork for non-Steam games.");
            Check(epicAfter.MediaSteamAppId == "793460"
                && epicAfter.ArtworkSource?.Contains("/793460/", StringComparison.Ordinal) == true
                && epicAfter.HeroArtworkSource?.Contains("/793460/", StringComparison.Ordinal) == true
                && !CoreMediaGalleryService.NeedsBackgroundArtworkLookup(epicAfter),
                "Persisted Steam AppID populates Steam cover and hero banner for Epic games.");
            Check(amzAfter.MediaSteamAppId == "322110"
                && amzAfter.HeroArtworkSource?.Contains("/322110/", StringComparison.Ordinal) == true
                && !CoreMediaGalleryService.NeedsBackgroundArtworkLookup(amzAfter),
                "Persisted Steam AppID populates missing Steam hero banner for non-Steam games that already have a store cover.");
            Check(gogAfter.ArtworkSource == "https://images.gog-statics.com/cover.jpg"
                && gogAfter.HeroArtworkSource == "https://images.gog-statics.com/bg.jpg"
                && !CoreMediaGalleryService.NeedsBackgroundArtworkLookup(gogAfter),
                "Persisted GOG catalog artwork populates cover and background for GOG games.");

            // Epic achievements resilience: null playerAchievements + case-insensitive IDs + empty displayName fallback
            var epicCalls = 0;
            using var epicAchHttp = new System.Net.Http.HttpClient(new EpicAchStubHandler(_ =>
            {
                epicCalls++;
                var json = epicCalls == 1
                    ? """{"data":{"Achievement":{"productAchievementsRecordBySandbox":{"sandboxId":"NS-112","totalAchievements":1,"achievements":[{"achievement":{"name":"ach_1","lockedDisplayName":"First","unlockedDisplayName":"First","lockedDescription":"Desc","unlockedDescription":"Desc","XP":100}}]}}}}"""
                    : """{"data":{"PlayerAchievement":{"playerAchievementGameRecordsBySandbox":{"records":[{"totalUnlocked":0,"playerAwards":[],"playerAchievements":null}]}}}}""";
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }));
            using var epicAchApi = new EpicApiClient(epicAchHttp);
            var epicAchSnap = await epicAchApi.GetAchievementSnapshotAsync(
                new EpicSession { AccountId = "epic-acct-1", DisplayName = "", AccessToken = "tok", RefreshToken = "ref", ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) },
                "ns-112");
            Check(epicAchSnap.Catalog.IsComplete
                && epicAchSnap.Catalog.Definitions.Count == 1
                && epicAchSnap.Progress.IsComplete
                && epicAchSnap.Progress.Account.DisplayName == "epic-acct-1"
                && epicAchSnap.Progress.States.Count == 1,
                "Epic achievement snapshot handles null playerAchievements, case-insensitive sandboxId, and empty displayName fallback.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { artworkRoot.Delete(recursive: true); } catch { }
        }

        // 1. Built-in OfferPopularityCatalog embedded resource in LaunchLess.Core + OfferEditorialSelector
        var popularity = OfferPopularityCatalog.LoadBuiltIn();
        Check(popularity.Count >= 20, "OfferPopularityCatalog loads built-in entries from LaunchLess.Core.");

        var selector = new OfferEditorialSelector(popularity);
        var now = DateTimeOffset.UtcNow;
        var offers = new[]
        {
            new GameOffer("SteamStore", "steam:367520", "Hollow Knight", GameOfferKind.Discount, OfferProductKind.Game,
                "Steam", "US", new OfferMoney(749, "USD", 2), new OfferMoney(1499, "USD", 2), 50,
                "https://store.steampowered.com/app/367520/", null, now.AddDays(-1), now.AddDays(5), null, null,
                "Steam", null, now, StoreProductId: "app:367520", PromotionMode: OfferPromotionMode.Discount),
            new GameOffer("EpicGames", "epic:free-1", "Celeste", GameOfferKind.Giveaway, OfferProductKind.Game,
                "Epic Games", "US", new OfferMoney(0, "USD", 2), new OfferMoney(1999, "USD", 2), 100,
                "https://store.epicgames.com/p/celeste", null, now.AddDays(-1), now.AddDays(2), null, null,
                "Epic", null, now, PromotionMode: OfferPromotionMode.TemporaryGiveaway),
            new GameOffer("GogStore", "gog:unknown-indie", "Uncharted Indie Gem", GameOfferKind.Discount, OfferProductKind.Game,
                "GOG", "US", new OfferMoney(599, "USD", 2), new OfferMoney(3999, "USD", 2), 85,
                "https://www.gog.com/game/uncharted_indie_gem", null, now.AddDays(-1), now.AddDays(3), null, null,
                "GOG", null, now, PromotionMode: OfferPromotionMode.Discount)
        };
        var fetched = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase)
        {
            ["SteamStore"] = now,
            ["EpicGames"] = now,
            ["GogStore"] = now
        };
        var snapshot = selector.Select(offers, fetched, now);
        Check(snapshot.TemporaryGiveaways.Any(o => o.Title == "Celeste"), "OfferEditorialSelector surfaces temporary giveaways.");
        Check(snapshot.HighestDiscounts.Any(o => o.DiscountPercent >= 85), "OfferEditorialSelector ranks highest discounts.");

        // 2. SkiaSharp MediaImageValidator + MediaFileStore (import, dedupe, thumbnail, reject invalid)
        var tempRoot = Path.Combine(Path.GetTempPath(), "launchless-core-media-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var validPng = Path.Combine(tempRoot, "sample-64x48.png");
            WriteSolidPng(validPng, 64, 48, new SKColor(0x28, 0x5C, 0xD8));

            var validated = MediaImageValidator.Validate(validPng, CancellationToken.None);
            Check(validated.Extension == ".png" && validated.Mime == "image/png" && validated.Width == 64 && validated.Height == 48,
                "MediaImageValidator validates PNG dimensions and pixels via SkiaSharp.");

            var tinyPng = Path.Combine(tempRoot, "tiny-16x16.png");
            WriteSolidPng(tinyPng, 16, 16, SKColors.White);
            var rejectedTiny = false;
            try { MediaImageValidator.Validate(tinyPng, CancellationToken.None); }
            catch (InvalidDataException) { rejectedTiny = true; }
            Check(rejectedTiny, "MediaImageValidator rejects images smaller than 32x32.");

            var corruptFile = Path.Combine(tempRoot, "corrupt.png");
            await File.WriteAllBytesAsync(corruptFile, [0x89, 0x50, 0x4E, 0x47, 0x00, 0x01, 0x02]);
            var rejectedCorrupt = false;
            try { MediaImageValidator.Validate(corruptFile, CancellationToken.None); }
            catch (InvalidDataException) { rejectedCorrupt = true; }
            Check(rejectedCorrupt, "MediaImageValidator rejects corrupt PNG files.");

            var store = new MediaFileStore(new MediaStorageOptions(Path.Combine(tempRoot, "store"), 10 * 1024 * 1024, 20 * 1024 * 1024));
            var asset = await store.ImportLocalAsync(validPng, GameMediaKind.PersonalScreenshot, MediaStorageKind.Managed);
            Check(asset.Width == 64 && asset.Height == 48 && asset.ContentHash is { Length: 64 },
                "MediaFileStore imports and content-hashes local screenshots.");

            var thumbPath = await store.GetThumbnailAsync(asset, 32);
            Check(File.Exists(thumbPath) && new FileInfo(thumbPath).Length > 16,
                "MediaFileStore generates PNG thumbnails via SkiaSharp.");
            using (var thumbStream = File.OpenRead(thumbPath))
            using (var managed = new SKManagedStream(thumbStream, disposeManagedStream: false))
            using (var codec = SKCodec.Create(managed))
            {
                Check(codec is not null && codec.Info.Width == 32 && codec.Info.Height == 24,
                    "MediaFileStore thumbnail preserves 4:3 aspect ratio within max dimension.");
            }
            var cachedThumbPath = await store.GetThumbnailAsync(asset, 32);
            Check(string.Equals(thumbPath, cachedThumbPath, StringComparison.Ordinal),
                "MediaFileStore reuses validated cached thumbnail.");

            // 3. EpicCatalogCache portrait/landscape selector + AchievementIconCache URL safety
            var portrait = EpicCatalogCache.SelectImage([
                new EpicImage("DieselGameBoxWide", "https://cdn.example/wide.jpg", 1920, 1080),
                new EpicImage("DieselGameBoxTall", "https://cdn.example/tall.jpg", 600, 900)
            ], portrait: true);
            Check(portrait?.Type == "DieselGameBoxTall", "EpicCatalogCache selects portrait artwork cleanly.");

            using var achCache = new AchievementIconCache(Path.Combine(tempRoot, "ach-icons"));
            Check(achCache.GetCachedPath("http://insecure.example/icon.png") is null,
                "AchievementIconCache rejects non-HTTPS icon URLs.");

            // 4. Standalone PluginHost resolver
            var resolvedHost = PluginHostClient.ResolveDefaultHostExecutablePath();
            Check(!string.IsNullOrWhiteSpace(resolvedHost), "PluginHostClient resolves a host executable path.");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void WriteSolidPng(string path, int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
            canvas.Clear(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        data.SaveTo(fs);
    }

    private sealed class EpicAchStubHandler(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> responder)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
            System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
