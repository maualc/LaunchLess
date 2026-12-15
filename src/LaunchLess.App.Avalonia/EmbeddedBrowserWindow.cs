using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Authentication;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Downloads;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Integrated Chromium Embedded Framework (CEF OSR) browser window for LaunchLess on Linux.
/// Supports tabbed web browsing, a 12-storefront quick-switcher with isolated profiles,
/// Steam Chat quick mode, and interactive storefront sign-in + library capture (Steam, EA, Ubisoft, Battle.net, Rockstar).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class EmbeddedBrowserWindow : Window
{
    private sealed record StorefrontQuickItem(string Key, string Label, string IconKey, string Url, string ProfileKey);

    private static readonly IReadOnlyList<StorefrontQuickItem> StorefrontQuickItems =
    [
        new("steam", "Steam", "Steam", "https://store.steampowered.com/", "storefront-steam"),
        new("epic", "Epic", "Epic", "https://store.epicgames.com/", "storefront-epic"),
        new("gog", "GOG", "GOG", "https://www.gog.com/", "storefront-gog"),
        new("xbox", "Xbox", "Xbox", "https://www.xbox.com/games/browse", "storefront-xbox"),
        new("ea", "EA", "EA", "https://www.ea.com/games", "storefront-ea"),
        new("ubisoft", "Ubisoft", "Ubisoft", "https://store.ubisoft.com/", "storefront-ubisoft"),
        new("battlenet", "Battle.net", "BattleNet", "https://shop.battle.net/", "storefront-battlenet"),
        new("rockstar", "Rockstar", "Rockstar", "https://store.rockstargames.com/view-all-games", "storefront-rockstar"),
        new("itch", "itch.io", "Itch", "https://itch.io/", "storefront-itch"),
        new("humble", "Humble", "Humble", "https://www.humblebundle.com/store", "browser"),
        new("fanatical", "Fanatical", "Fanatical", "https://www.fanatical.com/", "browser"),
        new("gmg", "Green Man Gaming", "GMG", "https://www.greenmangaming.com/", "browser")
    ];

    private sealed class BrowserTab
    {
        public required LinuxWebViewControl WebView { get; init; }
        public required string ProfileKey { get; init; }
        public required Border TabChip { get; init; }
        public required TextBlock TitleBlock { get; init; }
        public string Title { get; set; } = "New Tab";
        public string Url { get; set; } = "about:blank";
    }

    private const string DefaultBrowserHomeUrl = "https://www.google.com/";

    private readonly AvaloniaCoreServices _services;
    private readonly ResolvedAppearancePalette _palette;
    private readonly List<BrowserTab> _tabs = [];
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Grid _viewportHost = new();
    private readonly TextBox _addressBar;
    private readonly Button _backButton;
    private readonly Button _forwardButton;
    private readonly Button _reloadButton;
    private readonly Button? _newTabButton;
    private readonly TextBlock _statusText;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly string? _captureProvider;
    private readonly Func<Uri, bool>? _oauthCallbackMatcher;
    private readonly Func<Uri, CancellationToken, Task<string>>? _oauthCallbackCapture;
    private readonly bool _steamChatMode;
    private readonly bool _storefrontMode;
    private readonly string _homeUrl;
    private Button? _captureButton;
    private TextBlock? _captureStatusText;
    private BrowserTab? _activeTab;
    private bool _capturing;
    private int _navigationVersion;
    private string? _lastCaptureUrl;
    private bool _closed;

    public bool CapturedSession { get; private set; }
    internal void DeactivateEmbedded() => OnClosed(EventArgs.Empty);

    public EmbeddedBrowserWindow(
        AvaloniaCoreServices services,
        string? initialUrl = null,
        string profileKey = "browser",
        string? title = null,
        bool storefrontMode = false,
        bool steamChatMode = false)
        : this(services, initialUrl, profileKey, title, storefrontMode, steamChatMode, captureProvider: null, oauthCallbackMatcher: null, oauthCallbackCapture: null)
    {
    }

    private EmbeddedBrowserWindow(
        AvaloniaCoreServices services,
        string? initialUrl,
        string profileKey,
        string? title,
        bool storefrontMode,
        bool steamChatMode,
        string? captureProvider,
        Func<Uri, bool>? oauthCallbackMatcher = null,
        Func<Uri, CancellationToken, Task<string>>? oauthCallbackCapture = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _palette = AvaloniaAppearanceService.Current;
        _steamChatMode = steamChatMode;
        _storefrontMode = storefrontMode;
        _captureProvider = captureProvider;
        _oauthCallbackMatcher = oauthCallbackMatcher;
        _oauthCallbackCapture = oauthCallbackCapture;

        var startUrl = !string.IsNullOrWhiteSpace(initialUrl)
            ? initialUrl
            : steamChatMode
                ? CefStorefrontWebCapture.SteamChatUri.AbsoluteUri
                : "https://store.steampowered.com/";
        _homeUrl = startUrl;

        Title = string.IsNullOrWhiteSpace(title)
            ? steamChatMode
                ? "Steam Chat"
                : storefrontMode
                    ? "Stores"
                    : "LaunchLess Browser"
            : title;
        Width = steamChatMode ? 1050 : 1220;
        Height = steamChatMode ? 760 : 820;
        MinWidth = steamChatMode ? 520 : 760;
        MinHeight = steamChatMode ? 360 : 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (steamChatMode)
        {
            ShowInTaskbar = false;
            WindowDecorations = WindowDecorations.BorderOnly;
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaTitleBarHeightHint = 38;
        }
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var canvasBrush = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#101010");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1D1D1D");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#282828");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#454545");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F2F2F2");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#B3B3B3");

        var btnSize = storefrontMode ? 38 : 36;
        var iconSize = storefrontMode ? 18 : 16;

        Button MakeToolbarIconButton(string svgPath, string tooltip, Action onClick, bool enabled = true)
        {
            var b = new Button
            {
                Width = btnSize,
                Height = btnSize,
                Padding = new Thickness(0),
                IsEnabled = enabled,
                Content = WindowsParityIcons.CreateStroke(svgPath, iconSize, textBrush, storefrontMode ? 1.8 : 1.7)
            };
            ToolTip.SetTip(b, tooltip);
            b.Click += (_, _) => onClick();
            return b;
        }

        _backButton = MakeToolbarIconButton(
            storefrontMode ? WindowsParityIcons.Back : WindowsParityIcons.BrowserBack,
            "Back",
            () => _activeTab?.WebView.GoBack(),
            enabled: false);

        _forwardButton = MakeToolbarIconButton(
            storefrontMode ? WindowsParityIcons.Forward : WindowsParityIcons.BrowserForward,
            "Forward",
            () => _activeTab?.WebView.GoForward(),
            enabled: false);

        _reloadButton = MakeToolbarIconButton(
            WindowsParityIcons.Reload,
            "Reload",
            () =>
            {
                if (_activeTab is not { } tab) return;
                if (tab.WebView.IsLoading) tab.WebView.Stop();
                else tab.WebView.Reload();
            });

        var homeButton = MakeToolbarIconButton(
            WindowsParityIcons.Home,
            "Home",
            () => _activeTab?.WebView.Navigate(_homeUrl));

        var externalBtn = MakeToolbarIconButton(
            WindowsParityIcons.ExternalLink,
            "Open in system browser",
            () =>
            {
                if (_oauthCallbackMatcher is not null)
                {
                    _ = _services.Platform.OpenPathOrUriAsync(_homeUrl, _lifetime.Token);
                    SetCaptureStatus("After signing in, paste the full GOG return address in the address bar above and press Enter.");
                    return;
                }
                var url = _activeTab?.WebView.CurrentUrl ?? _addressBar?.Text;
                if (!string.IsNullOrWhiteSpace(url))
                    _ = _services.Platform.OpenPathOrUriAsync(url, _lifetime.Token);
            });

        _addressBar = new TextBox
        {
            PlaceholderText = "Enter URL or search…",
            Text = startUrl,
            MinWidth = 200,
            MinHeight = btnSize,
            FontSize = 13,
            Padding = new Thickness(12, 8),
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = raisedBrush,
            Foreground = textBrush,
            BorderBrush = lineBrush
        };
        _addressBar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _activeTab is { } tab)
            {
                if (_oauthCallbackMatcher is not null && Uri.TryCreate(_addressBar.Text, UriKind.Absolute, out var callback)
                    && _oauthCallbackMatcher(callback))
                {
                    e.Handled = true;
                    _addressBar.Text = "";
                    _ = CaptureOAuthCallbackAsync(callback);
                    return;
                }
                if (_captureProvider is not null && (!Uri.TryCreate(_addressBar.Text, UriKind.Absolute, out var destination)
                    || !CefStorefrontWebCapture.CreateNavigationFilter(_captureProvider)(destination)))
                {
                    e.Handled = true;
                    SetCaptureStatus("Enter a valid sign-in address for this account.");
                    return;
                }
                tab.WebView.Navigate(_addressBar.Text ?? "");
                tab.WebView.Focus();
                e.Handled = true;
            }
        };

        var root = new Grid
        {
            Margin = steamChatMode
                ? new Thickness(0)
                : storefrontMode ? new Thickness(16, 8, 16, 8) : new Thickness(16, 10, 16, 10),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto")
        };

        if (steamChatMode)
        {
            // 1:1 Windows SteamFriendChatWindow.cs: clean dark title bar with title + close button,
            // zero browser tabs, zero address/navigation bar, zero Sync button, edge-to-edge Steam Chat viewport.
            var closeChatBtn = new Button
            {
                Width = 42,
                Height = 38,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Content = WindowsParityIcons.CreateStroke(WindowsParityIcons.Close, 12, textBrush, 1.6)
            };
            ToolTip.SetTip(closeChatBtn, Loc.T("UiClose", "Close"));
            closeChatBtn.Click += (_, _) => Close();

            var titleLabel = new TextBlock
            {
                Text = Title,
                Foreground = textBrush,
                FontSize = 13,
                FontWeight = FontWeight.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(14, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children = { titleLabel, closeChatBtn }
            };
            Grid.SetColumn(closeChatBtn, 1);

            var titleBar = new Border
            {
                Height = 38,
                Background = canvasBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = headerGrid
            };
            titleBar.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(titleBar).Properties.IsLeftButtonPressed)
                {
                    try { BeginMoveDrag(e); } catch { }
                }
            };
            Grid.SetRow(titleBar, 0);
            root.Children.Add(titleBar);
        }
        else if (storefrontMode)
        {
            // 1:1 Windows StorefrontBrowserView.cs: single unified toolbar (5 SVG buttons left | Address center | 5 store icon buttons + "..." menu right)
            var leftNav = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Children = { _backButton, _forwardButton, _reloadButton, homeButton, externalBtn }
            };

            string[] primaryKeys = ["steam", "epic", "gog", "ubisoft", "xbox"];
            var storeButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            foreach (var key in primaryKeys)
            {
                var item = StorefrontQuickItems.FirstOrDefault(s => s.Key == key);
                if (item is null) continue;
                var captured = item;
                var sBtn = new Button
                {
                    Width = 42,
                    Height = 38,
                    Padding = new Thickness(6),
                    Content = StorefrontIconView.Create(item.IconKey, 22, textBrush)
                };
                ToolTip.SetTip(sBtn, item.Label);
                sBtn.Click += (_, _) => OpenOrActivateStorefrontTab(captured);
                storeButtons.Children.Add(sBtn);
            }

            // Overflow "..." button for Amazon, Battle.net, Rockstar, EA, PlayStation, itch.io, Humble, GMG
            var overflowMenu = new ContextMenu();
            var overflowItems = new List<object>();
            (string Key, string Label, string IconKey, string Url, string ProfileKey)[] extraStores =
            [
                ("amazon", "Amazon Games", "Amazon", "https://gaming.amazon.com/home", "browser"),
                ("battlenet", "Battle.net", "BattleNet", "https://shop.battle.net/", "storefront-battlenet"),
                ("rockstar", "Rockstar", "Rockstar", "https://store.rockstargames.com/view-all-games", "storefront-rockstar"),
                ("ea", "EA", "EA", "https://www.ea.com/games", "storefront-ea"),
                ("playstation", "PlayStation", "PlayStation", "https://store.playstation.com/", "browser"),
                ("itch", "itch.io", "Itch", "https://itch.io/", "storefront-itch")
            ];
            foreach (var extra in extraStores)
            {
                var item = new StorefrontQuickItem(extra.Key, extra.Label, extra.IconKey, extra.Url, extra.ProfileKey);
                var mi = new MenuItem
                {
                    Header = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        Children =
                        {
                            StorefrontIconView.Create(extra.IconKey, 18, textBrush),
                            new TextBlock { Text = extra.Label, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                mi.Click += (_, _) => OpenOrActivateStorefrontTab(item);
                overflowItems.Add(mi);
            }
            overflowMenu.ItemsSource = overflowItems;

            var moreBtn = new Button
            {
                Width = 42,
                Height = 38,
                Padding = new Thickness(6),
                Content = new TextBlock { Text = "⋯", FontSize = 18, FontWeight = FontWeight.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                ContextMenu = overflowMenu
            };
            ToolTip.SetTip(moreBtn, "More stores");
            moreBtn.Click += (_, _) => overflowMenu.Open(moreBtn);
            storeButtons.Children.Add(moreBtn);

            var toolbar = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Margin = new Thickness(0, 0, 0, 8),
                Children = { leftNav, _addressBar, storeButtons }
            };
            Grid.SetColumn(_addressBar, 1);
            Grid.SetColumn(storeButtons, 2);
            Grid.SetRow(toolbar, 1);
            root.Children.Add(toolbar);
        }
        else
        {
            // 1:1 Windows DesktopBrowserView.cs: floating tab strip on CanvasBrush with inline "+" right after last tab
            _newTabButton = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                Margin = new Thickness(2, 0, 0, 0),
                Content = WindowsParityIcons.CreateStroke(WindowsParityIcons.PlusLarge, 14, textBrush, 1.8)
            };
            ToolTip.SetTip(_newTabButton, "New tab");
            _newTabButton.Click += (_, _) => OpenNewTab(DefaultBrowserHomeUrl, "browser", "New Tab");
            if (_captureProvider is null) _tabStrip.Children.Add(_newTabButton);

            var tabScroll = new ScrollViewer
            {
                MinHeight = 36,
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = _tabStrip
            };
            Grid.SetRow(tabScroll, 0);
            root.Children.Add(tabScroll);

            // Row 1: Floating navigation toolbar (4 SVG buttons left | Address bar center | External SVG right)
            var leftNav = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Children = { _backButton, _forwardButton, _reloadButton, homeButton }
            };

            var rightNav = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0),
                Children = { externalBtn }
            };

            var navGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                Margin = new Thickness(0, 0, 0, 8),
                Children = { leftNav, _addressBar, rightNav }
            };
            Grid.SetColumn(_addressBar, 1);
            Grid.SetColumn(rightNav, 2);
            Grid.SetRow(navGrid, 1);
            root.Children.Add(navGrid);
        }

        // Row 2: Storefront login & capture banner (only when capturing a storefront session)
        if (!string.IsNullOrWhiteSpace(_captureProvider))
        {
            var profile = CefStorefrontWebCapture.FindProfile(_captureProvider);
            var displayName = profile?.DisplayName ?? _captureProvider;
            var isSteam = string.Equals(_captureProvider, "Steam", StringComparison.OrdinalIgnoreCase);
            var isOAuth = _oauthCallbackCapture is not null;

            _captureButton = new Button
            {
                Content = isSteam ? "Capture Steam Web Session" : isOAuth ? $"Capture {displayName} Session" : "Capture & Import Library",
                Classes = { "accent" },
                Padding = new Thickness(14, 7)
            };
            _captureButton.Click += async (_, _) =>
            {
                if (isOAuth)
                    await CaptureCurrentOAuthCallbackAsync();
                else
                    await CaptureStorefrontSessionAsync(_captureProvider);
            };

            _captureStatusText = new TextBlock
            {
                Text = isOAuth
                    ? $"Sign in to {displayName}. If Google blocks sign-in, use the external browser button above."
                    : $"Sign in to {displayName}. LaunchLess will close this window after verifying your account. If it stays open, use the button to retry.",
                Foreground = textBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            };

            var bannerDock = new DockPanel { Margin = new Thickness(12, 8) };
            DockPanel.SetDock(_captureButton, Dock.Right);
            bannerDock.Children.Add(_captureButton);
            bannerDock.Children.Add(_captureStatusText);

            var bannerBorder = new Border
            {
                Background = surfaceBrush,
                BorderBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#3B82F6"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = bannerDock
            };
            Grid.SetRow(bannerBorder, 2);
            root.Children.Add(bannerBorder);
        }

        // Row 3: Edge-to-edge viewport in Steam Chat mode (matching Windows SteamFriendChatWindow);
        // rounded bordered WebView viewport in browser/storefront mode.
        if (steamChatMode)
        {
            Grid.SetRow(_viewportHost, 3);
            root.Children.Add(_viewportHost);
        }
        else
        {
            var viewportFrame = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                Background = surfaceBrush,
                ClipToBounds = true,
                Child = _viewportHost
            };
            Grid.SetRow(viewportFrame, 3);
            root.Children.Add(viewportFrame);
        }

        // Row 4: Auto-collapsing status notice (hidden when empty, no permanent footer bar)
        _statusText = new TextBlock
        {
            Text = "",
            Foreground = mutedBrush,
            FontSize = 12,
            Margin = new Thickness(4, 6, 4, 0),
            IsVisible = false
        };
        Grid.SetRow(_statusText, 4);
        root.Children.Add(_statusText);

        root.AddHandler(KeyDownEvent, SectionKeyDown, RoutingStrategies.Tunnel);
        Content = steamChatMode
            ? new Border
            {
                Background = canvasBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                Child = root
            }
            : root;

        Deactivated += (_, _) =>
        {
            if (_closed) return;
            try { _activeTab?.WebView.Session?.SetFocus(false); } catch { }
        };

        Func<Uri, bool>? navFilter = !string.IsNullOrWhiteSpace(_captureProvider) && (CefStorefrontWebCapture.Supports(_captureProvider) || _oauthCallbackCapture is not null)
            ? CefStorefrontWebCapture.CreateNavigationFilter(_captureProvider)
            : steamChatMode
                ? CefStorefrontWebCapture.CreateNavigationFilter("Steam")
                : null;

        if (_captureProvider is not null && navFilter is { } allowed)
        {
            navFilter = uri =>
            {
                if (allowed(uri)) return true;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closed && !_capturing)
                        SetCaptureStatus($"This sign-in page is not supported ({uri.Host}). Choose another sign-in method.");
                });
                return false;
            };
        }
        OpenNewTab(startUrl, profileKey, Title, navFilter);
    }

    public static EmbeddedBrowserWindow CreateBrowser(AvaloniaCoreServices services, string? url = null) =>
        new(
            services,
            initialUrl: string.IsNullOrWhiteSpace(url) ? DefaultBrowserHomeUrl : url,
            profileKey: "browser",
            title: "LaunchLess Browser",
            storefrontMode: false,
            steamChatMode: false);

    public static EmbeddedBrowserWindow CreateStorefronts(AvaloniaCoreServices services, string? storefrontKey = null)
    {
        var item = string.IsNullOrWhiteSpace(storefrontKey)
            ? StorefrontQuickItems[0]
            : StorefrontQuickItems.FirstOrDefault(s =>
                  s.Key.Equals(storefrontKey, StringComparison.OrdinalIgnoreCase)
                  || s.IconKey.Equals(storefrontKey, StringComparison.OrdinalIgnoreCase)
                  || s.Label.Equals(storefrontKey, StringComparison.OrdinalIgnoreCase))
              ?? StorefrontQuickItems[0];

        return new EmbeddedBrowserWindow(
            services,
            initialUrl: item.Url,
            profileKey: item.ProfileKey,
            title: $"Storefronts · {item.Label}",
            storefrontMode: true,
            steamChatMode: false);
    }

    internal static string FormatSteamChatTitle(string? friendDisplayName) =>
        string.IsNullOrWhiteSpace(friendDisplayName)
            ? Loc.T("UiSteamChat", "Steam Chat")
            : LocalizationService.FormatKey("FriendsSteamChatTitle", friendDisplayName.Trim());

    public static EmbeddedBrowserWindow CreateSteamChat(AvaloniaCoreServices services, string? friendDisplayName = null) =>
        new(
            services,
            initialUrl: CefStorefrontWebCapture.SteamChatUri.AbsoluteUri,
            profileKey: "storefront-steam",
            title: FormatSteamChatTitle(friendDisplayName),
            storefrontMode: false,
            steamChatMode: true);

    public static EmbeddedBrowserWindow CreateStorefrontLogin(AvaloniaCoreServices services, string provider)
    {
        ArgumentNullException.ThrowIfNull(services);
        var profile = CefStorefrontWebCapture.GetProfile(provider);
        return new EmbeddedBrowserWindow(
            services,
            initialUrl: profile.LoginUri.AbsoluteUri,
            profileKey: profile.ProfileKey,
            title: $"{profile.DisplayName} Sign-In",
            storefrontMode: false,
            steamChatMode: false,
            captureProvider: profile.Provider);
    }

    public static EmbeddedBrowserWindow CreateGogLogin(
        AvaloniaCoreServices services,
        Func<Uri, CancellationToken, Task<AccountLibraryReport>> connectGogAsync)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connectGogAsync);
        return new EmbeddedBrowserWindow(
            services,
            initialUrl: LinuxDownloadQueue.GogLoginUri.AbsoluteUri,
            profileKey: "storefront-gog",
            title: "GOG Sign-In",
            storefrontMode: false,
            steamChatMode: false,
            captureProvider: "GOG",
            oauthCallbackMatcher: uri => GogAuthorization.TryGetCode(uri, out _),
            oauthCallbackCapture: async (callbackUri, ct) =>
            {
                var report = await connectGogAsync(callbackUri, ct);
                return $"Imported {report.Total} GOG games ({report.Added} new).";
            });
    }

    private void OpenOrActivateStorefrontTab(StorefrontQuickItem item)
    {
        var existing = _tabs.FirstOrDefault(t => string.Equals(t.ProfileKey, item.ProfileKey, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(item.ProfileKey, "browser", StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            ActivateTab(existing);
            return;
        }
        OpenNewTab(item.Url, item.ProfileKey, item.Label);
    }

    private void OpenNewTab(string url, string profileKey, string initialTitle, Func<Uri, bool>? navigationFilter = null)
    {
        var webView = new LinuxWebViewControl(_services, profileKey, url, navigationFilter);
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        var titleBlock = new TextBlock
        {
            Text = TruncateTitle(initialTitle),
            Foreground = textBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 170,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var closeBtn = new Button
        {
            Content = "×",
            Padding = new Thickness(5, 1),
            FontSize = 11,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };

        var chipContent = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { titleBlock, closeBtn }
        };

        var chip = new Border
        {
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = chipContent
        };

        var tab = new BrowserTab
        {
            WebView = webView,
            ProfileKey = profileKey,
            TabChip = chip,
            TitleBlock = titleBlock,
            Title = initialTitle,
            Url = url
        };

        chip.PointerPressed += (_, _) => ActivateTab(tab);
        closeBtn.Click += async (_, _) => await CloseTabAsync(tab);

        webView.NavigationStateChanged += (_, e) =>
        {
            if (_closed) return;
            tab.Url = e.CurrentUrl;
            if (!string.IsNullOrWhiteSpace(e.Title))
            {
                tab.Title = e.Title;
                tab.TitleBlock.Text = TruncateTitle(e.Title);
            }
            if (ReferenceEquals(_activeTab, tab))
                SyncToolbarFromTab(tab);

            if (_oauthCallbackMatcher is not null && _oauthCallbackCapture is not null
                && !_capturing && !CapturedSession && !_closed
                && Uri.TryCreate(e.CurrentUrl, UriKind.Absolute, out var callbackUri)
                && _oauthCallbackMatcher(callbackUri))
            {
                _ = CaptureOAuthCallbackAsync(callbackUri);
            }
            else if (_captureProvider is { } provider && _oauthCallbackMatcher is null && ReferenceEquals(tab, _activeTab))
            {
                var version = ++_navigationVersion;
                if (e.IsLoading) _lastCaptureUrl = null;
                else if (e.CurrentUrl != _lastCaptureUrl && CefStorefrontWebCapture.CanCheckSignIn(provider, e.CurrentUrl))
                    _ = CheckSignInAfterNavigationAsync(tab, provider, e.CurrentUrl, version);
            }
        };

        webView.PopupRequested += (_, e) =>
        {
            if (_closed) return;
            // Steam Chat mode matches Windows SteamFriendChatWindow: never spawn browser tabs from popups.
            if (_steamChatMode) return;
            if (e.TargetUrl is { IsAbsoluteUri: true } target && target.Scheme is "http" or "https")
            {
                if (navigationFilter is not null && !navigationFilter(target)) return;
                if (_captureProvider is not null)
                {
                    // CEF OSR cancels native popups. Keep the provider's original request context.
                    if (_oauthCallbackMatcher?.Invoke(target) == true)
                        _ = CaptureOAuthCallbackAsync(target);
                    else
                        tab.WebView.Navigate(target.AbsoluteUri);
                    return;
                }
                OpenNewTab(target.AbsoluteUri, tab.ProfileKey, target.Host, navigationFilter);
            }
            else if (_captureProvider is not null)
                SetCaptureStatus("This sign-in method needs a separate window. Try another sign-in method.");
        };

        _tabs.Add(tab);
        if (_newTabButton is not null && _captureProvider is null)
        {
            var insertIdx = Math.Max(0, _tabStrip.Children.IndexOf(_newTabButton));
            _tabStrip.Children.Insert(insertIdx, chip);
        }
        else
        {
            _tabStrip.Children.Add(chip);
        }
        _viewportHost.Children.Add(webView);
        ActivateTab(tab);
    }

    private void ActivateTab(BrowserTab target)
    {
        var accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#3B82F6");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var canvasBrush = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#14161A");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        _activeTab = target;
        foreach (var tab in _tabs)
        {
            var isCurrent = ReferenceEquals(tab, target);
            tab.WebView.IsVisible = isCurrent;
            tab.WebView.SetHidden(!isCurrent);
            tab.TabChip.Background = isCurrent ? canvasBrush : surfaceBrush;
            tab.TabChip.BorderBrush = isCurrent ? accentBrush : lineBrush;
        }

        SyncToolbarFromTab(target);
        target.WebView.Focus();
    }

    private async Task CloseTabAsync(BrowserTab tab)
    {
        var idx = _tabs.IndexOf(tab);
        if (idx < 0) return;

        _tabs.RemoveAt(idx);
        _tabStrip.Children.Remove(tab.TabChip);
        _viewportHost.Children.Remove(tab.WebView);
        await tab.WebView.DisposeAsync();
        if (_closed) return;

        if (_tabs.Count == 0)
        {
            if (string.IsNullOrWhiteSpace(_captureProvider) && !_steamChatMode)
            {
                var fallbackUrl = _storefrontMode ? _homeUrl : DefaultBrowserHomeUrl;
                var fallbackProfile = _storefrontMode ? tab.ProfileKey : "browser";
                var fallbackTitle = _storefrontMode ? (Title ?? "Stores") : "New Tab";
                OpenNewTab(fallbackUrl, fallbackProfile, fallbackTitle);
                return;
            }
            Close();
            return;
        }

        if (ReferenceEquals(_activeTab, tab))
            ActivateTab(_tabs[Math.Clamp(idx, 0, _tabs.Count - 1)]);
    }

    private void SyncToolbarFromTab(BrowserTab tab)
    {
        if (_steamChatMode || _closed) return;
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F2F2F2");
        var iconSize = _storefrontMode ? 18 : 16;
        _backButton.IsEnabled = tab.WebView.CanGoBack;
        _forwardButton.IsEnabled = tab.WebView.CanGoForward;
        _reloadButton.Content = WindowsParityIcons.CreateStroke(
            tab.WebView.IsLoading ? WindowsParityIcons.Close : WindowsParityIcons.Reload,
            iconSize,
            textBrush,
            _storefrontMode ? 1.8 : 1.7);
        if (!_addressBar.IsFocused)
            _addressBar.Text = tab.WebView.CurrentUrl;
        var notice = tab.WebView.IsLoading ? $"Loading {tab.WebView.CurrentUrl}…" : "";
        _statusText.Text = notice;
        _statusText.IsVisible = !string.IsNullOrWhiteSpace(notice);
    }

    private async Task CheckSignInAfterNavigationAsync(BrowserTab tab, string provider, string url, int version)
    {
        // Wait for the redirect chain to settle. The provider still has to verify the session.
        try { await Task.Delay(750, _lifetime.Token); }
        catch (OperationCanceledException) { return; }
        if (_closed || _capturing || CapturedSession || version != _navigationVersion
            || tab != _activeTab || tab.WebView.IsLoading || tab.WebView.CurrentUrl != url) return;
        _lastCaptureUrl = url;
        await CaptureStorefrontSessionAsync(provider);
    }

    internal static bool ShouldAutoCloseAfterCapture(string? captureProvider, bool capturedSession, bool closed) =>
        !closed && capturedSession && !string.IsNullOrWhiteSpace(captureProvider);

    private async Task CaptureCurrentOAuthCallbackAsync()
    {
        var currentUrl = _activeTab?.WebView.CurrentUrl;
        if (!string.IsNullOrWhiteSpace(currentUrl)
            && Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri)
            && _oauthCallbackMatcher?.Invoke(uri) == true)
        {
            await CaptureOAuthCallbackAsync(uri);
        }
        else
        {
            SetCaptureStatus($"Complete sign-in to {_captureProvider} in the browser below first.");
        }
    }

    private async Task CaptureOAuthCallbackAsync(Uri callbackUri)
    {
        if (_capturing || _closed || CapturedSession || _oauthCallbackCapture is null) return;
        _capturing = true;
        var shouldClose = false;
        if (_captureButton is not null) _captureButton.IsEnabled = false;
        SetCaptureStatus($"Connecting {_captureProvider} account and syncing library…");

        try
        {
            var summary = await _oauthCallbackCapture(callbackUri, _lifetime.Token);
            CapturedSession = true;
            SetCaptureStatus(summary);
            shouldClose = ShouldAutoCloseAfterCapture(_captureProvider, CapturedSession, _closed);
        }
        catch (OperationCanceledException)
        {
            SetCaptureStatus("Sign-in cancelled.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("EmbeddedBrowserWindow", $"OAuth sign-in capture failed for {_captureProvider}.", ex);
            SetCaptureStatus($"Sign-in failed: {ex.Message}");
        }
        finally
        {
            _capturing = false;
            if (_captureButton is not null && !_closed && !shouldClose)
                _captureButton.IsEnabled = true;
        }

        if (shouldClose && !_closed)
            Close();
    }

    private async Task CaptureStorefrontSessionAsync(string provider)
    {
        if (_capturing || _closed || CapturedSession) return;
        var session = _activeTab?.WebView.Session;
        if (session is null || session.IsDisposed)
        {
            SetCaptureStatus("Browser session is not ready yet. Install or wait for CEF to load first.");
            return;
        }

        if (!Uri.TryCreate(session.CurrentUrl, UriKind.Absolute, out var official)
            || CefStorefrontWebCapture.EvaluateNavigation(provider, official) != StoreNavigationDecision.AllowOfficialPage)
        {
            SetCaptureStatus($"Finish signing in and return to {provider} first.");
            return;
        }
        _capturing = true;
        var shouldClose = false;
        if (_captureButton is not null) _captureButton.IsEnabled = false;
        SetCaptureStatus($"Capturing {provider} session…");

        try
        {
            if (string.Equals(provider, "Steam", StringComparison.OrdinalIgnoreCase))
            {
                var steamSession = await _services.StorefrontWebCapture.CaptureSteamWebSessionAsync(session, _lifetime.Token);
                CapturedSession = true;
                var cookiesNote = steamSession.AchievementsAvailable ? "with Steam Community cookies" : "without Community cookies";
                SetCaptureStatus($"Captured Steam web session for {steamSession.DisplayName} ({steamSession.AccountId}) {cookiesNote}.");
            }
            else
            {
                var progress = new Progress<int>(pct => Dispatcher.UIThread.Post(() =>
                    SetCaptureStatus($"Importing {provider} library… {pct}%")));
                var report = await _services.StorefrontWebCapture.CaptureAndImportStorefrontAsync(
                    provider,
                    session,
                    interactive: true,
                    progress: progress,
                    ct: _lifetime.Token);
                CapturedSession = true;
                SetCaptureStatus($"Imported {report.Total} {provider} games ({report.Added} new, {report.Updated} updated).");
            }

            shouldClose = ShouldAutoCloseAfterCapture(_captureProvider, CapturedSession, _closed);
        }
        catch (CefStorefrontSignInRequiredException ex)
        {
            SetCaptureStatus(ex.Message);
        }
        catch (OperationCanceledException)
        {
            SetCaptureStatus("Capture cancelled.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("EmbeddedBrowserWindow", $"Storefront capture failed for {provider}.", ex);
            SetCaptureStatus($"Capture failed: {ex.Message}");
        }
        finally
        {
            _capturing = false;
            if (_captureButton is not null && !_closed && !shouldClose)
                _captureButton.IsEnabled = true;
        }

        if (shouldClose && !_closed)
            Close();
    }

    private void SetCaptureStatus(string message)
    {
        _statusText.Text = message;
        if (_captureStatusText is not null)
            _captureStatusText.Text = message;
    }

    private void SectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (_steamChatMode)
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
                return;
            }
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.T when _captureProvider is null:
                    OpenNewTab(DefaultBrowserHomeUrl, "browser", "New Tab");
                    e.Handled = true;
                    return;
                case Key.W when _activeTab is { } current:
                    _ = CloseTabAsync(current);
                    e.Handled = true;
                    return;
                case Key.L:
                    _addressBar.Focus();
                    _addressBar.SelectAll();
                    e.Handled = true;
                    return;
                case Key.R:
                    _activeTab?.WebView.Reload();
                    e.Handled = true;
                    return;
            }
        }
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            if (e.Key == Key.Left) { _activeTab?.WebView.GoBack(); e.Handled = true; return; }
            if (e.Key == Key.Right) { _activeTab?.WebView.GoForward(); e.Handled = true; return; }
        }
        else if (e.Key == Key.F5)
        {
            _activeTab?.WebView.Reload();
            e.Handled = true;
            return;
        }
        else if (e.Key == Key.Escape)
        {
            if (_activeTab?.WebView.IsLoading == true)
                _activeTab.WebView.Stop();
            else if (IsVisible)
                Close();
            else return;
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_closed)
        {
            base.OnClosed(e);
            return;
        }
        _closed = true;
        try { _lifetime.Cancel(); } catch { }

        var tabsToDispose = _tabs.ToArray();
        _tabs.Clear();
        _activeTab = null;
        _viewportHost.Children.Clear();
        _tabStrip.Children.Clear();
        foreach (var tab in tabsToDispose)
        {
            _ = DisposeTabSafelyAsync(tab);
        }

        base.OnClosed(e);
    }

    private static async Task DisposeTabSafelyAsync(BrowserTab tab)
    {
        try { await tab.WebView.DisposeAsync(); }
        catch { }
    }

    private static string TruncateTitle(string title) =>
        string.IsNullOrWhiteSpace(title)
            ? "New Tab"
            : title.Length <= 28 ? title : title[..27] + "…";
}
