using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace LauncherLess.Desktop;

internal sealed class YouTubePrivacyWindow : Window
{
    public YouTubePrivacyWindow(Window owner)
    {
        Owner = owner;
        Title = LocalizationService.TranslateKey("YouTubePrivacyTitle");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        Width = Math.Min(640, SystemParameters.WorkArea.Width);
        Height = Math.Min(540, SystemParameters.WorkArea.Height);
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new DockPanel { Margin = new Thickness(24) };
        var header = DialogWindowAppearance.CreateHeader(Title, Close);
        DockPanel.SetDock(header, Dock.Top); root.Children.Add(header);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = LocalizationService.TranslateKey("CommonCancel"), MinWidth = 90, MinHeight = 38, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton"); cancel.Click += (_, _) => Close();
        var agree = new Button { Content = LocalizationService.TranslateKey("YouTubeConsentAgree"), MinWidth = 120, MinHeight = 38 };
        agree.SetResourceReference(StyleProperty, "PrimaryButton"); agree.Click += (_, _) => DialogResult = true;
        footer.Children.Add(cancel); footer.Children.Add(agree);
        DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("YouTubePrivacyText"), TextWrapping = TextWrapping.Wrap, FontSize = 15 });
        content.Children.Add(Link("YouTubeTermsLink", "https://www.youtube.com/t/terms"));
        content.Children.Add(Link("YouTubeGooglePrivacyLink", "https://policies.google.com/privacy"));
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = root;
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += (_, _) => cancel.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }

    private static TextBlock Link(string label, string url)
    {
        var link = new Hyperlink(new Run(LocalizationService.TranslateKey(label))) { NavigateUri = new Uri(url) };
        link.RequestNavigate += (_, e) =>
        {
            try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            e.Handled = true;
        };
        var text = new TextBlock { Margin = new Thickness(0, 12, 0, 0), TextWrapping = TextWrapping.Wrap };
        text.Inlines.Add(link);
        return text;
    }
}
