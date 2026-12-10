using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal enum ImageBrowserMode { PickImage, PickFolder }

/// <summary>
/// Console-friendly, theme-aware image and folder browser built in Avalonia so Linux Console mode
/// never needs an external desktop file picker.
/// </summary>
internal sealed class AvaloniaImageBrowserWindow : Window
{
    private sealed record BrowserEntry(string Name, string FullPath, bool IsDirectory)
    {
        public string Display => IsDirectory ? $"📁  {Name}" : $"🖼  {Name}";
    }

    private static readonly HashSet<string> AvatarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"
    };

    private readonly ImageBrowserMode _mode;
    private readonly bool _allowGif;
    private readonly string _managedBackgroundsDir;
    private readonly ListBox _list;
    private readonly TextBlock _pathText;
    private readonly TextBlock _statusText;
    private readonly Image _preview;
    private readonly Button _confirmButton;
    private string _currentDir;
    private Bitmap? _previewBitmap;

    public string CurrentDirectory => _currentDir;

    public AvaloniaImageBrowserWindow(
        ImageBrowserMode mode,
        string appDataRoot,
        string? initialDirectory = null,
        bool allowGif = false,
        ResolvedAppearancePalette? palette = null)
    {
        _mode = mode;
        _allowGif = allowGif;
        _managedBackgroundsDir = PersonalBackgroundScannerCore.DefaultFolder(appDataRoot);

        var active = palette ?? AvaloniaAppearanceService.Current;
        Title = mode == ImageBrowserMode.PickFolder
            ? LocalizationService.TranslateKey("ConsolePersonalBackgroundsChangeFolder")
            : LocalizationService.TranslateKey("ConsoleImageBrowserTitle");
        Width = 780;
        Height = 540;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, active);

        _currentDir = ResolveInitialDirectory(initialDirectory, _managedBackgroundsDir);

        var root = new Grid
        {
            Margin = new Thickness(20),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 12
        };

        var header = new TextBlock
        {
            Text = Title,
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(active, "TextBrush")
        };
        root.Children.Add(header);

        var shortcuts = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        shortcuts.Children.Add(ShortcutButton(LocalizationService.TranslateKey("ConsoleImageBrowserUp"), NavigateUp));
        shortcuts.Children.Add(ShortcutButton(LocalizationService.TranslateKey("ConsoleImageBrowserPictures"), () => NavigateTo(PicturesDirectory())));
        shortcuts.Children.Add(ShortcutButton(LocalizationService.TranslateKey("ConsoleBackgroundCategoryPersonal"), () =>
        {
            Directory.CreateDirectory(_managedBackgroundsDir);
            NavigateTo(_managedBackgroundsDir);
        }));
        shortcuts.Children.Add(ShortcutButton(LocalizationService.TranslateKey("ConsoleImageBrowserHome"), () =>
            NavigateTo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))));

        _pathText = new TextBlock
        {
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = AvaloniaAppearanceService.Brush(active, "MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var navStack = new StackPanel { Spacing = 6 };
        navStack.Children.Add(shortcuts);
        navStack.Children.Add(_pathText);
        Grid.SetRow(navStack, 1);
        root.Children.Add(navStack);

        var content = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("58*,42*"),
            ColumnSpacing = 14
        };
        _list = new ListBox
        {
            Background = AvaloniaAppearanceService.Brush(active, "SurfaceBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(active, "LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        _list.SelectionChanged += (_, _) => UpdatePreview();
        _list.DoubleTapped += (_, _) => ActivateSelected();
        content.Children.Add(_list);

        var previewCard = new Border
        {
            Background = AvaloniaAppearanceService.Brush(active, "SurfaceBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(active, "LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12)
        };
        _preview = new Image { Stretch = Stretch.Uniform };
        previewCard.Child = _preview;
        Grid.SetColumn(previewCard, 1);
        content.Children.Add(previewCard);
        Grid.SetRow(content, 2);
        root.Children.Add(content);

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            ColumnSpacing = 8
        };
        _statusText = new TextBlock
        {
            Foreground = AvaloniaAppearanceService.Brush(active, "MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        footer.Children.Add(_statusText);

        var cancel = new Button { Content = LocalizationService.TranslateKey("ProfileEditorCancel"), IsCancel = true };
        cancel.Click += (_, _) => Close(null);
        Grid.SetColumn(cancel, 1);
        footer.Children.Add(cancel);

        _confirmButton = new Button
        {
            Content = mode == ImageBrowserMode.PickFolder
                ? LocalizationService.TranslateKey("ConsoleImageBrowserSelectFolder")
                : LocalizationService.TranslateKey("ConsoleImageBrowserSelectImage"),
            Classes = { "accent" }
        };
        _confirmButton.Click += (_, _) => ConfirmSelection();
        Grid.SetColumn(_confirmButton, 2);
        footer.Children.Add(_confirmButton);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;
        NavigateTo(_currentDir);
        Opened += (_, _) => _list.Focus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Back)
        {
            NavigateUp();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Enter && _list.IsKeyboardFocusWithin)
        {
            ActivateSelected();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Back:
                Close(null);
                break;
            case GamepadNavigationAction.Up:
                if (_list.ItemCount > 0)
                    _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1);
                break;
            case GamepadNavigationAction.Down:
                if (_list.ItemCount > 0)
                    _list.SelectedIndex = Math.Min(_list.ItemCount - 1, _list.SelectedIndex + 1);
                break;
            case GamepadNavigationAction.Left:
                NavigateUp();
                break;
            case GamepadNavigationAction.Play:
                ActivateSelected();
                break;
            case GamepadNavigationAction.QuickMenu:
                if (_mode == ImageBrowserMode.PickFolder) Close(_currentDir);
                break;
        }
    }

    private Button ShortcutButton(string label, Action action)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => action();
        return button;
    }

    private void NavigateUp()
    {
        var parent = Directory.GetParent(_currentDir);
        if (parent is not null && parent.Exists)
            NavigateTo(parent.FullName);
    }

    internal void NavigateTo(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;
        _currentDir = Path.GetFullPath(directory);
        _pathText.Text = _currentDir;

        var items = new List<BrowserEntry>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_currentDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith('.')) continue;
                items.Add(new BrowserEntry(name, dir, true));
            }
            if (_mode == ImageBrowserMode.PickImage)
            {
                foreach (var file in Directory.EnumerateFiles(_currentDir).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsAllowedImage(file)) continue;
                    items.Add(new BrowserEntry(Path.GetFileName(file), file, false));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _statusText.Text = error.Message;
        }

        _list.ItemsSource = items.Select(i => new ListBoxItem { Content = i.Display, Tag = i }).ToList();
        if (_list.ItemCount > 0) _list.SelectedIndex = 0;
        _statusText.Text = items.Count == 0
            ? LocalizationService.TranslateKey("ConsoleImageBrowserEmpty")
            : $"{items.Count}";
        UpdatePreview();
    }

    private bool IsAllowedImage(string path)
    {
        var ext = Path.GetExtension(path);
        return _allowGif
            ? AvatarExtensions.Contains(ext)
            : PersonalBackgroundScannerCore.IsSupportedImageFile(path);
    }

    private BrowserEntry? SelectedEntry => (_list.SelectedItem as ListBoxItem)?.Tag as BrowserEntry;

    private void UpdatePreview()
    {
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        _preview.Source = null;

        if (SelectedEntry is { IsDirectory: false } file)
        {
            _previewBitmap = AvaloniaAvatarHelper.LoadFileBitmap(file.FullPath, 420);
            _preview.Source = _previewBitmap;
            _confirmButton.IsEnabled = true;
        }
        else
        {
            _confirmButton.IsEnabled = _mode == ImageBrowserMode.PickFolder || SelectedEntry is { IsDirectory: true };
        }
    }

    private void ActivateSelected()
    {
        if (SelectedEntry is { IsDirectory: true } dir)
        {
            NavigateTo(dir.FullPath);
            return;
        }
        ConfirmSelection();
    }

    private void ConfirmSelection()
    {
        if (_mode == ImageBrowserMode.PickFolder)
        {
            Close(_currentDir);
            return;
        }
        if (SelectedEntry is { IsDirectory: false } file)
            Close(file.FullPath);
    }

    private static string ResolveInitialDirectory(string? initial, string managedBackgrounds)
    {
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial)) return Path.GetFullPath(initial);
        if (Directory.Exists(managedBackgrounds)) return managedBackgrounds;
        var pictures = PicturesDirectory();
        if (Directory.Exists(pictures)) return pictures;
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private static string PicturesDirectory()
    {
        var pics = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (!string.IsNullOrWhiteSpace(pics) && Directory.Exists(pics)) return pics;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var spanish = Path.Combine(home, "Imágenes");
        if (Directory.Exists(spanish)) return spanish;
        var english = Path.Combine(home, "Pictures");
        if (Directory.Exists(english)) return english;
        return home;
    }
}
