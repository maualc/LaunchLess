using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    public const int FeaturedBannerDecodeWidth = 1200;
    public const int FeaturedScreenshotDecodeWidth = 312;

    private readonly SteamStoreAppSearchService _featuredSteamStore = new();
    private readonly Dictionary<string, BitmapImage> _featuredBanners = new(StringComparer.Ordinal);
    private readonly Dictionary<(uint AppId, string Country, string Language), FeaturedSteamMedia> _featuredSteamMedia = [];
    private readonly Dictionary<(uint AppId, string Country, string Language), Task<FeaturedSteamMedia?>> _featuredSteamRequests = [];
    private CancellationTokenSource? _featuredMediaCancellation;
    private OfferListing? _featuredMediaOffer;
    private string? _featuredMediaLanguage;

    public FeaturedOfferMedia FeaturedMedia { get; } = new();

    private void OffersFeaturedCarousel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        RefreshFeaturedOfferMedia();
        UpdateOfferCarouselTimer();
    }

    private void RefreshFeaturedOfferMedia(bool force = false)
    {
        if (_viewModel is null || !IsInitialized || _exitCancellation.IsCancellationRequested) return;

        var offer = OffersFeaturedCarousel.IsVisible ? _viewModel.SelectedFeaturedOffer : null;
        var language = LocalizationService.SteamLanguage;
        if (!force && ReferenceEquals(offer, _featuredMediaOffer) && language == _featuredMediaLanguage) return;

        CancelFeaturedOfferMedia();
        _featuredMediaOffer = offer;
        _featuredMediaLanguage = language;
        FeaturedMedia.SetOffer(offer);
        if (offer is not { SteamMediaAppId: > 0 })
        {
            _featuredBanners.Clear();
            return;
        }

        _featuredMediaCancellation = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _ = LoadFeaturedSteamMediaAsync((offer.SteamMediaAppId, offer.Offer.CountryCode, language), _featuredMediaCancellation.Token);
    }

    private void PreloadFeaturedBanners()
    {
        // The selected banner starts through its binding. Keep the other Steam banners decoded
        // at the same size so the arrows and dots can reuse them when the selection moves.
        var banners = _viewModel.FeaturedOfferListings
            .Where(offer => offer.SteamMediaAppId > 0)
            .Select(offer => offer.FeaturedCapsuleSources[0])
            .ToHashSet(StringComparer.Ordinal);
        foreach (var obsolete in _featuredBanners.Keys.Where(url => !banners.Contains(url)).ToArray())
            _featuredBanners.Remove(obsolete);
        foreach (var url in banners)
        {
            if (!_featuredBanners.ContainsKey(url)
                && OfferArtworkImage.PreloadRemoteImage(url, FeaturedBannerDecodeWidth) is { } banner)
                _featuredBanners.Add(url, banner);
        }
    }

    private async Task LoadFeaturedSteamMediaAsync((uint AppId, string Country, string Language) key, CancellationToken token)
    {
        try
        {
            var settings = await _viewModel.MediaPolicy.LoadAsync(token);
            token.ThrowIfCancellationRequested();
            if (!MediaPolicyService.Evaluate(settings, GameMediaKind.PromotionalScreenshot, MediaNetworkOperation.Streaming, MediaRequestTrigger.Selection).Allowed)
            {
                _featuredBanners.Clear();
                _featuredSteamMedia.Clear();
                return;
            }

            PreloadFeaturedBanners();
            var selected = GetFeaturedSteamMediaAsync(key);
            foreach (var adjacent in new[] { _viewModel.PreviousFeaturedOffer, _viewModel.NextFeaturedOffer })
                if (adjacent is { SteamMediaAppId: > 0 })
                    _ = GetFeaturedSteamMediaAsync((adjacent.SteamMediaAppId, adjacent.Offer.CountryCode, key.Language));

            var media = await selected.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (media is not null) FeaturedMedia.SetSteamMedia(media.Media);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is HttpRequestException or IOException or System.Data.Common.DbException)
        {
            System.Diagnostics.Debug.WriteLine(error);
        }
        finally
        {
            if (!token.IsCancellationRequested) FeaturedMedia.CompleteArtwork();
        }
    }

    private Task<FeaturedSteamMedia?> GetFeaturedSteamMediaAsync((uint AppId, string Country, string Language) key)
    {
        if (_featuredSteamMedia.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.LoadedAt < TimeSpan.FromMinutes(30))
            return Task.FromResult<FeaturedSteamMedia?>(cached);
        if (_featuredSteamRequests.TryGetValue(key, out var pending)) return pending;
        return _featuredSteamRequests[key] = FetchFeaturedSteamMediaAsync(key, _exitCancellation.Token);
    }

    private async Task<FeaturedSteamMedia?> FetchFeaturedSteamMediaAsync(
        (uint AppId, string Country, string Language) key, CancellationToken token)
    {
        // Register the shared task before the request can complete.
        await Task.Yield();
        try
        {
            token.ThrowIfCancellationRequested();
            var media = await _featuredSteamStore.GetFeaturedOfferMediaAsync(key.AppId, key.Country, token);
            token.ThrowIfCancellationRequested();
            if (media is null) return null;

            // Keep the bitmaps alive so the thumbnail controls reuse the same downloads.
            var thumbnails = FeaturedOfferMedia.ScreenshotUrls(media)
                .Select(url => OfferArtworkImage.PreloadRemoteImage(url, FeaturedScreenshotDecodeWidth))
                .OfType<BitmapImage>().ToArray();
            var prepared = new FeaturedSteamMedia(media, DateTimeOffset.UtcNow, thumbnails);
            if (_featuredSteamMedia.Count >= 24 && !_featuredSteamMedia.ContainsKey(key))
                _featuredSteamMedia.Remove(_featuredSteamMedia.Keys.First());
            return _featuredSteamMedia[key] = prepared;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or System.Text.Json.JsonException)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return null;
        }
        finally { _featuredSteamRequests.Remove(key); }
    }

    private sealed record FeaturedSteamMedia(SteamStoreSearchMatch Media, DateTimeOffset LoadedAt, IReadOnlyList<BitmapImage> Thumbnails);

    private void CancelFeaturedOfferMedia()
    {
        _featuredMediaCancellation?.Cancel();
        _featuredMediaCancellation?.Dispose();
        _featuredMediaCancellation = null;
    }

    private void FeaturedPrevious_Click(object sender, RoutedEventArgs e) => _viewModel.MoveFeaturedOffer(-1);

    private void FeaturedNext_Click(object sender, RoutedEventArgs e) => _viewModel.MoveFeaturedOffer(1);

    private void FeaturedScreenshot_Entered(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FeaturedOfferScreenshot screenshot })
            FeaturedMedia.Preview(screenshot);
    }

    private void FeaturedScreenshot_Left(object sender, RoutedEventArgs e)
    {
        if (sender is Button { IsMouseOver: false, IsKeyboardFocused: false })
            FeaturedMedia.Preview(null);
    }

    private void FeaturedScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FeaturedOfferScreenshot screenshot })
            FeaturedMedia.ToggleScreenshot(screenshot);
    }
}

