using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LauncherLess.Desktop.Presentation;

namespace LauncherLess.Desktop;

/// <summary>
/// The palettes of Settings › Appearance: the palette tiles (the user's own first), and below them every colour of the chosen palette.
/// Changing a colour previews it across the app; it is kept by saving it as a new palette (or over the user's own palette) and
/// dropped when the section is left without saving.
/// </summary>
public partial class MainWindow
{
    private static readonly string[] PaletteRoleLabels =
    [
        "DesktopPaletteRoleCanvas", "DesktopPaletteRoleSidebar", "DesktopPaletteRoleSurface", "DesktopPaletteRoleRaised", "DesktopPaletteRoleLine",
        "DesktopPaletteRoleText", "DesktopPaletteRoleMuted", "DesktopPaletteRoleHover", "DesktopPaletteRoleSelected", "DesktopPaletteRoleAccent"
    ];

    private readonly List<DesktopPaletteTile> _paletteTiles = [];
    private readonly List<(TextBox Box, Border Swatch)> _paletteColorFields = [];
    private string[] _paletteDraft = [];
    private bool _paletteDirty;
    private bool _paletteFieldsLoading;
    private bool _palettePanelHooked;
    private TextBox _paletteName = null!;
    private Button _paletteSaveNew = null!, _paletteSaveChanges = null!, _paletteDiscard = null!, _paletteDelete = null!;
    private TextBlock _paletteStatus = null!;
    private WrapPanel? _paletteTilePanel;

    /// <summary>Draws the palettes and the colours of the chosen one again (after loading or resetting the settings).</summary>
    private void RefreshAppearancePalettePanel()
    {
        var tilePanel = _paletteTilePanel ?? BuildAppearancePalettePanel();
        _paletteDirty = false;
        tilePanel.Children.Clear();
        _paletteTiles.Clear();
        var userPalettes = AppearancePaletteService.UserPalettes;
        var choices = DesktopPaletteCatalog.All(userPalettes).ToList();
        var surface = AppearancePaletteService.SurfacePalette;
        var accent = AppearancePaletteService.AccentPalette;
        if (!choices.Any(choice => choice.Surface == surface && choice.Accent == accent))
            choices.Insert(0, new DesktopPalette(surface, accent, LocalizationService.TranslateKey("ProfileEditorPaletteCurrent")));
        foreach (var choice in choices)
        {
            var tile = new DesktopPaletteTile(choice, AppearancePaletteService.SurfaceColors(choice.Surface), AppearancePaletteService.AccentColor(choice.Accent))
            {
                IsChosen = choice.Surface == surface && choice.Accent == accent
            };
            tile.Click += async (_, _) => await ChooseDesktopPaletteAsync(choice);
            _paletteTiles.Add(tile);
            tilePanel.Children.Add(tile);
        }
        _paletteDraft = [.. AppearancePaletteService.SurfaceColors(surface), AppearancePaletteService.AccentColor(accent)];
        _paletteFieldsLoading = true;
        try
        {
            for (var index = 0; index < _paletteColorFields.Count; index++)
            {
                _paletteColorFields[index].Box.Text = _paletteDraft[index];
                _paletteColorFields[index].Swatch.Background = DesktopPaletteTile.Brush(_paletteDraft[index]);
            }
            var own = AppearancePaletteService.FindUser(surface);
            _paletteName.Text = own?.Name ?? SuggestedPaletteName();
        }
        finally { _paletteFieldsLoading = false; }
        UpdatePaletteActions();
    }

