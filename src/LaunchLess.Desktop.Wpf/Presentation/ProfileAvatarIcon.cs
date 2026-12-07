using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Presentation;

internal static class ProfileAvatarIcon
{
    private sealed record AnimatedAvatarTag(string FullPath, long Stamp, double Size);

    private static long FileStamp(string fullPath)
    {
        try { return File.GetLastWriteTimeUtc(fullPath).Ticks ^ new FileInfo(fullPath).Length; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static bool HasMatchingAnimatedEllipse(Grid host, string fullPath, long stamp, double size, bool wantAnimation) =>
        host.Children.Count == 1
        && host.Children[0] is System.Windows.Shapes.Ellipse { Fill: ImageBrush brush, Tag: AnimatedAvatarTag existing } ellipse
        && (!wantAnimation || brush.HasAnimatedProperties || AnimatedAvatar.IsManaged(ellipse))
        && string.Equals(existing.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)
        && existing.Stamp == stamp
        && Math.Abs(existing.Size - size) < 0.01;

    public static void SetImage(Grid host, ImageSource? source)
    {
        host.Children.Clear();
        if (source is null)
        {
            var icon = ControllerIcons.Create("Perfil", host.Width);
            BindingOperations.SetBinding(icon, System.Windows.Shapes.Shape.StrokeProperty, new Binding("Foreground")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1)
            });
            host.Children.Add(icon);
            return;
        }
        host.Children.Add(new Image
        {
            Source = source, Stretch = Stretch.UniformToFill,
            Clip = new EllipseGeometry(new Rect(0, 0, host.Width, host.Height))
        });
    }

    // a GIF avatar moves while it is on screen and animations are allowed
    private static bool DefaultAvatarAnimationAllowed() =>
        !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast;

    private static void SetAnimated(Grid host, string path, Func<bool>? animationAllowed = null)
    {
        var fullPath = Path.GetFullPath(path);
        var stamp = FileStamp(fullPath);
        var allow = animationAllowed ?? DefaultAvatarAnimationAllowed;
        if (HasMatchingAnimatedEllipse(host, fullPath, stamp, host.Width, allow())) return;
        host.Children.Clear();
        var ellipse = new System.Windows.Shapes.Ellipse
        {
            Width = host.Width,
            Height = host.Height,
            SnapsToDevicePixels = false,
            CacheMode = null,
            Tag = new AnimatedAvatarTag(fullPath, stamp, host.Width)
        };
        AnimatedAvatar.Fill(ellipse, fullPath, 256, allow);
        if (ellipse.Fill is null) { SetImage(host, null); return; }
        host.Children.Add(ellipse);
    }

    public static async Task RefreshAsync(Grid host, LibraryStore store, Func<bool>? animationAllowed = null)
    {
        ImageSource? source = null;
        try
        {
            var profile = await store.GetActiveLocalProfileAsync();
            if (profile.AvatarPath is not null && LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile);
                if (File.Exists(path))
                {
                    if (AnimatedGifDecoder.IsGif(path))
                    {
                        SetAnimated(host, path, animationAllowed);
                        return;
                    }
                    using var input = File.OpenRead(path);
                    var bitmap = new BitmapImage();
                    bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                    bitmap.DecodePixelWidth = 96; bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                    source = bitmap;
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (NotSupportedException) { }
        catch (System.IO.FileFormatException) { }
        SetImage(host, source);
    }

    public static async Task RefreshHeroAsync(Grid host, LibraryStore store, double size = 86, Func<bool>? animationAllowed = null)
    {
        string displayName = "";
        ImageSource? source = null;
        string? animatedPath = null;
        try
        {
            var profile = await store.GetActiveLocalProfileAsync();
            displayName = profile.Name;
            if (profile.AvatarPath is not null && LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile);
                if (File.Exists(path))
                {
                    if (AnimatedGifDecoder.IsGif(path))
                    {
                        animatedPath = path;
                    }
                    else
                    {
                        using var input = File.OpenRead(path);
                        var bitmap = new BitmapImage();
                        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                        bitmap.DecodePixelWidth = (int)Math.Ceiling(size * 2.5);
                        bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                        source = bitmap;
                    }
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (NotSupportedException) { }
        catch (System.IO.FileFormatException) { }

        if (animatedPath is not null)
        {
            var fullPath = Path.GetFullPath(animatedPath);
            var stamp = FileStamp(fullPath);
            var allow = animationAllowed ?? DefaultAvatarAnimationAllowed;
            if (HasMatchingAnimatedEllipse(host, fullPath, stamp, size, allow())) return;
            host.Children.Clear();
            var ellipse = new System.Windows.Shapes.Ellipse
            {
                Width = size,
                Height = size,
                SnapsToDevicePixels = false,
                CacheMode = null,
                Tag = new AnimatedAvatarTag(fullPath, stamp, size)
            };
            AnimatedAvatar.Fill(ellipse, fullPath, 256, allow);
            if (ellipse.Fill is not null)
            {
                host.Children.Add(ellipse);
                return;
            }
        }
        else
        {
            host.Children.Clear();
        }
        if (source is not null)
        {
            host.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = size,
                Height = size,
                Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill }
            });
            return;
        }

        var badge = new System.Windows.Shapes.Ellipse { Width = size, Height = size };
        badge.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        var initials = new TextBlock
        {
            Text = GetInitials(displayName),
            FontSize = Math.Round(size * 0.38),
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        host.Children.Add(badge);
        host.Children.Add(initials);
    }

    public static string GetInitials(string? name)
    {
        var clean = (name ?? "").Trim();
        if (clean.Length == 0) return "?";
        var parts = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1
            ? clean[..1].ToUpperInvariant()
            : string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
    }
}
