using LauncherLess.Desktop.Services.AccountLibraries;

namespace LauncherLess.Desktop.Services.Media;

internal sealed class BattleNetScreenshotProvider : IGameMediaProvider
{
    public const string ProviderName = "BattleNet";

    internal static IReadOnlyList<string> ImageHosts { get; } =
    [
        "blz-contentstack-images.akamaized.net",
        "bnetcmsus-a.akamaihd.net",
        "shared.akamai.steamstatic.com",
        "images.gog-statics.com"
    ];

    internal static bool IsApprovedImageUri(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.Port == 443
        && string.IsNullOrEmpty(uri.UserInfo) && ImageHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var images = BattleNetArtwork.Find(context.ExternalProductId)?.Screenshots ?? [];
        IReadOnlyList<MediaCandidate> candidates = images.Select((image, index) =>
        {
            var uri = new Uri(image);
            return new MediaCandidate(GameMediaKind.PromotionalScreenshot, ProviderName, context.ExternalProductId,
                uri.AbsolutePath, uri, index);
        }).ToArray();
        return Task.FromResult(candidates);
    }
}
