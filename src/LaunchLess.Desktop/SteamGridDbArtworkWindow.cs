using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Metadata;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Shape = System.Windows.Shapes.Shape;
using ShapePath = System.Windows.Shapes.Path;

namespace LaunchLess.Desktop;

/// <summary>
/// Integrated LaunchLess dialog to browse and apply community artwork (covers, heroes, logos, icons)
/// from SteamGridDB using a locally DPAPI-protected user API key.
/// </summary>
public sealed class SteamGridDbArtworkWindow : Window
{
    private readonly LibraryStore _store;
    private readonly Game _game;
    private readonly GameMetadataService _metadata;
    private readonly SteamGridDbService _sgdb;
    private readonly MetadataImageStore _imageStore;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly PasswordBox _apiKeyInput = new() { MinWidth = 260, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _apiStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox _searchInput = new() { MinWidth = 260, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _gamePicker = new() { MinWidth = 260, DisplayMemberPath = nameof(GameChoice.Label), Margin = new Thickness(0, 0, 8, 0) };
    private readonly ComboBox _rolePicker = new() { Width = 170 };
    private readonly WrapPanel _resultsPanel = new();
    private readonly TextBlock _statusText = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _applyButton = new() { IsEnabled = false };

    private SteamGridDbAsset? _selectedAsset;
    private Border? _selectedTile;
    private CancellationTokenSource? _loadCts;
    public bool AppliedAnyArtwork { get; private set; }

    private sealed record GameChoice(SteamGridDbGame Game, string Label);
    private sealed record RoleChoice(MetadataImageRole Role, string Label);

    public SteamGridDbArtworkWindow(LibraryStore store, Game game, GameMetadataService metadata)
    {
        _store = store;
        _game = game;
        _metadata = metadata;
        _sgdb = new SteamGridDbService(new SteamGridDbCredentialStore(store));
        _imageStore = new MetadataImageStore(Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))!);

        Title = LocalizationService.TranslateKey("SteamGridDbTitle") + " · " + game.Title;
        Width = 880;
        Height = 700;
        MinWidth = 640;
        MinHeight = 520;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(6),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var root = new DockPanel();
        root.SetResourceReference(Panel.BackgroundProperty, "CanvasBrush");
        Content = root;

        // Custom caption bar matching GameEditorWindow
        var captionContent = new DockPanel();
        var captionButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(captionButtons, Dock.Right);
        captionContent.Children.Add(captionButtons);
        captionButtons.Children.Add(CreateCaptionButton("Minimize", "M0,5 L10,5", (_, _) => SystemCommands.MinimizeWindow(this)));
        captionButtons.Children.Add(CreateCaptionButton("Close window", "M0,0 L10,10 M10,0 L0,10", (_, _) => SystemCommands.CloseWindow(this), close: true));
        var captionTitle = new TextBlock
        {
            Text = Title,
            Margin = new Thickness(20, 0, 0, 0),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        captionTitle.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        captionContent.Children.Add(captionTitle);
        var caption = new Border { Height = 40, BorderThickness = new Thickness(0, 0, 0, 1), Child = captionContent };
        caption.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        caption.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        DockPanel.SetDock(caption, Dock.Top);
        root.Children.Add(caption);

        var body = new DockPanel { Margin = new Thickness(22, 16, 22, 18) };
        root.Children.Add(body);

        // Footer actions
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var footerButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var closeButton = new Button { Content = LocalizationService.Translate("Cerrar"), IsCancel = true, Margin = new Thickness(0, 0, 8, 0) };
        closeButton.SetResourceReference(StyleProperty, "SecondaryButton");
        closeButton.Click += (_, _) => Close();
        _applyButton.Content = LocalizationService.TranslateKey("SteamGridDbApply");
        _applyButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _applyButton.Click += async (_, _) => await ApplySelectedAsync();
        footerButtons.Children.Add(closeButton);
        footerButtons.Children.Add(_applyButton);
        DockPanel.SetDock(footerButtons, Dock.Right);
        footer.Children.Add(footerButtons);
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        footer.Children.Add(_statusText);
        body.Children.Add(footer);

        // Top controls (API key expander + Search bar)
        var topPanel = new StackPanel();
        DockPanel.SetDock(topPanel, Dock.Top);

        var apiExpander = new Expander
        {
            Header = LocalizationService.TranslateKey("SteamGridDbApiKeyHeader"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var apiContent = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
        var apiRow = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var saveKeyBtn = new Button { Content = LocalizationService.TranslateKey("SteamGridDbSaveKey"), Margin = new Thickness(0, 0, 8, 0) };
        saveKeyBtn.SetResourceReference(StyleProperty, "PrimaryButton");
        saveKeyBtn.Click += async (_, _) => await SaveApiKeyAsync(apiExpander);
        var removeKeyBtn = new Button { Content = LocalizationService.TranslateKey("SteamGridDbRemoveKey"), Margin = new Thickness(0, 0, 8, 0) };
        removeKeyBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        removeKeyBtn.Click += async (_, _) => await RemoveApiKeyAsync();
        var openKeyPageBtn = new Button { Content = LocalizationService.TranslateKey("SteamGridDbGetKey") };
        openKeyPageBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        openKeyPageBtn.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("https://www.steamgriddb.com/profile/preferences/api") { UseShellExecute = true })?.Dispose(); }
            catch { }
        };
        apiRow.Children.Add(_apiKeyInput);
        apiRow.Children.Add(saveKeyBtn);
        apiRow.Children.Add(removeKeyBtn);
        apiRow.Children.Add(openKeyPageBtn);
        apiContent.Children.Add(apiRow);
        _apiStatus.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        apiContent.Children.Add(_apiStatus);
        apiExpander.Content = apiContent;
        topPanel.Children.Add(apiExpander);

        var searchRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        _searchInput.Text = game.Title;
        _searchInput.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter) { e.Handled = true; await SearchAsync(); }
        };
        var searchBtn = new Button { Content = LocalizationService.TranslateKey("SteamGridDbSearch"), Margin = new Thickness(0, 0, 12, 0) };
        searchBtn.SetResourceReference(StyleProperty, "SecondaryButton");
        searchBtn.Click += async (_, _) => await SearchAsync();

        _rolePicker.ItemsSource = new RoleChoice[]
        {
            new(MetadataImageRole.Cover, LocalizationService.Translate("Carátula")),
            new(MetadataImageRole.Background, LocalizationService.Translate("Fondo")),
            new(MetadataImageRole.Logo, LocalizationService.Translate("Logo")),
            new(MetadataImageRole.Icon, LocalizationService.Translate("Icono"))
        };
        _rolePicker.DisplayMemberPath = nameof(RoleChoice.Label);
        _rolePicker.SelectedIndex = 0;
        _rolePicker.SelectionChanged += async (_, _) => await LoadAssetsForSelectedGameAsync();
        _gamePicker.SelectionChanged += async (_, _) => await LoadAssetsForSelectedGameAsync();

        searchRow.Children.Add(_searchInput);
        searchRow.Children.Add(searchBtn);
        searchRow.Children.Add(_gamePicker);
        searchRow.Children.Add(_rolePicker);
        topPanel.Children.Add(searchRow);
        body.Children.Add(topPanel);

        // Scrollable artwork grid
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _resultsPanel
        };
        var resultsFrame = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10),
            Child = scroll
        };
        resultsFrame.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        resultsFrame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        body.Children.Add(resultsFrame);

        Loaded += async (_, _) =>
        {
            var hasKey = await _sgdb.HasApiKeyAsync(_lifetime.Token);
            _apiStatus.Text = LocalizationService.TranslateKey(hasKey ? "SteamGridDbKeyConfigured" : "SteamGridDbKeyMissing");
            apiExpander.IsExpanded = !hasKey;
            if (hasKey) await InitialLookupAsync();
        };
        Closed += (_, _) =>
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _lifetime.Cancel();
            _lifetime.Dispose();
            _sgdb.Dispose();
            _imageStore.Dispose();
        };
    }

    private async Task SaveApiKeyAsync(Expander expander)
    {
        try
        {
            await _sgdb.SaveApiKeyAsync(_apiKeyInput.Password, _lifetime.Token);
            _apiKeyInput.Clear();
            _apiStatus.Text = LocalizationService.TranslateKey("SteamGridDbKeyConfigured");
            expander.IsExpanded = false;
            await InitialLookupAsync();
        }
        catch (Exception error)
        {
            _apiStatus.Text = LocalizationService.Translate(error.Message);
        }
    }

    private async Task RemoveApiKeyAsync()
    {
        await _sgdb.RemoveApiKeyAsync(_lifetime.Token);
        _apiStatus.Text = LocalizationService.TranslateKey("SteamGridDbKeyMissing");
        _resultsPanel.Children.Clear();
        _gamePicker.ItemsSource = null;
        _selectedAsset = null;
        _applyButton.IsEnabled = false;
    }

    private async Task InitialLookupAsync()
    {
        var steamAppId = _game.SourceCopies.FirstOrDefault(c => c.Store == "Steam")?.ExternalId ?? _game.MediaSteamAppId;
        if (!string.IsNullOrWhiteSpace(steamAppId))
        {
            _statusText.Text = LocalizationService.TranslateKey("SteamGridDbSearching");
            var exact = await _sgdb.FindBySteamAppIdAsync(steamAppId, _lifetime.Token);
            if (exact is not null)
            {
                _gamePicker.ItemsSource = new[] { new GameChoice(exact, FormatGameLabel(exact)) };
                _gamePicker.SelectedIndex = 0;
                return;
            }
        }
        await SearchAsync();
    }

    private async Task SearchAsync()
    {
        try
        {
            _statusText.Text = LocalizationService.TranslateKey("SteamGridDbSearching");
            var matches = await _sgdb.SearchGamesAsync(_searchInput.Text, _lifetime.Token);
            var choices = matches.Select(g => new GameChoice(g, FormatGameLabel(g))).ToArray();
            _gamePicker.ItemsSource = choices;
            if (choices.Length > 0)
            {
                _gamePicker.SelectedIndex = 0;
            }
            else
            {
                _resultsPanel.Children.Clear();
                _statusText.Text = LocalizationService.TranslateKey("SteamGridDbNoMatches");
            }
        }
        catch (Exception error)
        {
            _statusText.Text = LocalizationService.Translate(error.Message);
        }
    }

    private async Task LoadAssetsForSelectedGameAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _loadCts.Token;

        _resultsPanel.Children.Clear();
        _selectedAsset = null;
        _selectedTile = null;
        _applyButton.IsEnabled = false;

        if (_gamePicker.SelectedItem is not GameChoice gameChoice || _rolePicker.SelectedItem is not RoleChoice roleChoice)
            return;

        try
        {
            _statusText.Text = LocalizationService.TranslateKey("SteamGridDbLoadingAssets");
            var assets = await _sgdb.GetAssetsAsync(gameChoice.Game.Id, roleChoice.Role, ct);
            if (ct.IsCancellationRequested) return;
            if (assets.Count == 0)
            {
                _statusText.Text = LocalizationService.TranslateKey("SteamGridDbNoAssets");
                return;
            }

            _statusText.Text = LocalizationService.FormatKey("SteamGridDbAssetCount", assets.Count);
            var isWide = roleChoice.Role is MetadataImageRole.Background or MetadataImageRole.Logo;
            var tileWidth = isWide ? 240d : 138d;
            var tileHeight = isWide ? 115d : 196d;

            foreach (var asset in assets.Take(24))
            {
                var image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var caption = new TextBlock
                {
                    Text = asset.Width > 0 && asset.Height > 0 ? $"{asset.Width}×{asset.Height}" : asset.Style,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 0)
                };
                caption.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");

                var inner = new DockPanel();
                DockPanel.SetDock(caption, Dock.Bottom);
                inner.Children.Add(caption);
                inner.Children.Add(image);

                var tile = new Border
                {
                    Width = tileWidth,
                    Height = tileHeight,
                    Margin = new Thickness(0, 0, 10, 10),
                    Padding = new Thickness(6),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(2),
                    Cursor = Cursors.Hand,
                    Child = inner
                };
                tile.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
                tile.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                tile.MouseLeftButtonUp += (_, _) => SelectTile(tile, asset);
                _resultsPanel.Children.Add(tile);

                _ = LoadThumbnailAsync(image, asset.ThumbUrl, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            _statusText.Text = LocalizationService.Translate(error.Message);
        }
    }

    private async Task LoadThumbnailAsync(Image target, string url, CancellationToken ct)
    {
        try
        {
            var bmp = await _imageStore.LoadPreviewAsync(url, ct, allowSteamGridDb: true);
            if (!ct.IsCancellationRequested) target.Source = bmp;
        }
        catch { }
    }

    private void SelectTile(Border tile, SteamGridDbAsset asset)
    {
        if (_selectedTile is not null)
            _selectedTile.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _selectedTile = tile;
        _selectedAsset = asset;
        tile.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        _applyButton.IsEnabled = true;
    }

    private async Task ApplySelectedAsync()
    {
        if (_selectedAsset is null) return;
        _applyButton.IsEnabled = false;
        _statusText.Text = LocalizationService.TranslateKey("SteamGridDbApplying");
        try
        {
            var images = new Dictionary<MetadataImageRole, MetadataImageEdit>
            {
                [_selectedAsset.Role] = new MetadataImageEdit(
                    MetadataChangeAction.Set,
                    ProviderUrl: _selectedAsset.Url,
                    Source: MetadataFieldSource.SteamGridDb,
                    ProviderId: _selectedAsset.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
            };
            var preview = await _metadata.CreateManualPreviewAsync([_game.Id], new Dictionary<GameMetadataField, MetadataFieldEdit>(), images, _lifetime.Token);
            var report = await _metadata.ApplyPreviewAsync(preview, _lifetime.Token);
            if (report.Applied > 0)
            {
                AppliedAnyArtwork = true;
                _statusText.Text = LocalizationService.TranslateKey("SteamGridDbApplied");
            }
            else
            {
                var detail = report.Items.FirstOrDefault()?.Message ?? LocalizationService.TranslateKey("SteamGridDbApplyFailed");
                _statusText.Text = detail;
            }
        }
        catch (Exception error)
        {
            _statusText.Text = LocalizationService.Translate(error.Message);
        }
        finally
        {
            _applyButton.IsEnabled = _selectedAsset is not null;
        }
    }

    private static string FormatGameLabel(SteamGridDbGame game) =>
        game.ReleaseYear is > 0 ? $"{game.Name} ({game.ReleaseYear})" : game.Name;

    private Button CreateCaptionButton(string label, string geometry, RoutedEventHandler click, bool close = false)
    {
        var button = new Button { ToolTip = LocalizationService.Translate(label) };
        button.SetResourceReference(StyleProperty, close ? "CloseWindowButton" : "WindowCaptionButton");
        var icon = new ShapePath { Data = Geometry.Parse(geometry), Width = 10, Height = 10, StrokeThickness = 1 };
        icon.SetBinding(Shape.StrokeProperty, new Binding(nameof(Button.Foreground)) { Source = button });
        button.Content = icon;
        button.Click += click;
        return button;
    }
}
