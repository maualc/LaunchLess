using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private readonly ScrollViewer _homeScreenshots = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        Margin = new Thickness(22, 4, 0, 0),
        Visibility = Visibility.Collapsed
    };
    private CancellationTokenSource? _homeScreenshotsCancellation;

    private void CancelHomeScreenshots()
    {
        var previous = _homeScreenshotsCancellation;
        _homeScreenshotsCancellation = null;
        previous?.Cancel();
        _homeScreenshots.Content = null;
        _homeScreenshots.Visibility = Visibility.Collapsed;
    }

    private void ScheduleHomeScreenshots(Game game)
    {
        CancelHomeScreenshots();
        if (_mediaGalleryService is null || !game.Copies.Any(copy => copy.Store == "Steam" && !copy.IsRetired)) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCancellation.Token);
        _homeScreenshotsCancellation = cancellation;
        _ = LoadHomeScreenshotsAsync(game, cancellation);
    }

    private async Task LoadHomeScreenshotsAsync(Game game, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        bool Current() => !token.IsCancellationRequested && !_closed && _screen == "Inicio"
            && _detail is null && _previewGame?.Id == game.Id && ReferenceEquals(_homeScreenshotsCancellation, cancellation);
        try
        {
            await Task.Delay(450, token);
            var service = _mediaGalleryService!;
            var result = await service.GetCachedAsync(game.Id, token);
            if (!Current()) return;
            await RenderHomeScreenshotsAsync(result, service, Current, token);

            var settings = await _vm.MediaPolicy.LoadAsync(token);
            if (!Current()) return;
            if (settings.Images.NetworkMode == MediaNetworkMode.OnSelection && settings.Images.AllowPersistentDownloads)
            {
                var copy = game.Copies.First(item => item.Store == "Steam" && !item.IsRetired);
                result = await service.LoadAsync(game, copy, MediaRequestTrigger.Selection, token);
                if (Current()) await RenderHomeScreenshotsAsync(result, service, Current, token);
            }
            else if (_homeScreenshots.Visibility != Visibility.Visible)
            {
                _homeScreenshots.Content = new TextBlock { Text = LocalizationService.Translate("MediaGalleryNetworkRestricted"),
                    TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, Opacity = .75, MaxWidth = 600 };
                _homeScreenshots.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (MediaPolicyDeniedException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally
        {
            if (ReferenceEquals(_homeScreenshotsCancellation, cancellation)) _homeScreenshotsCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task RenderHomeScreenshotsAsync(MediaGalleryLoadResult result, MediaGalleryService service,
        Func<bool> current, CancellationToken token)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var entry in result.Entries.Where(item => item.Asset.Kind == GameMediaKind.PromotionalScreenshot
                     && item.Link.Provider == "Steam" && item.Asset.Availability == MediaAvailability.LocalReady))
        {
            try
            {
                var thumbnail = await service.GetThumbnailPathAsync(entry.Asset, 600, token);
                if (!current()) return;
                if (ResolveArtwork(thumbnail, 600) is not { } image) continue;
                row.Children.Add(new Border { Width = 350, Height = 197, Margin = new Thickness(0, 0, 16, 0),
                    CornerRadius = new CornerRadius(4), ClipToBounds = true,
                    Child = new Image { Source = image, Stretch = Stretch.UniformToFill } });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
        }
        if (!current()) return;
        _homeScreenshots.Content = row;
        _homeScreenshots.Visibility = row.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
