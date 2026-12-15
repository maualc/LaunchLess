using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using SkiaSharp;

namespace LaunchLess.App.Avalonia;

internal sealed record AvaloniaFriendAvatarPickerResult(
    bool ResetToPlatform,
    byte[]? SelectedBytes,
    string? Extension,
    string? SourceFilePath);

/// <summary>
/// LaunchLess-themed modal dialog to pick a custom profile picture for a friend from an uploaded file,
/// the user's saved avatar library, included built-in avatars, or Xbox gamerpics.
/// </summary>
internal sealed class FriendAvatarPickerWindow : Window
{
    private const double PreviewSize = 84;
    private const double TileSize = 46;

    private readonly LibraryStore _store;
    private readonly FriendEntry _friend;
    private readonly ResolvedAppearancePalette _palette;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly XboxGamerpicCatalog _xboxCatalog;

    private readonly Border _previewFrame;
    private readonly TextBlock _statusText;
    private readonly Button _resetButton;
    private readonly Button _saveButton;
    private readonly List<(Ellipse Face, string Id)> _gamerpicTiles = [];

    private Button? _selectedTile;
    private byte[]? _selectedBytes;
    private string? _selectedExtension;
    private string? _selectedSourceFile;
    private bool _resetRequested;
    private bool _hasChanges;
    private int _selectionRequest;

    public FriendAvatarPickerWindow(LibraryStore store, FriendEntry friend)
    {
        _store = store;
        _friend = friend;
        _palette = AvaloniaAppearanceService.Current;
        _xboxCatalog = new XboxGamerpicCatalog(store.AppDataRoot);

        Title = LocalizationService.TranslateKey("FriendsAvatarDialogTitle");
        Width = 540;
        Height = 600;
        MinWidth = 460;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#454545");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#B3B3B3");

        _previewFrame = new Border
        {
            Width = PreviewSize,
            Height = PreviewSize,
            CornerRadius = new CornerRadius(PreviewSize / 2.0),
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        ShowInitialPreview();

        var uploadBtn = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsAvatarUploadButton"),
            Padding = new Thickness(14, 7)
        };
        uploadBtn.Click += UploadButtonClicked;

        _resetButton = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsResetAvatar"),
            Padding = new Thickness(14, 7),
            IsEnabled = friend.HasCustomAvatar
        };
        _resetButton.Click += ResetButtonClicked;

        _statusText = new TextBlock
        {
            FontSize = 12,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        var headerRight = new StackPanel
        {
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = friend.Name, FontSize = 18, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock
                {
                    Text = LocalizationService.FormatKey("FriendsAvatarDialogSubtitle", friend.Name),
                    FontSize = 12.5,
                    Foreground = mutedBrush,
                    TextWrapping = TextWrapping.Wrap
                },
                new WrapPanel
                {
                    ItemSpacing = 8,
                    LineSpacing = 6,
                    Margin = new Thickness(0, 4, 0, 0),
                    Children = { uploadBtn, _resetButton }
                },
                _statusText
            }
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 16,
            Margin = new Thickness(0, 0, 0, 14),
            Children = { _previewFrame, headerRight }
        };
        Grid.SetColumn(headerRight, 1);

        var divider = new Border { Height = 1, Background = lineBrush, Margin = new Thickness(0, 0, 0, 12) };

        var catalogStack = new StackPanel { Spacing = 10 };
        PopulateUserImages(catalogStack);
        PopulateBuiltInAvatars(catalogStack);
        PopulateGamerpics(catalogStack);

        var scroll = new ScrollViewer
        {
            Content = catalogStack,
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };

        var cancelBtn = new Button
        {
            Content = LocalizationService.Translate("Cancelar"),
            IsCancel = true,
            MinWidth = 96,
            Padding = new Thickness(14, 8)
        };
        cancelBtn.Click += (_, _) => Close(null);

