using System.IO;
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

/// <summary>The profile editor (name, picture and desktop palette) and the confirmation before deleting a profile.</summary>
internal sealed partial class StartupProfileWindow
{
    private const double EditorAvatarSize = 104, BuiltInAvatarSize = 38;
    private LocalProfileInfo? _screenProfile;

    /// <summary>True when the name, picture or palette of the profile whose session is open here changed.</summary>
    public bool OpenProfileEdited { get; private set; }

    private void ShowScreen(UIElement content)
    {
        ClearStatus();
        _screens.Children.Clear();
        _screens.Children.Add(content);
        _body.Visibility = Visibility.Collapsed;
        _ask.Visibility = Visibility.Collapsed;
        _screens.Visibility = Visibility.Visible;
    }

    private void CloseScreen()
    {
        if (_busy) return;
        if (_editActiveProfile) { Close(); return; }
        _screens.Visibility = Visibility.Collapsed;
        _screens.Children.Clear();
        _body.Visibility = Visibility.Visible;
        _ask.Visibility = Visibility.Visible;
        var profile = _screenProfile;
        _screenProfile = null;
        var card = _cards.FirstOrDefault(card => profile is not null && ((LocalProfileInfo)card.Tag).Id == profile.Id);
        if (card is not null) card.Focus();
        else _add.Focus();
    }

