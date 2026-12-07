using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models.Offers;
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
}