        _saveButton = new Button
        {
            Content = LocalizationService.Translate("Guardar"),
            IsDefault = true,
            IsEnabled = false,
            MinWidth = 104,
            Padding = new Thickness(16, 8),
            Classes = { "accent" }
        };
        _saveButton.Click += (_, _) =>
        {
            if (!_hasChanges) { Close(null); return; }
            Close(new AvaloniaFriendAvatarPickerResult(_resetRequested, _selectedBytes, _selectedExtension, _selectedSourceFile));
        };

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { cancelBtn, _saveButton }
        };

        var root = new Grid
        {
            Margin = new Thickness(22, 18, 22, 18),
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto")
        };
        root.Children.Add(headerGrid);
        Grid.SetRow(divider, 1);
        root.Children.Add(divider);
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);
        Grid.SetRow(footer, 3);
        root.Children.Add(footer);

        Content = root;

        Opened += (_, _) => _ = LoadGamerpicThumbnailsAsync();
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _xboxCatalog.Dispose();
            _lifetime.Dispose();
        };
    }

    public static Task<AvaloniaFriendAvatarPickerResult?> ShowAsync(Window owner, LibraryStore store, FriendEntry friend)
    {
        var dialog = new FriendAvatarPickerWindow(store, friend);
        return dialog.ShowDialog<AvaloniaFriendAvatarPickerResult?>(owner);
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
        if (path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)
            && AvaloniaAnimatedGif.Attach(ellipse, path, 256))
        {
            _previewFrame.Child = ellipse;
            return;
        }
        if (AvaloniaAvatarHelper.LoadFileBitmap(path, 256) is { } bmp)
        {
            ellipse.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
            _previewFrame.Child = ellipse;
            return;
        }
        ShowInitialsPreview();
    }

    private void ShowBitmapPreview(Bitmap bitmap)
    {
        _previewFrame.Child = new Ellipse
        {
            Width = PreviewSize,
            Height = PreviewSize,
            Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill }
        };
    }

    private void ShowInitialsPreview()
    {
        _previewFrame.Child = new TextBlock
        {
            Text = _friend.Initials,
            FontSize = 28,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#E6E6E6"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
    }

    private void SetStatus(string? message)
    {
        _statusText.Text = message ?? "";
        _statusText.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    private void MarkTile(Button? tile)
    {
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#454545");
        var accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#E6E6E6");
        if (_selectedTile is not null)
        {
            _selectedTile.BorderBrush = lineBrush;
            _selectedTile.BorderThickness = new Thickness(1);
        }
        _selectedTile = tile;
        if (tile is not null)
        {
            tile.BorderBrush = accentBrush;
            tile.BorderThickness = new Thickness(2);
        }
    }

    private void MarkSelectionReady(bool canReset)
    {
        _hasChanges = true;
        _saveButton.IsEnabled = true;
        _resetButton.IsEnabled = canReset;
    }

    private async void UploadButtonClicked(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.TranslateKey("FriendsAvatarUploadButton"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(LocalizationService.Translate("Imágenes"))
                {
                    Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp", "*.gif", "*.webp"]
                }
            ]
        });
        var filePath = picked.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;

        try
        {
            var rawBytes = await File.ReadAllBytesAsync(filePath, _lifetime.Token);
            var isAnimated = UserAvatarLibraryCore.HasMultipleGifFrames(rawBytes);

            byte[] finalBytes;
            string finalExt;
            if (isAnimated)
            {
                finalBytes = rawBytes;
                finalExt = ".gif";
                await UserAvatarLibraryCore.AddFileAsync(_store.AppDataRoot, filePath, System.IO.Path.GetFileName(filePath), isAnimatedOverride: true, _lifetime.Token);
                ShowFilePreview(filePath);
            }
            else
            {
                var cropDialog = new AvaloniaAvatarCropWindow(filePath, palette: _palette);
                var crop = await cropDialog.ShowDialog<AvatarCropMetadata?>(this);
                if (crop is null) return;

                finalBytes = CropToPngBytes(filePath, crop) ?? rawBytes;
                finalExt = ".png";
                await UserAvatarLibraryCore.AddBytesAsync(_store.AppDataRoot, finalBytes, finalExt, System.IO.Path.GetFileName(filePath), isAnimated: false, _lifetime.Token);
                using var ms = new MemoryStream(finalBytes, writable: false);
                ShowBitmapPreview(new Bitmap(ms));
            }

            _selectionRequest++;
            _resetRequested = false;
            _selectedBytes = finalBytes;
            _selectedExtension = finalExt;
            _selectedSourceFile = null;
            MarkTile(null);
            SetStatus(System.IO.Path.GetFileName(filePath));
            MarkSelectionReady(canReset: true);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetStatus(LocalizationService.Translate(error.Message));
        }
    }

    private void ResetButtonClicked(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e)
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

    private void PopulateUserImages(StackPanel container)
    {
        var entries = UserAvatarLibraryCore.List(_store.AppDataRoot);
        if (entries.Count == 0) return;

        container.Children.Add(SectionHeader(LocalizationService.TranslateKey("FriendsAvatarYourImagesSection")));
        var wrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 0, 0, 6) };
        foreach (var entry in entries)
        {
            var captured = entry;
            var tile = CreateTile(captured.OriginalName, out var face);
            if (captured.IsAnimated)
                AvaloniaAnimatedGif.Attach(face, captured.FullPath, 96);
            else if (AvaloniaAvatarHelper.LoadFileBitmap(captured.FullPath, 96) is { } bmp)
                face.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };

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
        var wrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 0, 0, 6) };
        var number = 0;
        foreach (var style in AvaloniaAvatarHelper.BuiltInAvatarStyles)
        {
            foreach (var seed in ConsoleBackgroundCatalogCore.BuiltInAvatarSeeds)
            {
                var capturedStyle = style;
                var capturedSeed = seed;
                var bmp = AvaloniaAvatarHelper.LoadBuiltInAvatarBitmap(capturedStyle, capturedSeed, 96);
                if (bmp is null) continue;

                var label = string.Format(LocalizationService.TranslateKey("ProfileEditorBuiltInAvatar"), ++number);
                var tile = CreateTile(label, out var face);
                face.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };

                tile.Click += (_, _) =>
                {
                    var bytes = AvaloniaAvatarHelper.LoadBuiltInAvatarBytes(capturedStyle, capturedSeed);
                    if (bytes is null) return;
                    _selectionRequest++;
                    _resetRequested = false;
                    _selectedBytes = bytes;
                    _selectedExtension = ".png";
                    _selectedSourceFile = null;
                    ShowBitmapPreview(bmp);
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
        var wrap = new WrapPanel { ItemSpacing = 8, LineSpacing = 8, Margin = new Thickness(0, 0, 0, 6) };
        var number = 0;
        foreach (var id in XboxGamerpicCatalog.Ids)
        {
            var capturedId = id;
            var label = $"Gamerpic {++number}";
            var tile = CreateTile(label, out var face);
            _gamerpicTiles.Add((face, capturedId));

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

    private async Task LoadGamerpicThumbnailsAsync()
    {
        var ct = _lifetime.Token;
        using var sem = new SemaphoreSlim(4, 4);
        var tasks = _gamerpicTiles.Select(async item =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested) return;
                var file = await _xboxCatalog.DownloadAsync(item.Id, large: false, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(file)) return;
                var bmp = AvaloniaAvatarHelper.LoadFileBitmap(file, 96);
                if (bmp is null || ct.IsCancellationRequested) return;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!ct.IsCancellationRequested)
                        item.Face.Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                });
            }
            catch (OperationCanceledException) { }
            finally { sem.Release(); }
        });

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private TextBlock SectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 12,
        FontWeight = FontWeight.SemiBold,
        Foreground = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#B3B3B3"),
        Margin = new Thickness(0, 2, 0, 2)
    };

    private Button CreateTile(string label, out Ellipse face)
    {
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1D1D1D");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#454545");

        face = new Ellipse
        {
            Width = TileSize - 6,
            Height = TileSize - 6,
            Fill = raisedBrush
        };
        var button = new Button
        {
            Width = TileSize,
            Height = TileSize,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(TileSize / 2.0),
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = face
        };
        ToolTip.SetTip(button, label);
        return button;
    }

    private static byte[]? CropToPngBytes(string sourcePath, AvatarCropMetadata crop)
    {
        try
        {
            using var original = SKBitmap.Decode(sourcePath);
            if (original is null || original.Width <= 0 || original.Height <= 0) return null;

            var (rx, ry, rw, rh) = crop.ToClampedBounds();
            var srcRect = new SKRect(
                (float)(rx * original.Width),
                (float)(ry * original.Height),
                (float)((rx + rw) * original.Width),
                (float)((ry + rh) * original.Height));

            const int outputSize = 256;
            using var surface = SKSurface.Create(new SKImageInfo(outputSize, outputSize));
            if (surface is null) return null;
            using var paint = new SKPaint { IsAntialias = true };
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.DrawBitmap(original, srcRect, new SKRect(0, 0, outputSize, outputSize), paint);
            using var snapshot = surface.Snapshot();
            using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 95);
            return encoded?.ToArray();
        }
        catch
        {
            return null;
        }
    }
}
