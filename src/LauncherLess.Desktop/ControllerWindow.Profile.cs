using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private const string ProfileNameKey = "profile.displayName";
    private const string ProfileAvatarKey = "profile.avatarPath";
    private const string ProfileScopeKey = "profile.consoleScope";
    private const string ProfileAvatarRelativePath = "profile/avatar.png";
    private const int AvatarInputLimitBytes = 20 * 1024 * 1024;
    private const double AvatarCropViewport = 420;
    private int _profileSummaryGeneration;
    private void RenderConsoleProfile()
    {
        var singleColumn = Width < 1500 || _accessibilitySettings.TextScale >= 150;
        var layout = new Grid
        {
            Margin = new Thickness(0, 4, 0, 8)
        };
        if (singleColumn)
        {
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        else
        {
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(Width * .245, 260, 340)) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var identity = BuildProfileIdentity(out var avatar, out var initials, out var name, out var removeAvatar);
        identity.Margin = singleColumn ? new Thickness(0, 0, 0, 18) : new Thickness(0, 0, 26, 0);
        Grid.SetColumn(identity, 0);
        if (singleColumn) Grid.SetRow(identity, 0);
        layout.Children.Add(identity);

        var content = new StackPanel { Margin = new Thickness(0, 0, 10, 12) };
        if (singleColumn) Grid.SetRow(content, 1);
        else Grid.SetColumn(content, 1);
        layout.Children.Add(content);
        _body.Children.Add(layout);

        var generation = _generation;
        var scopeOptions = new (string Id, string Label)[]
        {
            ("all", "Biblioteca completa"),
            ("controller", "Juegos compatibles con mando")
        };
        var scopeSelector = CreateConsoleValueSelector("profile-scope", "Alcance de estadísticas",
            "Elige qué juegos se incluyen en el resumen.", "Perfil", "all", scopeOptions, value =>
            {
                _ = Safe(async () =>
                {
                    await _store.SetPreferenceAsync(ProfileScopeKey, value);
                    await LoadConsoleProfileSummaryAsync(generation, value, content);
                });
            });
        scopeSelector.Row.Margin = new Thickness(0, 10, 0, 18);
        scopeSelector.Row.IsEnabled = false;
        content.Children.Add(Text("Resumen del jugador", 34));
        content.Children.Add(scopeSelector.Row);

        _ = InitializeProfileIdentityAsync(generation, avatar, initials, name, removeAvatar);
        _ = InitializeConsoleProfileSummaryAsync(generation, content, scopeSelector.Row, scopeSelector.UpdateValue);
        FocusFirst(layout);
    }

    private Border BuildProfileIdentity(out Image avatar, out TextBlock initials, out TextBlock name, out Button removeAvatar)
    {
        avatar = new Image { Stretch = Stretch.UniformToFill, Visibility = Visibility.Collapsed };
        initials = new TextBlock
        {
            Text = "J",
            FontSize = 58,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        var avatarCircle = new Grid
        {
            Width = 180,
            Height = 180,
            HorizontalAlignment = HorizontalAlignment.Center,
            Clip = new EllipseGeometry(new Rect(0, 0, 180, 180)),
            Margin = new Thickness(0, 4, 0, 18)
        };
        avatarCircle.SetResourceReference(Panel.BackgroundProperty, "AccentBrush");
        avatarCircle.Children.Add(initials);
        avatar.Clip = new EllipseGeometry(new Rect(0, 0, 180, 180));
        avatarCircle.Children.Add(avatar);

        name = new TextBlock
        {
            Text = LocalizationService.Translate("Jugador"),
            FontSize = 29,
            FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 3)
        };
        var avatarElement = avatar;
        var initialsElement = initials;
        var nameElement = name;
        var heading = Text("Perfil de jugador", 15);
        heading.HorizontalAlignment = HorizontalAlignment.Center;
        heading.Margin = new Thickness(0, 0, 0, 18);
        heading.Opacity = .72;

        var actions = new StackPanel { Margin = new Thickness(0, 22, 0, 0) };
        Button? removeAvatarReference = null;
        var removeButton = Button("Quitar imagen", () => _ = Safe(() => RemoveProfileAvatarAsync(avatarElement, initialsElement, nameElement, removeAvatarReference)));
        removeAvatarReference = removeButton;
        removeButton.IsEnabled = false;
        removeAvatar = removeButton;
        var chooseAvatar = Button("Elige una imagen desde este PC", () => ChooseProfileAvatar(avatarElement, initialsElement, removeButton));
        chooseAvatar.Content = new TextBlock
        {
            Text = LocalizationService.Translate("Elige una imagen desde este PC"),
            FontSize = chooseAvatar.FontSize,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        chooseAvatar.MinHeight = 64;
        System.Windows.Automation.AutomationProperties.SetName(chooseAvatar, LocalizationService.Translate("Elige una imagen desde este PC"));
        actions.Children.Add(chooseAvatar);
        actions.Children.Add(removeButton);
        actions.Children.Add(Button("Cambiar nombre", () => Keyboard("Nombre del jugador", nameElement.Text, value => _ = Safe(async () =>
        {
            var clean = value.Trim();
            if (clean.Length is < 1 or > 32) throw new InvalidOperationException("El nombre debe tener entre 1 y 32 caracteres.");
            await _store.SetPreferenceAsync(ProfileNameKey, clean);
            nameElement.Text = clean;
            initialsElement.Text = GetProfileInitials(clean);
        }))));

        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        stack.Children.Add(avatarCircle);
        stack.Children.Add(name);
        stack.Children.Add(heading);
        stack.Children.Add(actions);
        var identity = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(24, 22, 24, 22), Child = stack };
        identity.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        identity.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        identity.BorderThickness = new Thickness(1);
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(identity, UsesModernConsolePresentation);
        return identity;
    }

    private async Task InitializeProfileIdentityAsync(int generation, Image avatar, TextBlock initials, TextBlock name, Button removeAvatar)
    {
        try
        {
            var values = await Task.WhenAll(_store.GetPreferenceAsync(ProfileNameKey), _store.GetPreferenceAsync(ProfileAvatarKey));
            if (!IsCurrentProfile(generation)) return;
            var playerName = values[0]?.Trim();
            name.Text = string.IsNullOrWhiteSpace(playerName) ? LocalizationService.Translate("Jugador") : playerName;
            initials.Text = GetProfileInitials(name.Text);
            if (values[1] == ProfileAvatarRelativePath)
            {
                var imagePath = ProfileAvatarPath;
                if (File.Exists(imagePath))
                {
                    avatar.Source = DecodeProfileImage(imagePath);
                    avatar.Visibility = Visibility.Visible;
                    initials.Visibility = Visibility.Collapsed;
                    removeAvatar.IsEnabled = true;
                }
            }
        }
        catch (Exception error) { if (IsCurrentProfile(generation)) Fail(error); }
    }

    private async Task InitializeConsoleProfileSummaryAsync(int generation, StackPanel content, Button scopeSelector, Action<string> updateScopeValue)
    {
        try
        {
            var scope = await _store.GetPreferenceAsync(ProfileScopeKey) == "controller" ? "controller" : "all";
            if (!IsCurrentProfile(generation)) return;
            updateScopeValue(scope);
            scopeSelector.IsEnabled = true;
            await LoadConsoleProfileSummaryAsync(generation, scope, content);
        }
        catch (Exception error) { if (IsCurrentProfile(generation)) Fail(error); }
    }

    private async Task LoadConsoleProfileSummaryAsync(int generation, string scope, StackPanel content)
    {
        var request = ++_profileSummaryGeneration;
        var data = await Task.Run(async () =>
        {
            IReadOnlyCollection<long>? gameIds = null;
            if (scope == "controller")
            {
                var compatible = await _library.LoadAsync(_partial, new ControllerFilter("profile-compatible", "Juegos compatibles con mando"));
                gameIds = compatible.Select(game => game.Id).Distinct().ToArray();
            }
            return await _store.GetProfileForGamesAsync(gameIds);
        });
        if (!IsCurrentProfile(generation) || request != _profileSummaryGeneration) return;
        while (content.Children.Count > 3) content.Children.RemoveAt(3);
        AddProfileMetrics(content, data);
        AddProfileActivity(content, data);
        AddProfileGames(content, LocalizationService.Translate("Más jugados"), data.MostPlayed);
        AddProfileGames(content, LocalizationService.Translate("Jugados recientemente"), data.RecentlyPlayed);
        AddProfileAchievements(content, data);
        if (scope == "controller" && data.GamesTotal == 0)
            content.Children.Add(ProfileMessage("No hay juegos con compatibilidad verificada para este mando."));
        ScheduleAccessibilityAppearance();
    }

    private void AddProfileMetrics(Panel panel, ProfileData data)
    {
        var metrics = new UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 18) };
        AddMetric(LocalizationService.Translate("Tiempo jugado"), data.PlaytimeLabel);
        AddMetric(LocalizationService.Translate("Juegos en la biblioteca"), data.GamesTotal.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));
        AddMetric(LocalizationService.Translate("Logros desbloqueados"), data.AchievementsTotal == 0
            ? data.AchievementsUnlocked.ToString("N0", System.Globalization.CultureInfo.CurrentCulture)
            : data.AchievementCountLabel);
        AddMetric(LocalizationService.Translate("100% completed games"), data.AchievementsHundredPercentGames.ToString("N0", System.Globalization.CultureInfo.CurrentCulture));

        void AddMetric(string label, string value)
        {
            var text = new StackPanel();
            var amount = RawText(value, 30);
            amount.FontWeight = FontWeights.SemiBold;
            amount.Margin = new Thickness(0, 0, 0, 2);
            var caption = RawText(label, 16);
            caption.Opacity = .76;
            caption.Margin = new Thickness(0);
            text.Children.Add(amount);
            text.Children.Add(caption);
            var card = new Border { Child = text, Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 12, 12), CornerRadius = new CornerRadius(8) };
            card.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
            LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
            metrics.Children.Add(card);
        }
        panel.Children.Add(metrics);
    }

    private void AddProfileActivity(Panel panel, ProfileData data)
    {
        var section = new StackPanel();
        section.Children.Add(Text("Actividad de juego", 24));
        section.Children.Add(Text("Sesiones registradas", 15));
        section.Children.Add(RawText(data.SessionsTotal.ToString("N0", System.Globalization.CultureInfo.CurrentCulture), 15));
        if (data.ActivityWeeks.Count == 0)
        {
            section.Children.Add(Text("Todavía no hay actividad de juego.", 17));
        }
        else
        {
            var bars = new UniformGrid { Rows = 1, Columns = data.ActivityWeeks.Count, Height = 66, Margin = new Thickness(0, 4, 0, 12) };
            foreach (var activity in data.ActivityWeeks)
            {
                var rail = new Grid { Height = 58, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(1, 0, 1, 0), ToolTip = activity.Tooltip };
                var bar = new Border { Height = Math.Max(3, activity.Height), CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Bottom, Opacity = activity.DurationSeconds == 0 ? .2 : .9 };
                bar.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                rail.Children.Add(bar);
                bars.Children.Add(rail);
            }
            section.Children.Add(bars);
        }
        AddSectionCard(panel, section);
    }

    private void AddProfileGames(Panel panel, string title, IReadOnlyList<Game> games)
    {
        var section = new StackPanel();
        section.Children.Add(RawText(title, 24));
        if (games.Count == 0)
        {
            section.Children.Add(Text("Todavía no hay actividad de juego.", 17));
        }
        else
        {
            foreach (var game in games.Take(6))
            {
                var row = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 10), MinHeight = 66 };
                var cover = new Grid { Width = 48, Height = 64, Margin = new Thickness(0, 0, 12, 0), ClipToBounds = true };
                cover.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
                var image = new Image
                {
                    Source = game.ArtworkSource is { } artwork ? _images.Convert(artwork, typeof(ImageSource), 120, System.Globalization.CultureInfo.CurrentCulture) as ImageSource : null,
                    Stretch = Stretch.UniformToFill
                };
                cover.Children.Add(image);
                DockPanel.SetDock(cover, Dock.Left);
                row.Children.Add(cover);
                var name = RawText(game.Title, 18);
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.Margin = new Thickness(0, 3, 12, 2);
                var played = RawText(game.PlaytimeLabel, 14);
                played.Opacity = .72;
                played.Margin = new Thickness(0, 0, 12, 0);
                var labels = new StackPanel();
                labels.Children.Add(name);
                labels.Children.Add(played);
                row.Children.Add(labels);
                if (UsesModernConsolePresentation)
                {
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 0) };
                    divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                    section.Children.Add(divider);
                }
                section.Children.Add(row);
            }
        }
        AddSectionCard(panel, section);
    }

    private void AddProfileAchievements(Panel panel, ProfileData data)
    {
        var section = new StackPanel();
        section.Children.Add(Text("Logros recientes", 24));
        if (data.RecentAchievements.Count == 0)
        {
            section.Children.Add(Text("No hay logros verificados recientes.", 17));
        }
        else
        {
            foreach (var achievement in data.RecentAchievements.Take(6))
            {
                var title = RawText(achievement.AchievementName, 18);
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, 2, 0, 0);
                var game = RawText(achievement.GameTitle + " · " + achievement.DetailLabel, 14);
                game.Opacity = .75;
                game.Margin = new Thickness(0, 0, 0, 10);
                section.Children.Add(title);
                section.Children.Add(game);
                if (UsesModernConsolePresentation)
                {
                    var divider = new Border { Height = 1, Margin = new Thickness(0, 0, 0, 8) };
                    divider.SetResourceReference(Border.BackgroundProperty, "LineBrush");
                    section.Children.Add(divider);
                }
            }
        }
        AddSectionCard(panel, section);
    }

    private void AddSectionCard(Panel panel, Panel content)
    {
        var card = new Border { Child = content, Padding = new Thickness(20, 14, 20, 12), Margin = new Thickness(0, 0, 0, 14), CornerRadius = new CornerRadius(8) };
        card.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        card.BorderThickness = new Thickness(1);
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
        panel.Children.Add(card);
    }

    private Border ProfileMessage(string message)
    {
        var text = Text(message, 18);
        text.Margin = new Thickness(0);
        var card = new Border { Child = text, Padding = new Thickness(18), Margin = new Thickness(0, 0, 0, 14), CornerRadius = new CornerRadius(8) };
        card.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        LauncherLess.Desktop.Presentation.ConsoleComponents.StyleSurface(card, UsesModernConsolePresentation);
        return card;
    }

    private async Task RemoveProfileAvatarAsync(Image avatar, TextBlock initials, TextBlock name, Button? removeButton = null)
    {
        await _store.DeletePreferencesAsync([ProfileAvatarKey]);
        try { if (File.Exists(ProfileAvatarPath)) File.Delete(ProfileAvatarPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        avatar.Source = null;
        avatar.Visibility = Visibility.Collapsed;
        initials.Text = GetProfileInitials(name.Text);
        initials.Visibility = Visibility.Visible;
        if (removeButton is not null) removeButton.IsEnabled = false;
    }

    private void ChooseProfileAvatar(Image avatar, TextBlock initials, Button removeAvatar)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Translate("Elige una imagen desde este PC"),
            Filter = LocalizationService.Translate("Imágenes") + " (*.png;*.jpg;*.jpeg;*.bmp;*.gif)|*.png;*.jpg;*.jpeg;*.bmp;*.gif",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;
        try { ShowProfileAvatarCrop(DecodeProfileImage(dialog.FileName), avatar, initials, removeAvatar); }
        catch (Exception error) { Fail(error); }
    }

    private void ShowProfileAvatarCrop(BitmapSource source, Image avatar, TextBlock initials, Button removeAvatar)
    {
        var baseScale = AvatarCropViewport / Math.Min(source.PixelWidth, source.PixelHeight);
        var zoom = 1d;
        var imageWidth = source.PixelWidth * baseScale;
        var imageHeight = source.PixelHeight * baseScale;
        var left = (AvatarCropViewport - imageWidth) / 2;
        var top = (AvatarCropViewport - imageHeight) / 2;
        var image = new Image { Source = source, Width = imageWidth, Height = imageHeight, Stretch = Stretch.Fill, RenderTransform = new TranslateTransform(left, top) };
        var crop = new Canvas
        {
            Width = AvatarCropViewport,
            Height = AvatarCropViewport,
            Clip = new EllipseGeometry(new Rect(0, 0, AvatarCropViewport, AvatarCropViewport)),
            Background = Brushes.Transparent,
            Cursor = Cursors.SizeAll
        };
        crop.Children.Add(image);

        var panel = new StackPanel();
        panel.Children.Add(Text("Ajustar encuadre", 30));
        var previewFrame = new Border { Child = crop, Width = AvatarCropViewport, Height = AvatarCropViewport, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 6) };
        previewFrame.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        panel.Children.Add(previewFrame);
        var instruction = Text("Pulsa y arrastra para ajustar la imagen.", 16);
        instruction.HorizontalAlignment = HorizontalAlignment.Center;
        panel.Children.Add(instruction);

        var zoomControls = new DockPanel { Margin = new Thickness(0, 4, 0, 10) };
        zoomControls.Children.Add(Text("Acercar imagen", 16));
        var slider = new Slider { Minimum = 1, Maximum = 3, Value = zoom, SmallChange = .05, LargeChange = .25, MinWidth = 240, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 0, 8) };
        zoomControls.Children.Add(slider);
        panel.Children.Add(zoomControls);
        var directions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        directions.Children.Add(RawButton("←", () => MoveCrop(-18, 0)));
        directions.Children.Add(RawButton("↑", () => MoveCrop(0, -18)));
        directions.Children.Add(RawButton("↓", () => MoveCrop(0, 18)));
        directions.Children.Add(RawButton("→", () => MoveCrop(18, 0)));
        panel.Children.Add(directions);
        var save = Button("Guardar imagen", () => _ = Safe(async () => await SaveProfileAvatarAsync(source, () => new Rect(left, top, imageWidth, imageHeight), avatar, initials, removeAvatar)));
        panel.Children.Add(save);

        var dragging = false;
        var previous = new Point();
        crop.MouseLeftButtonDown += (_, e) => { dragging = true; previous = e.GetPosition(crop); crop.CaptureMouse(); e.Handled = true; };
        crop.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var current = e.GetPosition(crop);
            MoveCrop(current.X - previous.X, current.Y - previous.Y);
            previous = current;
        };
        crop.MouseLeftButtonUp += (_, _) => { dragging = false; crop.ReleaseMouseCapture(); };
        slider.ValueChanged += (_, _) =>
        {
            var centerX = left + imageWidth / 2;
            var centerY = top + imageHeight / 2;
            zoom = slider.Value;
            imageWidth = source.PixelWidth * baseScale * zoom;
            imageHeight = source.PixelHeight * baseScale * zoom;
            left = centerX - imageWidth / 2;
            top = centerY - imageHeight / 2;
            ClampCrop();
        };
        ShowModal(panel);
        crop.Focusable = true;

        void MoveCrop(double dx, double dy)
        {
            left += dx;
            top += dy;
            ClampCrop();
        }

        void ClampCrop()
        {
            left = Math.Clamp(left, AvatarCropViewport - imageWidth, 0);
            top = Math.Clamp(top, AvatarCropViewport - imageHeight, 0);
            ((TranslateTransform)image.RenderTransform).X = left;
            ((TranslateTransform)image.RenderTransform).Y = top;
        }
    }

    private async Task SaveProfileAvatarAsync(BitmapSource source, Func<Rect> readCrop, Image avatar, TextBlock initials, Button removeAvatar)
    {
        var target = ProfileAvatarPath;
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".avatar-" + Guid.NewGuid().ToString("N") + ".png");
        var previous = Path.Combine(directory, ".avatar-" + Guid.NewGuid().ToString("N") + ".bak");
        var hadPrevious = File.Exists(target);
        try
        {
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.PushTransform(new ScaleTransform(512 / AvatarCropViewport, 512 / AvatarCropViewport));
                drawing.PushClip(new EllipseGeometry(new Rect(0, 0, AvatarCropViewport, AvatarCropViewport)));
                drawing.DrawImage(source, readCrop());
                drawing.Pop();
                drawing.Pop();
            }
            var bitmap = new RenderTargetBitmap(512, 512, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                encoder.Save(output);
            var avatarSource = DecodeProfileImage(temp);

            if (hadPrevious) File.Copy(target, previous, overwrite: true);
            File.Move(temp, target, overwrite: true);
            await _store.SetPreferenceAsync(ProfileAvatarKey, ProfileAvatarRelativePath);
            avatar.Source = avatarSource;
            avatar.Visibility = Visibility.Visible;
            initials.Visibility = Visibility.Collapsed;
            removeAvatar.IsEnabled = true;
            Dismiss();
        }
        catch
        {
            if (File.Exists(previous)) File.Copy(previous, target, overwrite: true);
            else if (!hadPrevious && File.Exists(target)) File.Delete(target);
            throw;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
            if (File.Exists(previous)) File.Delete(previous);
        }
    }

    private static BitmapSource DecodeProfileImage(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0) throw new InvalidDataException("No se pudo leer la imagen seleccionada.");
        if (info.Length > AvatarInputLimitBytes) throw new InvalidDataException("La imagen supera el tamaño máximo de 20 MB.");
        var extension = Path.GetExtension(path);
        if (!new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("Selecciona una imagen JPG, PNG, BMP o GIF.");

        using (var metadata = File.OpenRead(path))
        {
            var decoder = BitmapDecoder.Create(metadata, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0) throw new InvalidDataException("No se pudo leer la imagen seleccionada.");
            var frame = decoder.Frames[0];
            if (frame.PixelWidth < 16 || frame.PixelHeight < 16 || frame.PixelWidth > 12_000 || frame.PixelHeight > 12_000
                || (long)frame.PixelWidth * frame.PixelHeight > 60_000_000)
                throw new InvalidDataException("La imagen es demasiado grande para el recorte.");
        }

        using var input = File.OpenRead(path);
        var loaded = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var normalized = new FormatConvertedBitmap(loaded, PixelFormats.Pbgra32, null, 0);
        normalized.Freeze();
        return normalized;
    }

    private string ProfileAvatarPath => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!, "profile", "avatar.png");
    private bool IsCurrentProfile(int generation) => !_closed && generation == _generation && _screen == "Perfil";
    private static string GetProfileInitials(string value) => string.Concat(value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(part => char.ToUpperInvariant(part[0])));
}