    private async Task ShowEditorAsync(LocalProfileInfo? profile)
    {
        if (_busy) return;
        _screenProfile = profile;
        IReadOnlyList<UserPalette> userPalettes = [];
        string surface = DesktopPaletteCatalog.Default.Surface, accent = DesktopPaletteCatalog.Default.Accent;
        try
        {
            if (profile is not null)
            {
                userPalettes = AppearancePaletteService.ParseUserPalettes(
                    await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.UserPalettesKey));
                surface = AppearancePaletteService.NormalizeSurface(
                    await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.SurfaceKey), userPalettes);
                accent = AppearancePaletteService.NormalizeAccent(
                    await _store.GetLocalProfilePreferenceAsync(profile.Id, AppearancePaletteService.AccentKey), userPalettes);
            }
        }
        catch (Exception error) { ShowError(error); return; }

        var editing = profile;
        BitmapSource? picture = null;
        string? animatedPicture = null;
        string? selectedUserAvatarHash = null;
        var followSteamAvatar = profile is not null && await SteamAvatarSyncService.IsFollowingSteamAvatarAsync(_store, profile.Id);
        var backgroundPicker = await DesktopProfileBackgroundPicker.CreateAsync(this, _store, profile);
        var avatarRequest = 0;
        var avatarLoading = false;

        var panel = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(22, 18, 22, 18), MaxWidth = 1000 };
        panel.Resources = new ResourceDictionary();
        panel.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        panel.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.Child = layout;

        var heading = new TextBlock
        {
            Text = LocalizationService.TranslateKey(profile is null ? "ProfileEditorNewHeading" : "ProfileEditorEditHeading"),
            FontSize = 24, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        layout.Children.Add(heading);

        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(columns, 1);
        layout.Children.Add(columns);

        // ---- left: the picture ----
        var left = new StackPanel();
        left.Children.Add(Label(LocalizationService.TranslateKey("ProfileEditorPicture")));
        var avatarFrame = new Border
        {
            Width = EditorAvatarSize, Height = EditorAvatarSize, CornerRadius = new CornerRadius(EditorAvatarSize / 2),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 6), ClipToBounds = true
        };
        avatarFrame.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        avatarFrame.Child = profile is null ? Initial("?", EditorAvatarSize) : Avatar(profile, EditorAvatarSize);
        left.Children.Add(avatarFrame);

        var name = new TextBox { MaxLength = 32, MinHeight = 38, FontSize = 15, VerticalContentAlignment = VerticalAlignment.Center, Text = profile?.Name ?? "" };
        AutomationProperties.SetName(name, LocalizationService.TranslateKey("StartupProfileName"));
        name.ToolTip = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
        name.TextChanged += (_, _) =>
        {
            if (picture is null && (profile is null || LocalProfileAvatarStorage.ResolveRelativePath(profile) is null))
                avatarFrame.Child = Initial(name.Text.Trim().Length > 0 ? name.Text : "?", EditorAvatarSize);
        };

        var builtIns = new WrapPanel { Margin = new Thickness(-2, 2, 0, 0) };
        Button? chosenAvatar = null;
        void MarkAvatar(Button? button)
        {
            if (chosenAvatar is not null) { ApplySingleBorderStyle(chosenAvatar, "LineBrush"); chosenAvatar.BorderThickness = new Thickness(1); }
            chosenAvatar = button;
            if (button is not null) { ApplySingleBorderStyle(button, "AccentBrush"); button.BorderThickness = new Thickness(2); }
        }
        void ShowPicture(ImageSource source, string? gif = null)
        {
            var preview = new Ellipse { Width = EditorAvatarSize, Height = EditorAvatarSize };
            if (gif is not null)
                AnimatedAvatar.Fill(preview, gif, 256, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
            if (preview.Fill is null)
                preview.Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill };
            avatarFrame.Child = preview;
        }

        var choose = Button(LocalizationService.TranslateKey("ProfileEditorChoosePicture"), "SecondaryButton");
        choose.HorizontalAlignment = HorizontalAlignment.Left;
        choose.Margin = new Thickness(0, 0, 0, 4);
        var pictureStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
        var hideEmptyStatus = new DataTrigger
        {
            Binding = new Binding(nameof(TextBlock.Text)) { RelativeSource = RelativeSource.Self },
            Value = string.Empty
        };
        hideEmptyStatus.Setters.Add(new Setter(VisibilityProperty, Visibility.Collapsed));
        pictureStatus.Style = new Style(typeof(TextBlock)) { Triggers = { hideEmptyStatus } };
        pictureStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        choose.Click += async (_, _) =>
        {
            if (_busy) return;
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true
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
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException)
            {
                pictureStatus.Text = LocalizationService.Translate(error.Message);
            }
        };
        left.Children.Add(choose);
        var followSteamCheck = new CheckBox
        {
            Content = LocalizationService.TranslateKey("ConsoleFollowSteamAvatarLabel"),
            IsChecked = followSteamAvatar,
            FontSize = 12.5,
            Margin = new Thickness(0, 14, 0, 4)
        };
        followSteamCheck.Checked += (_, _) => followSteamAvatar = true;
        followSteamCheck.Unchecked += (_, _) => followSteamAvatar = false;
        left.Children.Add(pictureStatus);

        // "Tus imágenes" (reusable deduplicated user avatars, newest first).
        foreach (var userEntry in UserAvatarLibraryService.List(_store.AppDataRoot))
        {
            var option = CreateAvatarOption(userEntry.OriginalName, out var face);
            if (userEntry.IsAnimated)
                AnimatedAvatar.Fill(face, userEntry.FullPath, 96, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
            else if (AnimatedAvatar.CreateBrush(userEntry.FullPath, 96, animate: false) is { } brush)
                face.Fill = brush;
            option.Click += (_, _) =>
            {
                if (_busy) return;
                var bmp = DecodeAvatarOption(userEntry.FullPath);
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
            var option = CreateAvatarOption(label, out var face);
            face.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            option.Click += (_, _) =>
            {
                if (_busy) return;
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
        var pictureColumn = new Grid { Margin = new Thickness(0, 0, 26, 0) };
        pictureColumn.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        pictureColumn.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        pictureColumn.Children.Add(left);
        Grid.SetRow(avatarScroll, 1);
        pictureColumn.Children.Add(avatarScroll);
        columns.Children.Add(pictureColumn);

        var avatarLifetime = new CancellationTokenSource();
        var avatarToken = avatarLifetime.Token;
        XboxGamerpicCatalog? xboxCatalog = null;
        SteamCommunityItemCatalog? steamCatalog = null;
        void CloseAvatarSources(object sender, RoutedEventArgs args)
        {
            panel.Unloaded -= CloseAvatarSources;
            avatarLifetime.Cancel();
            xboxCatalog?.Dispose();
            steamCatalog?.Dispose();
            avatarLifetime.Dispose();
        }
        panel.Unloaded += CloseAvatarSources;

        var thumbnails = new List<(Ellipse Face, Func<Task<string?>> Download)>();
        var thumbnailLayoutPending = false;
        void LoadAvatarThumbnails()
        {
            if (avatarToken.IsCancellationRequested || avatarScroll.ViewportHeight <= 0) return;
            thumbnailLayoutPending = false;
            for (var index = thumbnails.Count - 1; index >= 0; index--)
            {
                var (face, download) = thumbnails[index];
                if (!face.IsArrangeValid)
                {
                    thumbnailLayoutPending = true;
                    continue;
                }
                var top = face.TranslatePoint(new Point(), avatarScroll).Y;
                if (top + face.ActualHeight < 0 || top >= avatarScroll.ViewportHeight) continue;
                thumbnails.RemoveAt(index);
                _ = LoadThumbnailAsync(face, download);
            }
        }

        async Task LoadThumbnailAsync(Ellipse face, Func<Task<string?>> download)
        {
            try
            {
                var file = await download();
                if (avatarToken.IsCancellationRequested || file is null) return;
                if (AnimatedGifDecoder.IsGif(file))
                {
                    AnimatedAvatar.Fill(face, file, 96, () => !AppearancePaletteService.HighContrast && !SystemParameters.HighContrast);
                    if (face.Fill is not null) return;
                }
                if (AnimatedAvatar.CreateBrush(file, 128, animate: false) is { } brush)
                    face.Fill = brush;
            }
            catch (OperationCanceledException) when (avatarToken.IsCancellationRequested) { }
        }

        void AddOnlineAvatar(string label, Func<Task<string?>>? thumbnail,
            Func<Task<(string? Still, string? Gif)>> download, Brush? preview = null, bool account = false)
        {
            var option = CreateAvatarOption(label, out var face);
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
                if (_busy) return;
                var request = ++avatarRequest;
                avatarLoading = true;
                pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
                try
                {
                    var (still, gif) = await download();
                    if (avatarToken.IsCancellationRequested || request != avatarRequest) return;
                    var bitmap = DecodeAvatarOption(still) ?? DecodeAvatarOption(gif);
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
                catch (OperationCanceledException) when (avatarToken.IsCancellationRequested) { }
                finally { if (request == avatarRequest) avatarLoading = false; }
            };
        }

        async Task LoadAvatarSourcesAsync()
        {
            var source = _store;
            if (profile is not null && _store.Profiles is { } directory)
            {
                var database = directory.DatabasePathFor(profile.Id);
                if (!File.Exists(database)) return;
                source = new LibraryStore(database, directory);
            }

            var steamId = await new SteamCredentialStore(source).GetConnectedSteamIdAsync(avatarToken);
            var cached = await Task.Run(() => SteamInstallationScanner.AccountAvatarCache(steamId), avatarToken);
            avatarToken.ThrowIfCancellationRequested();
            var local = DecodeAvatarOption(cached);
            var accountLabel = LocalizationService.TranslateKey("ConsoleSteamAccountAvatar");
            var images = (await new MediaPolicyService(source).LoadAsync(avatarToken)).Images;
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
                    steamAccountButton = CreateAvatarOption(title, out steamAccountFace);
                    builtIns.Children.Insert(0, steamAccountButton);
                    var button = steamAccountButton;
                    button.Click += async (_, _) =>
                    {
                        if (_busy) return;
                        var request = ++avatarRequest;
                        avatarLoading = true;
                        if (steamAccountGif is null && steamAccountUpgradeTask is { IsCompleted: false } pending)
                        {
                            pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
                            try { await pending; }
                            catch (OperationCanceledException) when (avatarToken.IsCancellationRequested) { }
                        }
                        try
                        {
                            if (avatarToken.IsCancellationRequested || request != avatarRequest) return;
                            var bitmap = DecodeAvatarOption(steamAccountStill) ?? DecodeAvatarOption(steamAccountGif);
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
                    var upgradedBitmap = previewBitmap ?? DecodeAvatarOption(gifPath) ?? picture;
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
            if (!allowDownloads)
            {
                if (avatarRequest == 0 && pictureStatus.Text.Length == 0)
                    pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsOffline");
                return;
            }

            var directoryPath = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(source.DatabasePath))!;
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
                var previewBitmap = DecodeAvatarOption(still) ?? DecodeAvatarOption(moving) ?? local;
                EnsureSteamAccountTile(previewBitmap, moving, $"{accountLabel} · {item.Title}");
            }

            async Task LoadSteamLibraryAsync()
            {
                var games = await source.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, avatarToken);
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

        builtIns.LayoutUpdated += (_, _) => { if (thumbnailLayoutPending) LoadAvatarThumbnails(); };
        avatarScroll.ScrollChanged += (_, _) => LoadAvatarThumbnails();

        // ---- right: name and palette ----
        var right = new StackPanel();
        right.Children.Add(Label(LocalizationService.TranslateKey("StartupProfileName")));
        name.Margin = new Thickness(0, 6, 0, 18);
        right.Children.Add(name);
        right.Children.Add(Label(LocalizationService.TranslateKey("ProfileEditorPalette")));
        var hint = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ProfileEditorPaletteHint"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 10)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        right.Children.Add(hint);
        var palettes = new WrapPanel();
        right.Children.Add(palettes);
        right.Children.Add(backgroundPicker.Root);
        right.Children.Add(followSteamCheck);
        var paletteScroll = new ScrollViewer
        {
            Content = right,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetColumn(paletteScroll, 1);
        columns.Children.Add(paletteScroll);

        var choices = DesktopPaletteCatalog.All(userPalettes).ToList();
        // a combination that is not one of the palettes stays available as it is
        if (!choices.Any(choice => choice.Surface == surface && choice.Accent == accent))
            choices.Insert(0, new DesktopPalette(surface, accent, LocalizationService.TranslateKey("ProfileEditorPaletteCurrent")));
        var chosen = choices.First(choice => choice.Surface == surface && choice.Accent == accent);
        var tiles = new List<DesktopPaletteTile>();
        void Preview(DesktopPalette palette)
        {
            AppearancePaletteService.ApplyColors(panel.Resources, AppearancePaletteService.HighContrast || SystemParameters.HighContrast,
                AppearancePaletteService.SurfaceColors(palette.Surface, userPalettes), AppearancePaletteService.AccentColor(palette.Accent, userPalettes));
            foreach (var tile in tiles) tile.IsChosen = tile.Palette == palette;
        }
        foreach (var choice in choices)
        {
            var tile = new DesktopPaletteTile(choice, AppearancePaletteService.SurfaceColors(choice.Surface, userPalettes),
                AppearancePaletteService.AccentColor(choice.Accent, userPalettes));
            tile.Click += (_, _) => { chosen = choice; Preview(choice); };
            tiles.Add(tile);
            palettes.Children.Add(tile);
        }
        Preview(chosen);

        // ---- footer ----
        var footer = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        footer.Children.Add(status);
        var cancel = Button(LocalizationService.TranslateKey("ProfileEditorCancel"), "SecondaryButton");
        cancel.MinWidth = 110;
        cancel.Click += (_, _) => CloseScreen();
        Grid.SetColumn(cancel, 1); footer.Children.Add(cancel);
        var save = Button(profile is null ? LocalizationService.Translate("Crear perfil") : LocalizationService.TranslateKey("ProfileEditorSave"), "PrimaryButton");
        save.MinWidth = 130;
        save.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(save, 2); footer.Children.Add(save);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);

        async Task SaveAsync()
        {
            if (_busy || avatarLoading) return;
            var text = name.Text.Trim();
            if (text.Length is < 1 or > 32)
            {
                status.Text = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
                name.Focus();
                return;
            }
            _busy = true;
            save.IsEnabled = cancel.IsEnabled = false;
            status.Text = "";
            try
            {
                var created = editing is null;
                var target = editing ?? await _store.CreateLocalProfileAsync(text);
                // a retry after a later step failed edits the profile that was made instead of making another one
                editing = target;
                var open = target.Id == await _store.GetActiveLocalProfileIdAsync();
                if (picture is not null)
                {
                    if (animatedPicture is not null) await LocalProfileAvatarWriter.SaveAnimatedAsync(_store, target, text, animatedPicture);
                    else await LocalProfileAvatarWriter.SaveStillAsync(_store, target, text, picture);
                }
                else if (!created && text != target.Name) await _store.UpdateLocalProfileIdentityAsync(target.Id, text, null);
                var extraPrefs = new Dictionary<string, string>(backgroundPicker.BuildChangedPreferences(created), StringComparer.Ordinal)
                {
                    [SteamAvatarSyncService.FollowSteamAvatarKey] = followSteamAvatar ? "true" : "false"
                };
                if (selectedUserAvatarHash is not null)
                    extraPrefs[UserAvatarLibraryService.SourceHashPreferenceKey] = selectedUserAvatarHash;
                if (created ? chosen.Key != DesktopPaletteCatalog.Default.Key
                    : chosen.Surface != surface || chosen.Accent != accent)
                {
                    extraPrefs[AppearancePaletteService.SurfaceKey] = chosen.Surface;
                    extraPrefs[AppearancePaletteService.AccentKey] = chosen.Accent;
                    surface = chosen.Surface; accent = chosen.Accent;
                }
                if (extraPrefs.Count > 0)
                    await _store.SetLocalProfilePreferencesAsync(target.Id, extraPrefs);
                if (open)
                {
                    OpenProfileEdited = true;
                    await AppearancePaletteService.LoadAsync(_store);
                }
                _busy = false;
                _screenProfile = target;
                CloseScreen();
                if (created && !_managing) await SelectAsync(target.Id);
                else await LoadAsync(target.Id);
            }
            catch (Exception error)
            {
                status.Text = LocalizationService.Translate(error.Message);
                _busy = false;
                save.IsEnabled = cancel.IsEnabled = true;
            }
        }
        save.Click += async (_, _) => await SaveAsync();
        name.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await SaveAsync(); } };

        ShowScreen(panel);
        panel.Unloaded += (_, _) => AvatarGifCropper.TryDeleteTempFile(animatedPicture);
        name.Focus();
        name.SelectAll();
        _ = InitializeAvatarSourcesAsync();

        async Task InitializeAvatarSourcesAsync()
        {
            try { await LoadAvatarSourcesAsync(); }
            catch (OperationCanceledException) when (avatarToken.IsCancellationRequested) { }
            catch (Exception error)
            {
                System.Diagnostics.Debug.WriteLine(error);
                if (!avatarToken.IsCancellationRequested && avatarRequest == 0 && pictureStatus.Text.Length == 0)
                    pictureStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed");
            }
        }
    }

    private Button CreateAvatarOption(string label, out Ellipse face)
    {
        face = new Ellipse { Width = BuiltInAvatarSize, Height = BuiltInAvatarSize };
        face.SetResourceReference(Shape.FillProperty, "RaisedBrush");
        var option = new Button
        {
            Padding = new Thickness(2), Margin = new Thickness(2), Background = Brushes.Transparent,
            BorderThickness = new Thickness(1), Content = face, ToolTip = label
        };
        ApplySingleBorderStyle(option, "LineBrush");
        AutomationProperties.SetName(option, label);
        return option;
    }

    private static BitmapSource? DecodeAvatarOption(string? file)
    {
        if (file is null) return null;
        try { return ControllerWindow.DecodeProfileImage(file); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or FileFormatException) { return null; }
    }

    private void ShowDeleteConfirmation(LocalProfileInfo profile)
    {
        if (_busy) return;
        _screenProfile = profile;
        var panel = new Border
        {
            CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(28, 24, 28, 22),
            MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        panel.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        panel.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        var content = new StackPanel();
        panel.Child = content;
        var avatar = new Border
        {
            Width = 72, Height = 72, CornerRadius = new CornerRadius(36), ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14), Child = Avatar(profile, 72)
        };
        avatar.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        content.Children.Add(avatar);
        var heading = new TextBlock
        {
            Text = string.Format(LocalizationService.TranslateKey("ProfileDeleteHeading"), profile.Name), FontSize = 22, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 0, 10)
        };
        heading.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        content.Children.Add(heading);
        var message = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ProfileDeleteDetails"),
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, FontSize = 14
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        content.Children.Add(message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 22, 0, 0) };
        var cancel = Button(LocalizationService.TranslateKey("ProfileEditorCancel"), "SecondaryButton");
        cancel.MinWidth = 130;
        cancel.Click += (_, _) => CloseScreen();
        buttons.Children.Add(cancel);
        var delete = Button(LocalizationService.Translate("Eliminar perfil"), "PrimaryButton");
        delete.MinWidth = 130;
        delete.Margin = new Thickness(10, 0, 0, 0);
        delete.Click += async (_, _) =>
        {
            if (_busy) return;
            _busy = true;
            cancel.IsEnabled = delete.IsEnabled = false;
            try { await DeleteProfileAsync(profile); }
            finally { _busy = false; }
            if (_screens.Visibility == Visibility.Visible) CloseScreen();
        };
        buttons.Children.Add(delete);
        content.Children.Add(buttons);
        ShowScreen(panel);
        cancel.Focus();
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 14, FontWeight = FontWeights.SemiBold };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return label;
    }
}
