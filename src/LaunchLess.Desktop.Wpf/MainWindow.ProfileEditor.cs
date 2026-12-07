using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private const double InlineEditorAvatarSize = 112;
    private const double InlineAvatarOptionSize = 44;
    private Action? _inlineProfileEditorCleanup;
    private bool _inlineProfileEditorBusy;

    private void CloseInlineProfileEditor()
    {
        if (_inlineProfileEditorBusy) return;
        var cleanup = _inlineProfileEditorCleanup;
        _inlineProfileEditorCleanup = null;
        ProfileEditorHost.Children.Clear();
        ProfileEditorHost.Visibility = Visibility.Collapsed;
        ProfileStatsView.Visibility = Visibility.Visible;
        cleanup?.Invoke();
    }

    private async Task OpenInlineProfileEditorAsync()
    {
        if (_inlineProfileEditorBusy) return;
        CloseInlineProfileEditor();

        LocalProfileInfo profile;
        IReadOnlyList<UserPalette> userPalettes;
        string surface, accent;
        try
        {
            profile = await _store.GetActiveLocalProfileAsync(_exitCancellation.Token);
            userPalettes = AppearancePaletteService.ParseUserPalettes(
                await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.UserPalettesKey, _exitCancellation.Token));
            surface = AppearancePaletteService.NormalizeSurface(
                await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.SurfaceKey, _exitCancellation.Token), userPalettes);
            accent = AppearancePaletteService.NormalizeAccent(
                await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.AccentKey, _exitCancellation.Token), userPalettes);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine(error);
            return;
        }

        var editorCts = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        var avatarToken = editorCts.Token;

        BitmapSource? picture = null;
        string? animatedPicture = null;
        string? selectedUserAvatarHash = null;
        var followSteamAvatar = await SteamAvatarSyncService.IsFollowingSteamAvatarAsync(_store, profile.Id, _exitCancellation.Token);
        var backgroundPicker = await DesktopProfileBackgroundPicker.CreateAsync(this, _store, profile, _exitCancellation.Token);
        var avatarRequest = 0;
        var avatarLoading = false;
        XboxGamerpicCatalog? xboxCatalog = null;
        SteamCommunityItemCatalog? steamCatalog = null;
        var cleanedUp = false;
        void CleanupEditor()
        {
            if (cleanedUp) return;
            cleanedUp = true;
            try { editorCts.Cancel(); } catch (ObjectDisposedException) { }
            xboxCatalog?.Dispose();
            xboxCatalog = null;
            steamCatalog?.Dispose();
            steamCatalog = null;
            try { editorCts.Dispose(); } catch (ObjectDisposedException) { }
            AvatarGifCropper.TryDeleteTempFile(animatedPicture);
        }
        _inlineProfileEditorCleanup = CleanupEditor;

        var previewContainer = new Grid { MaxWidth = 1160, HorizontalAlignment = HorizontalAlignment.Stretch };
        previewContainer.Resources = new ResourceDictionary();
        previewContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        previewContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        previewContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- Header ----
        var headerBar = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 0, 0, 18) };
        var titleBlock = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var heading = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ProfileEditorEditHeading"),
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleBlock.Children.Add(heading);
        DockPanel.SetDock(titleBlock, Dock.Left);
        headerBar.Children.Add(titleBlock);

        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var cancelTop = new Button
        {
            Content = LocalizationService.TranslateKey("ProfileEditorCancel"),
            MinWidth = 104,
            MinHeight = 36,
            Padding = new Thickness(14, 7, 14, 7)
        };
        cancelTop.SetResourceReference(StyleProperty, "SecondaryButton");
        cancelTop.Click += (_, _) => CloseInlineProfileEditor();

        var saveTop = new Button
        {
            Content = LocalizationService.TranslateKey("ProfileEditorSave"),
            MinWidth = 124,
            MinHeight = 36,
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(8, 0, 0, 0)
        };
        saveTop.SetResourceReference(StyleProperty, "PrimaryButton");
        headerActions.Children.Add(cancelTop);
        headerActions.Children.Add(saveTop);
        DockPanel.SetDock(headerActions, Dock.Right);
        headerBar.Children.Add(headerActions);
        Grid.SetRow(headerBar, 0);
        previewContainer.Children.Add(headerBar);

        // ---- Main 2-column content ----
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(columns, 1);
        previewContainer.Children.Add(columns);

        // ---- Left card: Avatar preview + picker + gallery ----
        var avatarCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20)
        };
        avatarCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        avatarCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        Grid.SetColumn(avatarCard, 0);
        columns.Children.Add(avatarCard);

        var leftGrid = new Grid();
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        leftGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        avatarCard.Child = leftGrid;

        var pictureHeading = CreateInlineEditorLabel(LocalizationService.TranslateKey("ProfileEditorPicture"));
        Grid.SetRow(pictureHeading, 0);
        leftGrid.Children.Add(pictureHeading);

        var avatarTop = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 14) };
        var avatarFrame = new Border
        {
            Width = InlineEditorAvatarSize,
            Height = InlineEditorAvatarSize,
            CornerRadius = new CornerRadius(InlineEditorAvatarSize / 2),
            ClipToBounds = true
        };
        avatarFrame.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        avatarFrame.Child = CreateInlineProfileAvatarVisual(profile, InlineEditorAvatarSize);
        avatarTop.Children.Add(avatarFrame);

        var avatarMeta = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 0), MaxWidth = 180 };
        var choose = new Button
        {
            Content = LocalizationService.TranslateKey("ProfileEditorChoosePicture"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(14, 8, 14, 8)
        };
        choose.SetResourceReference(StyleProperty, "SecondaryButton");
        avatarMeta.Children.Add(choose);

        var pictureStatus = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        pictureStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var followSteamCheck = new CheckBox
        {
            Content = LocalizationService.TranslateKey("ConsoleFollowSteamAvatarLabel"),
            IsChecked = followSteamAvatar,
            FontSize = 12.5,
            Margin = new Thickness(0, 6, 0, 0)
        };
        followSteamCheck.Checked += (_, _) => followSteamAvatar = true;
        followSteamCheck.Unchecked += (_, _) => followSteamAvatar = false;
        avatarMeta.Children.Add(followSteamCheck);
        avatarMeta.Children.Add(pictureStatus);
        avatarTop.Children.Add(avatarMeta);
        Grid.SetRow(avatarTop, 1);
        leftGrid.Children.Add(avatarTop);

        var name = new TextBox
        {
            MaxLength = 32,
            MinHeight = 40,
            FontSize = 15,
            VerticalContentAlignment = VerticalAlignment.Center,
            Text = profile.Name
        };
        AutomationProperties.SetName(name, LocalizationService.TranslateKey("StartupProfileName"));
        name.ToolTip = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
        name.TextChanged += (_, _) =>
        {
            if (picture is null && LocalProfileAvatarStorage.ResolveRelativePath(profile) is null)
                avatarFrame.Child = CreateInlineInitialVisual(name.Text.Trim().Length > 0 ? name.Text : "?", InlineEditorAvatarSize);
        };

        var builtIns = new WrapPanel { Margin = new Thickness(-3, 2, 0, 0) };
        Button? chosenAvatar = null;
        void MarkAvatar(Button? button)
        {
            if (chosenAvatar is not null)
            {
                chosenAvatar.SetResourceReference(Control.BorderBrushProperty, "LineBrush");
                chosenAvatar.BorderThickness = new Thickness(1);
            }
            chosenAvatar = button;
            if (button is not null)
            {
                button.SetResourceReference(Control.BorderBrushProperty, "AccentBrush");
                button.BorderThickness = new Thickness(2);
            }
        }
        void ShowPicture(ImageSource source, string? gif = null)
        {
            var preview = new Ellipse { Width = InlineEditorAvatarSize, Height = InlineEditorAvatarSize };
            if (gif is not null)
                AnimatedAvatar.Fill(preview, gif, 256, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
            if (preview.Fill is null)
                preview.Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            avatarFrame.Child = preview;
        }

        choose.Click += async (_, _) =>
        {
            if (_inlineProfileEditorBusy) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                var cropped = AvatarCropDialog.Show(this, dialog.FileName);
                if (cropped is null) return;
                if (!string.Equals(animatedPicture, cropped.CroppedGifPath, StringComparison.OrdinalIgnoreCase))
                    AvatarGifCropper.TryDeleteTempFile(animatedPicture);
                picture = cropped.PreviewBitmap;
                animatedPicture = cropped.CroppedGifPath;
                followSteamAvatar = false;
                followSteamCheck.IsChecked = false;
                var savedEntry = animatedPicture is not null
                    ? await UserAvatarLibraryService.AddFileAsync(_store.AppDataRoot, animatedPicture, System.IO.Path.GetFileName(dialog.FileName))
                    : await UserAvatarLibraryService.AddStillBitmapAsync(_store.AppDataRoot, picture, System.IO.Path.GetFileName(dialog.FileName));
                selectedUserAvatarHash = savedEntry.Hash;
                avatarRequest++;
                avatarLoading = false;
                ShowPicture(picture, animatedPicture);
                MarkAvatar(null);
                pictureStatus.Text = System.IO.Path.GetFileName(dialog.FileName);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
            {
                pictureStatus.Text = LocalizationService.Translate(error.Message);
            }
        };

        foreach (var userEntry in UserAvatarLibraryService.List(_store.AppDataRoot))
        {
            var option = CreateInlineAvatarOption(userEntry.OriginalName, out var face);
            if (userEntry.IsAnimated)
                AnimatedAvatar.Fill(face, userEntry.FullPath, 96, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
            else if (AnimatedAvatar.CreateBrush(userEntry.FullPath, 96, animate: false) is { } brush)
                face.Fill = brush;
            option.Click += (_, _) =>
            {
                if (_inlineProfileEditorBusy) return;
                var bmp = DecodeInlineAvatarOption(userEntry.FullPath);
                if (bmp is null) return;
                avatarRequest++;
                avatarLoading = false;
                picture = bmp;
                animatedPicture = userEntry.IsAnimated ? ControllerWindow.AnimatedAvatarFile(userEntry.FullPath) : null;
                selectedUserAvatarHash = userEntry.Hash;
                followSteamAvatar = false;
                followSteamCheck.IsChecked = false;
                ShowPicture(bmp, animatedPicture);
                MarkAvatar(option);
                pictureStatus.Text = userEntry.OriginalName;
            };
            builtIns.Children.Add(option);
        }

        var avatarNumber = 0;
        foreach (var seed in ControllerWindow.ConsoleAvatarSeeds)
        {
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/LaunchLess;component/Assets/Avatars/{ControllerWindow.ConsoleAvatarStyle}-{seed}.png"));
            bitmap.Freeze();
            var label = string.Format(LocalizationService.TranslateKey("ProfileEditorBuiltInAvatar"), ++avatarNumber);
            var option = CreateInlineAvatarOption(label, out var face);
            face.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            option.Click += (_, _) =>
            {
                if (_inlineProfileEditorBusy) return;
                avatarRequest++;
                avatarLoading = false;
                picture = bitmap;
                animatedPicture = null;
                ShowPicture(bitmap);
                MarkAvatar(option);
                pictureStatus.Text = "";
            };
            builtIns.Children.Add(option);
        }

        var avatarScroll = new ScrollViewer
        {
            Content = builtIns,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(avatarScroll, 2);
        leftGrid.Children.Add(avatarScroll);

        var thumbnails = new List<(Ellipse Face, Func<Task<string?>> Load)>();
        var startedThumbnails = new HashSet<Ellipse>();
        var thumbnailGate = new SemaphoreSlim(6);
        var thumbnailLayoutPending = false;
        void LoadAvatarThumbnails()
        {
            thumbnailLayoutPending = false;
            if (avatarToken.IsCancellationRequested || avatarScroll.ActualHeight <= 0) return;
            foreach (var (face, load) in thumbnails)
            {
                if (startedThumbnails.Contains(face) || !face.IsVisible) continue;
                var top = face.TranslatePoint(new Point(0, 0), avatarScroll).Y;
                if (top + InlineAvatarOptionSize < -120 || top > avatarScroll.ActualHeight + 220) continue;
                startedThumbnails.Add(face);
                _ = LoadThumbnailAsync(face, load);
            }
        }
        async Task LoadThumbnailAsync(Ellipse face, Func<Task<string?>> load)
        {
            var acquired = false;
            try
            {
                await thumbnailGate.WaitAsync(avatarToken);
                acquired = true;
                var path = await load();
                if (avatarToken.IsCancellationRequested || string.IsNullOrWhiteSpace(path)) return;
                if (AnimatedGifDecoder.IsGif(path))
                {
                    AnimatedAvatar.Fill(face, path, 96, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
                    if (face.Fill is not null) return;
                }
                if (DecodeInlineAvatarOption(path) is { } bitmap)
                    face.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
            finally
            {
                if (acquired)
                {
                    try { thumbnailGate.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }
        void AddOnlineAvatar(string label, Func<Task<string?>>? thumbnail, Func<Task<(string? Still, string? Gif)>> download, Brush? preview = null, bool account = false)
        {
            var option = CreateInlineAvatarOption(label, out var face);
            if (preview is not null) face.Fill = preview;
            if (account) builtIns.Children.Insert(0, option);
            else builtIns.Children.Add(option);
            if (thumbnail is not null)
            {
                thumbnails.Add((face, thumbnail));
                thumbnailLayoutPending = true;
            }
            option.Click += async (_, _) =>
            {
                if (_inlineProfileEditorBusy) return;
                var request = ++avatarRequest;
                avatarLoading = true;
                pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
                try
                {
                    var (still, gif) = await download();
                    if (avatarToken.IsCancellationRequested || request != avatarRequest) return;
                    var bitmap = DecodeInlineAvatarOption(still) ?? DecodeInlineAvatarOption(gif);
                    if (bitmap is null)
                    {
                        pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed");
                        return;
                    }
                    picture = bitmap;
                    animatedPicture = gif is null ? null : ControllerWindow.AnimatedAvatarFile(gif);
                    ShowPicture(bitmap, animatedPicture);
                    MarkAvatar(option);
                    pictureStatus.Text = label;
                }
                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
                catch (Exception error)
                {
                    System.Diagnostics.Debug.WriteLine(error);
                    if (!avatarToken.IsCancellationRequested && request == avatarRequest)
                        pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed");
                }
                finally { if (request == avatarRequest) avatarLoading = false; }
            };
        }
        builtIns.LayoutUpdated += (_, _) => { if (thumbnailLayoutPending) LoadAvatarThumbnails(); };
        avatarScroll.ScrollChanged += (_, _) => LoadAvatarThumbnails();

        // ---- Right column: Name card + Colour palette card ----
        var rightStack = new StackPanel();
        var identityCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20),
            Margin = new Thickness(0, 0, 0, 16)
        };
        identityCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        identityCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var identityContent = new StackPanel();
        identityContent.Children.Add(CreateInlineEditorLabel(LocalizationService.TranslateKey("StartupProfileName")));
        name.Margin = new Thickness(0, 8, 0, 0);
        identityContent.Children.Add(name);
        identityCard.Child = identityContent;
        rightStack.Children.Add(identityCard);

        var paletteCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(20)
        };
        paletteCard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        paletteCard.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var paletteContent = new StackPanel();
        paletteContent.Children.Add(CreateInlineEditorLabel(LocalizationService.TranslateKey("ProfileEditorPalette")));
        var hint = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ProfileEditorPaletteHint"),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 14)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        paletteContent.Children.Add(hint);

        var palettes = new WrapPanel();
        paletteContent.Children.Add(palettes);
        paletteContent.Children.Add(backgroundPicker.Root);
        paletteCard.Child = paletteContent;
        rightStack.Children.Add(paletteCard);

        var rightScroll = new ScrollViewer
        {
            Content = rightStack,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(rightScroll, 2);
        columns.Children.Add(rightScroll);

        var choices = DesktopPaletteCatalog.All(userPalettes).ToList();
        if (!choices.Any(choice => choice.Surface == surface && choice.Accent == accent))
            choices.Insert(0, new DesktopPalette(surface, accent, LocalizationService.TranslateKey("ProfileEditorPaletteCurrent")));
        var chosen = choices.First(choice => choice.Surface == surface && choice.Accent == accent);
        var tiles = new List<DesktopPaletteTile>();
        void PreviewPalette(DesktopPalette palette)
        {
            AppearancePaletteService.ApplyColors(previewContainer.Resources, AppearancePaletteService.HighContrast || SystemParameters.HighContrast,
                AppearancePaletteService.SurfaceColors(palette.Surface, userPalettes), AppearancePaletteService.AccentColor(palette.Accent, userPalettes));
            foreach (var tile in tiles) tile.IsChosen = tile.Palette == palette;
        }
        foreach (var choice in choices)
        {
            var tile = new DesktopPaletteTile(choice, AppearancePaletteService.SurfaceColors(choice.Surface, userPalettes),
                AppearancePaletteService.AccentColor(choice.Accent, userPalettes));
            tile.Click += (_, _) => { chosen = choice; PreviewPalette(choice); };
            tiles.Add(tile);
            palettes.Children.Add(tile);
        }
        PreviewPalette(chosen);

        // ---- Status footer ----
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 12, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
        Grid.SetRow(status, 2);
        previewContainer.Children.Add(status);

        async Task SaveAsync()
        {
            if (_inlineProfileEditorBusy || avatarLoading) return;
            var text = name.Text.Trim();
            if (text.Length is < 1 or > 32)
            {
                status.Text = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
                name.Focus();
                return;
            }
            _inlineProfileEditorBusy = true;
            saveTop.IsEnabled = cancelTop.IsEnabled = false;
            status.Text = "";
            try
            {
                if (picture is not null)
                {
                    if (animatedPicture is not null) await LocalProfileAvatarWriter.SaveAnimatedAsync(_store, profile, text, animatedPicture);
                    else await LocalProfileAvatarWriter.SaveStillAsync(_store, profile, text, picture);
                }
                else if (text != profile.Name)
                {
                    await _store.UpdateLocalProfileIdentityAsync(profile.Id, text, null);
                }
                var extraPrefs = new Dictionary<string, string>(backgroundPicker.BuildChangedPreferences(newProfile: false), StringComparer.Ordinal)
                {
                    [SteamAvatarSyncService.FollowSteamAvatarKey] = followSteamAvatar ? "true" : "false"
                };
                if (selectedUserAvatarHash is not null)
                    extraPrefs[UserAvatarLibraryService.SourceHashPreferenceKey] = selectedUserAvatarHash;
                var paletteChanged = chosen.Surface != surface || chosen.Accent != accent;
                if (paletteChanged)
                {
                    extraPrefs[AppearancePaletteService.SurfaceKey] = chosen.Surface;
                    extraPrefs[AppearancePaletteService.AccentKey] = chosen.Accent;
                }
                if (extraPrefs.Count > 0)
                    await _store.SetLocalProfilePreferencesAsync(profile.Id, extraPrefs);
                if (paletteChanged)
                    await AppearancePaletteService.LoadAsync(_store);
                await _viewModel.RefreshActiveProfileIdentityAsync(_exitCancellation.Token);
                await LoadSettingsControlsAsync();
                _inlineProfileEditorBusy = false;
                CloseInlineProfileEditor();
                if (_profileIconReady) await RefreshProfileAvatarsAsync();
            }
            catch (Exception error)
            {
                status.Text = LocalizationService.Translate(error.Message);
                _inlineProfileEditorBusy = false;
                saveTop.IsEnabled = cancelTop.IsEnabled = true;
            }
        }

        saveTop.Click += async (_, _) => await SaveAsync();
        name.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await SaveAsync(); }
            else if (e.Key == Key.Escape) { e.Handled = true; CloseInlineProfileEditor(); }
        };
        previewContainer.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !_inlineProfileEditorBusy) { e.Handled = true; CloseInlineProfileEditor(); }
        };
        previewContainer.Unloaded += (_, _) => CleanupEditor();

        ProfileEditorHost.Children.Clear();
        ProfileEditorHost.Children.Add(previewContainer);
        ProfileStatsView.Visibility = Visibility.Collapsed;
        ProfileEditorHost.Visibility = Visibility.Visible;
        name.Focus();
        name.SelectAll();

        _ = LoadOnlineAvatarsAsync();

        async Task LoadOnlineAvatarsAsync()
        {
            try
            {
                var steamId = await new SteamCredentialStore(_store).GetConnectedSteamIdAsync(avatarToken);
                var cached = await Task.Run(() => SteamInstallationScanner.AccountAvatarCache(steamId), avatarToken);
                avatarToken.ThrowIfCancellationRequested();
                var local = DecodeInlineAvatarOption(cached);
                var accountLabel = LocalizationService.TranslateKey("ConsoleSteamAccountAvatar");
                var images = (await new MediaPolicyService(_store).LoadAsync(avatarToken)).Images;
                avatarToken.ThrowIfCancellationRequested();
                var allowDownloads = images.NetworkMode != MediaNetworkMode.Off && images.AllowPersistentDownloads;

                Button? steamAccountButton = null;
                Ellipse? steamAccountFace = null;
                string? steamAccountStill = cached;
                string? steamAccountGif = null;
                string steamAccountTitle = accountLabel;
                Task? steamAccountUpgradeTask = null;

                void EnsureSteamAccountTile(BitmapSource? previewBitmap, string? gifPath, string title)
                {
                    steamAccountTitle = title;
                    if (steamAccountButton is null)
                    {
                        steamAccountButton = CreateInlineAvatarOption(title, out steamAccountFace);
                        builtIns.Children.Insert(0, steamAccountButton);
                        var button = steamAccountButton;
                        button.Click += async (_, _) =>
                        {
                            if (_inlineProfileEditorBusy) return;
                            var request = ++avatarRequest;
                            avatarLoading = true;
                            if (steamAccountGif is null && steamAccountUpgradeTask is { IsCompleted: false } pending)
                            {
                                pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
                                try { await pending; }
                                catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException) { }
                            }
                            try
                            {
                                if (avatarToken.IsCancellationRequested || request != avatarRequest) return;
                                var bitmap = DecodeInlineAvatarOption(steamAccountStill) ?? DecodeInlineAvatarOption(steamAccountGif);
                                if (bitmap is null)
                                {
                                    pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed");
                                    return;
                                }
                                picture = bitmap;
                                animatedPicture = steamAccountGif is null ? null : ControllerWindow.AnimatedAvatarFile(steamAccountGif);
                                ShowPicture(bitmap, animatedPicture);
                                MarkAvatar(button);
                                pictureStatus.Text = steamAccountTitle;
                            }
                            finally { if (request == avatarRequest) avatarLoading = false; }
                        };
                    }
                    else
                    {
                        steamAccountButton.ToolTip = title;
                        AutomationProperties.SetName(steamAccountButton, title);
                    }

                    if (gifPath is not null)
                    {
                        AnimatedAvatar.Fill(steamAccountFace!, gifPath, 128, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
                        if (steamAccountFace!.Fill is null && previewBitmap is not null)
                            steamAccountFace.Fill = new ImageBrush(previewBitmap) { Stretch = Stretch.UniformToFill };
                    }
                    else if (previewBitmap is not null)
                    {
                        steamAccountFace!.Fill = new ImageBrush(previewBitmap) { Stretch = Stretch.UniformToFill };
                    }

                    if (ReferenceEquals(chosenAvatar, steamAccountButton) && gifPath is not null)
                    {
                        var upgradedBitmap = previewBitmap ?? DecodeInlineAvatarOption(gifPath) ?? picture;
                        if (upgradedBitmap is not null)
                        {
                            picture = upgradedBitmap;
                            animatedPicture = gifPath;
                            ShowPicture(upgradedBitmap, animatedPicture);
                            pictureStatus.Text = title;
                        }
                    }
                }

                if (local is not null) EnsureSteamAccountTile(local, null, accountLabel);
                if (!allowDownloads) return;

                var directoryPath = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_store.DatabasePath))!;
                var xbox = xboxCatalog = new XboxGamerpicCatalog(directoryPath);
                var steam = steamCatalog = new SteamCommunityItemCatalog(directoryPath);
                foreach (var id in XboxGamerpicCatalog.Ids)
                    AddOnlineAvatar("Xbox " + id, () => xbox.DownloadAsync(id, false, avatarToken), async () =>
                        (await xbox.DownloadAsync(id, true, avatarToken) ?? await xbox.DownloadAsync(id, false, avatarToken), null));

                async Task<(string? Still, string? Gif)> DownloadSteamAsync(SteamAvatarItem item)
                {
                    var gif = item.GifFile is not null
                        ? await steam.DownloadAsync(item, animated: true, avatarToken) : null;
                    var still = await steam.DownloadAsync(item, animated: false, avatarToken);
                    return (still, gif);
                }

                async Task LoadSteamAccountAsync()
                {
                    if (string.IsNullOrEmpty(steamId)) return;
                    if (await steam.GetEquippedAsync(steamId, LocalizationService.SteamLanguage, avatarToken) is not { AnimatedAvatar: { } item }
                        || avatarToken.IsCancellationRequested) return;
                    var gif = item.GifFile is not null ? await steam.DownloadAsync(item, animated: true, avatarToken) : null;
                    var still = await steam.DownloadAsync(item, animated: false, avatarToken);
                    if (avatarToken.IsCancellationRequested) return;
                    var moving = gif is null ? null : ControllerWindow.AnimatedAvatarFile(gif);
                    if (moving is null && still is null) return;
                    steamAccountStill = still ?? steamAccountStill ?? moving;
                    steamAccountGif = moving;
                    var previewBitmap = DecodeInlineAvatarOption(still) ?? DecodeInlineAvatarOption(moving) ?? local;
                    EnsureSteamAccountTile(previewBitmap, moving, $"{accountLabel} · {item.Title}");
                }

                async Task LoadSteamLibraryAsync()
                {
                    var games = await Task.Run(() => _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, avatarToken), avatarToken);
                    var apps = games.Where(game => !game.IsHidden).OrderByDescending(game => game.PlaytimeSeconds)
                        .SelectMany(game => game.SourceCopies.Where(copy => copy.Store == "Steam" && uint.TryParse(copy.ExternalId, out _))
                            .Select(copy => uint.Parse(copy.ExternalId)))
                        .Distinct().Take(120).ToArray();
                    if (apps.Length == 0) return;
                    var items = await steam.GetItemsAsync(apps, LocalizationService.SteamLanguage, avatarToken);
                    avatarToken.ThrowIfCancellationRequested();
                    foreach (var item in items.DistinctBy(item => (item.AppId, item.DefinitionId)).Take(60))
                        AddOnlineAvatar(
                            item.Title,
                            async () => (item.GifFile is not null ? await steam.DownloadAsync(item, animated: true, avatarToken) : null)
                                ?? await steam.DownloadAsync(item, animated: false, avatarToken),
                            () => DownloadSteamAsync(item));
                }

                steamAccountUpgradeTask = LoadSteamAccountAsync();
                await Task.WhenAll(steamAccountUpgradeTask, LoadSteamLibraryAsync());
            }
            catch (OperationCanceledException) when (avatarToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
        }
    }

    private UIElement CreateInlineProfileAvatarVisual(LocalProfileInfo profile, double size)
    {
        if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
        {
            try
            {
                var path = LocalProfileAvatarStorage.GetFullPath(_store.AppDataRoot, profile);
                if (File.Exists(path))
                {
                    if (AnimatedGifDecoder.IsGif(path))
                    {
                        var animated = new Ellipse { Width = size, Height = size, SnapsToDevicePixels = false, CacheMode = null };
                        AnimatedAvatar.Fill(animated, path, 256, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
                        if (animated.Fill is not null) return animated;
                    }
                    if (DecodeInlineAvatarOption(path) is { } bitmap)
                        return new Ellipse { Width = size, Height = size, Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } };
                }
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException) { }
        }
        return CreateInlineInitialVisual(profile.Name, size);
    }

    private static UIElement CreateInlineInitialVisual(string name, double size)
    {
        var initials = string.Concat(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(part => char.ToUpperInvariant(part[0])));
        var text = new TextBlock
        {
            Text = string.IsNullOrEmpty(initials) ? "?" : initials,
            FontSize = size * .38,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return new Grid { Width = size, Height = size, Children = { text } };
    }

    private static TextBlock CreateInlineEditorLabel(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return label;
    }

    private static Button CreateInlineAvatarOption(string label, out Ellipse face)
    {
        face = new Ellipse { Width = InlineAvatarOptionSize, Height = InlineAvatarOptionSize };
        face.SetResourceReference(Shape.FillProperty, "RaisedBrush");
        var option = new Button
        {
            Padding = new Thickness(2),
            Margin = new Thickness(3),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Content = face,
            ToolTip = label
        };
        option.SetResourceReference(Control.BorderBrushProperty, "LineBrush");
        var template = new ControlTemplate(typeof(Button));
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        surface.SetBinding(Border.BorderBrushProperty, new Binding(nameof(Control.BorderBrush)) { RelativeSource = RelativeSource.TemplatedParent });
        surface.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(Control.BorderThickness)) { RelativeSource = RelativeSource.TemplatedParent });
        surface.SetBinding(Border.BackgroundProperty, new Binding(nameof(Control.Background)) { RelativeSource = RelativeSource.TemplatedParent });
        surface.SetBinding(Border.PaddingProperty, new Binding(nameof(Control.Padding)) { RelativeSource = RelativeSource.TemplatedParent });
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(presenter);
        template.VisualTree = surface;
        option.Template = template;
        AutomationProperties.SetName(option, label);
        return option;
    }

    private static BitmapSource? DecodeInlineAvatarOption(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 160;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch { return null; }
    }
}
