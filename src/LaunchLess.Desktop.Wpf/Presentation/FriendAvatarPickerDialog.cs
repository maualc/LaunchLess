using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

internal sealed record FriendAvatarPickerResult(
    bool ResetToPlatform,
    byte[]? SelectedBytes,
    string? Extension,
    string? SourceFilePath);

/// <summary>
/// LaunchLess-themed modal dialog to pick a custom profile picture for a friend from an uploaded file,
/// the user's saved avatar library, included built-in avatars, or Xbox gamerpics.
/// </summary>
internal sealed class FriendAvatarPickerDialog : Window
{
    private const double PreviewSize = 84;
    private const double TileSize = 46;
    private static readonly string[] BuiltInStyles = ["pixel-art", "lorelei", "notionists"];

    private readonly LibraryStore _store;
    private readonly FriendEntry _friend;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly XboxGamerpicCatalog _xboxCatalog;
    private readonly List<(Ellipse Face, Func<Task<string?>> Download)> _thumbnails = [];

    private readonly Border _previewFrame;
    private readonly TextBlock _statusText;
    private readonly Button _resetButton;
    private readonly Button _saveButton;
    private readonly ScrollViewer _scroll;

    private Button? _selectedTile;
    private byte[]? _selectedBytes;
    private string? _selectedExtension;
    private string? _selectedSourceFile;
    private string? _tempGifToDelete;
    private bool _resetRequested;
    private bool _hasChanges;
    private int _selectionRequest;
    private bool _thumbnailLayoutPending;

    public FriendAvatarPickerResult? Result { get; private set; }

    public static FriendAvatarPickerResult? Show(Window? owner, LibraryStore store, FriendEntry friend)
    {
        var dialog = new FriendAvatarPickerDialog(store, friend) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }

    private FriendAvatarPickerDialog(LibraryStore store, FriendEntry friend)
    {
        _store = store;
        _friend = friend;
        _xboxCatalog = new XboxGamerpicCatalog(store.AppDataRoot);

        Title = LocalizationService.TranslateKey("FriendsAvatarDialogTitle");
        Width = 540;
        Height = 600;
        MinWidth = 460;
        MinHeight = 480;
        ResizeMode = ResizeMode.CanResizeWithGrip;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        DialogWindowAppearance.UseTitleBar(this);

        var root = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header: preview + title + subtitle + upload/reset actions
        var header = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _previewFrame = new Border
        {
            Width = PreviewSize,
            Height = PreviewSize,
            CornerRadius = new CornerRadius(PreviewSize / 2),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Top
        };
        _previewFrame.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        _previewFrame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        ShowInitialPreview();
        header.Children.Add(_previewFrame);

        var headerRight = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = friend.Name,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        headerRight.Children.Add(titleBlock);

        var subtitleBlock = new TextBlock
        {
            Text = LocalizationService.FormatKey("FriendsAvatarDialogSubtitle", friend.Name),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 3, 0, 10)
        };
        subtitleBlock.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        headerRight.Children.Add(subtitleBlock);

