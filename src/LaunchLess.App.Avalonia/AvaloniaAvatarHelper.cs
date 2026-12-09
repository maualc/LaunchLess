using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Cross-platform Avalonia avatar loader, crop renderer (applying non-destructive <see cref="AvatarCropMetadata"/>
/// via <see cref="RelativeRect"/>), Steam avatar frame overlay helper, and built-in avatar asset loader.
/// </summary>
internal static class AvaloniaAvatarHelper
{
    public static readonly IReadOnlyList<string> BuiltInAvatarStyles = ["lorelei", "notionists", "pixel-art"];

    public static Uri BuiltInAvatarUri(string seed) =>
        BuiltInAvatarUri(ConsoleBackgroundCatalogCore.BuiltInAvatarStyle, seed);

    public static Uri BuiltInAvatarUri(string style, string seed) =>
        new($"avares://LaunchLess.App.Avalonia/Assets/Avatars/{style}-{seed}.png");

    public static byte[]? LoadBuiltInAvatarBytes(string seed) =>
        LoadBuiltInAvatarBytes(ConsoleBackgroundCatalogCore.BuiltInAvatarStyle, seed);

    public static byte[]? LoadBuiltInAvatarBytes(string style, string seed)
    {
        try
        {
            using var stream = AssetLoader.Open(BuiltInAvatarUri(style, seed));
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    public static Bitmap? LoadBuiltInAvatarBitmap(string seed, int decodeWidth = 128) =>
        LoadBuiltInAvatarBitmap(ConsoleBackgroundCatalogCore.BuiltInAvatarStyle, seed, decodeWidth);

    public static Bitmap? LoadBuiltInAvatarBitmap(string style, string seed, int decodeWidth = 128)
    {
        try
        {
            using var stream = AssetLoader.Open(BuiltInAvatarUri(style, seed));
            return Bitmap.DecodeToWidth(stream, decodeWidth);
        }
        catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    public static Bitmap? LoadFileBitmap(string? path, int decodeWidth = 256)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return decodeWidth > 0 ? Bitmap.DecodeToWidth(stream, decodeWidth) : new Bitmap(stream);
        }
        catch
        {
            // Fallback via SkiaSharp (handles WebP/APNG/GIF first frames when Avalonia's direct decoder fails).
            try
            {
                using var sk = SkiaSharp.SKBitmap.Decode(path);
                if (sk is null || sk.Width <= 0 || sk.Height <= 0) return null;
                SkiaSharp.SKBitmap? resized = null;
                try
                {
                    var source = sk;
                    if (decodeWidth > 0 && sk.Width > decodeWidth)
                    {
                        var h = Math.Max(1, (int)Math.Round((double)sk.Height * decodeWidth / sk.Width));
                        resized = sk.Resize(new SkiaSharp.SKImageInfo(decodeWidth, h), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear));
                        if (resized is not null) source = resized;
                    }
                    using var img = SkiaSharp.SKImage.FromBitmap(source);
                    using var data = img?.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
                    if (data is null) return null;
                    using var ms = new MemoryStream(data.ToArray(), writable: false);
                    return new Bitmap(ms);
                }
                finally { resized?.Dispose(); }
            }
            catch
            {
                return null;
            }
        }
    }

    public static ImageBrush CreateCroppedBrush(Bitmap bitmap, AvatarCropMetadata? crop = null)
    {
        var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
        if (crop is not null && !crop.IsIdentity)
        {
            var (x, y, w, h) = crop.ToClampedBounds();
            brush.SourceRect = new RelativeRect(x, y, w, h, RelativeUnit.Relative);
        }
        return brush;
    }

    /// <summary>Creates a circular profile avatar control with optional animated GIF playback, Steam frame overlay, and initials fallback.</summary>
    public static Control BuildAvatarControl(
        string? appDataRoot,
        LocalProfileInfo? profile,
        string? frameFullPath,
        double size,
        ResolvedAppearancePalette palette,
        Bitmap? overrideBitmap = null,
        AvatarCropMetadata? overrideCrop = null,
        string? overrideGifPath = null)
    {
        var host = new Grid { Width = size, Height = size };

        Bitmap? bitmap = overrideBitmap;
        AvatarCropMetadata? crop = overrideCrop;
        string? resolvedGifPath = overrideGifPath;
        if (bitmap is null && resolvedGifPath is null && !string.IsNullOrWhiteSpace(appDataRoot) && profile is not null
            && LocalProfileAvatarStorage.ResolveRelativePath(profile) is { } relPath)
        {
            try
            {
                var fullPath = LocalProfileAvatarStorage.GetFullPath(appDataRoot, profile);
                crop ??= AvatarCropMetadata.LoadSidecar(fullPath);
                if (relPath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) && File.Exists(fullPath))
                    resolvedGifPath = fullPath;
                else
                    bitmap = LoadFileBitmap(fullPath, (int)Math.Ceiling(size * 2));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        }

        var avatarEllipse = new Ellipse { Width = size, Height = size };
        var animatedAttached = !string.IsNullOrWhiteSpace(resolvedGifPath)
            && AvaloniaAnimatedGif.Attach(avatarEllipse, resolvedGifPath, (int)Math.Ceiling(size * 2), crop);
        if (animatedAttached)
        {
            host.Children.Add(avatarEllipse);
        }
        else
        {
            bitmap ??= !string.IsNullOrWhiteSpace(resolvedGifPath)
                ? LoadFileBitmap(resolvedGifPath, (int)Math.Ceiling(size * 2))
                : null;
            if (bitmap is not null)
            {
                avatarEllipse.Fill = CreateCroppedBrush(bitmap, crop);
                host.Children.Add(avatarEllipse);
            }
            else
            {
                var initials = ProfileInitials(profile?.Name ?? "?");
                host.Children.Add(new Border
                {
                    Width = size,
                    Height = size,
                    CornerRadius = new CornerRadius(size / 2.0),
                    Background = AvaloniaAppearanceService.Brush(palette, "RaisedBrush", "#282828"),
                    BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush", "#454545"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = initials,
                        FontSize = Math.Max(11, size * 0.38),
                        FontWeight = FontWeight.SemiBold,
                        Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush", "#F2F4F7"),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(frameFullPath) && LoadFileBitmap(frameFullPath, (int)Math.Ceiling(size * 2.4)) is { } frameBmp)
        {
            var frameSize = size * 1.24;
            host.Children.Add(new Image
            {
                Source = frameBmp,
                Width = frameSize,
                Height = frameSize,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            });
        }

        return host;
    }

    public static string ProfileInitials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return "?";
        if (parts.Length == 1) return parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
    }
}
