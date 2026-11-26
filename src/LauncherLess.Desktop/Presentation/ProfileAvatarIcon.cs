using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop.Infrastructure;

namespace LauncherLess.Desktop.Presentation;

internal static class ProfileAvatarIcon
{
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

    // a GIF avatar moves while it is on screen and the system allows animations
    private static void SetAnimated(Grid host, string path)
    {
        host.Children.Clear();
        var ellipse = new System.Windows.Shapes.Ellipse { Width = host.Width, Height = host.Height };
        AnimatedAvatar.Fill(ellipse, path, 96, () => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast);
        if (ellipse.Fill is null) { SetImage(host, null); return; }
        host.Children.Add(ellipse);
    }

    public static async Task RefreshAsync(Grid host, LibraryStore store)
    {
        ImageSource? source = null;
        try
        {
            var profile = await store.GetActiveLocalProfileAsync();
            if (profile.AvatarPath is not null && LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                var path = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile);
                if (AnimatedGifDecoder.IsGif(path))
                {
                    SetAnimated(host, path);
                    return;
                }
                using var input = File.OpenRead(path);
                var bitmap = new BitmapImage();
                bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 96; bitmap.StreamSource = input; bitmap.EndInit(); bitmap.Freeze();
                source = bitmap;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (NotSupportedException) { }
        catch (System.IO.FileFormatException) { }
        SetImage(host, source);
    }

    public static async Task RefreshHeroAsync(Grid host, LibraryStore store, double size = 86)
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

        host.Children.Clear();
        if (animatedPath is not null)
        {
            var ellipse = new System.Windows.Shapes.Ellipse { Width = size, Height = size };
            AnimatedAvatar.Fill(ellipse, animatedPath, (int)Math.Ceiling(size * 2), () => SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast);
            if (ellipse.Fill is not null)
            {
                host.Children.Add(ellipse);
                return;
            }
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