        var topButtons = new WrapPanel();
        var uploadBtn = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsAvatarUploadButton"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 6)
        };
        uploadBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        uploadBtn.Click += UploadButton_Click;
        topButtons.Children.Add(uploadBtn);

        _resetButton = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsResetAvatar"),
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(0, 0, 8, 6),
            IsEnabled = friend.HasCustomAvatar
        };
        _resetButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _resetButton.Click += ResetButton_Click;
        topButtons.Children.Add(_resetButton);

        headerRight.Children.Add(topButtons);

        _statusText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        headerRight.Children.Add(_statusText);

        Grid.SetColumn(headerRight, 1);
        header.Children.Add(headerRight);
        root.Children.Add(header);

        // Divider
        var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 12) };
        divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);

        // Scrollable catalog sections
        var catalogStack = new StackPanel();
        PopulateUserImages(catalogStack);
        PopulateBuiltInAvatars(catalogStack);
        PopulateGamerpics(catalogStack);

        _scroll = new ScrollViewer
        {
            Content = catalogStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        _scroll.ScrollChanged += (_, _) => LoadVisibleThumbnails();
        _scroll.SizeChanged += (_, _) => LoadVisibleThumbnails();
        _scroll.LayoutUpdated += (_, _) => { if (_thumbnailLayoutPending) LoadVisibleThumbnails(); };
        Grid.SetRow(_scroll, 2);
        root.Children.Add(_scroll);

        // Footer
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0)
        };
        var cancelBtn = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            IsCancel = true,
            MinWidth = 96,
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 0, 8, 0)
        };
        cancelBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        cancelBtn.Click += (_, _) => DialogResult = false;

        _saveButton = new Button
        {
            Content = LocalizationService.Translate("Guardar"),
            IsDefault = true,
            IsEnabled = false,
            MinWidth = 104,
            Padding = new Thickness(16, 8, 16, 8)
        };
        _saveButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _saveButton.Click += SaveButton_Click;

        footer.Children.Add(cancelBtn);
        footer.Children.Add(_saveButton);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        Loaded += (_, _) => LoadVisibleThumbnails();
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _xboxCatalog.Dispose();
            _lifetime.Dispose();
            if (DialogResult != true)
                AvatarGifCropper.TryDeleteTempFile(_tempGifToDelete);
        };
    }

    private void ShowInitialPreview()
    {
        if (!string.IsNullOrWhiteSpace(_friend.AvatarPath) && File.Exists(_friend.AvatarPath))
        {
            ShowFilePreview(_friend.AvatarPath);
            return;
        }
        ShowInitialsPreview();
    }

    private void ShowPlatformPreview()
    {
        var platformPath = _friend.Accounts
            .OrderByDescending(a => a.Availability >= FriendAvailability.Away && a.AvatarPath is not null)
            .Select(a => a.AvatarPath)
            .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p));
        if (platformPath is not null) ShowFilePreview(platformPath);
        else ShowInitialsPreview();
    }

    private void ShowFilePreview(string path)
    {
        var ellipse = new Ellipse { Width = PreviewSize, Height = PreviewSize };
        if (AnimatedGifDecoder.IsGif(path))
            AnimatedAvatar.Fill(ellipse, path, 256, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
        if (ellipse.Fill is null && AnimatedAvatar.CreateBrush(path, 256, animate: false) is { } brush)
            ellipse.Fill = brush;
        if (ellipse.Fill is not null)
        {
            _previewFrame.Child = ellipse;
            return;
        }
        ShowInitialsPreview();
    }

    private void ShowBitmapPreview(ImageSource source, string? gifPath = null)
    {
        var ellipse = new Ellipse { Width = PreviewSize, Height = PreviewSize };
        if (!string.IsNullOrWhiteSpace(gifPath))
            AnimatedAvatar.Fill(ellipse, gifPath, 256, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
        if (ellipse.Fill is null)
            ellipse.Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
        _previewFrame.Child = ellipse;
    }

    private void ShowInitialsPreview()
    {
        var text = new TextBlock
        {
            Text = _friend.Initials,
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        _previewFrame.Child = text;
    }

    private void SetStatus(string? message)
    {
        _statusText.Text = message ?? "";
        _statusText.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MarkTile(Button? tile)
    {
        if (_selectedTile is not null)
        {
            _selectedTile.SetResourceReference(BorderBrushProperty, "LineBrush");
            _selectedTile.BorderThickness = new Thickness(1);
        }
        _selectedTile = tile;
        if (tile is not null)
        {
            tile.SetResourceReference(BorderBrushProperty, "AccentBrush");
            tile.BorderThickness = new Thickness(2);
        }
    }

    private void MarkSelectionReady(bool canReset)
    {
        _hasChanges = true;
        _saveButton.IsEnabled = true;
        _resetButton.IsEnabled = canReset;
    }

    private async void UploadButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var cropped = AvatarCropDialog.Show(this, dialog.FileName);
            if (cropped is null) return;

            var request = ++_selectionRequest;
            if (!string.Equals(_tempGifToDelete, cropped.CroppedGifPath, StringComparison.OrdinalIgnoreCase))
                AvatarGifCropper.TryDeleteTempFile(_tempGifToDelete);
            _tempGifToDelete = cropped.CroppedGifPath;

            if (cropped.CroppedGifPath is not null)
            {
                await UserAvatarLibraryService.AddFileAsync(_store.AppDataRoot, cropped.CroppedGifPath, System.IO.Path.GetFileName(dialog.FileName), _lifetime.Token);
                if (request != _selectionRequest) return;
                _selectedBytes = await File.ReadAllBytesAsync(cropped.CroppedGifPath, _lifetime.Token);
                _selectedExtension = ".gif";
                _selectedSourceFile = null;
            }
            else
            {
                var savedEntry = await UserAvatarLibraryService.AddStillBitmapAsync(_store.AppDataRoot, cropped.PreviewBitmap, System.IO.Path.GetFileName(dialog.FileName), _lifetime.Token);
                if (request != _selectionRequest) return;
                _selectedBytes = EncodePng(cropped.PreviewBitmap);
                _selectedExtension = ".png";
                _selectedSourceFile = savedEntry.FullPath;
            }

            _resetRequested = false;
            ShowBitmapPreview(cropped.PreviewBitmap, cropped.CroppedGifPath);
            MarkTile(null);
            SetStatus(System.IO.Path.GetFileName(dialog.FileName));
            MarkSelectionReady(canReset: true);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
        {
            SetStatus(LocalizationService.Translate(error.Message));
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        _selectionRequest++;
        _resetRequested = true;
        _selectedBytes = null;
        _selectedExtension = null;
        _selectedSourceFile = null;
        MarkTile(null);
        ShowPlatformPreview();
        SetStatus(LocalizationService.TranslateKey("FriendsResetAvatar"));
        MarkSelectionReady(canReset: false);
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasChanges)
        {
            DialogResult = false;
            return;
        }
        Result = new FriendAvatarPickerResult(_resetRequested, _selectedBytes, _selectedExtension, _selectedSourceFile);
        DialogResult = true;
    }

    private void PopulateUserImages(StackPanel container)
    {
        var entries = UserAvatarLibraryService.List(_store.AppDataRoot);
        if (entries.Count == 0) return;

        container.Children.Add(SectionHeader(LocalizationService.TranslateKey("FriendsAvatarYourImagesSection")));
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        foreach (var entry in entries)
        {
            var captured = entry;
            var tile = CreateTile(captured.OriginalName, out var face);
            if (captured.IsAnimated)
                AnimatedAvatar.Fill(face, captured.FullPath, 96, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
            else if (AnimatedAvatar.CreateBrush(captured.FullPath, 96, animate: false) is { } brush)
                face.Fill = brush;

            tile.Click += (_, _) =>
            {
                _selectionRequest++;
                _resetRequested = false;
                _selectedBytes = null;
                _selectedExtension = System.IO.Path.GetExtension(captured.FullPath);
                _selectedSourceFile = captured.FullPath;
                ShowFilePreview(captured.FullPath);
                MarkTile(tile);
                SetStatus(captured.OriginalName);
                MarkSelectionReady(canReset: true);
            };
            wrap.Children.Add(tile);
        }
        container.Children.Add(wrap);
    }

    private void PopulateBuiltInAvatars(StackPanel container)
    {
        container.Children.Add(SectionHeader(LocalizationService.TranslateKey("FriendsAvatarBuiltInSection")));
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
        var number = 0;
        foreach (var style in BuiltInStyles)
        {
            foreach (var seed in ConsoleBackgroundCatalogCore.BuiltInAvatarSeeds)
            {
                var uri = new Uri($"pack://application:,,,/LaunchLess;component/Assets/Avatars/{style}-{seed}.png");
                BitmapImage bitmap;
                try
                {
                    bitmap = new BitmapImage(uri);
                    bitmap.Freeze();
                }
                catch (IOException)
                {
                    continue;
                }

                var label = string.Format(LocalizationService.TranslateKey("ProfileEditorBuiltInAvatar"), ++number);
                var tile = CreateTile(label, out var face);
                face.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
                var capturedBitmap = bitmap;
                tile.Click += (_, _) =>
                {
                    _selectionRequest++;
                    _resetRequested = false;
                    _selectedBytes = EncodePng(capturedBitmap);
                    _selectedExtension = ".png";
                    _selectedSourceFile = null;
                    ShowBitmapPreview(capturedBitmap);
                    MarkTile(tile);
                    SetStatus(null);
                    MarkSelectionReady(canReset: true);
                };
                wrap.Children.Add(tile);
            }
        }
        container.Children.Add(wrap);
    }

    private void PopulateGamerpics(StackPanel container)
    {
        container.Children.Add(SectionHeader(LocalizationService.TranslateKey("FriendsAvatarGamerpicsSection")));
        var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
        var number = 0;
        foreach (var id in XboxGamerpicCatalog.Ids)
        {
            var capturedId = id;
            var label = $"Gamerpic {++number}";
            var tile = CreateTile(label, out var face);
            _thumbnails.Add((face, () => _xboxCatalog.DownloadAsync(capturedId, large: false, _lifetime.Token)));
            _thumbnailLayoutPending = true;

            tile.Click += async (_, _) =>
            {
                var request = ++_selectionRequest;
                SetStatus(LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading"));
                try
                {
                    var file = await _xboxCatalog.DownloadAsync(capturedId, large: true, _lifetime.Token)
                        ?? await _xboxCatalog.DownloadAsync(capturedId, large: false, _lifetime.Token);
                    if (_lifetime.IsCancellationRequested || request != _selectionRequest) return;
                    if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
                    {
                        SetStatus(LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed"));
                        return;
                    }
                    _resetRequested = false;
                    _selectedBytes = null;
                    _selectedExtension = ".png";
                    _selectedSourceFile = file;
                    ShowFilePreview(file);
                    MarkTile(tile);
                    SetStatus(null);
                    MarkSelectionReady(canReset: true);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            };
            wrap.Children.Add(tile);
        }
        container.Children.Add(wrap);
    }

    private void LoadVisibleThumbnails()
    {
        if (_lifetime.IsCancellationRequested || _scroll.ViewportHeight <= 0) return;
        _thumbnailLayoutPending = false;
        for (var i = _thumbnails.Count - 1; i >= 0; i--)
        {
            var (face, download) = _thumbnails[i];
            if (!face.IsArrangeValid)
            {
                _thumbnailLayoutPending = true;
                continue;
            }
            var top = face.TranslatePoint(new Point(), _scroll).Y;
            if (top + face.ActualHeight < -40 || top >= _scroll.ViewportHeight + 80) continue;
            _thumbnails.RemoveAt(i);
            _ = LoadThumbnailAsync(face, download);
        }
    }

    private async Task LoadThumbnailAsync(Ellipse face, Func<Task<string?>> download)
    {
        try
        {
            var file = await download();
            if (_lifetime.IsCancellationRequested || string.IsNullOrWhiteSpace(file)) return;
            if (AnimatedAvatar.CreateBrush(file, 96, animate: false) is { } brush)
                face.Fill = brush;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private static TextBlock SectionHeader(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 2, 0, 8)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return block;
    }

    private static Button CreateTile(string label, out Ellipse face)
    {
        face = new Ellipse { Width = TileSize - 6, Height = TileSize - 6 };
        face.SetResourceReference(Shape.FillProperty, "RaisedBrush");
        var button = new Button
        {
            Width = TileSize,
            Height = TileSize,
            Padding = new Thickness(2),
            Margin = new Thickness(0, 0, 8, 8),
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            Content = face,
            ToolTip = label
        };
        button.SetResourceReference(BackgroundProperty, "SurfaceBrush");
        button.SetResourceReference(BorderBrushProperty, "LineBrush");
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(TileSize / 2));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding(nameof(Background)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderBrushProperty, new System.Windows.Data.Binding(nameof(BorderBrush)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.BorderThicknessProperty, new System.Windows.Data.Binding(nameof(BorderThickness)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetBinding(Border.PaddingProperty, new System.Windows.Data.Binding(nameof(Padding)) { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        button.Template = template;
        AutomationProperties.SetName(button, label);
        return button;
    }

    private static byte[] EncodePng(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
