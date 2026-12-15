using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using Path = System.IO.Path;

namespace LaunchLess.App.Avalonia;

internal sealed record AppearanceWizardResult(
    bool Saved,
    string ProfileId,
    string SurfacePalette,
    string AccentPalette,
    string BackgroundStyle,
    string BackgroundImage,
    string BackgroundShading,
    string SteamBackgroundVideo,
    bool GameArtEnabled);

/// <summary>
/// Full 2-step Profile & Appearance Wizard and direct "Cambiar tema" screen for Linux (Avalonia),
/// matching Windows Console/Desktop parity across themes (dark, light, custom), generated motifs,
/// bundled & personal backgrounds, adaptive contrast, user avatar library, Steam sync, frames, and Steam backgrounds.
/// </summary>
internal sealed class AppearanceWizardWindow : Window
{
    private const int ThemeFocusDebounceMs = 120;
    private const int BackgroundFocusDebounceMs = 450;

    private readonly LibraryStore _store;
    private readonly LocalProfileInfo? _editingProfile;
    private readonly bool _quickThemeOnly;
    private readonly Func<string, string?> _steamAvatarCacheFinder;
    private readonly Action<ResolvedAppearancePalette, string, string?, string, string?>? _onLivePreview;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly ResolvedAppearancePalette _originalPalette;
    private readonly string _originalSurface;
    private readonly string _originalAccent;
    private readonly string _originalBackgroundStyle;
    private readonly string _originalBackgroundImage;
    private readonly string _originalShading;
    private readonly string _originalSteamVideo;
    private readonly bool _originalGameArt;

    private string _surface;
    private string _accent;
    private List<UserPalette> _userPalettes;
    private string _backgroundStyle;
    private string _backgroundImage;
    private string _shading;
    private string _steamVideo;
    private bool _gameArt;
    private string _personalFolder;

    private byte[]? _pendingStillAvatarBytes;
    private string? _pendingAnimatedGifPath;
    private AvatarCropMetadata? _pendingAvatarCrop;
    private string? _selectedUserAvatarHash;
    private bool _followSteamAvatar;
    private string? _selectedAvatarFramePath;
    private bool _avatarFrameChanged;
    private int _step; // 0 = Profile & Avatar, 1 = Theme & Background

    private readonly Grid _root;
    private readonly StackPanel _dotsPanel;
    private readonly Ellipse _dot0;
    private readonly Ellipse _dot1;
    private readonly TextBlock _headerTitle;
    private readonly ContentControl _stepHost;
    private readonly Button _backButton;
    private readonly Button _primaryButton;
    private readonly TextBlock _statusText;
    private readonly ConsoleSearchPanel _virtualKeyboard;
    private readonly Border _inlineOverlay;

    private TextBox? _nameBox;
    private ContentControl? _avatarPreviewHost;
    private WrapPanel? _userImagesPanel;
    private WrapPanel? _steamAvatarsPanel;
    private Button? _steamStaticAccountAvatarTile;
    private WrapPanel? _steamFramesPanel;
    private WrapPanel? _xboxAvatarsPanel;

    private AvaloniaConsoleBackdrop? _previewBackdrop;
    private TextBlock? _previewTitleText;
    private TextBlock? _previewSubtitleText;
    private Button? _previewPlayButton;
    private TextBlock? _previewPlayText;
    private TextBlock? _previewBackgroundLabel;
    private StackPanel? _previewPaletteStrip;
    private readonly List<Border> _previewMiniCards = [];
    private Button? _gameArtToggleButton;
    private WrapPanel? _darkThemesPanel;
    private WrapPanel? _lightThemesPanel;
    private WrapPanel? _backgroundItemsPanel;
    private readonly Dictionary<string, Button> _categoryButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _shadingButtons = new(StringComparer.Ordinal);
    private readonly List<(Button Button, Border Frame, Border CheckBadge, TextBlock Caption, string Style, string? ImagePath, AvaloniaConsoleBackdrop? LiveThumb)> _backgroundTiles = [];
    private string _activeBackgroundCategory = "included";
    private readonly DispatcherTimer _previewDebounceTimer = new();
    private Action? _pendingDebouncedPreview;
    private bool _saved;
    private bool _busy;

    private Window? _childDialog;
    private SteamCommunityItemCatalog? _steamCatalog;
    private readonly bool _ownsSteamCatalog;
    private XboxGamerpicCatalog? _xboxCatalog;

    public int CurrentStep => _step;
    public bool IsQuickThemeOnly => _quickThemeOnly;
    public bool HasProgressDots => _dotsPanel.IsVisible;
    public string SelectedSurface => _surface;
    public string SelectedAccent => _accent;
    public string SelectedBackgroundStyle => _backgroundStyle;
    public string SelectedBackgroundImage => _backgroundImage;
    public string SelectedShading => _shading;
    public string SelectedSteamVideo => _steamVideo;
    public bool GameArtPreviewEnabled => _gameArt;
    internal int SteamBackgroundTileCount => _activeBackgroundCategory == "steam" ? (_backgroundItemsPanel?.Children.Count ?? 0) : 0;
    internal int SteamAvatarTileCount => _steamAvatarsPanel?.Children.Count ?? 0;
    internal int SteamFrameTileCount => _steamFramesPanel?.Children.Count ?? 0;

    public AppearanceWizardWindow(
        LibraryStore store,
        LocalProfileInfo? profile,
        bool quickThemeOnly,
        IReadOnlyDictionary<string, string> initialPreferences,
        Func<string, string?>? steamAvatarCacheFinder = null,
        Action<ResolvedAppearancePalette, string, string?, string, string?>? onLivePreview = null,
        SteamCommunityItemCatalog? steamCatalogOverride = null)
    {
        _store = store;
        _editingProfile = profile;
        _quickThemeOnly = quickThemeOnly;
        _steamAvatarCacheFinder = steamAvatarCacheFinder ?? (_ => null);
        _onLivePreview = onLivePreview;
        _steamCatalog = steamCatalogOverride;
        _ownsSteamCatalog = steamCatalogOverride is null;

        _userPalettes = AppearancePaletteCore.ParseUserPalettes(initialPreferences.GetValueOrDefault(AppearancePaletteCore.UserPalettesKey)).ToList();
        _originalSurface = AppearancePaletteCore.NormalizeSurface(initialPreferences.GetValueOrDefault(AppearancePaletteCore.SurfaceKey), _userPalettes);
        _originalAccent = AppearancePaletteCore.NormalizeAccent(initialPreferences.GetValueOrDefault(AppearancePaletteCore.AccentKey), _userPalettes);
        _originalBackgroundStyle = ConsoleBackgroundCatalogCore.NormalizeStyle(initialPreferences.GetValueOrDefault(ConsoleBackgroundCatalogCore.PreferenceKey));
        _originalBackgroundImage = initialPreferences.GetValueOrDefault(ConsoleBackgroundCatalogCore.ImagePreferenceKey) ?? "";
        _originalShading = ConsoleBackgroundCatalogCore.NormalizeShading(initialPreferences.GetValueOrDefault(ConsoleBackgroundCatalogCore.ShadingPreferenceKey));
        _originalSteamVideo = initialPreferences.GetValueOrDefault(ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey) ?? "";
        _originalGameArt = !string.Equals(initialPreferences.GetValueOrDefault(ConsoleBackgroundCatalogCore.GameArtPreferenceKey), "false", StringComparison.OrdinalIgnoreCase);
        _originalPalette = AppearancePaletteCore.Resolve(_originalSurface, _originalAccent, _userPalettes, AvaloniaAppearanceService.HighContrast);

        _surface = _originalSurface;
        _accent = _originalAccent;
        _backgroundStyle = _originalBackgroundStyle;
        _backgroundImage = _originalBackgroundImage;
        _shading = _originalShading;
        _steamVideo = _originalSteamVideo;
        _gameArt = _originalGameArt;
        _personalFolder = PersonalBackgroundScannerCore.ResolveFolder(
            store.AppDataRoot,
            initialPreferences.GetValueOrDefault(PersonalBackgroundScannerCore.FolderPreferenceKey));
        _followSteamAvatar = string.Equals(initialPreferences.GetValueOrDefault(SteamAvatarSyncCore.FollowSteamAvatarKey), "true", StringComparison.OrdinalIgnoreCase);
        _selectedUserAvatarHash = initialPreferences.GetValueOrDefault(UserAvatarLibraryCore.SourceHashPreferenceKey);
        var storedFrame = initialPreferences.GetValueOrDefault(SteamAvatarSyncCore.AvatarFrameKey);
        if (!string.IsNullOrWhiteSpace(storedFrame))
        {
            var full = Path.IsPathRooted(storedFrame)
                ? storedFrame
                : Path.Combine(store.AppDataRoot, storedFrame.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full)) _selectedAvatarFramePath = full;
        }

        _step = quickThemeOnly ? 1 : 0;

        Title = quickThemeOnly
            ? LocalizationService.TranslateKey("ConsoleQuickChangeTheme")
            : profile is null
                ? LocalizationService.Translate("Crear perfil")
                : LocalizationService.TranslateKey("ProfileEditorTitle");
        Width = 1080;
        Height = 720;
        MinWidth = 820;
        MinHeight = 580;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _previewDebounceTimer.Tick += (_, _) =>
        {
            _previewDebounceTimer.Stop();
            var action = _pendingDebouncedPreview;
            _pendingDebouncedPreview = null;
            action?.Invoke();
        };

