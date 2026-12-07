using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private static readonly HashSet<string> ConsoleAvatarExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".gif"
    };

    private static readonly HashSet<string> ConsoleBackgroundExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp"
    };

    /// <summary>
    /// Console-native image and folder browser (Pictures, Desktop, Downloads, personal backgrounds, and drives)
    /// that replaces Windows' <c>OpenFileDialog</c> inside Console so controller navigation stays seamless.
    /// </summary>
    private void ShowConsoleImageBrowserModal(
        string title,
        bool includeGif,
        bool selectFolder,
        Action<string> onSelected,
        string? initialDirectory = null)
    {
        var allowedExtensions = includeGif ? ConsoleAvatarExtensions : ConsoleBackgroundExtensions;
        var personalRoot = PersonalBackgroundCatalogService.DefaultFolder(_store.AppDataRoot);
        try { Directory.CreateDirectory(personalRoot); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        var quickRoots = BuildImageBrowserRoots(personalRoot);
        var currentDirectory = !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
            ? Path.GetFullPath(initialDirectory)
            : quickRoots.FirstOrDefault(root => Directory.Exists(root.Path)).Path
              ?? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(currentDirectory) || !Directory.Exists(currentDirectory))
            currentDirectory = personalRoot;

        var loadGeneration = 0;
        var panel = new Grid
        {
            Tag = "console-image-browser",
            Width = Math.Clamp(Width * 0.84, 760, 1420),
            Height = Math.Clamp(Height * 0.82, 520, 860)
        };
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var heading = QuickMenuText(title, 28);
        heading.FontWeight = FontWeights.SemiBold;
        heading.Margin = new Thickness(0, 0, 0, 10);
        Grid.SetColumnSpan(heading, 2);
        panel.Children.Add(heading);

        var pathRow = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var pathText = QuickMenuText(currentDirectory, 16);
        pathText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        pathText.TextTrimming = TextTrimming.CharacterEllipsis;
        pathText.VerticalAlignment = VerticalAlignment.Center;
        pathRow.Children.Add(pathText);
        Grid.SetRow(pathRow, 1);
        Grid.SetColumnSpan(pathRow, 2);
        panel.Children.Add(pathRow);

        var sidebarPanel = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var sidebarScroll = new ScrollViewer
        {
            Content = sidebarPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        Grid.SetRow(sidebarScroll, 2);
        Grid.SetColumn(sidebarScroll, 0);
        panel.Children.Add(sidebarScroll);

        var gridHost = new WrapPanel { Margin = new Thickness(4) };
        var gridScroll = new ScrollViewer
        {
            Content = gridHost,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false
        };
        var emptyLabel = QuickMenuText("", 18);
        emptyLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        emptyLabel.HorizontalAlignment = HorizontalAlignment.Center;
        emptyLabel.VerticalAlignment = VerticalAlignment.Center;
        emptyLabel.Visibility = Visibility.Collapsed;
        var contentHost = new Grid();
        contentHost.Children.Add(gridScroll);
        contentHost.Children.Add(emptyLabel);
        Grid.SetRow(contentHost, 2);
        Grid.SetColumn(contentHost, 1);
        panel.Children.Add(contentHost);

        var pendingThumbs = new List<(Image Target, string Path)>();
        var loadingThumbs = false;
        Button? upButton = null;
        Button? cancel = null;

        async Task LoadVisibleThumbnailsAsync(int generation)
        {
            if (loadingThumbs || gridScroll.ViewportHeight <= 0) return;
            loadingThumbs = true;
            try
            {
                while (!_closed && generation == loadGeneration && pendingThumbs.Count > 0)
                {
                    var picked = -1;
                    for (var i = 0; i < pendingThumbs.Count; i++)
                    {
                        var target = pendingThumbs[i].Target;
                        try
                        {
                            var top = target.TranslatePoint(new Point(0, 0), gridScroll).Y;
                            if (top + 140 >= -gridScroll.ViewportHeight && top <= gridScroll.ViewportHeight * 2)
                            {
                                picked = i;
                                break;
                            }
                        }
                        catch (InvalidOperationException) { }
                    }
                    if (picked < 0) break;
                    var (imageControl, imagePath) = pendingThumbs[picked];
                    pendingThumbs.RemoveAt(picked);
                    var thumb = await PersonalBackgroundCatalogService.LoadThumbnailAsync(imagePath, 220);
                    if (_closed || generation != loadGeneration) return;
                    if (thumb is not null) imageControl.Source = thumb;
                }
            }
            finally { loadingThumbs = false; }
        }
        gridScroll.ScrollChanged += (_, _) => _ = LoadVisibleThumbnailsAsync(loadGeneration);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        upButton = RawButton(LocalizationService.TranslateKey("ImageBrowserUpFolder"), () =>
        {
            try
            {
                var parent = Directory.GetParent(currentDirectory);
                if (parent is not null && parent.Exists) NavigateTo(parent.FullName);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        });
        upButton.Tag = "image-browser-up";
        upButton.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
        upButton.MinHeight = 52;
        upButton.Padding = new Thickness(18, 0, 18, 0);
        upButton.Margin = new Thickness(0, 0, 10, 0);
        footer.Children.Add(upButton);

        if (selectFolder)
        {
            var useFolder = RawButton(LocalizationService.TranslateKey("ImageBrowserUseFolder"), () =>
            {
                var chosen = currentDirectory;
                Dismiss();
                onSelected(chosen);
            });
            useFolder.Tag = "image-browser-use-folder";
            useFolder.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
            useFolder.MinHeight = 52;
            useFolder.Padding = new Thickness(20, 0, 20, 0);
            useFolder.Margin = new Thickness(0, 0, 10, 0);
            footer.Children.Add(useFolder);
        }

        cancel = RawButton(LocalizationService.TranslateKey("QuickCancel"), Dismiss);
        SetClickSound(cancel, Services.Media.UiSound.Back);
        cancel.Tag = "image-browser-cancel";
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleProfileActionButton");
        cancel.MinHeight = 52;
        cancel.Padding = new Thickness(20, 0, 20, 0);
        footer.Children.Add(cancel);
        Grid.SetRow(footer, 3);
        Grid.SetColumnSpan(footer, 2);
        panel.Children.Add(footer);

        foreach (var (rootLabel, rootPath) in quickRoots)
        {
            var rootButton = RawButton(rootLabel, () => NavigateTo(rootPath));
            rootButton.Tag = "image-browser-root:" + rootPath;
            rootButton.HorizontalContentAlignment = HorizontalAlignment.Left;
            rootButton.MinHeight = 48;
            rootButton.Margin = new Thickness(0, 0, 0, 6);
            rootButton.Padding = new Thickness(12, 8, 12, 8);
            rootButton.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleKeyboardKey");
            sidebarPanel.Children.Add(rootButton);
        }

        void NavigateTo(string directory)
        {
            if (!Directory.Exists(directory)) return;
            currentDirectory = Path.GetFullPath(directory);
            pathText.Text = currentDirectory;
            if (upButton is not null) upButton.IsEnabled = Directory.GetParent(currentDirectory) is not null;
            var generation = ++loadGeneration;
            gridHost.Children.Clear();
            pendingThumbs.Clear();
            emptyLabel.Visibility = Visibility.Collapsed;
            gridScroll.ScrollToTop();

            _ = Safe(async () =>
            {
                var (folders, files) = await Task.Run(() => ReadBrowserEntries(currentDirectory, allowedExtensions));
                if (_closed || generation != loadGeneration) return;

                foreach (var folder in folders)
                {
                    var folderName = Path.GetFileName(folder);
                    if (string.IsNullOrWhiteSpace(folderName)) folderName = folder;
                    var tile = CreateBrowserFolderTile(folderName, () => NavigateTo(folder));
                    tile.Tag = "image-browser-folder:" + folder;
                    gridHost.Children.Add(tile);
                }

                foreach (var file in files)
                {
                    var fileName = Path.GetFileName(file);
                    var (tile, preview) = CreateBrowserImageTile(fileName, () =>
                    {
                        if (selectFolder) return;
                        Dismiss();
                        onSelected(file);
                    });
                    tile.Tag = "image-browser-file:" + file;
                    if (selectFolder) tile.IsEnabled = false;
                    gridHost.Children.Add(tile);
                    pendingThumbs.Add((preview, file));
                }

                if (folders.Count == 0 && files.Count == 0)
                {
                    emptyLabel.Text = LocalizationService.TranslateKey("ImageBrowserEmpty");
                    emptyLabel.Visibility = Visibility.Visible;
                }

                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (_closed || generation != loadGeneration) return;
                    _ = LoadVisibleThumbnailsAsync(generation);
                    if (gridHost.Children.OfType<Button>().FirstOrDefault(b => b.IsEnabled) is { } first)
                        first.Focus();
                    else
                        (sidebarPanel.Children.OfType<Button>().FirstOrDefault() ?? cancel)?.Focus();
                }));
            });
        }

        ShowModal(panel, pushCurrentModal: _modal is not null, backRow: false, width: panel.Width + 64);
        NavigateTo(currentDirectory);
    }

    private static List<(string Label, string Path)> BuildImageBrowserRoots(string personalRoot)
    {
        var roots = new List<(string Label, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddRoot(string label, string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.GetFullPath(path);
                if (Directory.Exists(full) && seen.Add(full))
                    roots.Add((label, full));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        AddRoot(LocalizationService.TranslateKey("ImageBrowserRootPictures"), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        AddRoot(LocalizationService.TranslateKey("ImageBrowserRootDesktop"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        AddRoot(LocalizationService.TranslateKey("ImageBrowserRootDownloads"), downloads);
        AddRoot(LocalizationService.TranslateKey("ProfileLookYourBackgrounds"), personalRoot);

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                var label = string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.Name.TrimEnd('\\')
                    : $"{drive.Name.TrimEnd('\\')} ({drive.VolumeLabel})";
                AddRoot(label, drive.RootDirectory.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return roots;
    }

    private static (List<string> Folders, List<string> Files) ReadBrowserEntries(string directory, HashSet<string> extensions)
    {
        var folders = new List<string>();
        var files = new List<string>();
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                try
                {
                    var attrs = File.GetAttributes(sub);
                    if ((attrs & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0)
                        continue;
                    folders.Add(sub);
                    if (folders.Count >= 200) break;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            folders.Sort(StringComparer.OrdinalIgnoreCase);

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                if (!extensions.Contains(Path.GetExtension(file))) continue;
                files.Add(file);
                if (files.Count >= 400) break;
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { }
        return (folders, files);
    }

    private Button CreateBrowserFolderTile(string name, Action open)
    {
        var icon = ControllerIcons.Create("Folder", 34);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");

        var box = new Border
        {
            Width = 156,
            Height = 96,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = icon
        };
        box.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var caption = QuickMenuText(name, 14);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.MaxWidth = 156;
        caption.Margin = new Thickness(0, 6, 0, 0);

        var content = new StackPanel();
        content.Children.Add(box);
        content.Children.Add(caption);

        var button = RawButton(name, open);
        button.Content = content;
        button.MinHeight = 0;
        button.Padding = new Thickness(6);
        button.Margin = new Thickness(4);
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMenuButton");
        AutomationProperties.SetName(button, name);
        return button;
    }

    private (Button Button, Image Preview) CreateBrowserImageTile(string name, Action choose)
    {
        var image = new Image { Width = 156, Height = 96, Stretch = Stretch.UniformToFill };
        var box = new Border
        {
            Width = 156,
            Height = 96,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Child = image
        };
        box.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var caption = QuickMenuText(name, 13);
        caption.HorizontalAlignment = HorizontalAlignment.Center;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        caption.MaxWidth = 156;
        caption.Margin = new Thickness(0, 6, 0, 0);

        var content = new StackPanel();
        content.Children.Add(box);
        content.Children.Add(caption);

        var button = RawButton(name, choose);
        button.Content = content;
        button.MinHeight = 0;
        button.Padding = new Thickness(6);
        button.Margin = new Thickness(4);
        button.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleQuickMenuButton");
        AutomationProperties.SetName(button, name);
        return (button, image);
    }
}
