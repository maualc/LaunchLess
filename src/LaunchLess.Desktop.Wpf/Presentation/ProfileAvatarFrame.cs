using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Overlays a Steam avatar frame (class 14 PNG/APNG first frame) cleanly around a profile avatar visual
/// in both Console and Desktop surfaces.
/// </summary>
internal static class ProfileAvatarFrame
{
    private const double FrameScale = 1.22;

    public static UIElement Wrap(UIElement avatar, double avatarSize, string? frameFilePath)
    {
        if (string.IsNullOrWhiteSpace(frameFilePath) || !File.Exists(frameFilePath))
            return avatar;

        var frameBitmap = DecodeFrame(frameFilePath, (int)Math.Ceiling(avatarSize * FrameScale * 1.5));
        if (frameBitmap is null) return avatar;

        var frameSize = avatarSize * FrameScale;
        var host = new Grid
        {
            Width = avatarSize,
            Height = avatarSize,
            ClipToBounds = false
        };
        host.Children.Add(avatar);
        var overlay = new Image
        {
            Source = frameBitmap,
            Width = frameSize,
            Height = frameSize,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness((avatarSize - frameSize) / 2)
        };
        RenderOptions.SetBitmapScalingMode(overlay, BitmapScalingMode.HighQuality);
        host.Children.Add(overlay);
        return host;
    }

    /// <summary>Loads the first frame of a PNG/APNG avatar frame image safely into a frozen bitmap.</summary>
    public static BitmapSource? DecodeFrame(string path, int maxDecodeWidth = 256)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is <= 0 or > 4L * 1024 * 1024) return null;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = Math.Clamp(maxDecodeWidth, 64, 512);
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or InvalidOperationException)
        {
            return null;
        }
    }
}
