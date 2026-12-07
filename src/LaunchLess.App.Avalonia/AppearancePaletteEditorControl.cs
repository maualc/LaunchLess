using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Full 10-role Appearance Palette Editor (9 surface roles + Accent) with visual miniature swatch tiles,
/// live app-wide preview, Canvas auto-derivation, and CRUD persistence for up to 24 custom user palettes.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed class AppearancePaletteEditorControl : StackPanel
{
    private sealed record PaletteChoice(string Surface, string Accent, string Name, bool IsUserMade = false)
    {
        public string Key => Surface + "|" + Accent;
    }

    private sealed class PaletteTileButton : Button
    {
        public const double FaceWidth = 132;
        public const double FaceHeight = 46;

        private readonly Border _face;
        private readonly Border _sidebarStrip;
        private readonly Border _canvasArea;
        private readonly Border _surfaceCard;
        private readonly TextBlock _sampleText;
        private readonly Border _mutedBar;
        private readonly Border _accentPill;
        private readonly TextBlock _caption;

        public PaletteChoice Choice { get; }

        public PaletteTileButton(PaletteChoice choice, IReadOnlyList<string> colors, string accent)
        {
            Choice = choice;
            Padding = new Thickness(5);
            Margin = new Thickness(0, 0, 6, 6);
            Background = Brushes.Transparent;
            BorderThickness = new Thickness(1);
            BorderBrush = Brushes.Transparent;
            CornerRadius = new CornerRadius(8);
            Cursor = new Cursor(StandardCursorType.Hand);

            _sidebarStrip = new Border { Width = 24 };
            _sampleText = new TextBlock
            {
                Text = "Aa",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            _mutedBar = new Border
            {
                Height = 3,
                Width = 24,
                CornerRadius = new CornerRadius(1.5),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            _accentPill = new Border
            {
                Width = 22,
                Height = 8,
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };

            var cardGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 4
            };
            var textStack = new StackPanel
            {
                Spacing = 3,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { _sampleText, _mutedBar }
            };
            Grid.SetColumn(textStack, 0);
            Grid.SetColumn(_accentPill, 1);
            cardGrid.Children.Add(textStack);
            cardGrid.Children.Add(_accentPill);

            _surfaceCard = new Border
            {
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 3),
                Margin = new Thickness(6, 5),
                Child = cardGrid
            };

            _canvasArea = new Border { Child = _surfaceCard };

            var miniUi = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            Grid.SetColumn(_sidebarStrip, 0);
            Grid.SetColumn(_canvasArea, 1);
            miniUi.Children.Add(_sidebarStrip);
            miniUi.Children.Add(_canvasArea);

            _face = new Border
            {
                Width = FaceWidth,
                Height = FaceHeight,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                BorderThickness = new Thickness(1),
                Child = miniUi
            };
            _face[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

            _caption = new TextBlock
            {
                Text = choice.Name,
                FontSize = 12,
                MaxWidth = FaceWidth,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            _caption[!TextBlock.ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

            Content = new StackPanel
            {
                Children = { _face, _caption }
            };

            ToolTip.SetTip(this, choice.Name);
            AutomationProperties.SetName(this, choice.Name);
            Paint(colors, accent);
        }

        public void Paint(IReadOnlyList<string> colors, string accent)
        {
            if (colors.Count < AppearancePaletteCore.SurfaceRoles.Count) return;
            _canvasArea.Background = CreateBrush(colors[0]);
            _sidebarStrip.Background = CreateBrush(colors[1]);
            _surfaceCard.Background = CreateBrush(colors[2]);
            _surfaceCard.BorderBrush = CreateBrush(colors[4]);
            _sampleText.Foreground = CreateBrush(colors[5]);
            _mutedBar.Background = CreateBrush(colors[6]);
            _accentPill.Background = CreateBrush(accent);
        }

        public void SetChosen(bool chosen)
        {
            _face.BorderThickness = new Thickness(chosen ? 2 : 1);
            _face[!Border.BorderBrushProperty] = this.GetResourceObservable(chosen ? "AccentBrush" : "LineBrush").ToBinding();
            _caption.FontWeight = chosen ? FontWeight.SemiBold : FontWeight.Normal;
        }
    }

    private static readonly string[] PaletteRoleKeys =
    [
        "DesktopPaletteRoleCanvas",
        "DesktopPaletteRoleSidebar",
        "DesktopPaletteRoleSurface",
        "DesktopPaletteRoleRaised",
        "DesktopPaletteRoleLine",
        "DesktopPaletteRoleText",
        "DesktopPaletteRoleMuted",
        "DesktopPaletteRoleHover",
        "DesktopPaletteRoleSelected",
        "DesktopPaletteRoleAccent"
    ];

    private static readonly (string Surface, string Accent, string LocKey, string Fallback)[] BuiltInPresets =
    [
        ("charcoal", "neutral", "UiPalettePresetCharcoal", "Charcoal"),
        ("oled", "blue", "UiPalettePresetOled", "OLED Black"),
        ("soft", "violet", "UiPalettePresetSoft", "Soft Dark"),
        ("midnight", "blue", "UiPalettePresetMidnight", "Midnight Blue"),
        ("warm", "amber", "UiPalettePresetWarm", "Warm Ember")
    ];

    private readonly LibraryStore _store;
    private readonly Window _ownerWindow;

    private readonly TextBlock _headingText;
    private readonly TextBlock _hintText;
    private readonly WrapPanel _tilePanel;
    private readonly TextBlock _colorsHeadingText;
    private readonly Button _autoDeriveBtn;
    private readonly List<PaletteTileButton> _tiles = [];
    private readonly List<(TextBox Box, Border Swatch, TextBlock Caption)> _colorFields = [];
    private readonly TextBlock _nameLabel;
    private readonly TextBox _nameBox;
    private readonly Button _saveChangesBtn;
    private readonly Button _saveNewBtn;
    private readonly Button _discardBtn;
    private readonly Button _deleteBtn;
    private readonly TextBlock _statusText;

    private string[] _draft = [];
    private bool _dirty;
    private bool _fieldsLoading;

    public event Action? PaletteChanged;

    public bool IsDirty => _dirty;

    public AppearancePaletteEditorControl(LibraryStore store, Window ownerWindow)
    {
        _store = store;
        _ownerWindow = ownerWindow;
        Spacing = 10;

        _headingText = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold };
        _hintText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _hintText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        _tilePanel = new WrapPanel { ItemSpacing = 2, LineSpacing = 4 };

        _colorsHeadingText = new TextBlock { FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _autoDeriveBtn = new Button { Padding = new Thickness(10, 5) };
        _autoDeriveBtn.Click += (_, _) => AutoDeriveFromCanvas();

        var colorsHeaderRow = new WrapPanel
        {
            ItemSpacing = 10,
            LineSpacing = 6,
            Margin = new Thickness(0, 6, 0, 2),
            Children = { _colorsHeadingText, _autoDeriveBtn }
        };

        var colorsWrap = new WrapPanel { ItemSpacing = 10, LineSpacing = 6 };
        var monoFont = new FontFamily("monospace, JetBrains Mono, Cascadia Mono, Consolas");
        for (var i = 0; i < PaletteRoleKeys.Length; i++)
        {
            var roleIndex = i;
            var row = new Grid
            {
                Width = 300,
                ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"),
                ColumnSpacing = 8,
                Margin = new Thickness(0, 0, 6, 4)
            };

            var swatch = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center
            };
            swatch[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
            Grid.SetColumn(swatch, 0);

            var box = new TextBox
            {
                Width = 96,
                MaxLength = 7,
                FontFamily = monoFont,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(box, 1);

            var caption = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(caption, 2);

            box.TextChanged += (_, _) => OnColorEdited(roleIndex, box.Text ?? "");
            box.LostFocus += (_, _) =>
            {
                if (roleIndex < _draft.Length && AppearancePaletteCore.NormalizeHex(box.Text) is null)
                    box.Text = _draft[roleIndex];
            };

            row.Children.Add(swatch);
            row.Children.Add(box);
            row.Children.Add(caption);

            _colorFields.Add((box, swatch, caption));
            colorsWrap.Children.Add(row);
        }

        _nameLabel = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        _nameBox = new TextBox { Width = 210, MaxLength = 32, VerticalAlignment = VerticalAlignment.Center };
        _nameBox.TextChanged += (_, _) => UpdateActions();

        _saveChangesBtn = new Button { Classes = { "accent" }, Padding = new Thickness(12, 6) };
        _saveChangesBtn.Click += async (_, _) => await SaveOwnPaletteAsync(asNew: false);

        _saveNewBtn = new Button { Padding = new Thickness(12, 6) };
        _saveNewBtn.Click += async (_, _) => await SaveOwnPaletteAsync(asNew: true);

        _discardBtn = new Button { Padding = new Thickness(12, 6) };
        _discardBtn.Click += (_, _) => DiscardDraft();

        _deleteBtn = new Button { Padding = new Thickness(12, 6) };
        _deleteBtn[!Button.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        _deleteBtn.Click += async (_, _) => await DeleteOwnPaletteAsync();

        var actionsWrap = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { _nameLabel, _nameBox, _saveChangesBtn, _saveNewBtn, _discardBtn, _deleteBtn }
        };

        _statusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _statusText[!TextBlock.ForegroundProperty] = this.GetResourceObservable("MutedBrush").ToBinding();

        Children.Add(_headingText);
        Children.Add(_hintText);
        Children.Add(_tilePanel);
        Children.Add(colorsHeaderRow);
        Children.Add(colorsWrap);
        Children.Add(actionsWrap);
        Children.Add(_statusText);

        ApplyLocalization();
        Refresh();
    }

    public void Refresh()
    {
        _dirty = false;
        _tilePanel.Children.Clear();
        _tiles.Clear();

        var userPalettes = AvaloniaAppearanceService.UserPalettes;
        var surface = AvaloniaAppearanceService.SurfacePalette;
        var accent = AvaloniaAppearanceService.AccentPalette;

        var choices = new List<PaletteChoice>();
        foreach (var user in userPalettes)
            choices.Add(new PaletteChoice(user.Key, user.Key, user.Name, IsUserMade: true));

        foreach (var preset in BuiltInPresets)
            choices.Add(new PaletteChoice(preset.Surface, preset.Accent, Loc.T(preset.LocKey, preset.Fallback)));

        foreach (var theme in AppearanceThemeCatalog.All)
            choices.Add(new PaletteChoice(theme.Key, theme.Key, theme.Name));

        if (!choices.Any(c => string.Equals(c.Surface, surface, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(c.Accent, accent, StringComparison.OrdinalIgnoreCase)))
        {
            choices.Insert(0, new PaletteChoice(surface, accent, Loc.T("ProfileEditorPaletteCurrent", "Current palette")));
        }

        foreach (var choice in choices)
        {
            var colors = AppearancePaletteCore.SurfaceColors(choice.Surface, userPalettes);
            var accentHex = AppearancePaletteCore.AccentColor(choice.Accent, userPalettes);
            var tile = new PaletteTileButton(choice, colors, accentHex);
            var isActive = string.Equals(choice.Surface, surface, StringComparison.OrdinalIgnoreCase)
                           && string.Equals(choice.Accent, accent, StringComparison.OrdinalIgnoreCase);
            tile.SetChosen(isActive);
            tile.Click += async (_, _) => await ChoosePaletteAsync(choice);
            _tiles.Add(tile);
            _tilePanel.Children.Add(tile);
        }

        var activeSurface = AppearancePaletteCore.SurfaceColors(surface, userPalettes);
        var activeAccent = AppearancePaletteCore.AccentColor(accent, userPalettes);
        _draft = [.. activeSurface, activeAccent];

        _fieldsLoading = true;
        try
        {
            for (var i = 0; i < _colorFields.Count && i < _draft.Length; i++)
            {
                _colorFields[i].Box.Text = _draft[i];
                _colorFields[i].Swatch.Background = CreateBrush(_draft[i]);
            }
            var own = AppearancePaletteCore.FindUser(surface, userPalettes);
            _nameBox.Text = own?.Name ?? SuggestedPaletteName();
        }
        finally
        {
            _fieldsLoading = false;
        }

        UpdateActions();
    }

    public void DiscardDraftIfDirty()
    {
        if (_dirty) DiscardDraft();
    }

    public void ApplyLocalization()
    {
        _headingText.Text = Loc.T("DesktopPaletteHeading", "Colour palette");
        _hintText.Text = Loc.T("DesktopPaletteHint", "Choose a palette, or change any of its colours below and save it as your own.");
        _colorsHeadingText.Text = Loc.T("DesktopPaletteColors", "Colours of the palette");
        _autoDeriveBtn.Content = Loc.T("UiPaletteAutoDerive", "Auto-derive surfaces from Canvas");
        AutomationProperties.SetName(_autoDeriveBtn, Loc.T("UiPaletteAutoDerive", "Auto-derive surfaces from Canvas"));

        var hexHint = Loc.T("DesktopPaletteHexHint", "A colour in #RRGGBB format");
        for (var i = 0; i < _colorFields.Count && i < PaletteRoleKeys.Length; i++)
        {
            var label = Loc.T(PaletteRoleKeys[i], PaletteRoleKeys[i]);
            _colorFields[i].Caption.Text = label;
            ToolTip.SetTip(_colorFields[i].Box, hexHint);
            AutomationProperties.SetName(_colorFields[i].Box, label);
        }

        var nameLabel = Loc.T("DesktopPaletteName", "Name");
        _nameLabel.Text = nameLabel;
        AutomationProperties.SetName(_nameBox, nameLabel);

        _saveChangesBtn.Content = Loc.T("DesktopPaletteSaveChanges", "Save changes");
        _saveNewBtn.Content = Loc.T("DesktopPaletteSaveNew", "Save as a new palette");
        _discardBtn.Content = Loc.T("DesktopPaletteDiscard", "Discard changes");
        _deleteBtn.Content = Loc.T("DesktopPaletteDelete", "Delete palette");

        if (!_dirty && _tiles.Count > 0)
            Refresh();
    }

    private async Task ChoosePaletteAsync(PaletteChoice choice)
    {
        try
        {
            await AvaloniaAppearanceService.SetPaletteAsync(_store, choice.Surface, choice.Accent);
            Refresh();
            _statusText.Text = "";
            PaletteChanged?.Invoke();
            _tiles.FirstOrDefault(t => string.Equals(t.Choice.Key, choice.Key, StringComparison.OrdinalIgnoreCase))?.Focus();
        }
        catch (Exception ex)
        {
            _statusText.Text = Loc.F("UiPaletteSaveFailed", "Could not save palette: {0}", ex.Message);
        }
    }

    private void OnColorEdited(int roleIndex, string text)
    {
        if (_fieldsLoading || roleIndex >= _draft.Length) return;
        if (AppearancePaletteCore.NormalizeHex(text) is not { } normalized) return;

        _colorFields[roleIndex].Swatch.Background = CreateBrush(normalized);
        if (string.Equals(_draft[roleIndex], normalized, StringComparison.Ordinal)) return;

        _draft[roleIndex] = normalized;
        _dirty = true;
        ApplyLiveDraftPreview();
        _statusText.Text = Loc.T("DesktopPaletteUnsaved", "The changes are only a preview until you save them.");
        UpdateActions();
    }

    private void AutoDeriveFromCanvas()
    {
        if (_draft.Length < 10) return;
        var derived = AppearancePaletteCore.BuildCustomPalette("preview", "Preview", _draft[0], _draft[9]);
        _fieldsLoading = true;
        try
        {
            for (var i = 0; i < 9 && i < derived.Surface.Length; i++)
            {
                _draft[i] = derived.Surface[i];
                _colorFields[i].Box.Text = _draft[i];
                _colorFields[i].Swatch.Background = CreateBrush(_draft[i]);
            }
            _draft[9] = derived.Accent;
            _colorFields[9].Box.Text = _draft[9];
            _colorFields[9].Swatch.Background = CreateBrush(_draft[9]);
        }
        finally
        {
            _fieldsLoading = false;
        }

        _dirty = true;
        ApplyLiveDraftPreview();
        _statusText.Text = Loc.T("UiPaletteAutoDerivedStatus", "Derived readable surfaces from the current Canvas colour (preview).");
        UpdateActions();
    }

    private void ApplyLiveDraftPreview()
    {
        if (_draft.Length < 10) return;
        var surfaces = _draft[..9];
        var accent = _draft[9];
        AvaloniaAppearanceService.ApplyExplicitPreview(surfaces, accent);
        _tiles.FirstOrDefault(t =>
                string.Equals(t.Choice.Surface, AvaloniaAppearanceService.SurfacePalette, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.Choice.Accent, AvaloniaAppearanceService.AccentPalette, StringComparison.OrdinalIgnoreCase))
            ?.Paint(surfaces, accent);
    }

    private void DiscardDraft()
    {
        _dirty = false;
        AvaloniaAppearanceService.Refresh();
        Refresh();
        _statusText.Text = "";
    }

    private void UpdateActions()
    {
        var own = AppearancePaletteCore.FindUser(AvaloniaAppearanceService.SurfacePalette, AvaloniaAppearanceService.UserPalettes);
        var trimmed = (_nameBox.Text ?? "").Trim();
        var named = trimmed.Length is >= 1 and <= 32;

        _saveChangesBtn.IsVisible = own is not null;
        _saveChangesBtn.IsEnabled = own is not null && named && (_dirty || !string.Equals(trimmed, own.Name, StringComparison.Ordinal));
        _saveNewBtn.IsEnabled = named && AvaloniaAppearanceService.UserPalettes.Count < AppearancePaletteCore.MaximumUserPalettes;
        _discardBtn.IsVisible = _dirty;
        _deleteBtn.IsVisible = own is not null;
    }

    private string SuggestedPaletteName()
    {
        var baseName = Loc.T("DesktopPaletteDefaultName", "My palette");
        var taken = AvaloniaAppearanceService.UserPalettes
            .Select(p => p.Name)
            .ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!taken.Contains(baseName)) return baseName;
        for (var n = 2; ; n++)
        {
            var candidate = $"{baseName} {n}";
            if (!taken.Contains(candidate)) return candidate;
        }
    }

    private async Task SaveOwnPaletteAsync(bool asNew)
    {
        if (_draft.Length < 10) return;
        var name = (_nameBox.Text ?? "").Trim();
        if (name.Length is < 1 or > 32)
        {
            _statusText.Text = Loc.T("UiPaletteNameRequired", "Enter a palette name between 1 and 32 characters.");
            return;
        }

        var palettes = AvaloniaAppearanceService.UserPalettes.ToList();
        var own = asNew ? null : AppearancePaletteCore.FindUser(AvaloniaAppearanceService.SurfacePalette, palettes);
        if (own is null && palettes.Count >= AppearancePaletteCore.MaximumUserPalettes)
        {
            _statusText.Text = Loc.T("DesktopPaletteLimit", "You have reached the limit of 24 palettes of your own. Delete one to save another.");
            return;
        }

        var palette = new UserPalette(
            own?.Id ?? Guid.NewGuid().ToString("N")[..12],
            name,
            _draft[..9],
            _draft[9]);

        if (own is null)
            palettes.Insert(0, palette);
        else
            palettes[palettes.FindIndex(item => item.Id == own.Id)] = palette;

        try
        {
            await AvaloniaAppearanceService.SaveUserPalettesAsync(_store, palettes);
            await AvaloniaAppearanceService.SetPaletteAsync(_store, palette.Key, palette.Key);
            Refresh();
            _statusText.Text = Loc.T("DesktopPaletteSaved", "The palette has been saved.");
            PaletteChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _statusText.Text = Loc.F("UiPaletteSaveFailed", "Could not save palette: {0}", ex.Message);
        }
    }

    private async Task DeleteOwnPaletteAsync()
    {
        var own = AppearancePaletteCore.FindUser(AvaloniaAppearanceService.SurfacePalette, AvaloniaAppearanceService.UserPalettes);
        if (own is null) return;

        var title = Loc.T("DesktopPaletteDelete", "Delete palette");
        var message = string.Format(
            Loc.T("DesktopPaletteDeleteConfirm", "Delete the palette “{0}”? Profiles that use it go back to the default palette."),
            own.Name);

        if (!await ConfirmDialog.ShowAsync(_ownerWindow, title, message, title, Loc.T("UiCancel", "Cancel"), isDestructive: true))
            return;

        try
        {
            var remaining = AvaloniaAppearanceService.UserPalettes.Where(p => p.Id != own.Id).ToArray();
            await AvaloniaAppearanceService.SaveUserPalettesAsync(_store, remaining);
            Refresh();
            _statusText.Text = "";
            PaletteChanged?.Invoke();
        }
        catch (Exception ex)
        {
            _statusText.Text = Loc.F("UiPaletteSaveFailed", "Could not save palette: {0}", ex.Message);
        }
    }

    private static SolidColorBrush CreateBrush(string hex) =>
        new(AvaloniaAppearanceService.ParseColor(hex));
}
