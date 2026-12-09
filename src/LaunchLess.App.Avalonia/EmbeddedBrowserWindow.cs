using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Desktop.Services;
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

    private readonly AvaloniaCoreServices _services;
    private readonly ResolvedAppearancePalette _palette;
    private readonly List<BrowserTab> _tabs = [];
    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, Spacing = 4 };
    private readonly Grid _viewportHost = new();
    private readonly TextBox _addressBar;
    private readonly Button _backButton;
    private readonly Button _forwardButton;
    private readonly Button _reloadButton;
    private readonly TextBlock _statusText;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly string? _captureProvider;
    private readonly bool _steamChatMode;
    private Button? _captureButton;
    private TextBlock? _captureStatusText;
    private BrowserTab? _activeTab;
    private bool _capturing;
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
        : this(services, initialUrl, profileKey, title, storefrontMode, steamChatMode, captureProvider: null)
    {
    }

    private EmbeddedBrowserWindow(
        AvaloniaCoreServices services,
        string? initialUrl,
        string profileKey,
        string? title,
        bool storefrontMode,
        bool steamChatMode,
        string? captureProvider)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _palette = AvaloniaAppearanceService.Current;
        _steamChatMode = steamChatMode;
        _captureProvider = captureProvider;

        Title = string.IsNullOrWhiteSpace(title)
            ? steamChatMode
                ? "Steam Chat"
                : storefrontMode
                    ? "Storefronts"
                    : "LaunchLess Browser"
            : title;
        Width = steamChatMode ? 980 : 1220;
        Height = steamChatMode ? 720 : 820;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto")
        };

        // Row 0: Tab bar
        var tabBarDock = new DockPanel { Margin = new Thickness(8, 6, 8, 4) };
        var newTabBtn = new Button
        {
            Content = "+",
            Padding = new Thickness(10, 4),
            Margin = new Thickness(6, 0, 0, 0)
        };
        newTabBtn.Click += (_, _) => OpenNewTab("https://store.steampowered.com/", "browser", "New Tab");
        DockPanel.SetDock(newTabBtn, Dock.Right);
        tabBarDock.Children.Add(newTabBtn);

        var tabScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _tabStrip
        };
        tabBarDock.Children.Add(tabScroll);

        var tabBarBorder = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = tabBarDock
        };
        Grid.SetRow(tabBarBorder, 0);
        root.Children.Add(tabBarBorder);

        // Row 1: Navigation toolbar
        _backButton = new Button { Content = "←", Padding = new Thickness(10, 5), IsEnabled = false };
        _backButton.Click += (_, _) => _activeTab?.WebView.GoBack();

        _forwardButton = new Button { Content = "→", Padding = new Thickness(10, 5), IsEnabled = false };
        _forwardButton.Click += (_, _) => _activeTab?.WebView.GoForward();

        _reloadButton = new Button { Content = "↻", Padding = new Thickness(10, 5) };
        _reloadButton.Click += (_, _) =>
        {
            if (_activeTab is not { } tab) return;
            if (tab.WebView.IsLoading) tab.WebView.Stop();
            else tab.WebView.Reload();
        };

        _addressBar = new TextBox
        {
            PlaceholderText = "Enter URL or search…",
            Text = initialUrl ?? "",
            VerticalAlignment = VerticalAlignment.Center
        };
        _addressBar.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _activeTab is { } tab)
            {
                tab.WebView.Navigate(_addressBar.Text ?? "");
                tab.WebView.Focus();
                e.Handled = true;
            }
        };

        var externalBtn = new Button { Content = "External ↗", Padding = new Thickness(10, 5) };
        externalBtn.Click += async (_, _) =>
        {
            var url = _activeTab?.WebView.CurrentUrl ?? _addressBar.Text;
            if (!string.IsNullOrWhiteSpace(url))
                await _services.Platform.OpenPathOrUriAsync(url, _lifetime.Token);
        };

        var navGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(8, 6)
        };
        Grid.SetColumn(_backButton, 0);
        Grid.SetColumn(_forwardButton, 1);
        Grid.SetColumn(_reloadButton, 2);
        Grid.SetColumn(_addressBar, 3);
        Grid.SetColumn(externalBtn, 4);
        navGrid.Children.Add(_backButton);
        navGrid.Children.Add(_forwardButton);
        navGrid.Children.Add(_reloadButton);
        navGrid.Children.Add(_addressBar);
        navGrid.Children.Add(externalBtn);

        if (steamChatMode)
        {
            var captureSteamBtn = new Button { Content = "Sync Steam Session", Padding = new Thickness(10, 5), Classes = { "accent" } };
            captureSteamBtn.Click += async (_, _) => await CaptureStorefrontSessionAsync("Steam");
            navGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            Grid.SetColumn(captureSteamBtn, 5);
            navGrid.Children.Add(captureSteamBtn);
        }

        var navBorder = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = navGrid
        };
        Grid.SetRow(navBorder, 1);
        root.Children.Add(navBorder);

        // Row 2: Storefronts quick-switcher bar
        if (storefrontMode)
        {
            var switcherPanel = new WrapPanel
            {
                ItemSpacing = 6,
                LineSpacing = 4,
                Margin = new Thickness(8, 6)
            };

            foreach (var item in StorefrontQuickItems)
            {
                var content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        StorefrontIconView.Create(item.IconKey, 16, textBrush),
                        new TextBlock { Text = item.Label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12 }
                    }
                };
                var btn = new Button { Content = content, Padding = new Thickness(10, 4) };
                btn.Click += (_, _) => OpenOrActivateStorefrontTab(item);
                switcherPanel.Children.Add(btn);
            }

            var switcherBorder = new Border
            {
                Background = surfaceBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = switcherPanel
            };
            Grid.SetRow(switcherBorder, 2);
            root.Children.Add(switcherBorder);
        }

        // Row 3: Storefront login & capture banner
        if (!string.IsNullOrWhiteSpace(_captureProvider))
        {
            var profile = CefStorefrontWebCapture.FindProfile(_captureProvider);
            var displayName = profile?.DisplayName ?? _captureProvider;
            var isSteam = string.Equals(_captureProvider, "Steam", StringComparison.OrdinalIgnoreCase);

            _captureButton = new Button
            {
                Content = isSteam ? "Capture Steam Web Session" : "Capture & Import Library",
                Classes = { "accent" },
                Padding = new Thickness(14, 7)
            };
            _captureButton.Click += async (_, _) => await CaptureStorefrontSessionAsync(_captureProvider);

            _captureStatusText = new TextBlock
            {
                Text = isSteam
                    ? "Sign in to Steam below, then click 'Capture Steam Web Session' to link your library, friends, and achievements."
                    : $"Sign in to {displayName} below, then click 'Capture & Import Library' once logged in.",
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
                BorderThickness = new Thickness(0, 0, 0, 2),
                Child = bannerDock
            };
            Grid.SetRow(bannerBorder, 3);
            root.Children.Add(bannerBorder);
        }

        // Row 4: WebView viewport
        Grid.SetRow(_viewportHost, 4);
        root.Children.Add(_viewportHost);

        // Row 5: Status bar
        _statusText = new TextBlock
        {
            Text = "Ready",
            Foreground = mutedBrush,
            FontSize = 12,
            Margin = new Thickness(10, 4)
        };
        var statusBorder = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = _statusText
        };
        Grid.SetRow(statusBorder, 5);
        root.Children.Add(statusBorder);

        Content = root;

        var startUrl = !string.IsNullOrWhiteSpace(initialUrl)
            ? initialUrl
            : steamChatMode
                ? CefStorefrontWebCapture.SteamChatUri.AbsoluteUri
                : "https://store.steampowered.com/";

        Func<Uri, bool>? navFilter = !string.IsNullOrWhiteSpace(_captureProvider) && CefStorefrontWebCapture.Supports(_captureProvider)
            ? CefStorefrontWebCapture.CreateNavigationFilter(_captureProvider)
            : null;

        OpenNewTab(startUrl, profileKey, Title, navFilter);
    }

    public static EmbeddedBrowserWindow CreateBrowser(AvaloniaCoreServices services, string? url = null) =>
        new(
            services,
            initialUrl: string.IsNullOrWhiteSpace(url) ? "https://store.steampowered.com/" : url,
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

    public static EmbeddedBrowserWindow CreateSteamChat(AvaloniaCoreServices services) =>
        new(
            services,
            initialUrl: CefStorefrontWebCapture.SteamChatUri.AbsoluteUri,
            profileKey: "storefront-steam",
            title: "Steam Chat",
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
            tab.Url = e.CurrentUrl;
            if (!string.IsNullOrWhiteSpace(e.Title))
            {
                tab.Title = e.Title;
                tab.TitleBlock.Text = TruncateTitle(e.Title);
            }
            if (ReferenceEquals(_activeTab, tab))
                SyncToolbarFromTab(tab);
        };

        webView.PopupRequested += (_, e) =>
        {
            if (e.TargetUrl is { IsAbsoluteUri: true } target && target.Scheme is "http" or "https")
                OpenNewTab(target.AbsoluteUri, tab.ProfileKey, target.Host, navigationFilter);
        };

        _tabs.Add(tab);
        _tabStrip.Children.Add(chip);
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

        if (_tabs.Count == 0)
        {
            Close();
            return;
        }

        if (ReferenceEquals(_activeTab, tab))
            ActivateTab(_tabs[Math.Clamp(idx, 0, _tabs.Count - 1)]);
    }

    private void SyncToolbarFromTab(BrowserTab tab)
    {
        _backButton.IsEnabled = tab.WebView.CanGoBack;
        _forwardButton.IsEnabled = tab.WebView.CanGoForward;
        _reloadButton.Content = tab.WebView.IsLoading ? "✕" : "↻";
        if (!_addressBar.IsFocused)
            _addressBar.Text = tab.WebView.CurrentUrl;
        _statusText.Text = tab.WebView.IsLoading
            ? $"Loading {tab.WebView.CurrentUrl}…"
            : $"{(string.IsNullOrWhiteSpace(tab.WebView.PageTitle) ? tab.Title : tab.WebView.PageTitle)} · {tab.WebView.CurrentUrl}";
    }

    private async Task CaptureStorefrontSessionAsync(string provider)
    {
        if (_capturing || _closed) return;
        var session = _activeTab?.WebView.Session;
        if (session is null || session.IsDisposed)
        {
            SetCaptureStatus("Browser session is not ready yet. Install or wait for CEF to load first.");
            return;
        }

        _capturing = true;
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
            if (_captureButton is not null && !_closed)
                _captureButton.IsEnabled = true;
        }
    }

    private void SetCaptureStatus(string message)
    {
        _statusText.Text = message;
        if (_captureStatusText is not null)
            _captureStatusText.Text = message;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.T:
                    OpenNewTab("https://store.steampowered.com/", "browser", "New Tab");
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
            else
                Close();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();

        var tabsToDispose = _tabs.ToArray();
        _tabs.Clear();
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
