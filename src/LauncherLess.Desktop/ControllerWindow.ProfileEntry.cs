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
using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;

namespace LauncherLess.Desktop;

public sealed partial class ControllerWindow
{
    private bool _consoleProfileEntryRequired = true;
    private bool _consoleProfileSigningIn;
    private bool _consoleProfileReloadRequired;
    private LocalProfileInfo? _consoleSelectedProfile;
    private static readonly string[] ConsoleAvatarStyles = ["pixel-art", "lorelei", "notionists"];
    private static readonly string[] ConsoleAvatarSeeds = ["orbit", "nova", "comet", "luna", "atlas", "vega"];

    private void AddConsoleProfileActions(Grid overlay)
    {
        var actions = new WrapPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(24, 0, 24, 38)
        };
        var labelCanvas = new Canvas { IsHitTestVisible = false };
        var focusedLabel = QuickMenuText("", 18);
        focusedLabel.Width = 260;
        focusedLabel.TextAlignment = TextAlignment.Center;
        focusedLabel.Opacity = 0;
        var labelSlide = new TranslateTransform();
        focusedLabel.RenderTransform = labelSlide;
        labelCanvas.Children.Add(focusedLabel);
        overlay.Children.Add(labelCanvas);
        Add("ConsoleEditProfile", "Perfil", () =>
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

    private void AddProfileNameKeyboard(Panel container, TextBox name)
    {
        var keys = new UniformGrid { Columns = 10, Margin = new Thickness(0, 0, 0, 12) };
        foreach (var character in "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789")
        {
            var letter = character.ToString();
            var key = RawButton(letter, () =>
            {
                if (name.Text.Length < name.MaxLength) name.Text += letter;
                name.CaretIndex = name.Text.Length;
            });
            key.Tag = "console-profile-name-key";
            key.MinHeight = 46;
            key.Margin = new Thickness(3);
            key.Padding = new Thickness(2);
            keys.Children.Add(key);
        }
        container.Children.Add(keys);
        var controls = new WrapPanel { Margin = new Thickness(3, 0, 0, 12) };
        controls.Children.Add(RawButton(LocalizationService.TranslateKey("ConsoleKeyboardSpace"), () =>
        {
            if (name.Text.Length < name.MaxLength) name.Text += " ";
        }));
        controls.Children.Add(RawButton(LocalizationService.TranslateKey("ConsoleKeyboardBackspace"), () =>
        {
            if (name.Text.Length > 0) name.Text = name.Text[..^1];
        }));
        container.Children.Add(controls);
    }

    private Func<BitmapSource?> AddConsoleAvatarPicker(StackPanel content, LocalProfileInfo? editing)
    {
        BitmapSource? selected = null;
        var heading = QuickMenuText(LocalizationService.TranslateKey("ConsoleChooseAvatar"), 22);
        heading.Margin = new Thickness(0, 4, 0, 12);
        content.Children.Add(heading);
        var choices = new UniformGrid { Columns = 6 };
        Button? selectedButton = null;
        foreach (var style in ConsoleAvatarStyles)
        foreach (var seed in ConsoleAvatarSeeds)
        {
            var bitmap = new BitmapImage(new Uri($"pack://application:,,,/Assets/Avatars/{style}-{seed}.png"));
            bitmap.Freeze();
            var button = RawButton(style + " · " + seed, () => { });
            button.MinHeight = 76;
            button.Margin = new Thickness(4);
            button.Padding = new Thickness(6);
            button.Content = new System.Windows.Shapes.Ellipse { Width = 64, Height = 64,
                Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill } };
            button.Click += (_, _) =>
            {
                if (selectedButton is not null) selectedButton.BorderThickness = new Thickness(0);
                selected = bitmap;
                selectedButton = button;
                button.SetResourceReference(BorderBrushProperty, "AccentBrush");
                button.BorderThickness = new Thickness(3);
            };
            choices.Children.Add(button);
            if (editing is null && selected is null)
            {
                selected = bitmap; selectedButton = button;
                button.SetResourceReference(BorderBrushProperty, "AccentBrush");
                button.BorderThickness = new Thickness(3);
            }
        }
        var scroll = new ScrollViewer { Content = choices, MaxHeight = Math.Clamp(Height * .32, 150, 280),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        content.Children.Add(scroll);
        var ownStatus = QuickMenuText("", 16);
        content.Children.Add(Button(LocalizationService.TranslateKey("ConsoleOwnAvatar"), () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif", CheckFileExists = true };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                if (new FileInfo(picker.FileName).Length > AvatarInputLimitBytes)
                    throw new InvalidOperationException(LocalizationService.TranslateKey("ConsoleAvatarTooLarge"));
                selected = DecodeProfileImage(picker.FileName);
                if (selectedButton is not null) selectedButton.BorderThickness = new Thickness(0);
                ownStatus.Text = Path.GetFileName(picker.FileName);
            }
            catch (Exception error) { ownStatus.Text = LocalizationService.Translate(error.Message); }
        }, translate: false));
        content.Children.Add(ownStatus);
        return () => selected;
    }

    private async Task SaveConsoleProfileIdentityAsync(LocalProfileInfo profile, string name, BitmapSource? image)
    {
        if (image is null) { await _store.UpdateLocalProfileIdentityAsync(profile.Id, name, null); return; }
        var side = Math.Min(image.PixelWidth, image.PixelHeight);
        var cropped = new CroppedBitmap(image, new Int32Rect((image.PixelWidth - side) / 2, (image.PixelHeight - side) / 2, side, side));
        var normalized = new TransformedBitmap(cropped, new ScaleTransform(256d / side, 256d / side));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(normalized));
        var relative = LocalProfileAvatarStorage.RelativePathFor(profile.Id);
        var target = LocalProfileAvatarStorage.GetFullPath(_store.DatabasePath, profile with { AvatarPath = relative }, createPath: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var previous = File.Exists(target) ? await File.ReadAllBytesAsync(target) : null;
        try
        {
            using (var output = File.Create(temporary)) encoder.Save(output);
            File.Move(temporary, target, overwrite: true);
            await _store.UpdateLocalProfileIdentityAsync(profile.Id, name, relative);
        }
        catch
        {
            if (previous is not null) await File.WriteAllBytesAsync(target, previous);
            else if (File.Exists(target)) File.Delete(target);
            throw;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private async Task EnterConsoleProfileAsync(string profileId)
    {
        if (_consoleProfileSigningIn || _modal is not Grid overlay) return;
        _consoleProfileSigningIn = true;
        overlay.IsEnabled = false;
        try
        {
            if (MotionEnabled)
            {
                foreach (var card in Descendants(overlay).OfType<Button>().Where(button => button.Tag is string tag && tag.StartsWith("quick-profile-")))
                {
                    var selected = Equals(card.Tag, "quick-profile-card:" + profileId);
                    if (!selected) card.BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(170)));
                }
            }
            var activeId = await _store.GetActiveLocalProfileIdAsync();
            _shell.Opacity = 0;
            _screen = "Inicio";
            _previewGame = null;
            _homeInfo.Children.Clear();
            if (activeId != profileId || _consoleProfileReloadRequired)
            {
                await _store.SwitchLocalProfileAsync(profileId);
                await ReloadAfterLocalProfileSwitchAsync();
                _consoleProfileReloadRequired = false;
            }
            else await GoCoreAsync("Inicio", useCurrentFilter: false);
            if (_closed) return;
            _consoleProfileEntryRequired = false;
            if (MotionEnabled)
            {
                var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(260));
                fade.Completed += (_, _) => completion.TrySetResult();
                overlay.BeginAnimation(OpacityProperty, fade);
                await Task.WhenAny(completion.Task, Task.Delay(320));
            }
            if (_closed) return;
            Dismiss();
            _shell.Opacity = 1;
            if (MotionEnabled)
            {
                var shift = new TranslateTransform(32, 0);
                _shell.RenderTransform = shift;
                var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
                _shell.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(420)) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
                shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(32, 0, TimeSpan.FromMilliseconds(420)) { EasingFunction = easing, FillBehavior = FillBehavior.Stop });
            }
        }
        catch
        {
            overlay.BeginAnimation(OpacityProperty, null);
            overlay.Opacity = 1; overlay.IsEnabled = true;
            _shell.Opacity = 1;
            throw;
        }
        finally { _consoleProfileSigningIn = false; }
        RestoreScreenFocusFallback();
        if (_focusedGame is { } id && _games.FirstOrDefault(game => game.Id == id) is { } game) Preview(game);
        _ = DiscoverCompatibilityAsync();
    }
}