    private WrapPanel BuildAppearancePalettePanel()
    {
        var panel = AppearancePalettePanel;
        panel.Children.Clear();
        panel.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("DesktopPaletteHeading"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 3) });
        var hint = new TextBlock { Text = LocalizationService.TranslateKey("DesktopPaletteHint"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(hint);
        var tilePanel = _paletteTilePanel = new WrapPanel();
        panel.Children.Add(tilePanel);

        panel.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("DesktopPaletteColors"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 6) });
        var colors = new WrapPanel();
        for (var index = 0; index < PaletteRoleLabels.Length; index++)
        {
            var role = index;
            var field = new Grid { Width = 300, Margin = new Thickness(0, 0, 12, 6) };
            field.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            field.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            field.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var swatch = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
            swatch.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            field.Children.Add(swatch);
            var label = LocalizationService.TranslateKey(PaletteRoleLabels[index]);
            var box = new TextBox { Width = 96, MaxLength = 7, Margin = new Thickness(8, 0, 10, 0), FontFamily = new FontFamily("Consolas, Segoe UI"), ToolTip = LocalizationService.TranslateKey("DesktopPaletteHexHint") };
            AutomationProperties.SetName(box, label);
            Grid.SetColumn(box, 1); field.Children.Add(box);
            var caption = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(caption, 2); field.Children.Add(caption);
            box.TextChanged += (_, _) => PaletteColorEdited(role, box.Text);
            box.LostKeyboardFocus += (_, _) => { if (role < _paletteDraft.Length && AppearancePaletteService.NormalizeHex(box.Text) is null) box.Text = _paletteDraft[role]; };
            _paletteColorFields.Add((box, swatch));
            colors.Children.Add(field);
        }
        panel.Children.Add(colors);

        var actions = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        actions.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("DesktopPaletteName"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) });
        _paletteName = new TextBox { Width = 200, MaxLength = 32, Margin = new Thickness(0, 0, 8, 6) };
        AutomationProperties.SetName(_paletteName, LocalizationService.TranslateKey("DesktopPaletteName"));
        _paletteName.TextChanged += (_, _) => UpdatePaletteActions();
        actions.Children.Add(_paletteName);
        _paletteSaveChanges = PaletteButton("DesktopPaletteSaveChanges", "PrimaryButton", async () => await SaveOwnPaletteAsync(asNew: false));
        _paletteSaveNew = PaletteButton("DesktopPaletteSaveNew", "SecondaryButton", async () => await SaveOwnPaletteAsync(asNew: true));
        _paletteDiscard = PaletteButton("DesktopPaletteDiscard", "SecondaryButton", () => { DiscardPaletteDraft(); return Task.CompletedTask; });
        _paletteDelete = PaletteButton("DesktopPaletteDelete", "SecondaryButton", DeleteOwnPaletteAsync);
        actions.Children.Add(_paletteSaveChanges);
        actions.Children.Add(_paletteSaveNew);
        actions.Children.Add(_paletteDiscard);
        actions.Children.Add(_paletteDelete);
        panel.Children.Add(actions);
        _paletteStatus = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        _paletteStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        panel.Children.Add(_paletteStatus);

        if (!_palettePanelHooked)
        {
            _palettePanelHooked = true;
            // leaving the section without saving gives the app its saved palette back
            panel.IsVisibleChanged += (_, args) => { if (args.NewValue is false && _paletteDirty) DiscardPaletteDraft(); };
        }
        return tilePanel;
    }

    private Button PaletteButton(string key, string style, Func<Task> action)
    {
        var button = new Button { Content = LocalizationService.TranslateKey(key), MinHeight = 34, Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 6) };
        button.SetResourceReference(StyleProperty, style);
        AutomationProperties.SetName(button, LocalizationService.TranslateKey(key));
        button.Click += async (_, _) => await action();
        return button;
    }

    private async Task ChooseDesktopPaletteAsync(DesktopPalette palette)
    {
        try
        {
            await AppearancePaletteService.SetPaletteAsync(_store, palette.Surface, palette.Accent);
            RefreshAppearancePalettePanel();
            _paletteStatus.Text = "";
            _paletteTiles.FirstOrDefault(tile => tile.Palette.Key == palette.Key)?.Focus();
        }
        catch (Exception error)
        {
            _paletteStatus.Text = LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message);
        }
    }

    private void PaletteColorEdited(int role, string text)
    {
        if (_paletteFieldsLoading || role >= _paletteDraft.Length || AppearancePaletteService.NormalizeHex(text) is not { } color) return;
        _paletteColorFields[role].Swatch.Background = DesktopPaletteTile.Brush(color);
        if (_paletteDraft[role] == color) return;
        _paletteDraft[role] = color;
        _paletteDirty = true;
        // the whole app shows the colour while it is being chosen
        AppearancePaletteService.ApplyColors(Application.Current.Resources, AppearancePaletteService.HighContrast || SystemParameters.HighContrast,
            _paletteDraft[..9], _paletteDraft[9]);
        _paletteTiles.FirstOrDefault(tile => tile.Palette.Surface == AppearancePaletteService.SurfacePalette && tile.Palette.Accent == AppearancePaletteService.AccentPalette)
            ?.Paint(_paletteDraft[..9], _paletteDraft[9]);
        _paletteStatus.Text = LocalizationService.TranslateKey("DesktopPaletteUnsaved");
        UpdatePaletteActions();
    }

    private void DiscardPaletteDraft()
    {
        AppearancePaletteService.Refresh();
        RefreshAppearancePalettePanel();
        _paletteStatus.Text = "";
    }

    private void UpdatePaletteActions()
    {
        var own = AppearancePaletteService.FindUser(AppearancePaletteService.SurfacePalette);
        var named = _paletteName.Text.Trim().Length is >= 1 and <= 32;
        _paletteSaveChanges.Visibility = own is not null ? Visibility.Visible : Visibility.Collapsed;
        _paletteSaveChanges.IsEnabled = own is not null && named && (_paletteDirty || _paletteName.Text.Trim() != own.Name);
        _paletteSaveNew.IsEnabled = named && AppearancePaletteService.UserPalettes.Count < AppearancePaletteService.MaximumUserPalettes;
        _paletteDiscard.Visibility = _paletteDirty ? Visibility.Visible : Visibility.Collapsed;
        _paletteDelete.Visibility = own is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private string SuggestedPaletteName()
    {
        var name = LocalizationService.TranslateKey("DesktopPaletteDefaultName");
        var taken = AppearancePaletteService.UserPalettes.Select(palette => palette.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!taken.Contains(name)) return name;
        for (var number = 2; ; number++)
            if (!taken.Contains($"{name} {number}")) return $"{name} {number}";
    }

    private async Task SaveOwnPaletteAsync(bool asNew)
    {
        var name = _paletteName.Text.Trim();
        if (name.Length is < 1 or > 32) { _paletteStatus.Text = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres."); return; }
        var palettes = AppearancePaletteService.UserPalettes.ToList();
        var own = asNew ? null : AppearancePaletteService.FindUser(AppearancePaletteService.SurfacePalette);
        if (own is null && palettes.Count >= AppearancePaletteService.MaximumUserPalettes)
        {
            _paletteStatus.Text = LocalizationService.TranslateKey("DesktopPaletteLimit");
            return;
        }
        var palette = new UserPalette(own?.Id ?? Guid.NewGuid().ToString("N")[..12], name, _paletteDraft[..9], _paletteDraft[9]);
        if (own is null) palettes.Insert(0, palette);
        else palettes[palettes.FindIndex(item => item.Id == own.Id)] = palette;
        try
        {
            await AppearancePaletteService.SaveUserPalettesAsync(_store, palettes);
            await AppearancePaletteService.SetPaletteAsync(_store, palette.Key, palette.Key);
            RefreshAppearancePalettePanel();
            _paletteStatus.Text = LocalizationService.TranslateKey("DesktopPaletteSaved");
        }
        catch (Exception error)
        {
            _paletteStatus.Text = LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message);
        }
    }

    private async Task DeleteOwnPaletteAsync()
    {
        if (AppearancePaletteService.FindUser(AppearancePaletteService.SurfacePalette) is not { } own) return;
        if (DialogService.Show(this, string.Format(LocalizationService.TranslateKey("DesktopPaletteDeleteConfirm"), own.Name),
                LocalizationService.TranslateKey("DesktopPaletteDelete"), AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes)
            return;
        try
        {
            // the app takes the default palette when the chosen one is deleted
            await AppearancePaletteService.SaveUserPalettesAsync(_store, AppearancePaletteService.UserPalettes.Where(palette => palette.Id != own.Id).ToArray());
            RefreshAppearancePalettePanel();
            _paletteStatus.Text = "";
        }
        catch (Exception error)
        {
            _paletteStatus.Text = LocalizationService.Format("No se pudo guardar el ajuste: {0}", error.Message);
        }
    }
}
