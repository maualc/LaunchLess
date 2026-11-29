using LaunchLess.Desktop.Presentation;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static partial class Program
{
    private static void RunOfferArtworkChecks()
    {
        var root = Path.Combine(Path.GetTempPath(), "LaunchLess-artwork-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var fifth = CreateArtwork("fifth.png", 160, 90, Colors.Red);
            var sixth = CreateArtwork("sixth.png", 160, 90, Colors.Blue);
            var portrait = CreateArtwork("portrait.png", 90, 160, Colors.Green);
            var missing = Path.Combine(root, "missing.png");
            var converter = new FileImageConverter();
            var image = new OfferArtworkImage
            {
                SourceConverter = converter,
                ExpectedOrientation = OfferArtworkOrientation.Landscape,
                AllowUpscaling = true
            };
            var loadCount = 0;
            image.ImageLoaded += (_, _) => loadCount++;
            image.Sources = new[] { fifth };
            Check(image.Source is BitmapImage { IsFrozen: true } && image.HasLoadedImage,
                "Local frozen artwork loads without subscribing to mutable download events");
            var fifthBitmap = image.Source;
            image.Sources = new[] { fifth, sixth };
            Check(ReferenceEquals(image.Source, fifthBitmap) && loadCount == 1 && !image.AreSourcesExhausted,
                "Adding a fallback keeps the loaded landscape banner in place");
            image.Sources = new[] { missing };
            Check(image.Source is null && !image.HasLoadedImage && image.AreSourcesExhausted,
                "Missing sixth artwork clears the fifth image and marks the sources exhausted");
            image.Sources = new[] { missing, portrait, sixth };
            Check(image.Source is BitmapImage && !ReferenceEquals(image.Source, fifthBitmap) && image.HasLoadedImage && !image.AreSourcesExhausted,
                "Missing and portrait candidates are skipped before loading sixth landscape artwork");
            var sixthBitmap = image.Source;
            for (var index = 0; index < 10; index++)
            {
                image.Sources = new[] { fifth };
                image.Sources = new[] { sixth };
                Check(ReferenceEquals(image.Source, sixthBitmap) && image.HasLoadedImage,
                    "Repeated selection safely reuses frozen cached images");
            }
            image.Sources = Array.Empty<string>();
            Check(image.Source is null && !image.HasLoadedImage, "Empty candidates never retain previous artwork");
            image.ExpectedOrientation = OfferArtworkOrientation.PortraitOrSquare;
            image.Sources = new[] { sixth, portrait };
            Check(image.Source is BitmapImage bitmap && bitmap.PixelHeight > bitmap.PixelWidth && image.HasLoadedImage,
                "Cover slot skips landscape images and accepts portrait artwork");

            var panorama = CreateArtwork("library-hero.png", 1920, 620, Colors.Orange);
            var thumbnail = CreateArtwork("store-header.png", 460, 215, Colors.Purple);
            var backdrop = new OfferArtworkImage
            {
                SourceConverter = converter, ExpectedOrientation = OfferArtworkOrientation.Landscape,
                DecodePixelWidth = 1600, AllowUpscaling = true,
                MinimumSourcePixelWidth = 960, MinimumSourcePixelHeight = 300,
                Width = 1450, Height = 800, Stretch = Stretch.UniformToFill
            };
            backdrop.Measure(new System.Windows.Size(1450, 800));
            backdrop.Arrange(new System.Windows.Rect(0, 0, 1450, 800));
            backdrop.Sources = new[] { thumbnail, panorama };
            Check(backdrop.HasLoadedImage && backdrop.Source is BitmapSource loaded && loaded.PixelWidth >= 960,
                "A library hero remains valid when cropped to a tall background; a store thumbnail is skipped");
            backdrop.Sources = new[] { thumbnail };
            Check(!backdrop.HasLoadedImage && backdrop.Source is null,
                "A low-resolution header cannot be enlarged into a background or retain the previous panorama");

            // Adjacent page artwork preloader: preloads through the shared converter, resolves fallbacks, and bounds its window.
            var preloader = new OfferPageArtworkPreloader(converter);
            var page1Art = new[] { fifth };
            var page2Art = new[] { missing, sixth };
            var page3Art = new[] { panorama };

            preloader.UpdateTargets(
            [
                new OfferArtworkPreloadTarget(page1Art, 640),
                new OfferArtworkPreloadTarget(page2Art, 640)
            ]);
            Check(preloader.ActiveEntryCount == 2
                && preloader.HasLoadedTarget(page1Art, 640)
                && preloader.HasLoadedTarget(page2Art, 640),
                "Preloader loads current and next page artwork and skips missing primary sources to preload working fallbacks");

            var pinnedPage2 = preloader.GetPinnedBitmap(page2Art, 640);
            var cardImage = new OfferArtworkImage
            {
                SourceConverter = converter,
                DecodePixelWidth = 640,
                AllowUpscaling = true
            };
            cardImage.Sources = page2Art;
            Check(pinnedPage2 is not null && ReferenceEquals(cardImage.Source, pinnedPage2) && cardImage.HasLoadedImage,
                "Switching to the preloaded next page reuses the exact cached BitmapImage synchronously");

            // Moving forward to page 2 keeps page 1 (previous) and page 2 (current) and preloads page 3 (next).
            preloader.UpdateTargets(
            [
                new OfferArtworkPreloadTarget(page2Art, 640),
                new OfferArtworkPreloadTarget(page3Art, 640),
                new OfferArtworkPreloadTarget(page1Art, 640)
            ]);
            Check(preloader.ActiveEntryCount == 3
                && preloader.HasLoadedTarget(page1Art, 640)
                && preloader.HasLoadedTarget(page2Art, 640)
                && preloader.HasLoadedTarget(page3Art, 640),
                "Moving to a middle page keeps previous and current pages pinned and preloads the next page");

            // Moving to page 3 drops page 1 outside the previous/current/next window.
            preloader.UpdateTargets(
            [
                new OfferArtworkPreloadTarget(page3Art, 640),
                new OfferArtworkPreloadTarget(page2Art, 640)
            ]);
            Check(preloader.ActiveEntryCount == 2
                && !preloader.HasLoadedTarget(page1Art, 640)
                && preloader.HasLoadedTarget(page2Art, 640)
                && preloader.HasLoadedTarget(page3Art, 640),
                "Pages outside the previous/current/next window are released cleanly");

            preloader.Clear();
            Check(preloader.ActiveEntryCount == 0, "Clearing the preloader releases all pinned artwork entries");

            const string remoteScreenshotUrl = "https://example.invalid/offers/screenshot-4k.jpg";
            var remoteThumb = converter.Convert(remoteScreenshotUrl, typeof(ImageSource), 312, System.Globalization.CultureInfo.InvariantCulture) as BitmapImage;
            var remoteThumbAgain = converter.Convert(remoteScreenshotUrl, typeof(ImageSource), 312, System.Globalization.CultureInfo.InvariantCulture) as BitmapImage;
            var remotePreview = converter.Convert(remoteScreenshotUrl, typeof(ImageSource), 1600, System.Globalization.CultureInfo.InvariantCulture) as BitmapImage;
            Check(remoteThumb is not null && remotePreview is not null
                && ReferenceEquals(remoteThumb, remoteThumbAgain)
                && !ReferenceEquals(remoteThumb, remotePreview)
                && remoteThumb.CreateOptions.HasFlag(BitmapCreateOptions.IgnoreImageCache)
                && remotePreview.CreateOptions.HasFlag(BitmapCreateOptions.IgnoreImageCache),
                "Remote artwork bypasses WPF's URI-only decoder cache across decode widths while reusing per-width bitmaps");

            var wideCrop = OfferArtworkImage.ComputeUniformToFillRect(new System.Windows.Size(356, 200), new System.Windows.Size(460, 215));
            Check(Math.Abs(wideCrop.Height - 200) < 0.01 && wideCrop.Width > 356
                && Math.Abs(wideCrop.X - (356 - wideCrop.Width) / 2d) < 0.01 && Math.Abs(wideCrop.Y) < 0.01,
                "UniformToFill centers wider offer banners horizontally instead of cropping only the right edge");

            var tallCrop = OfferArtworkImage.ComputeUniformToFillRect(new System.Windows.Size(356, 200), new System.Windows.Size(600, 400));
            Check(Math.Abs(tallCrop.Width - 356) < 0.01 && tallCrop.Height > 200
                && Math.Abs(tallCrop.X) < 0.01 && Math.Abs(tallCrop.Y - (200 - tallCrop.Height) / 2d) < 0.01,
                "UniformToFill centers taller offer banners vertically instead of cropping only the bottom edge");

            var centeredImage = new OfferArtworkImage
            {
                SourceConverter = converter,
                DecodePixelWidth = 640,
                Stretch = Stretch.UniformToFill,
                AllowUpscaling = true,
                Sources = [CreateArtwork("wide-card.png", 460, 215, Colors.SteelBlue)]
            };
            centeredImage.Measure(new System.Windows.Size(356, 200));
            centeredImage.Arrange(new System.Windows.Rect(0, 0, 356, 200));
            Check(Math.Abs(centeredImage.RenderSize.Width - 356) < 0.01 && Math.Abs(centeredImage.RenderSize.Height - 200) < 0.01,
                "UniformToFill OfferArtworkImage arranges to the exact card viewport without overflowing");

            var localMultiA = converter.Convert(panorama, typeof(ImageSource), 320, System.Globalization.CultureInfo.InvariantCulture) as BitmapImage;
            var localMultiB = converter.Convert(panorama, typeof(ImageSource), 1600, System.Globalization.CultureInfo.InvariantCulture) as BitmapImage;
            Check(localMultiA is not null && localMultiB is not null
                && !ReferenceEquals(localMultiA, localMultiB)
                && localMultiA.CreateOptions.HasFlag(BitmapCreateOptions.IgnoreImageCache)
                && localMultiB.CreateOptions.HasFlag(BitmapCreateOptions.IgnoreImageCache),
                "Local artwork bypasses WPF's URI-only decoder cache across decode widths");

            var croppedBackdrop = new CenteredCropImage
            {
                Source = localMultiB,
                Stretch = Stretch.UniformToFill
            };
            croppedBackdrop.Measure(new System.Windows.Size(1536, 864));
            croppedBackdrop.Arrange(new System.Windows.Rect(0, 0, 1536, 864));
            Check(Math.Abs(croppedBackdrop.RenderSize.Width - 1536) < 0.01 && Math.Abs(croppedBackdrop.RenderSize.Height - 864) < 0.01,
                "CenteredCropImage bounds oversized UniformToFill Console backgrounds to the exact viewport");

            string CreateArtwork(string name, int width, int height, Color color)
            {
                var pixels = new byte[width * height * 4];
                for (var offset = 0; offset < pixels.Length; offset += 4)
                {
                    pixels[offset] = color.B; pixels[offset + 1] = color.G;
                    pixels[offset + 2] = color.R; pixels[offset + 3] = 255;
                }
                var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var path = Path.Combine(root, name);
                using var stream = File.Create(path);
                encoder.Save(stream);
                return path;
            }
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }
}