public sealed class FeaturedOfferMedia : INotifyPropertyChanged
{
    private IReadOnlyList<string> _fallbackArtwork = [];
    private FeaturedOfferScreenshot? _previewed;
    private FeaturedOfferScreenshot? _selected;

    public IReadOnlyList<string> Artwork { get; private set; } = [];
    public bool HasResolvedArtwork { get; private set; } = true;
    public IReadOnlyList<FeaturedOfferScreenshot> Screenshots { get; private set; } = [];
    public bool HasScreenshots => Screenshots.Count > 0;
    public IReadOnlyList<string>? PreviewArtwork => (_previewed ?? _selected)?.Sources;
    public string? Reviews { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetOffer(OfferListing? offer)
    {
        _fallbackArtwork = offer?.FeaturedCapsuleSources ?? [];
        _selected = _previewed = null;
        HasResolvedArtwork = offer is not { SteamMediaAppId: > 0 };
        var artwork = HasResolvedArtwork ? _fallbackArtwork : _fallbackArtwork.Take(1).ToArray();
        if (!Artwork.SequenceEqual(artwork, StringComparer.Ordinal)) Artwork = artwork;
        Screenshots = [];
        Reviews = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    internal void SetSteamMedia(SteamStoreSearchMatch media)
    {
        _selected = _previewed = null;
        ResolveArtwork(media.StoreCapsuleUrls);
        Screenshots = ScreenshotUrls(media)
            .Select((url, index) => new FeaturedOfferScreenshot([url], LocalizationService.FormatKey("OfferFeaturedScreenshot", index + 1))).ToArray();
        Reviews = media.ReviewSummary is { } reviews
            ? LocalizationService.FormatKey("OfferFeaturedReviews", reviews.Label, reviews.Count.ToString("N0", CultureInfo.CurrentCulture))
            : null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    internal static IEnumerable<string> ScreenshotUrls(SteamStoreSearchMatch media) => (media.StoreScreenshotUrls ?? []).Take(4);

    internal void CompleteArtwork()
    {
        if (HasResolvedArtwork) return;
        ResolveArtwork(null);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private void ResolveArtwork(IReadOnlyList<string>? steamCapsules)
    {
        var artwork = _fallbackArtwork.Take(1).Concat(steamCapsules ?? []).Concat(_fallbackArtwork)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!Artwork.SequenceEqual(artwork, StringComparer.Ordinal)) Artwork = artwork;
        HasResolvedArtwork = true;
    }

    internal void Preview(FeaturedOfferScreenshot? screenshot)
    {
        if (ReferenceEquals(_previewed, screenshot) || screenshot is not null && !Screenshots.Contains(screenshot)) return;
        _previewed = screenshot;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewArtwork)));
    }

    internal void ToggleScreenshot(FeaturedOfferScreenshot screenshot)
    {
        if (!Screenshots.Contains(screenshot)) return;
        _selected = ReferenceEquals(_selected, screenshot) ? null : screenshot;
        _previewed = null;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewArtwork)));
    }
}

public sealed record FeaturedOfferScreenshot(IReadOnlyList<string> Sources, string Label);
