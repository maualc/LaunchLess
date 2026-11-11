using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace LauncherLess.Desktop;

internal sealed class YouTubeTrailerUrlWindow : Window
{
    private readonly TextBox _urlInput;
    private readonly TextBlock _errorText;

    public string? VideoId { get; private set; }

    public YouTubeTrailerUrlWindow(Window owner, string? initialVideoId = null)
    {
        Title = LocalizationService.TranslateKey("YouTubeTrailerDialogTitle");
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        Width = Math.Min(520, SystemParameters.WorkArea.Width);
        SizeToContent = SizeToContent.Height;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var header = DialogWindowAppearance.CreateHeader(Title, Close);
        header.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is not Button) DragMove();
        };
        root.Children.Add(header);

        var description = new TextBlock
        {
            Text = LocalizationService.TranslateKey("YouTubeTrailerDialogDescription"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(description, 1);
        root.Children.Add(description);

        _urlInput = new TextBox
        {
            Text = initialVideoId is null ? string.Empty : YouTubeTrailerService.CreateWatchUri(initialVideoId).AbsoluteUri,
            MinHeight = 42,
            Padding = new Thickness(10, 7, 10, 7),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(_urlInput, LocalizationService.TranslateKey("YouTubeTrailerUrl"));
        AutomationProperties.SetHelpText(_urlInput, LocalizationService.TranslateKey("YouTubeTrailerDialogDescription"));
        Grid.SetRow(_urlInput, 2);
        root.Children.Add(_urlInput);

        var footer = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        _errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        _errorText.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        AutomationProperties.SetLiveSetting(_errorText, AutomationLiveSetting.Assertive);
        DockPanel.SetDock(_errorText, Dock.Left);
        footer.Children.Add(_errorText);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = CreateButton("CommonCancel", "SecondaryButton", Close);
        cancel.IsCancel = true;
        var save = CreateButton("CommonSave", "PrimaryButton", Save);
        save.IsDefault = true;
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        DockPanel.SetDock(buttons, Dock.Right);
        footer.Children.Add(buttons);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        DesktopAccessibilityService.ApplyToSecondaryWindow(this, owner);
        Loaded += (_, _) => { _urlInput.Focus(); _urlInput.SelectAll(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            else if (e.Key == Key.Enter) { e.Handled = true; Save(); }
        };
    }

    private Button CreateButton(string labelKey, string styleKey, Action action)
    {
        var button = new Button
        {
            Content = LocalizationService.TranslateKey(labelKey),
            MinWidth = 98,
            MinHeight = 38,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 0, 0)
        };
        button.SetResourceReference(StyleProperty, styleKey);
        button.Click += (_, _) => action();
        return button;
    }

    private void Save()
    {
        if (!YouTubeTrailerService.TryNormalizeVideoId(_urlInput.Text, out var videoId))
        {
            _errorText.Text = LocalizationService.TranslateKey("YouTubeTrailerInvalidUrl");
            _urlInput.Focus();
            _urlInput.SelectAll();
            return;
        }
        VideoId = videoId;
        DialogResult = true;
    }
}
