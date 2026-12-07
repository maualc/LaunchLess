using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Shared Console background picker section for Desktop profile editors (<see cref="StartupProfileWindow"/> and
/// <see cref="MainWindow"/>), using the same <see cref="ProfileLook"/> preferences model as Console.
/// </summary>
internal sealed class DesktopProfileBackgroundPicker
{
    public sealed record BackgroundChoice(string Id, string Label, string Kind, string Style);

    private readonly ComboBox _backgroundCombo;
    private readonly CheckBox _gameArtCheck;
    private readonly TextBlock _localFileLabel;
    private readonly List<BackgroundChoice> _choices = [];
    private string _localPath;
    private readonly ProfileLook _initial;

    public FrameworkElement Root { get; }

    private DesktopProfileBackgroundPicker(Window owner, ProfileLook initial)
    {
        _initial = initial;
        _localPath = initial.LocalPath;

        _choices.Add(new("theme-default", LocalizationService.TranslateKey("ProfileLookBackgroundTheme"), "ambient", ConsoleAmbientBackground.ThemeDefaultStyle));
        foreach (var gen in ConsoleThemeBackdrop.All)
            _choices.Add(new(gen, LocalizationService.TranslateKey(ConsoleThemeBackdrop.ResourceKey(gen)), "ambient", gen));
        _choices.Add(new("black-stars", LocalizationService.TranslateKey("ProfileLookBackgroundStars"), "ambient", "black-stars"));
        _choices.Add(new("black-waves", LocalizationService.TranslateKey("ProfileLookBackgroundBlackWaves"), "ambient", "black-waves"));
        _choices.Add(new("blue-waves", LocalizationService.TranslateKey("ProfileLookBackgroundBlueWaves"), "ambient", "blue-waves"));
        _choices.Add(new("pink-waves", LocalizationService.TranslateKey("ProfileLookBackgroundPinkWaves"), "ambient", "pink-waves"));
        _choices.Add(new("red-waves", LocalizationService.TranslateKey("ProfileLookBackgroundRedWaves"), "ambient", "red-waves"));
        _choices.Add(new("solid", LocalizationService.TranslateKey("ProfileLookBackgroundSolid"), "solid", initial.Style));
        _choices.Add(new("local", LocalizationService.TranslateKey("ProfileLookBackgroundLocal"), "local", initial.Style));
        foreach (var wp in ConsoleWallpapers.All)
        {
            var style = ConsoleWallpapers.Style(wp);
            _choices.Add(new(style, ConsoleWallpapers.Name(style), "ambient", style));
        }

        var stack = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        var label = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ProfileEditorBackgroundHeading"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        stack.Children.Add(label);

        var row = new DockPanel { LastChildFill = true };
        var browse = new Button
        {
            Content = LocalizationService.TranslateKey("ProfileLookBrowseImage"),
            MinHeight = 34,
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0)
        };
        browse.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);

        _backgroundCombo = new ComboBox
        {
            MinHeight = 34,
            DisplayMemberPath = nameof(BackgroundChoice.Label),
            ItemsSource = _choices
        };
        AutomationProperties.SetName(_backgroundCombo, LocalizationService.TranslateKey("ProfileEditorBackgroundHeading"));
        var selectedId = initial.Kind is "solid" or "local" ? initial.Kind : initial.Style;
        _backgroundCombo.SelectedItem = _choices.FirstOrDefault(c => c.Id == selectedId) ?? _choices[0];
        row.Children.Add(_backgroundCombo);
        stack.Children.Add(row);

        _localFileLabel = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 5, 0, 0),
            Text = string.IsNullOrWhiteSpace(_localPath) ? "" : Path.GetFileName(_localPath),
            Visibility = string.IsNullOrWhiteSpace(_localPath) ? Visibility.Collapsed : Visibility.Visible
        };
        _localFileLabel.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        stack.Children.Add(_localFileLabel);

        _gameArtCheck = new CheckBox
        {
            Content = LocalizationService.TranslateKey("ProfileLookGameArt"),
            IsChecked = initial.GameArt,
            FontSize = 13,
            Margin = new Thickness(0, 8, 0, 0)
        };
        stack.Children.Add(_gameArtCheck);

        browse.Click += (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = LocalizationService.Translate("Seleccionar imagen de fondo"),
                Filter = $"{LocalizationService.Translate("Imágenes")}|*.png;*.jpg;*.jpeg;*.bmp;*.webp",
                CheckFileExists = true
            };
            if (picker.ShowDialog(owner) != true) return;
            _localPath = Path.GetFullPath(picker.FileName);
            _localFileLabel.Text = Path.GetFileName(_localPath);
            _localFileLabel.Visibility = Visibility.Visible;
            _backgroundCombo.SelectedItem = _choices.First(c => c.Id == "local");
        };

        Root = stack;
    }

    public static async Task<DesktopProfileBackgroundPicker> CreateAsync(Window owner, LibraryStore store, LocalProfileInfo? profile, CancellationToken ct = default)
    {
        var initial = ProfileLook.NewProfile;
        if (profile is not null)
        {
            string[] keys =
            [
                "controller.appearance.linked", AppearancePaletteService.SurfaceKey, AppearancePaletteService.AccentKey,
                "controller.appearance.surface", "controller.appearance.accent", ConsoleAmbientBackground.PreferenceKey,
                "controller.background.mode", "controller.background.homeMode", "controller.background.localImage",
                ProfileLook.LocalVideoPreferenceKey
            ];
            var map = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var key in keys)
                map[key] = await store.GetLocalProfilePreferenceAsync(profile.Id, key, ct);
            initial = ProfileLook.FromPreferences(k => map.GetValueOrDefault(k));
        }
        return new DesktopProfileBackgroundPicker(owner, initial);
    }

    public IReadOnlyDictionary<string, string> BuildChangedPreferences(bool newProfile)
    {
        var selected = _backgroundCombo.SelectedItem as BackgroundChoice ?? _choices[0];
        var current = _initial with
        {
            Kind = selected.Kind,
            Style = selected.Kind == "ambient" ? selected.Style : _initial.Style,
            LocalPath = selected.Kind == "local" ? _localPath : _initial.LocalPath,
            GameArt = _gameArtCheck.IsChecked == true
        };
        // Only emit background keys (theme keys are saved by the Desktop palette picker).
        var all = current.ToPreferences(_initial, newProfile);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in all)
        {
            if (key.StartsWith("controller.background", StringComparison.Ordinal))
                result[key] = value;
        }
        return result;
    }
}
