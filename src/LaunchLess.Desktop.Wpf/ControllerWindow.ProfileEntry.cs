using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _consoleProfileEntryRequired = true;
    private bool _consoleProfileSigningIn;
    private bool _consoleProfileReloadRequired;
    private LocalProfileInfo? _consoleSelectedProfile;

    /// <summary>The profile was chosen before this Console opened (another profile's session): enter it without asking again.</summary>
    internal bool SkipProfileSelector { get; set; }

    /// <summary>Opens the session of another profile (its own library, connections and settings) in place of this one.</summary>
    internal Func<string, Task>? SwitchProfileSessionAsync { get; set; }
    internal const string ConsoleAvatarStyle = "pixel-art";
    internal static readonly string[] ConsoleAvatarSeeds = ["orbit", "nova", "comet", "luna", "atlas", "vega"];

    private void AddConsoleProfileActions(Grid overlay)
    {
        var actions = new WrapPanel
        {
            Tag = "console-profile-actions",
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(24, 0, 24, 38)
        };
        var labelCanvas = new Canvas { Tag = "console-profile-action-label", IsHitTestVisible = false };
        var focusedLabel = QuickMenuText("", 18);
        focusedLabel.Width = 260;
        focusedLabel.TextAlignment = TextAlignment.Center;
        focusedLabel.Opacity = 0;
        var labelSlide = new TranslateTransform();
        focusedLabel.RenderTransform = labelSlide;
        labelCanvas.Children.Add(focusedLabel);
        overlay.Children.Add(labelCanvas);
        Add("ConsoleEditProfile", "Editar", () =>
        {
            if (_consoleSelectedProfile is { } profile) ShowQuickProfileCreationDialog(profile);
        });
        Add("ConsoleDeleteProfile", "Limpiar", ShowConsoleDeleteProfile);
        Add("QuickDesktop", "Desktop", Close);
        Add("QuickPower", "Power", () => ShowConsoleProfilePanel(BuildQuickPowerPanel()));
        overlay.Children.Add(actions);
        overlay.PreviewKeyDown += (_, e) =>
        {
            if (_consoleProfileSigningIn || _quickProfileCreationLayer is not null) return;
            if (e.Key == Key.F2) { ShowQuickProfileCreationDialog(_consoleSelectedProfile); e.Handled = true; }
            if (e.Key == Key.Delete) { ShowConsoleDeleteProfile(); e.Handled = true; }
        };
        void Add(string key, string icon, Action action)
        {
            var label = LocalizationService.TranslateKey(key);
            var button = RawButton(label, action);
            button.Tag = "console-profile-action:" + key;
            button.Width = button.Height = 58;
            button.MinHeight = 0;
            button.Margin = new Thickness(14, 0, 14, 0);
            button.Padding = new Thickness(0);
            button.Background = Brushes.Transparent;
            button.BorderThickness = new Thickness(0);
            button.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            var glyph = ControllerIcons.Create(icon, 26);
            glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
            button.Content = glyph;
            AutomationProperties.SetName(button, label);
            button.GotKeyboardFocus += (_, _) =>
            {
                focusedLabel.Text = label;
                var bounds = button.TransformToAncestor(overlay).TransformBounds(new Rect(button.RenderSize));
                Canvas.SetLeft(focusedLabel, bounds.Left + bounds.Width / 2 - 130);
                Canvas.SetTop(focusedLabel, bounds.Top - 32);
                focusedLabel.BeginAnimation(OpacityProperty, null);
                focusedLabel.Opacity = 1;
                if (MotionEnabled)
                {
                    focusedLabel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
                    labelSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180)));
                }
            };
            button.LostKeyboardFocus += (_, _) => { focusedLabel.BeginAnimation(OpacityProperty, null); focusedLabel.Opacity = 0; };
            actions.Children.Add(button);
        }
    }

    private void ShowConsoleProfilePanel(Panel content)
    {
        if (_modal is not Grid overlay || _consoleProfileSigningIn) return;
        CloseQuickProfileCreationDialog();
        var layer = new Grid { Background = new SolidColorBrush(Color.FromArgb(210, 0, 0, 0)) };
        var panel = new Border { MaxWidth = 600, Padding = new Thickness(32),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        panel.SetResourceReference(StyleProperty, "ConsoleDialogSurface");
        content.Children.Add(Button(LocalizationService.TranslateKey("QuickCancel"), CloseQuickProfileCreationDialog, translate: false));
        panel.Child = content;
        layer.Children.Add(panel);
        foreach (UIElement sibling in overlay.Children) sibling.IsEnabled = false;
        overlay.Children.Add(layer);
        _quickProfileCreationLayer = layer;
        KeyboardNavigation.SetTabNavigation(layer, KeyboardNavigationMode.Cycle);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FocusFirst(content)));
    }

    private void ShowConsoleDeleteProfile()
    {
        if (_consoleSelectedProfile is not { } profile) return;
        var content = new StackPanel();
        content.Children.Add(QuickMenuText(LocalizationService.TranslateKey("ConsoleDeleteProfile"), 30));
        var explanation = QuickMenuText(LocalizationService.TranslateKey("ConsoleDeleteProfileMessage") + "\n" + profile.Name, 21);
        explanation.TextWrapping = TextWrapping.Wrap;
        explanation.Margin = new Thickness(0, 16, 0, 24);
        content.Children.Add(explanation);
        var status = QuickMenuText("", 18);
        content.Children.Add(status);
        content.Children.Add(RawAsyncButton(LocalizationService.TranslateKey("ConsoleDeleteProfile"), async () =>
        {
            try
            {
                await _store.DeleteLocalProfileAsync(profile.Id);
                _consoleProfileEntryRequired = true;
                _consoleProfileReloadRequired = true;
                _quickProfileCreationLayer = null;
                await OpenQuickProfileSelectorAsync();
            }
            catch (Exception error) { status.Text = LocalizationService.Translate(error.Message); }
        }));
        ShowConsoleProfilePanel(content);
    }

    // The keys of the search under the name: four rows of characters, then the space and erase. A letter typed at the start
    // of a word goes in as a capital, so a name comes out as "Ana María" without a shift key.
    private void AddProfileNameKeyboard(Panel container, TextBox name)
    {
        const double keySize = 62, keyGap = 8;
        var board = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 12) };
        void Type(string text)
        {
            if (name.Text.Length >= name.MaxLength) return;
            if (text == " " && (name.Text.Length == 0 || name.Text.EndsWith(' '))) return;
            var wordStart = name.Text.Length == 0 || name.Text.EndsWith(' ');
            name.Text += wordStart ? text.ToUpper(System.Globalization.CultureInfo.CurrentCulture) : text;
            name.CaretIndex = name.Text.Length;
        }
        Button Key(string label, double span, Action action, bool eraseGlyph = false)
        {
            var key = RawButton(label, action);
            key.Tag = "console-profile-name-key";
            key.Width = span * keySize + (span - 1) * keyGap;
            key.Height = keySize - 4; key.MinHeight = 0;
            key.Margin = new Thickness(keyGap / 2, 0, keyGap / 2, 0); key.Padding = new Thickness(0);
            key.FontSize = span > 1 ? 18 : 22;
            if (eraseGlyph)
            {
                var glyph = new System.Windows.Shapes.Path
                {
                    Data = Geometry.Parse("M9,4 H21 V18 H9 L3,11 Z M12,8 L17,14 M17,8 L12,14"),
                    Width = 24, Height = 18, Stretch = Stretch.Uniform, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round
                };
                glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
                key.Content = glyph;
                AutomationProperties.SetName(key, label);
            }
            return key;
        }
        StackPanel Row() => new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, keyGap) };
        foreach (var characters in new[] { "1234567890", "qwertyuiop", "asdfghjkl'", "zxcvbnm-." })
        {
            var row = Row();
            foreach (var character in characters)
            {
                var text = character.ToString();
                row.Children.Add(Key(text, 1, () => Type(text)));
            }
            board.Children.Add(row);
        }
        var actions = Row();
        actions.Children.Add(Key(LocalizationService.TranslateKey("ConsoleKeyboardSpace"), 4.4, () => Type(" ")));
        actions.Children.Add(Key(LocalizationService.TranslateKey("ConsoleKeyboardBackspace"), 2.1,
            () => { if (name.Text.Length > 0) name.Text = name.Text[..^1]; name.CaretIndex = name.Text.Length; }, eraseGlyph: true));
        board.Children.Add(actions);
        container.Children.Add(board);
    }

    // What the person picked as avatar: the picture, optional original GIF + non-destructive crop, user-library hash, follow-Steam flag, and optional Steam frame.
    private sealed record ConsoleAvatarChoice(
        BitmapSource Image,
        string? AnimatedFile,
        AvatarCropMetadata? Crop = null,
        string? SourceHash = null,
        bool FollowSteamAvatar = false,
        string? AvatarFramePath = null,
        bool AvatarFrameChanged = false);

    private Action<FrameworkElement?>? _profileEntryContextAction;

    private const long AnimatedAvatarLimitBytes = 8L * 1024 * 1024;
    private SteamCommunityItemCatalog? _steamAvatarCatalog;
    private XboxGamerpicCatalog? _xboxGamerpicCatalog;

    // The GIF itself when the file is a GIF with several frames within the size limit; otherwise null and the first frame is used.
    internal static string? AnimatedAvatarFile(string path) => AnimatedAvatarFileWithLimit(path, AnimatedAvatarLimitBytes);

    // For local file selection before cropping: allow GIFs up to the input limit since cropping downscales to 256 px.
    internal static string? AnimatedAvatarSourceFile(string path) => AnimatedAvatarFileWithLimit(path, AvatarInputLimitBytes);

    private static string? AnimatedAvatarFileWithLimit(string path, long limitBytes)
    {
        try
        {
            if (new FileInfo(path).Length is <= 0 or > AvatarInputLimitBytes || new FileInfo(path).Length > limitBytes) return null;
            Span<byte> head = stackalloc byte[6];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                if (stream.Read(head) < head.Length) return null;
            return AnimatedGifDecoder.HasGifHeader(head) && AnimatedGifDecoder.Decode(path, 256) is { Count: > 1 } ? path : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private Func<ConsoleAvatarChoice?> AddConsoleAvatarPicker(StackPanel content, LocalProfileInfo? editing)
    {
        BitmapSource? selected = null;
        string? selectedAnimated = null;
        AvatarCropMetadata? selectedCrop = null;
        string? selectedHash = null;
        var followSteamAvatar = false;
        string? selectedFramePath = null;
        var frameChanged = false;
        var hasSteamAccountTile = false;
        var userTileMap = new Dictionary<Button, UserAvatarEntry>();

        var heading = QuickMenuText(LocalizationService.TranslateKey("ConsoleChooseAvatar"), 22);
        heading.Margin = new Thickness(0, 4, 0, 12);
        content.Children.Add(heading);
        var choices = new UniformGrid { Columns = 6 };
        Button? selectedButton = null;
        void SelectAvatar(Button button)
        {
            if (selectedButton?.Content is System.Windows.Shapes.Ellipse previous) { previous.Stroke = Brushes.Transparent; previous.StrokeThickness = 0; }
            if (selectedButton?.Content is Border previousBorder) { previousBorder.BorderThickness = new Thickness(0); }
            selectedButton = button;
            if (button.Content is System.Windows.Shapes.Ellipse ellipse) { ellipse.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush"); ellipse.StrokeThickness = 3; }
            if (button.Content is Border border) { border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush"); border.BorderThickness = new Thickness(3); }
        }
        var ownStatus = QuickMenuText("", 16);
        Button? own = null;

        Button CreateUserImageTile(UserAvatarEntry entry)
        {
            var tile = RawButton(entry.OriginalName, () => { });
            tile.Tag = "console-avatar-choice";
            AutomationProperties.SetAutomationId(tile, "console-user-avatar:" + entry.Hash);
            tile.MinHeight = 76; tile.Margin = new Thickness(4); tile.Padding = new Thickness(6);
            tile.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            var face = new System.Windows.Shapes.Ellipse { Tag = "console-profile-avatar", Width = 64, Height = 64 };
            face.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "RaisedBrush");
            if (entry.IsAnimated)
                AnimatedAvatar.Fill(face, entry.FullPath, 128, () => !_reducedMotion && !SystemParameters.HighContrast);
            else if (AnimatedAvatar.CreateBrush(entry.FullPath, 128, animate: false) is { } stillBrush)
                face.Fill = stillBrush;
            tile.Content = face;
            tile.Click += (_, _) =>
            {
                try
                {
                    selected = DecodeProfileImage(entry.FullPath);
                    selectedAnimated = entry.IsAnimated ? AnimatedAvatarFile(entry.FullPath) : null;
                    selectedCrop = null;
                    selectedHash = entry.Hash;
                    followSteamAvatar = false;
                    UpdateFollowButtonLabel();
                    SelectAvatar(tile);
                    ownStatus.Text = LocalizationService.FormatKey("ConsoleUserAvatarSelectedHint", entry.OriginalName);
                }
                catch (Exception error) { ownStatus.Text = LocalizationService.Translate(error.Message); }
            };
            userTileMap[tile] = entry;
            return tile;
        }

        void TryDeleteFocusedUserImage(Button tile)
        {
            if (!userTileMap.TryGetValue(tile, out var entry)) return;
            _ = Safe(async () =>
            {
                var usingProfile = await UserAvatarLibraryService.FindUsingProfileNameAsync(_store, entry.Hash);
                if (usingProfile is not null)
                {
                    ownStatus.Text = LocalizationService.FormatKey("ConsoleUserAvatarInUse", usingProfile);
                    PlayConsoleSound(Services.Media.UiSound.Alert);
                    return;
                }
                var confirmPanel = new StackPanel();
                confirmPanel.Children.Add(QuickMenuText(LocalizationService.TranslateKey("ConsoleUserAvatarDeleteTitle"), 26));
                var prompt = QuickMenuText(LocalizationService.FormatKey("ConsoleUserAvatarDeletePrompt", entry.OriginalName), 18);
                prompt.TextWrapping = TextWrapping.Wrap;
                prompt.Margin = new Thickness(0, 14, 0, 20);
                confirmPanel.Children.Add(prompt);
                var confirmActions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                var cancelDelete = RawButton(LocalizationService.TranslateKey("QuickCancel"), Dismiss);
                cancelDelete.MinHeight = 46; cancelDelete.Margin = new Thickness(0, 0, 10, 0);
                var confirmDelete = RawButton(LocalizationService.TranslateKey("ConsoleUserAvatarDeleteConfirm"), () => _ = Safe(async () =>
                {
                    var (deleted, blocker) = await UserAvatarLibraryService.TryDeleteAsync(_store, entry.Hash);
                    Dismiss();
                    if (deleted)
                    {
                        choices.Children.Remove(tile);
                        userTileMap.Remove(tile);
                        if (selectedHash == entry.Hash) selectedHash = null;
                        ownStatus.Text = LocalizationService.TranslateKey("ConsoleUserAvatarDeleted");
                    }
                    else if (blocker is not null)
                    {
                        ownStatus.Text = LocalizationService.FormatKey("ConsoleUserAvatarInUse", blocker);
                    }
                }));
                confirmDelete.MinHeight = 46;
                confirmDelete.SetResourceReference(StyleProperty, "PrimaryButton");
                confirmActions.Children.Add(cancelDelete);
                confirmActions.Children.Add(confirmDelete);
                confirmPanel.Children.Add(confirmActions);
                ShowModal(confirmPanel, pushCurrentModal: _modal is not null, backRow: false, width: 520);
            });
        }

        Button? followSteamButton = null;
        Button? frameButton = null;
        void UpdateFollowButtonLabel()
        {
            if (followSteamButton is null) return;
            followSteamButton.Content = LocalizationService.TranslateKey(followSteamAvatar
                ? "ConsoleFollowSteamAvatarOn"
                : "ConsoleFollowSteamAvatarOff");
        }
        void UpdateFrameButtonLabel()
        {
            if (frameButton is null) return;
            frameButton.Content = string.IsNullOrWhiteSpace(selectedFramePath)
                ? LocalizationService.TranslateKey("ConsoleSteamAvatarFrameNone")
                : LocalizationService.TranslateKey("ConsoleSteamAvatarFrameActive");
        }

        own = RawButton(LocalizationService.TranslateKey("ConsoleOwnAvatar"), () =>
        {
            ShowConsoleImageBrowserModal(
                LocalizationService.TranslateKey("ConsoleOwnAvatar"),
                includeGif: true,
                selectFolder: false,
                filePath =>
                {
                    try
                    {
                        if (new FileInfo(filePath).Length > AvatarInputLimitBytes)
                            throw new InvalidOperationException(LocalizationService.TranslateKey("ConsoleAvatarTooLarge"));
                        var source = DecodeProfileImage(filePath);
                        var gifPath = AnimatedAvatarSourceFile(filePath);
                        var fileName = Path.GetFileName(filePath);
                        ShowConsoleAvatarCropModal(source, gifPath, cropRect =>
                        {
                            _ = Safe(async () =>
                            {
                                try
                                {
                                    var preview = AvatarGifCropper.CropStill(source, cropRect, AvatarCropViewport);
                                    string? finalAnimated = null;
                                    AvatarCropMetadata? finalCrop = null;
                                    UserAvatarEntry savedEntry;
                                    if (gifPath is not null)
                                    {
                                        var info = new FileInfo(gifPath);
                                        if (info.Exists && info.Length <= AnimatedAvatarLimitBytes)
                                        {
                                            // Keep original GIF intact and store non-destructive crop metadata.
                                            finalAnimated = gifPath;
                                            finalCrop = AvatarCropMetadataWpf.FromCropRect(cropRect, AvatarCropViewport);
                                            savedEntry = await UserAvatarLibraryService.AddFileAsync(_store.AppDataRoot, gifPath, fileName);
                                            finalAnimated = savedEntry.FullPath;
                                        }
                                        else
                                        {
                                            var croppedGif = AvatarGifCropper.CropGifToTempFile(gifPath, cropRect, AvatarCropViewport);
                                            savedEntry = await UserAvatarLibraryService.AddFileAsync(_store.AppDataRoot, croppedGif, fileName);
                                            AvatarGifCropper.TryDeleteTempFile(croppedGif);
                                            finalAnimated = savedEntry.FullPath;
                                        }
                                    }
                                    else
                                    {
                                        savedEntry = await UserAvatarLibraryService.AddStillBitmapAsync(_store.AppDataRoot, preview, fileName);
                                    }

                                    selected = preview;
                                    selectedAnimated = finalAnimated;
                                    selectedCrop = finalCrop;
                                    selectedHash = savedEntry.Hash;
                                    followSteamAvatar = false;
                                    UpdateFollowButtonLabel();

                                    var existingTile = userTileMap.FirstOrDefault(kv => string.Equals(kv.Value.Hash, savedEntry.Hash, StringComparison.OrdinalIgnoreCase)).Key;
                                    if (existingTile is null)
                                    {
                                        var newTile = CreateUserImageTile(savedEntry);
                                        var insertIndex = Math.Min(hasSteamAccountTile ? 2 : 1, choices.Children.Count);
                                        choices.Children.Insert(insertIndex, newTile);
                                        SelectAvatar(newTile);
                                    }
                                    else
                                    {
                                        SelectAvatar(existingTile);
                                    }
                                    ownStatus.Text = fileName;
                                    Dismiss();
                                }
                                catch (Exception error)
                                {
                                    ownStatus.Text = LocalizationService.Translate(error.Message);
                                    Dismiss();
                                }
                            });
                        });
                    }
                    catch (Exception error) { ownStatus.Text = LocalizationService.Translate(error.Message); }
                });
        });
        own.Tag = "console-avatar-choice"; own.MinHeight = 76; own.Margin = new Thickness(4); own.Padding = new Thickness(6);
        own.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
        var addIcon = ControllerIcons.Create("Add profile", 36);
        addIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        own.Content = new Border { Tag = "console-profile-avatar", Width = 64, Height = 64, CornerRadius = new CornerRadius(32), Child = addIcon };
        choices.Children.Add(own);

        // Existing reusable images from "Tus imágenes" (newest first, right after "+" / Steam account tile).
        foreach (var userEntry in UserAvatarLibraryService.List(_store.AppDataRoot))
            choices.Children.Add(CreateUserImageTile(userEntry));

        foreach (var seed in ConsoleAvatarSeeds)
        {
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/LaunchLess;component/Assets/Avatars/{ConsoleAvatarStyle}-{seed}.png"));
            bitmap.Freeze();
            var button = RawButton(ConsoleAvatarStyle + " · " + seed, () => { });
            button.Tag = "console-avatar-choice";
            button.MinHeight = 76;
            button.Margin = new Thickness(4);
            button.Padding = new Thickness(6);
            button.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            button.Content = new System.Windows.Shapes.Ellipse { Tag = "console-profile-avatar", Width = 64, Height = 64,
                Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } };
            button.Click += (_, _) =>
            {
                selected = bitmap;
                selectedAnimated = null;
                selectedCrop = null;
                selectedHash = null;
                followSteamAvatar = false;
                UpdateFollowButtonLabel();
                SelectAvatar(button);
            };
            choices.Children.Add(button);
            if (editing is null && selected is null)
            {
                selected = bitmap;
                SelectAvatar(button);
            }
        }
        // the picture of the connected Steam account, right after "+": the still one the Steam client keeps on this PC shows at once,
        // and the animated avatar the account wears on its profile replaces it when there is one and downloads are allowed
        _ = Safe(async () =>
        {
            if (editing is not null)
            {
                followSteamAvatar = await SteamAvatarSyncService.IsFollowingSteamAvatarAsync(_store, editing.Id);
                selectedFramePath = await SteamAvatarSyncService.GetAvatarFramePathAsync(_store, editing.Id);
                UpdateFollowButtonLabel();
                UpdateFrameButtonLabel();
            }
            var steamId = await new SteamCredentialStore(_store).GetConnectedSteamIdAsync();
            if (string.IsNullOrEmpty(steamId)) return;
            if (followSteamButton is not null) followSteamButton.Visibility = Visibility.Visible;
            var cached = await Task.Run(() => SteamInstallationScanner.AccountAvatarCache(steamId));
            Button? button = null;
            System.Windows.Shapes.Ellipse? face = null;
            BitmapSource? picture = null;
            string? animated = null;
            // (the grid may not be laid out yet when the answers come in; a discarded dialog just keeps a tile nobody sees)
            bool Alive() => !_closed;
            void Show(BitmapSource still, string? gif)
            {
                picture = still;
                animated = gif;
                if (button is null)
                {
                    button = RawButton(LocalizationService.TranslateKey("ConsoleSteamAccountAvatar"), () => { });
                    button.Tag = "console-avatar-choice";
                    System.Windows.Automation.AutomationProperties.SetAutomationId(button, "console-steam-account-avatar");
                    button.MinHeight = 76; button.Margin = new Thickness(4); button.Padding = new Thickness(6);
                    button.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
                    face = new System.Windows.Shapes.Ellipse { Tag = "console-profile-avatar", Width = 64, Height = 64 };
                    button.Content = face;
                    var target = button;
                    button.Click += (_, _) =>
                    {
                        selected = picture;
                        selectedAnimated = animated;
                        selectedCrop = null;
                        selectedHash = null;
                        followSteamAvatar = true;
                        UpdateFollowButtonLabel();
                        SelectAvatar(target);
                    };
                    hasSteamAccountTile = true;
                    choices.Children.Insert(Math.Min(1, choices.Children.Count), button);
                }
                else if (selectedButton == button) { selected = picture; selectedAnimated = animated; }
                if (gif is not null)
                {
                    AnimatedAvatar.Fill(face!, gif, 128, () => !_reducedMotion && !SystemParameters.HighContrast);
                    if (face!.Fill is null)
                        face.Fill = new ImageBrush(still) { Stretch = Stretch.UniformToFill };
                }
                else
                {
                    face!.Fill = new ImageBrush(still) { Stretch = Stretch.UniformToFill };
                }
            }
            static BitmapSource? Decode(string? path)
            {
                if (path is null) return null;
                try { return DecodeProfileImage(path); }
                catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or InvalidOperationException
                    or System.IO.FileFormatException or UnauthorizedAccessException) { return null; }
            }
            if (Decode(cached) is { } local && Alive()) Show(local, null);
            var images = _mediaPolicySettings.Images;
            if (images.NetworkMode == LaunchLess.Desktop.Services.Media.MediaNetworkMode.Off || !images.AllowPersistentDownloads || !Alive()) return;
            var catalog = _steamAvatarCatalog ??= new SteamCommunityItemCatalog(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
            if (editing is not null && followSteamAvatar)
                _ = Safe(() => SteamAvatarSyncService.SyncIfDueAsync(_store, editing, _mediaPolicySettings, catalog, force: true));
            var equipped = await catalog.GetEquippedAsync(steamId, LocalizationService.SteamLanguage);
            if (equipped?.AnimatedAvatar is { } worn)
            {
                var gif = worn.GifFile is not null
                    ? await catalog.DownloadAsync(worn, animated: true) : null;
                var moving = gif is null ? null : AnimatedAvatarFile(gif);
                if (moving is not null && Alive())
                {
                    var still = Decode(await catalog.DownloadAsync(worn, animated: false)) ?? Decode(moving) ?? picture;
                    if (still is not null && Alive()) Show(still, moving);
                }
            }
        });
        // right after the presets in the same grid, with no button to press: the Xbox gamer pictures, then the avatars Steam sells with
        // points for the games of the library (the one the account wears is already the second tile). A tile downloads its picture when
        // it scrolls into view.
        var onlineStatus = QuickMenuText("", 16);
        onlineStatus.TextWrapping = TextWrapping.Wrap;
        var list = new StackPanel();
        list.Children.Add(choices);
        // a first height; the dialog then matches it to the name and keyboard column beside it
        var scroll = new ScrollViewer { Content = list, Height = Math.Clamp(Height * .40, 220, 720),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        content.Children.Add(scroll);

        // Optional controls below the grid: Follow Steam Avatar & Steam Avatar Frame picker.
        var extrasRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 2) };
        followSteamButton = RawButton(LocalizationService.TranslateKey("ConsoleFollowSteamAvatarOff"), () =>
        {
            followSteamAvatar = !followSteamAvatar;
            UpdateFollowButtonLabel();
        });
        followSteamButton.Tag = "console-follow-steam-avatar";
        followSteamButton.Visibility = Visibility.Collapsed;
        followSteamButton.MinHeight = 40;
        followSteamButton.FontSize = 15;
        followSteamButton.Padding = new Thickness(12, 6, 12, 6);
        followSteamButton.Margin = new Thickness(0, 0, 8, 4);
        followSteamButton.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
        extrasRow.Children.Add(followSteamButton);

        frameButton = RawButton(LocalizationService.TranslateKey("ConsoleSteamAvatarFrameNone"), () =>
            _ = Safe(() => ShowConsoleAvatarFramePickerAsync(selectedFramePath, chosenFrame =>
            {
                selectedFramePath = chosenFrame;
                frameChanged = true;
                UpdateFrameButtonLabel();
            })));
        frameButton.Tag = "console-steam-avatar-frame";
        frameButton.MinHeight = 40;
        frameButton.FontSize = 15;
        frameButton.Padding = new Thickness(12, 6, 12, 6);
        frameButton.Margin = new Thickness(0, 0, 0, 4);
        frameButton.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
        extrasRow.Children.Add(frameButton);
        content.Children.Add(extrasRow);

        content.Children.Add(onlineStatus);
        content.Children.Add(ownStatus);

        _profileEntryContextAction = focused =>
        {
            if (focused is Button tile && userTileMap.ContainsKey(tile))
                TryDeleteFocusedUserImage(tile);
        };
        content.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Delete && System.Windows.Input.Keyboard.FocusedElement is Button tile && userTileMap.ContainsKey(tile))
            {
                TryDeleteFocusedUserImage(tile);
                args.Handled = true;
            }
        };

        var waiting = new List<(System.Windows.Shapes.Ellipse Face, Func<Task<string?>> Preview)>();
        // the tiles inside the visible part of the list (and a screen above and below it) get their picture
        void LoadVisible()
        {
            if (_closed || waiting.Count == 0 || scroll.ViewportHeight <= 0) return;
            for (var index = waiting.Count - 1; index >= 0; index--)
            {
                var (face, preview) = waiting[index];
                double top;
                try { top = face.TranslatePoint(new Point(0, 0), scroll).Y; }
                catch (InvalidOperationException) { continue; }
                if (top + face.ActualHeight < -scroll.ViewportHeight || top > scroll.ViewportHeight * 2) continue;
                waiting.RemoveAt(index);
                _ = Safe(async () =>
                {
                    var file = await preview();
                    if (file is null || _closed) return;
                    if (AnimatedGifDecoder.IsGif(file))
                    {
                        AnimatedAvatar.Fill(face, file, 96, () => !_reducedMotion && !SystemParameters.HighContrast);
                        if (face.Fill is not null) return;
                    }
                    if (AnimatedAvatar.CreateBrush(file, 128, animate: false) is { } brush) face.Fill = brush;
                });
            }
        }
        scroll.ScrollChanged += (_, _) => LoadVisible();
        Button OnlineTile(string label, Func<Task<string?>> preview, Func<Button, Task> choose)
        {
            var tile = RawButton(label, () => { });
            tile.Tag = "console-avatar-choice";
            tile.MinHeight = 76; tile.Margin = new Thickness(4); tile.Padding = new Thickness(6);
            tile.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            var face = new System.Windows.Shapes.Ellipse { Tag = "console-profile-avatar", Width = 64, Height = 64 };
            face.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "RaisedBrush");
            tile.Content = face;
            tile.Click += (_, _) => _ = Safe(() => choose(tile));
            choices.Children.Add(tile);
            waiting.Add((face, preview));
            return tile;
        }

        var downloads = _mediaPolicySettings.Images;
        if (downloads.NetworkMode == LaunchLess.Desktop.Services.Media.MediaNetworkMode.Off || !downloads.AllowPersistentDownloads)
            onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsOffline");
        else
        {
            var xbox = _xboxGamerpicCatalog ??= new XboxGamerpicCatalog(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
            foreach (var id in XboxGamerpicCatalog.Ids)
                OnlineTile("Xbox " + id, () => xbox.DownloadAsync(id, large: false), tile => ChooseXboxGamerpicAsync(xbox, id, tile));
            _ = Safe(LoadSteamAvatarsAsync);
        }

        async Task LoadSteamAvatarsAsync()
        {
            var catalog = _steamAvatarCatalog ??= new SteamCommunityItemCatalog(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
            var items = new List<SteamAvatarItem>();
            try
            {
                var apps = _games.Where(game => !game.IsHidden).OrderByDescending(game => game.PlaytimeSeconds)
                    .SelectMany(game => game.SourceCopies.Where(copy => copy.Store == "Steam" && uint.TryParse(copy.ExternalId, out _))
                        .Select(copy => uint.Parse(copy.ExternalId)))
                    .Distinct().Take(120).ToList();
                if (apps.Count > 0)
                    items.AddRange((await catalog.GetItemsAsync(apps, LocalizationService.SteamLanguage))
                        .DistinctBy(item => (item.AppId, item.DefinitionId)));
            }
            catch (Exception error) when (error is not OperationCanceledException) { items.Clear(); }
            // the dialog was closed while Steam answered
            if (_closed) return;
            foreach (var item in items.Take(60))
                OnlineTile(
                    item.Title,
                    async () => (item.GifFile is not null ? await catalog.DownloadAsync(item, animated: true) : null)
                        ?? await catalog.DownloadAsync(item, animated: false),
                    tile => ChooseSteamAvatarAsync(catalog, item, tile));
        }

        async Task ChooseXboxGamerpicAsync(XboxGamerpicCatalog catalog, string id, Button tile)
        {
            onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
            BitmapSource? picture = null;
            foreach (var large in new[] { true, false })
            {
                if (await catalog.DownloadAsync(id, large) is not { } path) continue;
                try { picture = DecodeProfileImage(path); break; }
                catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or System.IO.FileFormatException) { }
            }
            if (_closed) return;
            if (picture is null) { onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed"); return; }
            selected = picture;
            selectedAnimated = null;
            selectedCrop = null;
            selectedHash = null;
            followSteamAvatar = false;
            UpdateFollowButtonLabel();
            SelectAvatar(tile);
            onlineStatus.Text = "";
        }

        async Task ChooseSteamAvatarAsync(SteamCommunityItemCatalog catalog, SteamAvatarItem item, Button tile)
        {
            onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
            var gif = item.GifFile is not null
                ? await catalog.DownloadAsync(item, animated: true) : null;
            var still = await catalog.DownloadAsync(item, animated: false);
            var picture = still ?? gif;
            if (picture is null) { onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed"); return; }
            try { selected = DecodeProfileImage(picture); }
            catch (Exception error) when (error is InvalidDataException or IOException or NotSupportedException or System.IO.FileFormatException)
            {
                onlineStatus.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsFailed");
                return;
            }
            selectedAnimated = gif is null ? null : AnimatedAvatarFile(gif);
            selectedCrop = null;
            selectedHash = null;
            followSteamAvatar = false;
            UpdateFollowButtonLabel();
            SelectAvatar(tile);
            onlineStatus.Text = item.Title;
        }

        content.Unloaded += (_, _) =>
        {
            _profileEntryContextAction = null;
            AvatarGifCropper.TryDeleteTempFile(selectedAnimated);
        };
        return () => selected is null && !frameChanged && !followSteamAvatar
            ? null
            : new ConsoleAvatarChoice(selected!, selectedAnimated, selectedCrop, selectedHash, followSteamAvatar, selectedFramePath, frameChanged);
    }

    private async Task ShowConsoleAvatarFramePickerAsync(string? currentFramePath, Action<string?> onPicked)
    {
        var panel = new StackPanel { Tag = "console-avatar-frame-picker" };
        panel.Children.Add(QuickMenuText(LocalizationService.TranslateKey("ConsoleSteamAvatarFrameTitle"), 26));
        var grid = new WrapPanel { Margin = new Thickness(0, 14, 0, 12) };
        var status = QuickMenuText("", 15);
        status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

        var clearBtn = RawButton(LocalizationService.TranslateKey("ConsoleSteamAvatarFrameClear"), () =>
        {
            Dismiss();
            onPicked(null);
        });
        clearBtn.MinHeight = 52;
        clearBtn.Margin = new Thickness(4);
        clearBtn.Padding = new Thickness(14, 8, 14, 8);
        clearBtn.SetResourceReference(StyleProperty, "ConsoleKeyboardKey");
        grid.Children.Add(clearBtn);

        var scroll = new ScrollViewer
        {
            Content = grid,
            MaxHeight = 420,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        panel.Children.Add(scroll);
        panel.Children.Add(status);
        ShowModal(panel, pushCurrentModal: _modal is not null, backRow: true, width: 720);

        var images = _mediaPolicySettings.Images;
        if (images.NetworkMode == LaunchLess.Desktop.Services.Media.MediaNetworkMode.Off || !images.AllowPersistentDownloads)
        {
            status.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsOffline");
            return;
        }

        status.Text = LocalizationService.TranslateKey("ConsoleSteamAvatarsDownloading");
        var catalog = _steamAvatarCatalog ??= new SteamCommunityItemCatalog(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var frames = new List<SteamAvatarItem>();
        var steamId = await new SteamCredentialStore(_store).GetConnectedSteamIdAsync();
        if (!string.IsNullOrEmpty(steamId))
        {
            var equipped = await catalog.GetEquippedAsync(steamId, LocalizationService.SteamLanguage);
            if (equipped?.AvatarFrame is { } wornFrame) frames.Add(wornFrame);
        }
        var apps = _games.Where(g => !g.IsHidden).OrderByDescending(g => g.PlaytimeSeconds)
            .SelectMany(g => g.SourceCopies.Where(c => c.Store == "Steam" && uint.TryParse(c.ExternalId, out _))
                .Select(c => uint.Parse(c.ExternalId)))
            .Distinct().Take(60).ToList();
        if (apps.Count > 0)
        {
            var shopFrames = await catalog.GetItemsAsync(apps, LocalizationService.SteamLanguage, itemClass: SteamCommunityItemParser.AvatarFrameClass);
            frames.AddRange(shopFrames);
        }
        if (_closed) return;
        status.Text = frames.Count == 0 ? LocalizationService.TranslateKey("ConsoleSteamAvatarFrameEmpty") : "";
        foreach (var item in frames.DistinctBy(f => (f.AppId, f.DefinitionId)).Take(36))
        {
            var tile = RawButton(item.Title, () => _ = Safe(async () =>
            {
                var path = await catalog.DownloadAsync(item, animated: false);
                if (path is null || _closed) return;
                Dismiss();
                onPicked(path);
            }));
            tile.MinHeight = 82; tile.Width = 82; tile.Margin = new Thickness(4); tile.Padding = new Thickness(6);
            tile.SetResourceReference(StyleProperty, "ConsoleQuickMenuButton");
            var preview = new Image { Width = 64, Height = 64, Stretch = Stretch.Uniform };
            tile.Content = preview;
            grid.Children.Add(tile);
            _ = Safe(async () =>
            {
                var file = await catalog.DownloadAsync(item, animated: false);
                if (file is null || _closed) return;
                if (ProfileAvatarFrame.DecodeFrame(file, 128) is { } bmp) preview.Source = bmp;
            });
        }
    }

    private async Task SaveConsoleProfileIdentityAsync(LocalProfileInfo profile, string name, ConsoleAvatarChoice? choice)
    {
        if (choice is null) { await _store.UpdateLocalProfileIdentityAsync(profile.Id, name, null); return; }
        if (choice.Image is not null)
        {
            if (choice.AnimatedFile is { } animatedFile)
                await LocalProfileAvatarWriter.SaveAnimatedAsync(_store, profile, name, animatedFile, choice.Crop);
            else
                await LocalProfileAvatarWriter.SaveStillAsync(_store, profile, name, choice.Image);
        }
        else if (name != profile.Name)
        {
            await _store.UpdateLocalProfileIdentityAsync(profile.Id, name, null);
        }

        var prefs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [SteamAvatarSyncService.FollowSteamAvatarKey] = choice.FollowSteamAvatar ? "true" : "false",
            [UserAvatarLibraryService.SourceHashPreferenceKey] = choice.SourceHash ?? ""
        };
        if (choice.FollowSteamAvatar)
            prefs[SteamAvatarSyncService.LastCheckUtcKey] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        await _store.SetLocalProfilePreferencesAsync(profile.Id, prefs);
        if (choice.AvatarFrameChanged)
            await SteamAvatarSyncService.SetAvatarFrameAsync(_store, profile.Id, choice.AvatarFramePath);
    }

    // Leaves only the background of the selector, for a profile that was already chosen.
    private void HideConsoleProfileChoices(Grid overlay)
    {
        HideConsoleFocus();
        foreach (var element in Descendants(overlay).OfType<FrameworkElement>().Where(element => element.Tag is string tag
            && (tag.StartsWith("quick-profile-", StringComparison.Ordinal) || tag is "console-profile-heading" or "console-profile-actions" or "console-profile-action-label")))
            element.Opacity = 0;
    }

    private void ShowConsoleProfileNotice(string message)
    {
        var content = new StackPanel();
        var text = QuickMenuText(LocalizationService.Translate(message), 21);
        text.TextWrapping = TextWrapping.Wrap;
        text.Margin = new Thickness(0, 0, 0, 24);
        content.Children.Add(text);
        ShowConsoleProfilePanel(content);
    }

    private async Task EnterConsoleProfileAsync(string profileId, bool preselected = false)
    {
        if (_consoleProfileSigningIn || _modal is not Grid overlay) return;
        _consoleProfileSigningIn = true;
        _vm.Audio.SettleAmbientVolume();
        PlayConsoleSound(Services.Media.UiSound.SignIn);
        overlay.IsEnabled = false;
        var profileCards = Descendants(overlay).OfType<Button>()
            .Where(button => button.Tag is string tag && tag.StartsWith("quick-profile-", StringComparison.Ordinal)).ToArray();
        var chrome = Descendants(overlay).OfType<FrameworkElement>().Where(element =>
            element.Tag is string tag && tag is "console-profile-heading" or "console-profile-actions" or "console-profile-action-label").ToArray();
        var selectionStarted = System.Diagnostics.Stopwatch.StartNew();
        Task selectionFade = Task.CompletedTask;
        var switchingSession = false;
        if (preselected) HideConsoleProfileChoices(overlay);
        try
        {
            if (MotionEnabled && !preselected)
            {
                HideConsoleFocus();
                foreach (var element in chrome)
                    element.BeginAnimation(OpacityProperty, new DoubleAnimation(element.Opacity, 0, TimeSpan.FromMilliseconds(240)));
                foreach (var card in profileCards)
                {
                    var selected = Equals(card.Tag, "quick-profile-card:" + profileId);
                    if (!selected) card.BeginAnimation(OpacityProperty, new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(170)));
                    else
                    {
                        // Finish the selection against the profile's own background, with
                        // Home still hidden. Its entrance starts only after this fade.
                        var faded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var fade = new DoubleAnimation(card.Opacity, 0, TimeSpan.FromMilliseconds(450))
                        { BeginTime = TimeSpan.FromMilliseconds(220) };
                        fade.Completed += (_, _) => faded.TrySetResult();
                        selectionFade = faded.Task;
                        card.BeginAnimation(OpacityProperty, fade);
                        if (Descendants(card).OfType<FrameworkElement>().FirstOrDefault(element => Equals(element.Tag, "console-profile-avatar")) is not { } avatar) continue;
                        var scale = new ScaleTransform();
                        avatar.RenderTransformOrigin = new Point(.5, .5);
                        avatar.RenderTransform = scale;
                        var grow = new DoubleAnimation(1, 1.10, TimeSpan.FromMilliseconds(220))
                        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
                        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
                        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
                    }
                }
            }
            var activeId = await _store.GetActiveLocalProfileIdAsync();
            if (activeId != profileId && SwitchProfileSessionAsync is { } switchSession)
            {
                // The chosen profile's session loads behind this window, which stays in front until it closes.
                switchingSession = true;
                Topmost = true;
                await switchSession(profileId);
                return;
            }
            _shell.Opacity = 0;
            _screen = "Inicio";
            if (activeId != profileId || _consoleProfileReloadRequired)
            {
                await _store.SwitchLocalProfileAsync(profileId);
                await ReloadAfterLocalProfileSwitchAsync();
                _consoleProfileReloadRequired = false;
            }
            else await GoCoreAsync("Inicio", useCurrentFilter: false);
            if (_closed) return;
            _consoleProfileEntryRequired = false;
            _ = Safe(async () =>
            {
                var activeProfile = await _store.GetActiveLocalProfileAsync();
                await SteamAvatarSyncService.SyncIfDueAsync(_store, activeProfile, _mediaPolicySettings, _steamAvatarCatalog);
            });
            // Enter at the start of the displayed rail, regardless of the previous focus.
            // Use the home ordering rather than the library's underlying storage order.
            var initialGame = GetVisibleGames("Inicio").FirstOrDefault();
            _focusedGame = initialGame?.Id;
            _page = 0;
            _pendingViewPosition = null;
            _viewPositions.Remove("Inicio");
            _viewScrollOffsets[CurrentScrollKey] = 0;
            _returnFocus = null;
            HideHomeTilePanel();
            Render();
            _bodyScroll.ScrollToTop();
            _homeGamesScrollViewer?.ScrollToLeftEnd();
            // Prepare the first game before revealing Console, avoiding an empty frame.
            if (initialGame is not null)
            {
                if (_homePreviewGame?.Id != initialGame.Id || _homePreviewStale) PreviewGame(initialGame);
                else if (_homeScreenshots.Content is null) ScheduleHomeScreenshots(initialGame);
            }
            if (MotionEnabled && !preselected)
            {
                // Wait for the rendered animation, not just elapsed loading time.
                await selectionFade.WaitAsync(_discoveryCancellation.Token);
                var remaining = 850 - selectionStarted.Elapsed.TotalMilliseconds;
                if (remaining > 0) await Task.Delay(TimeSpan.FromMilliseconds(remaining));
                if (_closed) return;
            }
            _shell.Opacity = 1;
            _shell.UpdateLayout();
            AnimateConsoleProfileArrival();
            if (MotionEnabled)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                // Only the background remains in the selector at this point.
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(450));
                fade.Completed += (_, _) => completion.TrySetResult();
                overlay.BeginAnimation(OpacityProperty, fade);
                await Task.WhenAny(completion.Task, Task.Delay(950));
            }
            if (_closed) return;
            _consoleProfileSigningIn = false;
            Dismiss();
            _shell.Opacity = 1;
            _shell.UpdateLayout();
            if (!FocusHomeRailSelection()) QueueHomeFocus(returningHome: true);
            if (initialGame is not null && _homeScreenshots.Content is null && _homeScreenshotsCancellation is null)
                ScheduleHomeScreenshots(initialGame);
            _firstHomeReady.TrySetResult();
        }
        catch (OperationCanceledException) when (_closed) { return; }
        catch (Exception error)
        {
            Topmost = false;
            overlay.BeginAnimation(OpacityProperty, null);
            overlay.Opacity = 1; overlay.IsEnabled = true;
            foreach (var element in chrome)
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = 1;
            }
            foreach (var card in profileCards)
            {
                card.BeginAnimation(OpacityProperty, null);
                card.Opacity = 1;
                if (Descendants(card).OfType<FrameworkElement>().FirstOrDefault(element => Equals(element.Tag, "console-profile-avatar")) is { } avatar)
                    avatar.RenderTransform = Transform.Identity;
            }
            _shell.Opacity = 1;
            if (!switchingSession || _closed) throw;
            _consoleProfileSigningIn = false;
            _consoleFocus.Visibility = Visibility.Visible;
            ShowConsoleProfileNotice(error.Message);
            return;
        }
        finally { _consoleProfileSigningIn = false; }
        if (_focusedGame is { } id && _games.FirstOrDefault(game => game.Id == id) is { } game)
        {
            var trailerCopy = game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam" && !copy.IsRetired)
                ?? game.SourceCopies.FirstOrDefault(copy => !copy.IsRetired);
            ScheduleSteamTrailerPreview(game, trailerCopy);
        }
        _ = DiscoverCompatibilityAsync();
    }

    private void AnimateConsoleProfileArrival()
    {
        if (!MotionEnabled) return;
        // Animate content layers independently; leave the background and focus transforms intact.
        foreach (var child in _shell.Children.OfType<UIElement>())
            if (!ReferenceEquals(child, _contentHost)) Reveal(child, 0, 650);
        Reveal(_contentHost, 0, 750);
        var visibleIndex = 0;
        foreach (var card in _homeRailItems)
        {
            // Offscreen covers are ready immediately when the user scrolls to them.
            if (_homeGamesScrollViewer is null) break;
            var bounds = card.TransformToAncestor(_homeGamesScrollViewer).TransformBounds(new Rect(card.RenderSize));
            if (bounds.Right < 0 || bounds.Left > _homeGamesScrollViewer.ActualWidth) continue;
            Reveal(card, 80 + Math.Min(visibleIndex++, 7) * 25, 650);
        }
        Reveal(_homeInfo, 300, 650);
        if (_homeGamesScrollViewer is { } rail)
        {
            // Expand the complete rail without disturbing each cover's focus transform.
            var expansion = new ScaleTransform(1, 1);
            rail.RenderTransformOrigin = new Point(0, .5);
            rail.RenderTransform = new TransformGroup { Children = { expansion, _homeStripShift } };
            var grow = new DoubleAnimation(.94, 1, TimeSpan.FromMilliseconds(1050))
            {
                EasingFunction = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            expansion.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            expansion.BeginAnimation(ScaleTransform.ScaleYProperty, grow.Clone());
        }

        static void Reveal(UIElement element, int delay, int duration)
        {
            var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))));
            animation.KeyFrames.Add(new EasingDoubleKeyFrame(element.Opacity,
                KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + duration)),
                new CubicEase { EasingMode = EasingMode.EaseOut }));
            element.BeginAnimation(OpacityProperty, animation);
        }
    }

}
