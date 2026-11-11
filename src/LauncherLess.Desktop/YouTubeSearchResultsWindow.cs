using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

internal sealed class YouTubeSearchResultsWindow : Window
{
    private readonly ListBox _results;
    public YouTubeTrailerCandidate? SelectedCandidate { get; private set; }

    public YouTubeSearchResultsWindow(Window owner, IReadOnlyList<YouTubeTrailerCandidate> candidates)
    {
        Owner = owner;
        Title = LocalizationService.TranslateKey("YouTubeSearchTitle");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        Width = Math.Min(640, SystemParameters.WorkArea.Width);
        Height = Math.Min(520, SystemParameters.WorkArea.Height);
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        var root = new DockPanel { Margin = new Thickness(24) };
        var header = DialogWindowAppearance.CreateHeader(Title, Close);
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        var logo = YouTubeBranding.CreateLogoButton();
        DockPanel.SetDock(logo, Dock.Top);
        root.Children.Add(logo);
        var description = new TextBlock { Text = LocalizationService.TranslateKey("YouTubeSearchReview"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(description, Dock.Top);
        root.Children.Add(description);
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new Button { Content = LocalizationService.TranslateKey("CommonCancel"), MinHeight = 38, MinWidth = 90, Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        cancel.Click += (_, _) => Close();
        var select = new Button { Content = LocalizationService.TranslateKey("YouTubeSearchSelect"), MinHeight = 38, MinWidth = 90, IsDefault = true };
        select.SetResourceReference(StyleProperty, "PrimaryButton");
        select.Click += (_, _) => Accept();
        footer.Children.Add(cancel); footer.Children.Add(select);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        _results = new ListBox();
        AutomationProperties.SetName(_results, LocalizationService.TranslateKey("YouTubeSearchTitle"));
        foreach (var candidate in candidates)
        {
            var text = new StackPanel { Margin = new Thickness(6) };
            text.Children.Add(new TextBlock { Text = candidate.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            var channel = new TextBlock { Text = candidate.Channel, TextWrapping = TextWrapping.Wrap };
            channel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            text.Children.Add(channel);
            _results.Items.Add(new ListBoxItem { Content = text, Tag = candidate });
        }
        _results.SelectionChanged += (_, _) => select.IsEnabled = _results.SelectedItem is not null;
        _results.MouseDoubleClick += (_, _) => Accept();
        select.IsEnabled = false;
        root.Children.Add(_results);
        Content = root;
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        var expiry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(30) };
        expiry.Tick += (_, _) => Close();
        Closed += (_, _) => { expiry.Stop(); _results.Items.Clear(); };
        expiry.Start();
        Loaded += (_, _) => _results.Focus();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
    }

    private void Accept()
    {
        if (_results.SelectedItem is not ListBoxItem { Tag: YouTubeTrailerCandidate candidate }) return;
        SelectedCandidate = candidate;
        DialogResult = true;
    }
}
