using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

/// <summary>The profile editor (name, picture and desktop palette) and the confirmation before deleting a profile.</summary>
internal sealed partial class StartupProfileWindow
{
    private const double EditorAvatarSize = 112, BuiltInAvatarSize = 38;
    private LocalProfileInfo? _screenProfile;

    /// <summary>True when the name, picture or palette of the profile whose session is open here changed.</summary>
    public bool OpenProfileEdited { get; private set; }

    private void ShowScreen(UIElement content)
    {
        _status.Text = "";
        _screens.Children.Clear();
        _screens.Children.Add(content);
        _body.Visibility = Visibility.Collapsed;
        _ask.Visibility = Visibility.Collapsed;
        _screens.Visibility = Visibility.Visible;
    }

    private void CloseScreen()
    {
        if (_busy) return;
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
        var scroll = new ScrollViewer { Content = columns, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);

        // ---- left: the picture ----
        var left = new StackPanel { Margin = new Thickness(0, 0, 26, 0) };
        left.Children.Add(Label(LocalizationService.TranslateKey("ProfileEditorPicture")));
        var avatarFrame = new Border
        {
            Width = EditorAvatarSize, Height = EditorAvatarSize, CornerRadius = new CornerRadius(EditorAvatarSize / 2),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 12), ClipToBounds = true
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
        void ShowPicture(ImageSource source) => avatarFrame.Child = new Ellipse
        {
            Width = EditorAvatarSize, Height = EditorAvatarSize, Fill = new ImageBrush(source) { Stretch = Stretch.UniformToFill }
        };

        var choose = Button(LocalizationService.TranslateKey("ProfileEditorChoosePicture"), "SecondaryButton");
        choose.HorizontalAlignment = HorizontalAlignment.Left;
        choose.Margin = new Thickness(0, 0, 0, 10);
        var pictureStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        pictureStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        choose.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true) return;
            try
            {
                picture = ControllerWindow.DecodeProfileImage(dialog.FileName);
                animatedPicture = ControllerWindow.AnimatedAvatarFile(dialog.FileName);
                ShowPicture(picture);
                MarkAvatar(null);
                pictureStatus.Text = System.IO.Path.GetFileName(dialog.FileName);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException or System.IO.FileFormatException)
            {
                pictureStatus.Text = LocalizationService.Translate(error.Message);
            }
        };
        left.Children.Add(choose);
        left.Children.Add(pictureStatus);
        var avatarNumber = 0;
        foreach (var style in ControllerWindow.ConsoleAvatarStyles)
        foreach (var seed in ControllerWindow.ConsoleAvatarSeeds)
        {
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/LauncherLess;component/Assets/Avatars/{style}-{seed}.png"));
            bitmap.Freeze();
            var label = string.Format(LocalizationService.TranslateKey("ProfileEditorBuiltInAvatar"), ++avatarNumber);
            var option = new Button
            {
                Padding = new Thickness(2), Margin = new Thickness(2), Background = Brushes.Transparent, BorderThickness = new Thickness(1),
                Content = new Ellipse { Width = BuiltInAvatarSize, Height = BuiltInAvatarSize, Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } },
                ToolTip = label
            };
            ApplySingleBorderStyle(option, "LineBrush");
            AutomationProperties.SetName(option, label);
            option.Click += (_, _) =>
            {
                picture = bitmap;
                animatedPicture = null;
                ShowPicture(bitmap);
                MarkAvatar(option);
                pictureStatus.Text = "";
            };
            builtIns.Children.Add(option);
        }
        left.Children.Add(builtIns);
        columns.Children.Add(left);

        // ---- right: name and palette ----
        var right = new StackPanel();
        Grid.SetColumn(right, 1);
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
        columns.Children.Add(right);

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
            if (_busy) return;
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
                if (created ? chosen.Key != DesktopPaletteCatalog.Default.Key
                    : chosen.Surface != surface || chosen.Accent != accent)
                {
                    await _store.SetLocalProfilePreferencesAsync(target.Id, new Dictionary<string, string>
                    {
                        [AppearancePaletteService.SurfaceKey] = chosen.Surface,
                        [AppearancePaletteService.AccentKey] = chosen.Accent
                    });
                    surface = chosen.Surface; accent = chosen.Accent;
                }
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
        name.Focus();
        name.SelectAll();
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