        _root = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 14
        };

        // Header + Progress Dots
        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _headerTitle = new TextBlock { FontSize = 24, FontWeight = FontWeight.SemiBold };
        headerRow.Children.Add(_headerTitle);

        _dot0 = new Ellipse { Width = 10, Height = 10 };
        _dot1 = new Ellipse { Width = 10, Height = 10 };
        _dotsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = !quickThemeOnly
        };
        _dotsPanel.Children.Add(_dot0);
        _dotsPanel.Children.Add(_dot1);
        Grid.SetColumn(_dotsPanel, 1);
        headerRow.Children.Add(_dotsPanel);
        _root.Children.Add(headerRow);

        _stepHost = new ContentControl();
        Grid.SetRow(_stepHost, 1);
        _root.Children.Add(_stepHost);

        // Footer
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10 };
        _statusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        footer.Children.Add(_statusText);

        _backButton = new Button { MinWidth = 110 };
        _backButton.Click += (_, _) => GoBackOrCancel();
        Grid.SetColumn(_backButton, 1);
        footer.Children.Add(_backButton);

        _primaryButton = new Button { MinWidth = 140, Classes = { "accent" } };
        _primaryButton.Click += async (_, _) => await AdvanceOrSaveAsync();
        Grid.SetColumn(_primaryButton, 2);
        footer.Children.Add(_primaryButton);
        Grid.SetRow(footer, 2);
        _root.Children.Add(footer);

        _virtualKeyboard = new ConsoleSearchPanel { IsVisible = false };
        _virtualKeyboard.Closed += text =>
        {
            _virtualKeyboard.IsVisible = false;
            if (text is not null && _nameBox is not null) _nameBox.Text = text;
            _nameBox?.Focus();
        };

        _inlineOverlay = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(180, 0, 0, 0)),
            Padding = new Thickness(32)
        };

        var outer = new Grid();
        outer.Children.Add(_root);
        outer.Children.Add(_virtualKeyboard);
        outer.Children.Add(_inlineOverlay);
        Content = outer;

        ApplyWindowTheme(CurrentResolvedPalette());
        RenderCurrentStep();
    }

    protected override void OnClosed(EventArgs e)
    {
        _previewDebounceTimer.Stop();
        _lifetime.Cancel();
        if (_ownsSteamCatalog) _steamCatalog?.Dispose();
        _xboxCatalog?.Dispose();
        _lifetime.Dispose();
        if (!_saved) RestoreOriginalLook();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_virtualKeyboard.IsVisible && e.Key == Key.Escape)
        {
            _virtualKeyboard.HandleGamepad(GamepadNavigationAction.Back);
            e.Handled = true;
            return;
        }
        if (_inlineOverlay.IsVisible && e.Key == Key.Escape)
        {
            _inlineOverlay.IsVisible = false;
            _inlineOverlay.Child = null;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape)
        {
            GoBackOrCancel();
            e.Handled = true;
            return;
        }
        if (_step == 1 && e.Key == Key.X && e.KeyModifiers == KeyModifiers.None && FocusManager?.GetFocusedElement() is not TextBox)
        {
            ToggleGameArtPreview();
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        if (_childDialog is AvaloniaImageBrowserWindow browser) { browser.HandleGamepad(action); return; }
        if (_childDialog is AvaloniaAvatarCropWindow cropper) { cropper.HandleGamepad(action); return; }
        if (_virtualKeyboard.IsVisible) { _virtualKeyboard.HandleGamepad(action); return; }
        if (_inlineOverlay.IsVisible)
        {
            if (action == GamepadNavigationAction.Back)
            {
                _inlineOverlay.IsVisible = false;
                _inlineOverlay.Child = null;
            }
            return;
        }

        switch (action)
        {
            case GamepadNavigationAction.Up:
                MoveWizardFocus(NavigationDirection.Up);
                break;
            case GamepadNavigationAction.Down:
                MoveWizardFocus(NavigationDirection.Down);
                break;
            case GamepadNavigationAction.Left:
                MoveWizardFocus(NavigationDirection.Left);
                break;
            case GamepadNavigationAction.Right:
                MoveWizardFocus(NavigationDirection.Right);
                break;
            case GamepadNavigationAction.Back:
                GoBackOrCancel();
                break;
            case GamepadNavigationAction.QuickMenu:
                _ = AdvanceOrSaveAsync();
                break;
            case GamepadNavigationAction.Search when _step == 0 && _nameBox is not null:
                _virtualKeyboard.IsVisible = true;
                _virtualKeyboard.Open(_nameBox.Text ?? "", LocalizationService.TranslateKey("StartupProfileName"), 32);
                break;
            case GamepadNavigationAction.Search when _step == 1:
                ToggleGameArtPreview();
                break;
            case GamepadNavigationAction.Play:
                if (FocusManager?.GetFocusedElement() is Button focused)
                    focused.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else
                    _ = AdvanceOrSaveAsync();
                break;
        }
    }

    private void MoveWizardFocus(NavigationDirection direction)
    {
        var candidates = new List<Control>();
        CollectFocusableControls(_root, candidates);
        if (candidates.Count == 0) return;

        var focused = FocusManager?.GetFocusedElement() as Control;
        if (focused is null || !candidates.Contains(focused))
        {
            candidates[0].Focus();
            candidates[0].BringIntoView();
            return;
        }

        var origin = focused.TranslatePoint(new Point(focused.Bounds.Width / 2, focused.Bounds.Height / 2), _root);
        if (origin is null) return;

        Control? best = null;
        var bestScore = double.MaxValue;
        foreach (var cand in candidates)
        {
            if (ReferenceEquals(cand, focused)) continue;
            var pt = cand.TranslatePoint(new Point(cand.Bounds.Width / 2, cand.Bounds.Height / 2), _root);
            if (pt is null) continue;
            var dx = pt.Value.X - origin.Value.X;
            var dy = pt.Value.Y - origin.Value.Y;
            var primary = direction switch
            {
                NavigationDirection.Up => -dy,
                NavigationDirection.Down => dy,
                NavigationDirection.Left => -dx,
                NavigationDirection.Right => dx,
                _ => 0
            };
            if (primary <= 4) continue;
            var secondary = direction is NavigationDirection.Up or NavigationDirection.Down ? Math.Abs(dx) : Math.Abs(dy);
            var score = primary + secondary * 2.5;
            if (score < bestScore)
            {
                bestScore = score;
                best = cand;
            }
        }

        if (best is not null)
        {
            best.Focus();
            best.BringIntoView();
        }
    }

    private static void CollectFocusableControls(Control? root, List<Control> results)
    {
        if (root is null || !root.IsVisible || !root.IsEnabled) return;
        if ((root is Button || root is TextBox) && root.Focusable && root.Bounds.Width > 0 && root.Bounds.Height > 0)
        {
            results.Add(root);
            return;
        }
        if (root is Panel panel)
        {
            foreach (var child in panel.Children)
                CollectFocusableControls(child, results);
        }
        else if (root is ContentControl { Content: Control content })
        {
            CollectFocusableControls(content, results);
        }
        else if (root is Decorator { Child: Control child })
        {
            CollectFocusableControls(child, results);
        }
    }

    internal ResolvedAppearancePalette CurrentResolvedPalette() =>
        AppearancePaletteCore.Resolve(_surface, _accent, _userPalettes, AvaloniaAppearanceService.HighContrast);

    internal void SelectTheme(string surface, string accent, bool immediate = true)
    {
        _surface = AppearancePaletteCore.NormalizeSurface(surface, _userPalettes);
        _accent = AppearancePaletteCore.NormalizeAccent(accent, _userPalettes);
        if (immediate)
        {
            _previewDebounceTimer.Stop();
            ApplyLiveLook();
        }
        else
        {
            ScheduleDebouncedPreview(ThemeFocusDebounceMs, ApplyLiveLook);
        }
    }

    internal void SelectBackground(string style, string? imagePath = null, string? steamVideo = null, bool immediate = true)
    {
        _backgroundStyle = ConsoleBackgroundCatalogCore.NormalizeStyle(style);
        _backgroundImage = imagePath ?? "";
        _steamVideo = steamVideo ?? "";
        UpdateBackgroundSelectionState();
        if (immediate)
        {
            _previewDebounceTimer.Stop();
            ApplyLiveLook();
        }
        else
        {
            ScheduleDebouncedPreview(BackgroundFocusDebounceMs, ApplyLiveLook);
        }
    }

    internal void SelectShading(string shading)
    {
        _shading = ConsoleBackgroundCatalogCore.NormalizeShading(shading);
        UpdateShadingSelectionState();
        ApplyLiveLook();
    }

    internal void ToggleGameArtPreview()
    {
        _gameArt = !_gameArt;
        UpdateGameArtToggleLabel();
        ApplyLiveLook();
    }

    internal void AddCustomPalette(string name, string canvasHex, string accentHex)
    {
        var id = "custom" + Guid.NewGuid().ToString("N")[..8];
        var custom = AppearancePaletteCore.BuildCustomPalette(id, name, canvasHex, accentHex);
        _userPalettes.RemoveAll(p => string.Equals(p.Name, custom.Name, StringComparison.OrdinalIgnoreCase));
        _userPalettes.Add(custom);
        if (_userPalettes.Count > AppearancePaletteCore.MaximumUserPalettes)
            _userPalettes = _userPalettes.TakeLast(AppearancePaletteCore.MaximumUserPalettes).ToList();
        SelectTheme(custom.Key, custom.Key, immediate: true);
        if (_step == 1) RebuildThemeGrids();
    }

    internal void CancelAndRestore()
    {
        _saved = false;
        RestoreOriginalLook();
        Close(null);
    }

    internal async Task<AppearanceWizardResult?> ApplyAndSaveAsync()
    {
        if (_busy) return null;
        var profileName = _nameBox?.Text?.Trim() ?? _editingProfile?.Name ?? "";
        if (!_quickThemeOnly && profileName.Length is < 1 or > 32)
        {
            _statusText.Text = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
            _nameBox?.Focus();
            return null;
        }

        _busy = true;
        _primaryButton.IsEnabled = _backButton.IsEnabled = false;
        _statusText.Text = "";
        try
        {
            var ct = _lifetime.Token;
            var target = _editingProfile;
            if (target is null)
                target = await _store.CreateLocalProfileAsync(profileName, ct);

            if (!_quickThemeOnly)
            {
                if (_pendingAnimatedGifPath is not null)
                {
                    await SteamAvatarSyncCore.SaveAnimatedAvatarFileAsync(_store, target, profileName, _pendingAnimatedGifPath, _pendingAvatarCrop, ct);
                }
                else if (_pendingStillAvatarBytes is not null)
                {
                    await SteamAvatarSyncCore.SaveStillAvatarFileAsync(_store, target, profileName, _pendingStillAvatarBytes, _pendingAvatarCrop, ct);
                }
                else if (!string.Equals(profileName, target.Name, StringComparison.Ordinal))
                {
                    await _store.UpdateLocalProfileIdentityAsync(target.Id, profileName, null, ct);
                }
            }

            var prefs = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AppearancePaletteCore.SurfaceKey] = _surface,
                [AppearancePaletteCore.AccentKey] = _accent,
                [AppearancePaletteCore.UserPalettesKey] = AppearancePaletteCore.SerializeUserPalettes(_userPalettes),
                [ConsoleBackgroundCatalogCore.PreferenceKey] = _backgroundStyle,
                [ConsoleBackgroundCatalogCore.ImagePreferenceKey] = _backgroundImage,
                [ConsoleBackgroundCatalogCore.ShadingPreferenceKey] = _shading,
                [ConsoleBackgroundCatalogCore.SteamVideoPreferenceKey] = _steamVideo,
                [ConsoleBackgroundCatalogCore.GameArtPreferenceKey] = _gameArt ? "true" : "false",
                [PersonalBackgroundScannerCore.FolderPreferenceKey] = _personalFolder
            };

            if (!_quickThemeOnly)
            {
                prefs[SteamAvatarSyncCore.FollowSteamAvatarKey] = _followSteamAvatar ? "true" : "false";
                if (_selectedUserAvatarHash is not null)
                    prefs[UserAvatarLibraryCore.SourceHashPreferenceKey] = _selectedUserAvatarHash;
                if (_avatarFrameChanged)
                    await SteamAvatarSyncCore.SetAvatarFrameAsync(_store, target.Id, _selectedAvatarFramePath, ct);
            }

            await _store.SetLocalProfilePreferencesAsync(target.Id, prefs, ct);
            var activeId = await _store.GetActiveLocalProfileIdAsync(ct);
            if (string.Equals(activeId, target.Id, StringComparison.Ordinal))
            {
                AvaloniaAppearanceService.ApplyInMemory(_surface, _accent, AvaloniaAppearanceService.HighContrast, _userPalettes);
            }

            _saved = true;
            var result = new AppearanceWizardResult(true, target.Id, _surface, _accent, _backgroundStyle, _backgroundImage, _shading, _steamVideo, _gameArt);
            Close(result);
            return result;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _statusText.Text = error.Message;
            _busy = false;
            _primaryButton.IsEnabled = _backButton.IsEnabled = true;
            return null;
        }
    }

    private void ScheduleDebouncedPreview(int milliseconds, Action callback)
    {
        _previewDebounceTimer.Stop();
        _pendingDebouncedPreview = callback;
        _previewDebounceTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _previewDebounceTimer.Start();
    }

    private void ApplyLiveLook()
    {
        var palette = CurrentResolvedPalette();
        ApplyWindowTheme(palette);
        if (_previewBackdrop is not null)
        {
            _ = _previewBackdrop.ConfigureAsync(palette, _backgroundStyle, string.IsNullOrWhiteSpace(_backgroundImage) ? null : _backgroundImage, _shading, _lifetime.Token);
        }
        if (_previewTitleText is not null)
            _previewTitleText.Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush");
        if (_previewSubtitleText is not null)
            _previewSubtitleText.Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush");
        if (_previewPlayButton is not null)
        {
            _previewPlayButton.Background = AvaloniaAppearanceService.Brush(palette, "PlayBrush");
            _previewPlayButton.Foreground = AvaloniaAppearanceService.Brush(palette, "PlayTextBrush");
        }
        if (_previewPlayText is not null)
            _previewPlayText.Foreground = AvaloniaAppearanceService.Brush(palette, "PlayTextBrush");
        if (_previewBackgroundLabel is not null)
        {
            _previewBackgroundLabel.Text = CurrentBackgroundDisplayName();
            _previewBackgroundLabel.Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush");
        }
        RefreshPreviewPaletteStrip(palette);
        RefreshPreviewMiniCards(palette);
        RefreshLiveBackgroundThumbnails(palette);
        UpdateBackgroundSelectionState();
        UpdateCategoryTabStates();
        UpdateShadingSelectionState();
        _onLivePreview?.Invoke(palette, _backgroundStyle, string.IsNullOrWhiteSpace(_backgroundImage) ? null : _backgroundImage, _shading, string.IsNullOrWhiteSpace(_steamVideo) ? null : _steamVideo);
    }

    private void RestoreOriginalLook()
    {
        AvaloniaAppearanceService.ApplyInMemory(_originalSurface, _originalAccent, AvaloniaAppearanceService.HighContrast, _userPalettes);
        _onLivePreview?.Invoke(_originalPalette, _originalBackgroundStyle, string.IsNullOrWhiteSpace(_originalBackgroundImage) ? null : _originalBackgroundImage, _originalShading, string.IsNullOrWhiteSpace(_originalSteamVideo) ? null : _originalSteamVideo);
    }

    private void ApplyWindowTheme(ResolvedAppearancePalette palette)
    {
        AvaloniaAppearanceService.ApplyToWindow(this, palette);
        _headerTitle.Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush");
        _statusText.Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush");
        var activeDot = AvaloniaAppearanceService.Brush(palette, "AccentBrush");
        var idleDot = AvaloniaAppearanceService.Brush(palette, "LineBrush");
        _dot0.Fill = _step == 0 ? activeDot : idleDot;
        _dot1.Fill = _step == 1 ? activeDot : idleDot;
    }

    private void GoBackOrCancel()
    {
        if (!_quickThemeOnly && _step == 1)
        {
            _step = 0;
            RenderCurrentStep();
            return;
        }
        CancelAndRestore();
    }

    private async Task AdvanceOrSaveAsync()
    {
        if (_step == 0 && !_quickThemeOnly)
        {
            var text = _nameBox?.Text?.Trim() ?? "";
            if (text.Length is < 1 or > 32)
            {
                _statusText.Text = LocalizationService.Translate("Escribe un nombre de 1 a 32 caracteres.");
                _nameBox?.Focus();
                return;
            }
            _statusText.Text = "";
            _step = 1;
            RenderCurrentStep();
            return;
        }
        await ApplyAndSaveAsync();
    }

    private void RenderCurrentStep()
    {
        var palette = CurrentResolvedPalette();
        ApplyWindowTheme(palette);
        if (_step == 0)
        {
            _headerTitle.Text = _editingProfile is null
                ? LocalizationService.Translate("Crear perfil")
                : LocalizationService.TranslateKey("ProfileEditorTitle");
            _backButton.Content = LocalizationService.TranslateKey("ProfileEditorCancel");
            _primaryButton.Content = LocalizationService.TranslateKey("ConsoleWizardNext");
            _stepHost.Content = BuildProfileStep(palette);
            _ = LoadOnlineAvatarsAndFramesAsync();
        }
        else
        {
            _headerTitle.Text = _quickThemeOnly
                ? LocalizationService.TranslateKey("ConsoleQuickChangeTheme")
                : LocalizationService.TranslateKey("ConsoleWizardLookStep");
            _backButton.Content = _quickThemeOnly
                ? LocalizationService.TranslateKey("ProfileEditorCancel")
                : LocalizationService.TranslateKey("ConsoleWizardBack");
            _primaryButton.Content = LocalizationService.TranslateKey("ProfileEditorSave");
            _stepHost.Content = BuildThemeAndBackgroundStep(palette);
            ApplyLiveLook();
        }
    }

    // ---- Step 1: Profile name, Avatar, "Tus imágenes", Steam sync, Steam frames, Xbox gamerpics ----
    private Control BuildProfileStep(ResolvedAppearancePalette palette)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("260,*"),
            ColumnSpacing = 22
        };

        // Left column: avatar preview + name + local file + follow Steam
        var left = new StackPanel { Spacing = 12 };
        _avatarPreviewHost = new ContentControl { HorizontalAlignment = HorizontalAlignment.Center };
        RefreshAvatarPreview(palette);
        left.Children.Add(_avatarPreviewHost);

        left.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("StartupProfileName"),
            FontWeight = FontWeight.SemiBold
        });
        _nameBox = new TextBox
        {
            Text = _nameBox?.Text ?? _editingProfile?.Name ?? "",
            MaxLength = 32,
            PlaceholderText = LocalizationService.TranslateKey("StartupProfileName")
        };
        left.Children.Add(_nameBox);

        var pickLocalBtn = new Button { Content = LocalizationService.TranslateKey("ProfileEditorChoosePicture") };
        pickLocalBtn.Click += async (_, _) => await PickLocalAvatarAsync();
        left.Children.Add(pickLocalBtn);
        grid.Children.Add(left);

        // Right column: scrollable avatar galleries
        var rightStack = new StackPanel { Spacing = 16 };

        // 1. Tus imágenes
        rightStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleUserAvatarLibraryTitle"), palette));
        _userImagesPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        RebuildUserAvatarGallery(palette);
        rightStack.Children.Add(_userImagesPanel);

        // 2. Steam account / animated avatars
        rightStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleSteamAvatarsTitle"), palette));
        _steamAvatarsPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        _steamStaticAccountAvatarTile = null;
        rightStack.Children.Add(_steamAvatarsPanel);

        // 3. Steam avatar frames (class 14)
        rightStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleSteamAvatarFramesTitle"), palette));
        _steamFramesPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        var noFrameIcon = new global::Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M12,3 A9,9 0 1 0 12,21 A9,9 0 1 0 12,3 M5.64,5.64 L18.36,18.36"),
            Width = 24,
            Height = 24,
            Margin = new Thickness(0),
            Stretch = Stretch.Uniform,
            Stroke = AvaloniaAppearanceService.Brush(palette, "MutedBrush", "#B3B3B3"),
            StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var noFrame = new Button
        {
            Width = 66,
            Height = 66,
            MinWidth = 66,
            MinHeight = 66,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(33),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = noFrameIcon
        };
        ToolTip.SetTip(noFrame, LocalizationService.TranslateKey("ConsoleSteamAvatarFrameNone"));
        noFrame.Click += (_, _) =>
        {
            _selectedAvatarFramePath = null;
            _avatarFrameChanged = true;
            RefreshAvatarPreview(CurrentResolvedPalette());
        };
        _steamFramesPanel.Children.Add(noFrame);
        rightStack.Children.Add(_steamFramesPanel);

        // 4. Xbox gamerpics
        rightStack.Children.Add(SectionLabel("Xbox", palette));
        _xboxAvatarsPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        rightStack.Children.Add(_xboxAvatarsPanel);

        // 5. Built-in avatars (last section)
        rightStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleBuiltInAvatarsTitle"), palette));
        var builtInPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 8 };
        foreach (var style in AvaloniaAvatarHelper.BuiltInAvatarStyles)
        {
            foreach (var seed in ConsoleBackgroundCatalogCore.BuiltInAvatarSeeds)
            {
                var capturedStyle = style;
                var capturedSeed = seed;
                var bmp = AvaloniaAvatarHelper.LoadBuiltInAvatarBitmap(capturedStyle, capturedSeed, 96);
                if (bmp is null) continue;
                var btn = CreateAvatarTile($"{capturedStyle}-{capturedSeed}", bmp, () =>
                {
                    var bytes = AvaloniaAvatarHelper.LoadBuiltInAvatarBytes(capturedStyle, capturedSeed);
                    if (bytes is null) return;
                    _pendingStillAvatarBytes = bytes;
                    _pendingAnimatedGifPath = null;
                    _pendingAvatarCrop = null;
                    _selectedUserAvatarHash = null;
                    _followSteamAvatar = false;
                    RefreshAvatarPreview(CurrentResolvedPalette());
                });
                builtInPanel.Children.Add(btn);
            }
        }
        rightStack.Children.Add(builtInPanel);

        var rightScroll = new ScrollViewer { Content = rightStack };
        Grid.SetColumn(rightScroll, 1);
        grid.Children.Add(rightScroll);
        return grid;
    }

    private void RebuildUserAvatarGallery(ResolvedAppearancePalette palette)
    {
        if (_userImagesPanel is null) return;
        _userImagesPanel.Children.Clear();
        var entries = UserAvatarLibraryCore.List(_store.AppDataRoot);
        if (entries.Count == 0)
        {
            _userImagesPanel.Children.Add(new TextBlock
            {
                Text = LocalizationService.TranslateKey("ConsoleUserAvatarLibraryEmpty"),
                Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush"),
                FontSize = 12.5
            });
            return;
        }
        foreach (var entry in entries)
        {
            var bmp = AvaloniaAvatarHelper.LoadFileBitmap(entry.FullPath, 96);
            var container = new StackPanel { Spacing = 4, Width = 78 };
            var selectBtn = CreateAvatarTile(entry.OriginalName, bmp, () =>
            {
                if (entry.IsAnimated)
                {
                    _pendingAnimatedGifPath = entry.FullPath;
                    _pendingStillAvatarBytes = null;
                }
                else
                {
                    _pendingStillAvatarBytes = File.ReadAllBytes(entry.FullPath);
                    _pendingAnimatedGifPath = null;
                }
                _pendingAvatarCrop = null;
                _selectedUserAvatarHash = entry.Hash;
                _followSteamAvatar = false;
                RefreshAvatarPreview(CurrentResolvedPalette());
            }, entry.IsAnimated ? entry.FullPath : null);
            var deleteBtn = new Button
            {
                Content = "✕",
                FontSize = 11,
                Padding = new Thickness(6, 2),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            ToolTip.SetTip(deleteBtn, LocalizationService.TranslateKey("ConsoleUserAvatarDelete"));
            deleteBtn.Click += async (_, _) => await RequestDeleteUserAvatarAsync(entry);
            container.Children.Add(selectBtn);
            container.Children.Add(deleteBtn);
            _userImagesPanel.Children.Add(container);
        }
    }

    private async Task RequestDeleteUserAvatarAsync(UserAvatarEntry entry)
    {
        var usingProfile = await UserAvatarLibraryCore.FindUsingProfileNameAsync(_store, entry.Hash, _lifetime.Token);
        if (usingProfile is not null)
        {
            _statusText.Text = string.Format(LocalizationService.TranslateKey("ConsoleUserAvatarInUse"), usingProfile);
            return;
        }

        var palette = CurrentResolvedPalette();
        var card = new Border
        {
            Background = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20),
            MaxWidth = 420,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ConsoleUserAvatarDeleteConfirmTitle"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush")
        });
        stack.Children.Add(new TextBlock
        {
            Text = entry.OriginalName,
            TextWrapping = TextWrapping.Wrap,
            Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush")
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = LocalizationService.TranslateKey("ProfileEditorCancel") };
        cancel.Click += (_, _) => { _inlineOverlay.IsVisible = false; _inlineOverlay.Child = null; };
        var confirm = new Button { Content = LocalizationService.TranslateKey("ConsoleUserAvatarDelete"), Classes = { "accent" } };
        confirm.Click += async (_, _) =>
        {
            _inlineOverlay.IsVisible = false;
            _inlineOverlay.Child = null;
            var (deleted, blocker) = await UserAvatarLibraryCore.TryDeleteAsync(_store, entry.Hash, _lifetime.Token);
            if (!deleted && blocker is not null)
                _statusText.Text = string.Format(LocalizationService.TranslateKey("ConsoleUserAvatarInUse"), blocker);
            else
                RebuildUserAvatarGallery(CurrentResolvedPalette());
        };
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        stack.Children.Add(actions);
        card.Child = stack;
        _inlineOverlay.Child = card;
        _inlineOverlay.IsVisible = true;
    }

    private async Task PickLocalAvatarAsync()
    {
        var browser = new AvaloniaImageBrowserWindow(ImageBrowserMode.PickImage, _store.AppDataRoot, allowGif: true, palette: CurrentResolvedPalette());
        _childDialog = browser;
        string? picked;
        try { picked = await browser.ShowDialog<string?>(this); }
        finally { _childDialog = null; }
        if (string.IsNullOrWhiteSpace(picked) || !File.Exists(picked)) return;

        var cropper = new AvaloniaAvatarCropWindow(picked, null, CurrentResolvedPalette());
        _childDialog = cropper;
        AvatarCropMetadata? crop;
        try { crop = await cropper.ShowDialog<AvatarCropMetadata?>(this); }
        finally { _childDialog = null; }
        if (crop is null) return;

        var bytes = await File.ReadAllBytesAsync(picked, _lifetime.Token);
        var isAnimated = UserAvatarLibraryCore.HasMultipleGifFrames(bytes);
        var saved = await UserAvatarLibraryCore.AddFileAsync(_store.AppDataRoot, picked, Path.GetFileName(picked), isAnimated, _lifetime.Token);

        _selectedUserAvatarHash = saved.Hash;
        _pendingAvatarCrop = crop.IsIdentity ? null : crop;
        if (isAnimated)
        {
            _pendingAnimatedGifPath = saved.FullPath;
            _pendingStillAvatarBytes = null;
        }
        else
        {
            _pendingStillAvatarBytes = bytes;
            _pendingAnimatedGifPath = null;
        }
        _followSteamAvatar = false;
        RebuildUserAvatarGallery(CurrentResolvedPalette());
        RefreshAvatarPreview(CurrentResolvedPalette());
    }

    private async Task RefreshSteamFollowImmediatelyAsync()
    {
        if (_editingProfile is null) return;
        try
        {
            var policy = await new MediaPolicyService(_store).LoadAsync(_lifetime.Token);
            await SteamAvatarSyncCore.SetFollowSteamAvatarAsync(_store, _editingProfile.Id, true, ct: _lifetime.Token);
            var updated = await SteamAvatarSyncCore.SyncIfDueAsync(
                _store,
                _editingProfile,
                policy,
                token => SteamAvatarSyncCore.ResolveBasicSteamIdAsync(_store, token),
                _steamAvatarCacheFinder,
                gif => SteamAvatarSyncCore.SaveAnimatedAvatarFileAsync(_store, _editingProfile, _editingProfile.Name, gif, null, _lifetime.Token),
                async bytes =>
                {
                    await SteamAvatarSyncCore.SaveStillAvatarFileAsync(_store, _editingProfile, _editingProfile.Name, bytes, null, _lifetime.Token);
                    return true;
                },
                force: true,
                ct: _lifetime.Token);
            if (updated)
                Dispatcher.UIThread.Post(() => RefreshAvatarPreview(CurrentResolvedPalette()));
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    private async Task LoadOnlineAvatarsAndFramesAsync()
    {
        try
        {
            var ct = _lifetime.Token;
            var steamId = await SteamAvatarSyncCore.ResolveBasicSteamIdAsync(_store, ct);
            var policy = await new MediaPolicyService(_store).LoadAsync(ct);
            var allowOnline = policy.Images.NetworkMode != MediaNetworkMode.Off && policy.Images.AllowPersistentDownloads;

            if (!string.IsNullOrEmpty(steamId) && _steamAvatarCacheFinder(steamId) is { } cachedAvatar && File.Exists(cachedAvatar))
            {
                var bmp = AvaloniaAvatarHelper.LoadFileBitmap(cachedAvatar, 96);
                if (bmp is not null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_steamAvatarsPanel is null) return;
                        var tile = CreateAvatarTile(LocalizationService.TranslateKey("ConsoleSteamAccountAvatar"), bmp, () =>
                        {
                            _pendingStillAvatarBytes = File.ReadAllBytes(cachedAvatar);
                            _pendingAnimatedGifPath = null;
                            _pendingAvatarCrop = null;
                            RefreshAvatarPreview(CurrentResolvedPalette());
                        });
                        _steamStaticAccountAvatarTile = tile;
                        _steamAvatarsPanel.Children.Insert(0, tile);
                    });
                }
            }

            if (!allowOnline) return;

            var cacheDir = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            _steamCatalog ??= new SteamCommunityItemCatalog(cacheDir);
            _xboxCatalog ??= new XboxGamerpicCatalog(cacheDir);

            // Run Steam and Xbox avatar catalogs in parallel so one failure/slowness never blocks the other.
            await Task.WhenAll(
                LoadSteamAvatarsAndFramesAsync(steamId, ct),
                LoadXboxGamerpicsAsync(ct)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    private async Task LoadSteamAvatarsAndFramesAsync(string? steamId, CancellationToken ct)
    {
        if (_steamCatalog is not { } steamCatalog) return;
        var seenAvatars = new HashSet<string>(StringComparer.Ordinal);
        var seenFrames = new HashSet<string>(StringComparer.Ordinal);
        using var gate = new SemaphoreSlim(4, 4);

        try
        {
            if (!string.IsNullOrEmpty(steamId))
            {
                var equipped = await steamCatalog.GetEquippedAsync(steamId, LocalizationService.SteamLanguage, ct).ConfigureAwait(false);
                if (equipped?.AnimatedAvatar is { } eqAnim && seenAvatars.Add($"{eqAnim.AppId}:{eqAnim.DefinitionId}"))
                {
                    var path = await steamCatalog.DownloadAsync(eqAnim, animated: true, ct).ConfigureAwait(false)
                        ?? await steamCatalog.DownloadAsync(eqAnim, animated: false, ct).ConfigureAwait(false);
                    var bmp = AvaloniaAvatarHelper.LoadFileBitmap(path, 96);
                    if (path is not null && bmp is not null)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_steamAvatarsPanel is null) return;
                            if (_steamStaticAccountAvatarTile is { } oldStatic)
                            {
                                _steamAvatarsPanel.Children.Remove(oldStatic);
                                _steamStaticAccountAvatarTile = null;
                            }
                            _steamAvatarsPanel.Children.Insert(0, CreateAvatarTile(eqAnim.Title, bmp, () =>
                            {
                                _pendingAnimatedGifPath = path;
                                _pendingStillAvatarBytes = null;
                                _pendingAvatarCrop = null;
                                RefreshAvatarPreview(CurrentResolvedPalette());
                            }, animatedGifPath: path));
                        });
                    }
                }
                if (equipped?.AvatarFrame is { } eqFrame && seenFrames.Add($"{eqFrame.AppId}:{eqFrame.DefinitionId}"))
                {
                    var path = await steamCatalog.DownloadAsync(eqFrame, animated: false, ct).ConfigureAwait(false);
                    var bmp = AvaloniaAvatarHelper.LoadFileBitmap(path, 96);
                    if (path is not null && bmp is not null)
                    {
                        Dispatcher.UIThread.Post(() => _steamFramesPanel?.Children.Add(CreateAvatarTile(eqFrame.Title, bmp, () =>
                        {
                            _selectedAvatarFramePath = path;
                            _avatarFrameChanged = true;
                            RefreshAvatarPreview(CurrentResolvedPalette());
                        })));
                    }
                }
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { }

        try
        {
            var libraryAppIds = await GetLibrarySteamAppIdsAsync(ct).ConfigureAwait(false);
            if (libraryAppIds.Count == 0) return;

            var gameAvatars = await steamCatalog.GetItemsAsync(libraryAppIds, LocalizationService.SteamLanguage, ct, SteamCommunityItemParser.AnimatedAvatarClass).ConfigureAwait(false);
            var avatarTasks = gameAvatars
                .Where(item => seenAvatars.Add($"{item.AppId}:{item.DefinitionId}"))
                .Take(24)
                .Select(async item =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var thumbPath = await steamCatalog.DownloadAsync(item, animated: false, ct).ConfigureAwait(false)
                            ?? await steamCatalog.DownloadAsync(item, animated: true, ct).ConfigureAwait(false);
                        var bmp = AvaloniaAvatarHelper.LoadFileBitmap(thumbPath, 96);
                        if (thumbPath is null || bmp is null) return;
                        Dispatcher.UIThread.Post(() => _steamAvatarsPanel?.Children.Add(CreateAvatarTile(item.Title, bmp, async () =>
                        {
                            var gifPath = await steamCatalog.DownloadAsync(item, animated: true, _lifetime.Token);
                            if (gifPath is not null)
                            {
                                _pendingAnimatedGifPath = gifPath;
                                _pendingStillAvatarBytes = null;
                            }
                            else
                            {
                                _pendingStillAvatarBytes = await File.ReadAllBytesAsync(thumbPath, _lifetime.Token);
                                _pendingAnimatedGifPath = null;
                            }
                            _pendingAvatarCrop = null;
                            RefreshAvatarPreview(CurrentResolvedPalette());
                        })));
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { }
                    finally { gate.Release(); }
                }).ToArray();

            var gameFrames = await steamCatalog.GetItemsAsync(libraryAppIds, LocalizationService.SteamLanguage, ct, SteamCommunityItemParser.AvatarFrameClass).ConfigureAwait(false);
            var frameTasks = gameFrames
                .Where(frame => seenFrames.Add($"{frame.AppId}:{frame.DefinitionId}"))
                .Take(18)
                .Select(async frame =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var framePath = await steamCatalog.DownloadAsync(frame, animated: false, ct).ConfigureAwait(false);
                        var bmp = AvaloniaAvatarHelper.LoadFileBitmap(framePath, 96);
                        if (framePath is null || bmp is null) return;
                        Dispatcher.UIThread.Post(() => _steamFramesPanel?.Children.Add(CreateAvatarTile(frame.Title, bmp, () =>
                        {
                            _selectedAvatarFramePath = framePath;
                            _avatarFrameChanged = true;
                            RefreshAvatarPreview(CurrentResolvedPalette());
                        })));
                    }
                    catch (Exception error) when (error is not OperationCanceledException) { }
                    finally { gate.Release(); }
                }).ToArray();

            await Task.WhenAll(avatarTasks.Concat(frameTasks)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    private async Task LoadXboxGamerpicsAsync(CancellationToken ct)
    {
        if (_xboxCatalog is not { } xboxCatalog) return;
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = XboxGamerpicCatalog.Ids.Select(async id =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var small = await xboxCatalog.DownloadAsync(id, large: false, ct).ConfigureAwait(false);
                var bmp = AvaloniaAvatarHelper.LoadFileBitmap(small, 96);
                if (small is null || bmp is null) return;
                Dispatcher.UIThread.Post(() => _xboxAvatarsPanel?.Children.Add(CreateAvatarTile("Xbox " + id, bmp, async () =>
                {
                    var large = await xboxCatalog.DownloadAsync(id, large: true, _lifetime.Token) ?? small;
                    _pendingStillAvatarBytes = await File.ReadAllBytesAsync(large, _lifetime.Token);
                    _pendingAnimatedGifPath = null;
                    _pendingAvatarCrop = null;
                    RefreshAvatarPreview(CurrentResolvedPalette());
                })));
            }
            catch (Exception error) when (error is not OperationCanceledException) { }
            finally { gate.Release(); }
        }).ToArray();

        try { await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    private void RefreshAvatarPreview(ResolvedAppearancePalette palette)
    {
        if (_avatarPreviewHost is null) return;
        Bitmap? overrideBmp = null;
        if (_pendingAnimatedGifPath is null && _pendingStillAvatarBytes is not null)
        {
            using var ms = new MemoryStream(_pendingStillAvatarBytes, writable: false);
            overrideBmp = Bitmap.DecodeToWidth(ms, 220);
        }
        _avatarPreviewHost.Content = AvaloniaAvatarHelper.BuildAvatarControl(
            _store.AppDataRoot,
            _editingProfile,
            _selectedAvatarFramePath,
            116,
            palette,
            overrideBmp,
            _pendingAvatarCrop,
            _pendingAnimatedGifPath);
    }

    private Button CreateAvatarTile(string label, Bitmap? bitmap, Action onClick, string? animatedGifPath = null)
    {
        var ellipse = new Ellipse { Width = 54, Height = 54 };
        var animatedAttached = !string.IsNullOrWhiteSpace(animatedGifPath)
            && AvaloniaAnimatedGif.Attach(ellipse, animatedGifPath, maxSize: 96);
        if (!animatedAttached)
        {
            if (bitmap is not null)
                ellipse.Fill = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            else
                ellipse.Fill = AvaloniaAppearanceService.Brush(CurrentResolvedPalette(), "RaisedBrush");
        }

        var btn = new Button
        {
            Width = 66,
            Height = 66,
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(33),
            Content = ellipse
        };
        ToolTip.SetTip(btn, label);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    // ---- Step 2: Theme & Background + Live Home Preview ----
    private Control BuildThemeAndBackgroundStep(ResolvedAppearancePalette palette)
    {
        var grid = new Grid
        {
            RowDefinitions = new RowDefinitions("204,*"),
            RowSpacing = 14
        };

        // Top: Live Console Home preview card with adaptive scrim, mini tiles, palette strip + GameArt toggle
        var previewBorder = new Border
        {
            CornerRadius = new CornerRadius(12),
            ClipToBounds = true,
            BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
            BorderThickness = new Thickness(1)
        };
        var previewLayers = new Grid();
        _previewBackdrop = new AvaloniaConsoleBackdrop();
        previewLayers.Children.Add(_previewBackdrop);

        // Subtle left-to-right readability scrim over the live backdrop
        var previewScrim = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(Color.FromArgb(145, 0, 0, 0), 0),
                    new GradientStop(Color.FromArgb(55, 0, 0, 0), 0.55),
                    new GradientStop(Color.FromArgb(20, 0, 0, 0), 1)
                ]
            }
        };
        previewLayers.Children.Add(previewScrim);

        var previewOverlay = new Grid
        {
            Margin = new Thickness(22, 16),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("*,Auto")
        };

        var textCol = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        _previewSubtitleText = new TextBlock
        {
            Text = "LaunchLess Console",
            FontSize = 12,
            Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush")
        };
        _previewTitleText = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ConsolePreviewSampleGameTitle"),
            FontSize = 26,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush")
        };
        _previewPlayText = new TextBlock
        {
            Text = LocalizationService.Translate("Jugar"),
            FontSize = 13.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(palette, "PlayTextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _previewPlayButton = new Button
        {
            Content = _previewPlayText,
            MinWidth = 104,
            Height = 34,
            Padding = new Thickness(16, 4),
            CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = AvaloniaAppearanceService.Brush(palette, "PlayBrush"),
            Foreground = AvaloniaAppearanceService.Brush(palette, "PlayTextBrush"),
            IsHitTestVisible = false,
            Focusable = false
        };
        textCol.Children.Add(_previewSubtitleText);
        textCol.Children.Add(_previewTitleText);
        textCol.Children.Add(_previewPlayButton);
        previewOverlay.Children.Add(textCol);

        // Right column of preview: GameArt toggle at top + mini Console shelf mockup at bottom
        var rightPreviewCol = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        _gameArtToggleButton = new Button { VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right };
        _gameArtToggleButton.Click += (_, _) => ToggleGameArtPreview();
        UpdateGameArtToggleLabel();
        rightPreviewCol.Children.Add(_gameArtToggleButton);

        _previewMiniCards.Clear();
        var miniShelf = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 10, 0, 0),
            IsHitTestVisible = false
        };
        for (var i = 0; i < 4; i++)
        {
            var isFocusedCard = i == 0;
            var card = new Border
            {
                Width = isFocusedCard ? 54 : 46,
                Height = isFocusedCard ? 74 : 64,
                CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(isFocusedCard ? 2 : 1),
                VerticalAlignment = VerticalAlignment.Bottom,
                Opacity = isFocusedCard ? 0.96 : 0.72
            };
            _previewMiniCards.Add(card);
            miniShelf.Children.Add(card);
        }
        Grid.SetRow(miniShelf, 1);
        rightPreviewCol.Children.Add(miniShelf);
        Grid.SetColumn(rightPreviewCol, 1);
        previewOverlay.Children.Add(rightPreviewCol);

        // Bottom metadata bar inside preview: active palette swatch strip + active background name
        var metaRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0), IsHitTestVisible = false };
        _previewBackgroundLabel = new TextBlock
        {
            Text = CurrentBackgroundDisplayName(),
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush")
        };
        DockPanel.SetDock(_previewBackgroundLabel, Dock.Right);
        metaRow.Children.Add(_previewBackgroundLabel);

        _previewPaletteStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        metaRow.Children.Add(_previewPaletteStrip);
        Grid.SetRow(metaRow, 1);
        Grid.SetColumnSpan(metaRow, 2);
        previewOverlay.Children.Add(metaRow);

        previewLayers.Children.Add(previewOverlay);
        previewBorder.Child = previewLayers;
        grid.Children.Add(previewBorder);

        // Bottom: 2-column selector (Left = Themes Dark/Light/Custom, Right = Categorized Visual Backgrounds + Shading)
        var columns = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("44*,56*"),
            ColumnSpacing = 18
        };

        var themesStack = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 6, 8) };
        themesStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleThemesDarkSection"), palette));
        _darkThemesPanel = new WrapPanel { ItemSpacing = 6, LineSpacing = 8 };
        themesStack.Children.Add(_darkThemesPanel);

        themesStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleThemesLightSection"), palette));
        _lightThemesPanel = new WrapPanel { ItemSpacing = 6, LineSpacing = 8 };
        themesStack.Children.Add(_lightThemesPanel);

        RebuildThemeGrids();
        columns.Children.Add(new ScrollViewer { Content = themesStack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });

        var bgStack = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 6, 8) };
        bgStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleSettingsBackground"), palette));

        _categoryButtons.Clear();
        var tabs = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        tabs.Children.Add(CategoryTab("included", LocalizationService.TranslateKey("ConsoleBackgroundCategoryIncluded")));
        tabs.Children.Add(CategoryTab("motifs", LocalizationService.TranslateKey("ConsoleBackgroundCategoryGenerated")));
        tabs.Children.Add(CategoryTab("personal", LocalizationService.TranslateKey("ConsoleBackgroundCategoryPersonal")));
        tabs.Children.Add(CategoryTab("steam", LocalizationService.TranslateKey("ConsoleBackgroundCategorySteam")));
        bgStack.Children.Add(tabs);

        _backgroundItemsPanel = new WrapPanel { ItemSpacing = 8, LineSpacing = 10 };
        bgStack.Children.Add(_backgroundItemsPanel);

        // Shading intensity selector
        bgStack.Children.Add(SectionLabel(LocalizationService.TranslateKey("ConsoleBackgroundShadingTitle"), palette));
        _shadingButtons.Clear();
        var shadingRow = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var (key, label) in new[]
        {
            ("none", "0%"),
            ("soft", "65%"),
            ("normal", "100%"),
            ("strong", "125%")
        })
        {
            var captured = key;
            var btn = new Button { Content = label, Padding = new Thickness(12, 6), CornerRadius = new CornerRadius(6) };
            btn.Click += (_, _) => SelectShading(captured);
            _shadingButtons[captured] = btn;
            shadingRow.Children.Add(btn);
        }
        bgStack.Children.Add(shadingRow);

        RebuildBackgroundCategory();
        UpdateCategoryTabStates();
        UpdateShadingSelectionState();
        var bgScroll = new ScrollViewer { Content = bgStack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        Grid.SetColumn(bgScroll, 1);
        columns.Children.Add(bgScroll);

        Grid.SetRow(columns, 1);
        grid.Children.Add(columns);
        return grid;
    }

    private void RefreshPreviewPaletteStrip(ResolvedAppearancePalette palette)
    {
        if (_previewPaletteStrip is null) return;
        _previewPaletteStrip.Children.Clear();
        var surface = AppearancePaletteCore.SurfaceColors(_surface, _userPalettes);
        var accent = AppearancePaletteCore.AccentColor(_accent, _userPalettes);
        foreach (var hex in new[] { surface[0], surface[2], surface[3], surface[5], accent })
        {
            _previewPaletteStrip.Children.Add(new Border
            {
                Width = 14,
                Height = 14,
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(AvaloniaAppearanceService.ParseColor(hex, "#282828")),
                BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
                BorderThickness = new Thickness(1)
            });
        }
        var activeThemeName = AppearanceThemeCatalog.All.FirstOrDefault(t => string.Equals(t.Key, _surface, StringComparison.Ordinal))?.Name
            ?? _userPalettes.FirstOrDefault(u => string.Equals(u.Key, _surface, StringComparison.Ordinal))?.Name
            ?? LocalizationService.Translate("Oscuro");
        _previewPaletteStrip.Children.Add(new TextBlock
        {
            Text = activeThemeName,
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        });
    }

    private void RefreshPreviewMiniCards(ResolvedAppearancePalette palette)
    {
        var accent = AvaloniaAppearanceService.Brush(palette, "AccentBrush");
        var line = AvaloniaAppearanceService.Brush(palette, "LineBrush");
        var surface = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush");
        var raised = AvaloniaAppearanceService.Brush(palette, "RaisedBrush");
        for (var i = 0; i < _previewMiniCards.Count; i++)
        {
            var card = _previewMiniCards[i];
            card.Background = i == 0 ? raised : surface;
            card.BorderBrush = i == 0 ? accent : line;
        }
    }

    private void RefreshLiveBackgroundThumbnails(ResolvedAppearancePalette palette)
    {
        foreach (var tile in _backgroundTiles)
        {
            tile.LiveThumb?.ConfigureSync(palette, tile.Style, null, "none");
        }
    }

    private string CurrentBackgroundDisplayName()
    {
        if (!string.IsNullOrWhiteSpace(_backgroundImage))
            return Path.GetFileName(_backgroundImage);
        return BackgroundDisplayLabel(_backgroundStyle);
    }

    private static string BackgroundDisplayLabel(string style) => style switch
    {
        ConsoleBackgroundCatalogCore.ThemeDefaultStyle => LocalizationService.TranslateKey("ConsoleBackgroundFollowTheme"),
        "black-stars" => LocalizationService.Translate("Estrellas"),
        "black-waves" => LocalizationService.Translate("Ondas oscuras"),
        "blue-waves" => LocalizationService.Translate("Ondas azules"),
        "pink-waves" => LocalizationService.Translate("Ondas rosas"),
        "red-waves" => LocalizationService.Translate("Ondas rojas"),
        _ when ConsoleBackgroundCatalogCore.IsWallpaperStyle(style) => ConsoleBackgroundCatalogCore.WallpaperName(style),
        _ when ConsoleBackgroundCatalogCore.IsGeneratedMotif(style) => LocalizationService.TranslateKey(ConsoleBackgroundCatalogCore.MotifResourceKey(style)),
        _ => style
    };

    private void UpdateGameArtToggleLabel()
    {
        if (_gameArtToggleButton is null) return;
        _gameArtToggleButton.Content = _gameArt
            ? LocalizationService.TranslateKey("ConsolePreviewGameArtOn")
            : LocalizationService.TranslateKey("ConsolePreviewGameArtOff");
    }

    private void RebuildThemeGrids()
    {
        if (_darkThemesPanel is null || _lightThemesPanel is null) return;
        _darkThemesPanel.Children.Clear();
        _lightThemesPanel.Children.Clear();

        // Default charcoal + dark built-in themes
        _darkThemesPanel.Children.Add(CreateThemeTile("charcoal", "neutral", LocalizationService.Translate("Oscuro"),
            AppearancePaletteCore.SurfaceColors("charcoal", _userPalettes), AppearancePaletteCore.AccentColor("neutral", _userPalettes)));

        foreach (var theme in AppearanceThemeCatalog.Dark)
        {
            _darkThemesPanel.Children.Add(CreateThemeTile(theme.Key, theme.Key, theme.Name, theme.Surface, theme.Accent));
        }
        foreach (var user in _userPalettes.Where(p => !AppearancePaletteCore.IsLightColors(p.Surface)))
        {
            _darkThemesPanel.Children.Add(CreateThemeTile(user.Key, user.Key, user.Name, user.Surface, user.Accent));
        }

        // Light themes (all 4 WCAG AA themes)
        foreach (var theme in AppearanceThemeCatalog.Light)
        {
            _lightThemesPanel.Children.Add(CreateThemeTile(theme.Key, theme.Key, theme.Name, theme.Surface, theme.Accent));
        }
        foreach (var user in _userPalettes.Where(p => AppearancePaletteCore.IsLightColors(p.Surface)))
        {
            _lightThemesPanel.Children.Add(CreateThemeTile(user.Key, user.Key, user.Name, user.Surface, user.Accent));
        }

        // "Personalizado" tile at the end — matches Windows swatch card dimensions
        var palette = CurrentResolvedPalette();
        var customFace = new Border
        {
            Width = 124,
            Height = 42,
            CornerRadius = new CornerRadius(6),
            Background = AvaloniaAppearanceService.Brush(palette, "RaisedBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "+",
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var customCaption = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ConsoleThemeCustomTile"),
            FontSize = 11.5,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 124,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var customContent = new StackPanel();
        customContent.Children.Add(customFace);
        customContent.Children.Add(customCaption);
        var customBtn = new Button
        {
            Padding = new Thickness(5),
            CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Content = customContent
        };
        customBtn.Click += (_, _) => OpenCustomPaletteModal();
        _lightThemesPanel.Children.Add(customBtn);
    }

    private Button CreateThemeTile(string surfaceKey, string accentKey, string name, string[] surface, string accent)
    {
        var palette = CurrentResolvedPalette();
        var canvasColor = AvaloniaAppearanceService.ParseColor(surface[0], "#101010");
        var surfaceColor = AvaloniaAppearanceService.ParseColor(surface[2], "#1D1D1D");
        var raisedColor = AvaloniaAppearanceService.ParseColor(surface[3], "#282828");
        var lineColor = AvaloniaAppearanceService.ParseColor(surface[4], "#454545");
        var textColor = AvaloniaAppearanceService.ParseColor(surface[5], "#F2F2F2");
        var accentColor = AvaloniaAppearanceService.ParseColor(accent, "#78B7FF");
        var selected = string.Equals(_surface, surfaceKey, StringComparison.Ordinal)
            && string.Equals(_accent, accentKey, StringComparison.Ordinal);

        // Windows DesktopPaletteTile / ControllerWindow.ProfileAppearance.cs 3-stripe swatch card:
        // 3 equal vertical stripes (Canvas, Surface, Raised) + left veil + crisp "Aa" + right accent dot.
        var stripes = new Grid
        {
            Width = 124,
            Height = 42,
            ColumnDefinitions = new ColumnDefinitions("*,*,*")
        };
        var stripeColors = new[] { canvasColor, surfaceColor, raisedColor };
        for (var col = 0; col < 3; col++)
        {
            var stripe = new Border { Background = new SolidColorBrush(stripeColors[col]) };
            Grid.SetColumn(stripe, col);
            stripes.Children.Add(stripe);
        }

        var textVeil = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops =
                [
                    new GradientStop(canvasColor, 0),
                    new GradientStop(Color.FromArgb(0, canvasColor.R, canvasColor.G, canvasColor.B), 0.72)
                ]
            }
        };
        Grid.SetColumnSpan(textVeil, 2);
        stripes.Children.Add(textVeil);

        var sample = new TextBlock
        {
            Text = "Aa",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(textColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0)
        };
        Grid.SetColumnSpan(sample, 2);
        stripes.Children.Add(sample);

        var accentDot = new Ellipse
        {
            Width = 14,
            Height = 14,
            Fill = new SolidColorBrush(accentColor),
            Stroke = new SolidColorBrush(Color.FromArgb(140, canvasColor.R, canvasColor.G, canvasColor.B)),
            StrokeThickness = 1,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        Grid.SetColumn(accentDot, 2);
        stripes.Children.Add(accentDot);

        var face = new Border
        {
            Width = 124,
            Height = 42,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            BorderBrush = selected
                ? AvaloniaAppearanceService.Brush(palette, "AccentBrush")
                : new SolidColorBrush(lineColor),
            BorderThickness = new Thickness(selected ? 2.5 : 1),
            Child = stripes
        };

        var caption = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 124,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var stack = new StackPanel();
        stack.Children.Add(face);
        stack.Children.Add(caption);

        var btn = new Button
        {
            Padding = new Thickness(5),
            CornerRadius = new CornerRadius(8),
            Background = selected ? AvaloniaAppearanceService.Brush(palette, "SelectedBrush") : Brushes.Transparent,
            BorderBrush = selected ? AvaloniaAppearanceService.Brush(palette, "AccentBrush") : Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Content = stack
        };
        ToolTip.SetTip(btn, name);
        btn.GotFocus += (_, _) => SelectTheme(surfaceKey, accentKey, immediate: false);
        btn.Click += (_, _) =>
        {
            SelectTheme(surfaceKey, accentKey, immediate: true);
            RebuildThemeGrids();
        };
        return btn;
    }

    private void OpenCustomPaletteModal()
    {
        var palette = CurrentResolvedPalette();
        var card = new Border
        {
            Background = AvaloniaAppearanceService.Brush(palette, "SurfaceBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(22),
            Width = 400,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(new TextBlock
        {
            Text = LocalizationService.TranslateKey("ConsoleThemeCustomTile"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush")
        });
        var nameBox = new TextBox { Text = "Custom", MaxLength = 32, PlaceholderText = "Name" };
        var surfaceBox = new TextBox { Text = palette.Brushes["CanvasBrush"], PlaceholderText = "#14161A" };
        var accentBox = new TextBox { Text = palette.Brushes["AccentBrush"], PlaceholderText = "#78B7FF" };
        var errorText = new TextBlock { Foreground = AvaloniaAppearanceService.Brush(palette, "ErrorBrush"), FontSize = 12 };

        stack.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("StartupProfileName"), FontSize = 12 });
        stack.Children.Add(nameBox);
        stack.Children.Add(new TextBlock { Text = "Surface (#RRGGBB)", FontSize = 12 });
        stack.Children.Add(surfaceBox);
        stack.Children.Add(new TextBlock { Text = "Accent (#RRGGBB)", FontSize = 12 });
        stack.Children.Add(accentBox);
        stack.Children.Add(errorText);

        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = LocalizationService.TranslateKey("ProfileEditorCancel") };
        cancel.Click += (_, _) => { _inlineOverlay.IsVisible = false; _inlineOverlay.Child = null; };
        var save = new Button { Content = LocalizationService.TranslateKey("ProfileEditorSave"), Classes = { "accent" } };
        save.Click += (_, _) =>
        {
            var sHex = AppearancePaletteCore.NormalizeHex(surfaceBox.Text);
            var aHex = AppearancePaletteCore.NormalizeHex(accentBox.Text);
            var label = (nameBox.Text ?? "").Trim();
            if (label.Length is < 1 or > 32 || sHex is null || aHex is null)
            {
                errorText.Text = "Use a valid name and #RRGGBB hex colours.";
                return;
            }
            _inlineOverlay.IsVisible = false;
            _inlineOverlay.Child = null;
            AddCustomPalette(label, sHex, aHex);
        };
        row.Children.Add(cancel);
        row.Children.Add(save);
        stack.Children.Add(row);
        card.Child = stack;
        _inlineOverlay.Child = card;
        _inlineOverlay.IsVisible = true;
    }

    private Button CategoryTab(string id, string label)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(6)
        };
        btn.Click += (_, _) =>
        {
            _activeBackgroundCategory = id;
            UpdateCategoryTabStates();
            RebuildBackgroundCategory();
        };
        _categoryButtons[id] = btn;
        return btn;
    }

    private void UpdateCategoryTabStates()
    {
        var palette = CurrentResolvedPalette();
        var accent = AvaloniaAppearanceService.Brush(palette, "AccentBrush");
        var line = AvaloniaAppearanceService.Brush(palette, "LineBrush");
        foreach (var (id, btn) in _categoryButtons)
        {
            var active = string.Equals(_activeBackgroundCategory, id, StringComparison.Ordinal);
            btn.Classes.Set("accent", active);
            btn.BorderBrush = active ? accent : line;
            btn.BorderThickness = new Thickness(active ? 2 : 1);
        }
    }

    private void UpdateShadingSelectionState()
    {
        var palette = CurrentResolvedPalette();
        var accent = AvaloniaAppearanceService.Brush(palette, "AccentBrush");
        var line = AvaloniaAppearanceService.Brush(palette, "LineBrush");
        foreach (var (key, btn) in _shadingButtons)
        {
            var active = string.Equals(_shading, key, StringComparison.Ordinal);
            btn.Classes.Set("accent", active);
            btn.BorderBrush = active ? accent : line;
            btn.BorderThickness = new Thickness(active ? 2 : 1);
        }
    }

    private void UpdateBackgroundSelectionState()
    {
        var palette = CurrentResolvedPalette();
        var accent = AvaloniaAppearanceService.Brush(palette, "AccentBrush");
        var line = AvaloniaAppearanceService.Brush(palette, "LineBrush");
        var selectedBg = AvaloniaAppearanceService.Brush(palette, "SelectedBrush");
        var textBrush = AvaloniaAppearanceService.Brush(palette, "TextBrush");
        var hasCustomImg = !string.IsNullOrWhiteSpace(_backgroundImage);

        foreach (var tile in _backgroundTiles)
        {
            var isSelected = !string.IsNullOrWhiteSpace(tile.ImagePath)
                ? hasCustomImg && string.Equals(_backgroundImage, tile.ImagePath, StringComparison.OrdinalIgnoreCase)
                : !hasCustomImg && string.Equals(_backgroundStyle, tile.Style, StringComparison.OrdinalIgnoreCase);

            tile.Frame.BorderBrush = isSelected ? accent : line;
            tile.Frame.BorderThickness = new Thickness(isSelected ? 2.5 : 1);
            tile.CheckBadge.IsVisible = isSelected;
            tile.Caption.FontWeight = isSelected ? FontWeight.SemiBold : FontWeight.Normal;
            tile.Caption.Foreground = textBrush;
            tile.Button.Background = isSelected ? selectedBg : Brushes.Transparent;
        }
    }

    private void RebuildBackgroundCategory()
    {
        if (_backgroundItemsPanel is null) return;
        _backgroundItemsPanel.Children.Clear();
        _backgroundTiles.Clear();

        switch (_activeBackgroundCategory)
        {
            case "motifs":
                foreach (var motif in ConsoleBackgroundCatalogCore.GeneratedMotifs)
                {
                    var captured = motif;
                    _backgroundItemsPanel.Children.Add(CreateBackgroundTile(
                        LocalizationService.TranslateKey(ConsoleBackgroundCatalogCore.MotifResourceKey(captured)),
                        captured, null, null));
                }
                break;

            case "personal":
                var actionsBar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Width = 520, Margin = new Thickness(0, 0, 0, 4) };
                var chooseFolder = new Button { Content = LocalizationService.TranslateKey("ConsolePersonalBackgroundsChangeFolder") };
                chooseFolder.Click += async (_, _) =>
                {
                    var browser = new AvaloniaImageBrowserWindow(ImageBrowserMode.PickFolder, _store.AppDataRoot, _personalFolder, palette: CurrentResolvedPalette());
                    _childDialog = browser;
                    string? folder;
                    try { folder = await browser.ShowDialog<string?>(this); }
                    finally { _childDialog = null; }
                    if (!string.IsNullOrWhiteSpace(folder))
                    {
                        _personalFolder = folder;
                        RebuildBackgroundCategory();
                    }
                };
                var chooseFile = new Button { Content = LocalizationService.TranslateKey("ConsoleImageBrowserTitle") };
                chooseFile.Click += async (_, _) =>
                {
                    var browser = new AvaloniaImageBrowserWindow(ImageBrowserMode.PickImage, _store.AppDataRoot, _personalFolder, allowGif: false, palette: CurrentResolvedPalette());
                    _childDialog = browser;
                    string? file;
                    try { file = await browser.ShowDialog<string?>(this); }
                    finally { _childDialog = null; }
                    if (!string.IsNullOrWhiteSpace(file))
                        SelectBackground(ConsoleBackgroundCatalogCore.DefaultStyle, file, null, immediate: true);
                };
                actionsBar.Children.Add(chooseFolder);
                actionsBar.Children.Add(chooseFile);
                _backgroundItemsPanel.Children.Add(actionsBar);
                _ = PopulatePersonalBackgroundsAsync();
                break;

            case "steam":
                _ = PopulateSteamBackgroundsAsync();
                break;

            default: // included
                _backgroundItemsPanel.Children.Add(CreateBackgroundTile(
                    BackgroundDisplayLabel(ConsoleBackgroundCatalogCore.ThemeDefaultStyle),
                    ConsoleBackgroundCatalogCore.ThemeDefaultStyle, null, null));
                foreach (var style in new[] { "black-stars", "black-waves", "blue-waves", "pink-waves", "red-waves" })
                    _backgroundItemsPanel.Children.Add(CreateBackgroundTile(BackgroundDisplayLabel(style), style, null, null));
                foreach (var wp in ConsoleBackgroundCatalogCore.FeaturedWallpapers.Concat(
                    ConsoleBackgroundCatalogCore.AllWallpapers.Except(ConsoleBackgroundCatalogCore.FeaturedWallpapers).Take(18)))
                {
                    var style = ConsoleBackgroundCatalogCore.WallpaperStyle(wp);
                    _backgroundItemsPanel.Children.Add(CreateBackgroundTile(ConsoleBackgroundCatalogCore.WallpaperName(style), style, null, null));
                }
                break;
        }
        UpdateBackgroundSelectionState();
    }

    private async Task PopulatePersonalBackgroundsAsync()
    {
        var items = await PersonalBackgroundScannerCore.ScanAsync(_personalFolder, cancellationToken: _lifetime.Token);
        Dispatcher.UIThread.Post(() =>
        {
            if (_activeBackgroundCategory != "personal" || _backgroundItemsPanel is null) return;
            foreach (var item in items.Take(48))
                _backgroundItemsPanel.Children.Add(CreateBackgroundTile(item.DisplayName, ConsoleBackgroundCatalogCore.DefaultStyle, item.FullPath, null));
            UpdateBackgroundSelectionState();
        });
    }

    internal async Task LoadSteamBackgroundsAsync() => await PopulateSteamBackgroundsAsync();

    internal void SelectBackgroundCategory(string category)
    {
        _activeBackgroundCategory = category;
        RebuildBackgroundCategory();
    }

    private async Task<IReadOnlyList<uint>> GetLibrarySteamAppIdsAsync(CancellationToken ct)
    {
        var games = await _store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId, ct);
        var ids = new List<uint>();
        var seen = new HashSet<uint>();
        foreach (var game in games)
        {
            foreach (var copy in game.SourceCopies)
            {
                if (!copy.IsRetired && string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)
                    && uint.TryParse(copy.ExternalId, out var appId) && appId > 0 && seen.Add(appId))
                {
                    ids.Add(appId);
                    if (ids.Count >= 48) return ids;
                }
            }
        }
        return ids;
    }

    private async Task PopulateSteamBackgroundsAsync()
    {
        try
        {
            var ct = _lifetime.Token;
            var policy = await new MediaPolicyService(_store).LoadAsync(ct);
            if (policy.Images.NetworkMode == MediaNetworkMode.Off || !policy.Images.AllowPersistentDownloads) return;

            var cacheDir = Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!;
            _steamCatalog ??= new SteamCommunityItemCatalog(cacheDir);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var candidates = new List<SteamAvatarItem>();

            var steamId = await SteamAvatarSyncCore.ResolveBasicSteamIdAsync(_store, ct);
            if (!string.IsNullOrEmpty(steamId))
            {
                var equipped = await _steamCatalog.GetEquippedAsync(steamId, LocalizationService.SteamLanguage, ct);
                if (equipped?.ProfileBackground is { } eqBg && seen.Add($"{eqBg.AppId}:{eqBg.DefinitionId}"))
                    candidates.Add(eqBg);
            }

            var libraryAppIds = await GetLibrarySteamAppIdsAsync(ct);
            if (libraryAppIds.Count > 0)
            {
                var animated = await _steamCatalog.GetItemsAsync(libraryAppIds, LocalizationService.SteamLanguage, ct, SteamCommunityItemParser.AnimatedProfileBackgroundClass);
                var still = await _steamCatalog.GetItemsAsync(libraryAppIds, LocalizationService.SteamLanguage, ct, SteamCommunityItemParser.ProfileBackgroundClass);
                foreach (var item in animated.Concat(still))
                {
                    if (seen.Add($"{item.AppId}:{item.DefinitionId}"))
                        candidates.Add(item);
                    if (candidates.Count >= 36) break;
                }
            }

            foreach (var bg in candidates)
            {
                ct.ThrowIfCancellationRequested();
                var jpg = await _steamCatalog.DownloadAsync(bg, animated: false, ct);
                if (jpg is null) continue;
                var allowVideo = policy.Trailers.NetworkMode != MediaNetworkMode.Off && policy.Trailers.AllowPersistentDownloads;
                var capturedBg = bg;
                var capturedJpg = jpg;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (ct.IsCancellationRequested || _activeBackgroundCategory != "steam" || _backgroundItemsPanel is null) return;
                    var btn = CreateBackgroundTile(capturedBg.Title, ConsoleBackgroundCatalogCore.DefaultStyle, capturedJpg, null, hasVideo: capturedBg.HasVideo);
                    btn.Click += async (_, _) =>
                    {
                        string? videoPath = null;
                        if (allowVideo && capturedBg.HasVideo)
                            videoPath = await _steamCatalog.DownloadVideoAsync(capturedBg, preferSmall: true, _lifetime.Token);
                        SelectBackground(ConsoleBackgroundCatalogCore.DefaultStyle, capturedJpg, videoPath, immediate: true);
                    };
                    _backgroundItemsPanel.Children.Add(btn);
                    UpdateBackgroundSelectionState();
                });
            }
        }
        catch (Exception error) when (error is not OperationCanceledException) { }
    }

    private Button CreateBackgroundTile(string label, string style, string? imagePath, string? steamVideo, bool hasVideo = false)
    {
        var palette = CurrentResolvedPalette();
        const double thumbW = 148;
        const double thumbH = 84;

        var thumbLayers = new Grid { Width = thumbW, Height = thumbH };
        AvaloniaConsoleBackdrop? liveThumb = null;

        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            var img = new Image { Width = thumbW, Height = thumbH, Stretch = Stretch.UniformToFill };
            thumbLayers.Children.Add(img);
            var ct = _lifetime.Token;
            var pathCopy = imagePath;
            _ = Task.Run(async () =>
            {
                var bmp = await AvaloniaConsoleBackdrop.LoadThumbnailAsync(pathCopy, 280, ct);
                if (bmp is null || ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ct.IsCancellationRequested) img.Source = bmp;
                });
            }, ct);
        }
        else if (ConsoleBackgroundCatalogCore.IsWallpaperStyle(style))
        {
            var img = new Image { Width = thumbW, Height = thumbH, Stretch = Stretch.UniformToFill };
            thumbLayers.Children.Add(img);
            var ct = _lifetime.Token;
            var styleCopy = style;
            _ = Task.Run(async () =>
            {
                var bmp = await AvaloniaConsoleBackdrop.LoadWallpaperAsync(styleCopy, 280, ct);
                if (bmp is null || ct.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ct.IsCancellationRequested) img.Source = bmp;
                });
            }, ct);
        }
        else
        {
            liveThumb = new AvaloniaConsoleBackdrop { Width = thumbW, Height = thumbH, IsHitTestVisible = false };
            liveThumb.ConfigureSync(palette, style, null, "none");
            thumbLayers.Children.Add(liveThumb);
        }

        var checkBadge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = AvaloniaAppearanceService.Brush(palette, "AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 5, 5, 0),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "✓",
                FontSize = 11,
                FontWeight = FontWeight.Bold,
                Foreground = AvaloniaAppearanceService.Brush(palette, "AccentTextBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        thumbLayers.Children.Add(checkBadge);

        if (hasVideo)
        {
            thumbLayers.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 5, 5),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "▶",
                    FontSize = 9.5,
                    Foreground = Brushes.White
                }
            });
        }

        var frame = new Border
        {
            Width = thumbW,
            Height = thumbH,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Background = AvaloniaAppearanceService.Brush(palette, "RaisedBrush"),
            BorderBrush = AvaloniaAppearanceService.Brush(palette, "LineBrush"),
            BorderThickness = new Thickness(1),
            Child = thumbLayers
        };

        var shortLabel = label.IndexOf(" · ", StringComparison.Ordinal) is > 0 and var sep
            ? label[(sep + 3)..]
            : label;
        var caption = new TextBlock
        {
            Text = shortLabel,
            FontSize = 11.5,
            Foreground = AvaloniaAppearanceService.Brush(palette, "TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = thumbW,
            Margin = new Thickness(0, 4, 0, 0)
        };

        var stack = new StackPanel();
        stack.Children.Add(frame);
        stack.Children.Add(caption);

        var btn = new Button
        {
            Content = stack,
            Padding = new Thickness(4),
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        ToolTip.SetTip(btn, label);
        btn.GotFocus += (_, _) => SelectBackground(style, imagePath, steamVideo, immediate: false);
        btn.Click += (_, _) => SelectBackground(style, imagePath, steamVideo, immediate: true);
        _backgroundTiles.Add((btn, frame, checkBadge, caption, style, imagePath, liveThumb));
        return btn;
    }

    private static TextBlock SectionLabel(string text, ResolvedAppearancePalette palette) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeight.SemiBold,
        Foreground = AvaloniaAppearanceService.Brush(palette, "MutedBrush")
    };
}
