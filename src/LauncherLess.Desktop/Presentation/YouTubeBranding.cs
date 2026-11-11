using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LauncherLess.Desktop.Presentation;

internal static class YouTubeBranding
{
    // Unmodified digital logo from https://brand.youtube/youtube-logo/.
    public static Button CreateLogoButton()
    {
        var image = new Image
        {
            Source = new BitmapImage(new Uri("pack://application:,,,/LauncherLess;component/Assets/Brand/youtube-logo-white.png")),
            Width = 120,
            Height = 42,
            Stretch = Stretch.Uniform
        };
        var surface = new Border { Background = Brushes.Black, Padding = new Thickness(8), Child = image };
        var button = new Button { Content = surface, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 10), HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(button, "YouTube");
        button.Click += (_, _) => OpenHome();
        return button;
    }

    public static void OpenHome()
    {
        try { Process.Start(new ProcessStartInfo("https://www.youtube.com/") { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }
}
