using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public sealed class DesktopBrowserView : UserControl, IDisposable
{
    public const int TabLimit = 8;
    public static readonly Uri DefaultHomeUri = new("https://www.google.com/");

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);
    private static readonly byte[] SessionEntropy = System.Text.Encoding.UTF8.GetBytes("LauncherLess/DesktopBrowser/v1");
    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "javascript", "file", "data", "vbscript", "about", "edge", "chrome", "ftp", "mailto", "blob", "filesystem"
    };

    private readonly string _profileRoot;
    private readonly string _profilePath;
    private readonly string _sessionPath;
    private readonly bool _inGameOverlay;

    private readonly StackPanel _tabStrip = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly ScrollViewer _tabsScroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
    };
    private readonly Button _newTabButton = new();
    private readonly Button _backButton = new();
    private readonly Button _forwardButton = new();
    private readonly Button _reloadButton = new();
    private readonly Button _homeButton = new();
    private readonly Button _openExternalButton = new();
    private readonly TextBox _addressBox = new()
    {
        FontSize = 13,
        MinHeight = 36,
        Padding = new Thickness(10, 6, 10, 6),
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _addressPlaceholder = new()
    {
        FontSize = 13,
        Margin = new Thickness(12, 0, 12, 0),
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
        Opacity = 0.65
    };
    private readonly Grid _pagesHost = new() { ClipToBounds = true };
    private readonly Border _statusOverlay = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Padding = new Thickness(28, 22, 28, 22),
        CornerRadius = new CornerRadius(10),
        BorderThickness = new Thickness(1),
        MaxWidth = 540
    };
    private readonly TextBlock _statusText = new()
    {
        FontSize = 14,
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 16)
    };
    private readonly Button _retryButton = new();
    private readonly Button _statusOpenExternalButton = new();
    private readonly TextBlock _notice = new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(4, 6, 4, 0),
        Visibility = Visibility.Collapsed
    };

    private readonly List<BrowserTab> _tabs = [];
    private BrowserTab? _activeTab;
    private CoreWebView2Environment? _environment;
    private IDisposable? _profileLease;
    private Task? _initialization;
    private int _initializationGeneration;
    private Uri? _pendingUri;
    private DispatcherTimer? _sessionSaveTimer;
    private int _sessionRestores;
    private bool _sessionLoaded;
    private bool _ready;
    private bool _startupFailed;
    private bool _isActivePage;
    private bool _disposed;

    public DesktopBrowserView(string databasePath) : this(databasePath, inGameOverlay: false) { }

    internal DesktopBrowserView(string databasePath, bool inGameOverlay)
    {
        _inGameOverlay = inGameOverlay;
        var dataDirectory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(databasePath))!;
        _profileRoot = System.IO.Path.Combine(dataDirectory, "WebProfiles", inGameOverlay ? "GameOverlayBrowser" : "DesktopBrowser");
        _profilePath = System.IO.Path.Combine(_profileRoot, "Profile");
        _sessionPath = System.IO.Path.Combine(_profileRoot, "session.bin");

        BuildLayout();
        ApplyLocalization();
        UpdateToolbarState();

        LocalizationService.LanguageChanged += LocalizationService_LanguageChanged;
        PreviewKeyDown += DesktopBrowserView_PreviewKeyDown;
    }

    internal bool DeferWebViewInitializationForTesting { get; set; }
    internal int TabCount => _tabs.Count;
    internal string? ActiveTabUrl => _activeTab?.Url;
    internal Uri? PendingUri => _pendingUri;
    internal string AddressText => _addressBox.Text;
    internal string NoticeText => _notice.Text;
    internal IReadOnlyList<string> TabUrls => _tabs.Select(tab => tab.Url).ToArray();
    internal bool IsAddressFocused => _addressBox.IsKeyboardFocusWithin;
    internal event Action<bool>? WebTextFieldFocusChanged;
    internal event Action? WebTextFieldTyping;
    internal event Action<bool>? AddressFocusChanged;

    internal void AttachVirtualKeyboardPhysicalTyping(ConsoleVirtualKeyboard keyboard) =>
        keyboard.TrackPhysicalTyping(_addressBox);

    internal void FocusAddressBarForVirtualKeyboard()
    {
        if (_disposed) return;
        _addressBox.Focus();
        _addressBox.SelectAll();
        AddressFocusChanged?.Invoke(true);
    }

    internal void InsertAddressText(string value)
    {
        if (_disposed || string.IsNullOrEmpty(value)) return;
        if (!_addressBox.IsKeyboardFocused) _addressBox.Focus();
        var start = _addressBox.SelectionStart;
        _addressBox.SelectedText = value;
        _addressBox.CaretIndex = start + value.Length;
        _addressBox.SelectionLength = 0;
    }

    internal void BackspaceAddressText()
    {
        if (_disposed) return;
        if (!_addressBox.IsKeyboardFocused) _addressBox.Focus();
        if (_addressBox.SelectionLength > 0)
        {
            _addressBox.SelectedText = "";
            return;
        }
        if (_addressBox.CaretIndex > 0)
        {
            var caret = _addressBox.CaretIndex - 1;
            _addressBox.Text = _addressBox.Text.Remove(caret, 1);
            _addressBox.CaretIndex = caret;
        }
    }

    internal void MoveAddressCaret(int delta)
    {
        if (_disposed) return;
        if (!_addressBox.IsKeyboardFocused) _addressBox.Focus();
        _addressBox.CaretIndex = Math.Clamp(_addressBox.CaretIndex + delta, 0, _addressBox.Text.Length);
        _addressBox.SelectionLength = 0;
    }

    internal void ClearAddressText()
    {
        if (_disposed) return;
        _addressBox.Clear();
        _addressBox.CaretIndex = 0;
    }

    internal void SubmitAddressFromVirtualKeyboard() => NavigateAddressBar();

    internal void FocusActiveWebView()
    {
        if (!_disposed && _activeTab is { IsInitialized: true })
            _activeTab.View.Focus();
    }

    internal void NotifyWebTextFieldFocusForTesting(bool focused) =>
        WebTextFieldFocusChanged?.Invoke(focused);

    public static bool TryNormalizeBrowserUri(string? input, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 16_384) return false;
        var trimmed = input.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)) return false;
        if (parsed.UserInfo.Length > 0 || parsed.Scheme is not ("http" or "https") || !parsed.IsDefaultPort) return false;
        if (string.IsNullOrWhiteSpace(parsed.Host)) return false;
        uri = parsed;
        return true;
    }

    public static bool TryResolveAddressInput(string? rawInput, out Uri uri)
    {
        uri = null!;
        var text = (rawInput ?? "").Trim();
        if (text.Length == 0) return false;

        if (!text.Contains(' ', StringComparison.Ordinal))
        {
            var hasSchemeSeparator = text.Contains("://", StringComparison.Ordinal);
            var colonIndex = text.IndexOf(':');
            var hasBlockedScheme = colonIndex > 0 && BlockedSchemes.Contains(text[..colonIndex]);
            if (hasSchemeSeparator || hasBlockedScheme)
            {
                return TryNormalizeBrowserUri(text, out uri);
            }

            if (text.Contains('.', StringComparison.Ordinal)
                && !text.StartsWith('.')
                && !text.EndsWith('.')
                && TryNormalizeBrowserUri("https://" + text, out uri))
            {
                return true;
            }
        }

        uri = new Uri("https://www.google.com/search?q=" + Uri.EscapeDataString(text));
        return true;
    }

    public void OpenAddress(Uri uri)
    {
        if (_disposed || !TryNormalizeBrowserUri(uri.AbsoluteUri, out var safe)) return;
        _pendingUri = safe;
        ShowNotice("");

        if (_ready && _isActivePage)
        {
            _ = ConsumePendingAddressAsync();
        }
        else if (!_addressBox.IsKeyboardFocused)
        {
            _addressBox.Text = safe.AbsoluteUri;
        }
    }

    public async Task OnNavigatedToAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        _isActivePage = true;
        var generation = _initializationGeneration;

        try
        {
            if (_initialization is null && !_ready)
            {
                generation = ++_initializationGeneration;
                _startupFailed = false;
                _statusOverlay.Visibility = Visibility.Collapsed;
                _initialization = InitializeBrowserAsync(generation);
            }
            else
            {
                generation = _initializationGeneration;
            }

            if (_initialization is { } init)
            {
                await init.WaitAsync(StartupTimeout, cancellationToken);
            }

            if (_disposed || !_isActivePage || generation != _initializationGeneration || !_ready) return;

            await ConsumePendingAddressAsync();
            if (_disposed || !_isActivePage || generation != _initializationGeneration || !_ready) return;

            if (_activeTab is { IsInitialized: true, View.CoreWebView2: { } core })
            {
                core.IsMuted = false;
            }
            else if (_activeTab is { IsInitialized: false, IsInitializing: false } pendingTab
                && !DeferWebViewInitializationForTesting
                && _environment is not null)
            {
                pendingTab.IsLoading = true;
                UpdateToolbarState();
                UpdateStatusOverlay();
                _ = InitializeSelectedTabAsync(pendingTab);
            }

            UpdateToolbarState();
            UpdateStatusOverlay();
        }
        catch (OperationCanceledException) when (_disposed || cancellationToken.IsCancellationRequested)
        {
        }
        catch (TimeoutException) when (generation == _initializationGeneration)
        {
            ObserveTask(_initialization);
            _initializationGeneration++;
            _initialization = null;
            ShowStartupFailure(LocalizationService.TranslateKey("DesktopBrowserStartupTimeout"));
        }
        catch (Exception) when (generation == _initializationGeneration)
        {
            _initialization = null;
            ShowStartupFailure(LocalizationService.TranslateKey("DesktopBrowserStartupFailed"));
        }
    }

    public void OnNavigatedFrom()
    {
        _isActivePage = false;
        if (_inGameOverlay)
        {
            WebTextFieldFocusChanged?.Invoke(false);
            AddressFocusChanged?.Invoke(false);
        }
        foreach (var tab in _tabs)
        {
            if (tab.IsInitialized && tab.View.CoreWebView2 is { } core)
            {
                core.IsMuted = true;
            }
            if (tab.IsInitialized)
            {
                _ = WebViewPerformance.TrySuspendWhenHiddenAsync(tab.View);
            }
        }
        FlushSession();
    }

    public void ReleaseBrowserViews()
    {
        if (_disposed) return;
        FlushSession();
        _sessionSaveTimer?.Stop();
        _initializationGeneration++;
        ObserveTask(_initialization);
        _initialization = null;
        _ready = false;
        _sessionLoaded = false;
        _startupFailed = false;
        _activeTab = null;

        foreach (var tab in _tabs.ToArray())
        {
            _pagesHost.Children.Remove(tab.Page);
            _tabStrip.Children.Remove(tab.TabChrome);
            DisposeTab(tab);
        }
        _tabs.Clear();
        _environment = null;
        _profileLease?.Dispose();
        _profileLease = null;

        _statusOverlay.Visibility = Visibility.Collapsed;
        if (_pendingUri is { } pending)
        {
            _addressBox.Text = pending.AbsoluteUri;
        }
        else
        {
            _addressBox.Text = "";
        }
        UpdateToolbarState();
    }

    internal async Task CreateNewTabForTestingAsync(Uri? address = null) =>
        await CreateTabAsync(address, activate: true, isUntouchedHome: address is null);

    internal void CloseActiveTabForTesting()
    {
        if (_activeTab is { } tab) CloseTab(tab);
    }

    internal void SubmitAddressForTesting(string text)
    {
        _addressBox.Text = text;
        NavigateAddressBar();
    }

    private void BuildLayout()
    {
        SetResourceReference(BackgroundProperty, "CanvasBrush");

        var root = new Grid { Margin = _inGameOverlay ? new Thickness(7) : new Thickness(16, 10, 16, 10) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Row 0: Tab strip
        var toolbarButtonSize = _inGameOverlay ? 29 : 36;
        var toolbarButtonGap = _inGameOverlay ? 3 : 6;
        StyleIconButton(_newTabButton, CreateControllerIcon("Nueva pestaña", 14, _newTabButton), size: toolbarButtonSize - 2);
        _newTabButton.Margin = new Thickness(2, 0, 0, 0);
        _newTabButton.Click += (_, _) => _ = CreateTabAsync(null, activate: true, isUntouchedHome: true);
        _tabStrip.Children.Add(_newTabButton);

        _tabsScroll.Content = _tabStrip;
        _tabsScroll.MinHeight = toolbarButtonSize;
        _tabsScroll.Margin = new Thickness(0, 0, 0, 6);
        Grid.SetRow(_tabsScroll, 0);
        root.Children.Add(_tabsScroll);

        // Row 1: Navigation toolbar
        var toolbar = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 8) };

        var leftControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        StyleIconButton(_backButton, CreateControllerIcon("Página anterior", 16, _backButton), size: toolbarButtonSize);
        _backButton.Margin = new Thickness(0, 0, toolbarButtonGap, 0);
        _backButton.Click += (_, _) => GoBack();

        StyleIconButton(_forwardButton, CreateControllerIcon("Página siguiente", 16, _forwardButton), size: toolbarButtonSize);
        _forwardButton.Margin = new Thickness(0, 0, toolbarButtonGap, 0);
        _forwardButton.Click += (_, _) => GoForward();

        StyleIconButton(_reloadButton, CreateControllerIcon("Actualizar", 16, _reloadButton), size: toolbarButtonSize);
        _reloadButton.Margin = new Thickness(0, 0, toolbarButtonGap, 0);
        _reloadButton.Click += (_, _) => ReloadOrStop();

        StyleIconButton(_homeButton, CreatePathIcon("M2,11 L12,2 L22,11 M5,9 V22 H10 V15 H14 V22 H19 V9", 16, _homeButton), size: 36);
        _homeButton.Margin = new Thickness(0, 0, 8, 0);
        _homeButton.Click += (_, _) => NavigateActiveTab(DefaultHomeUri);

        leftControls.Children.Add(_backButton);
        leftControls.Children.Add(_forwardButton);
        leftControls.Children.Add(_reloadButton);
        if (!_inGameOverlay) leftControls.Children.Add(_homeButton);
        DockPanel.SetDock(leftControls, Dock.Left);
        toolbar.Children.Add(leftControls);

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        StyleIconButton(_openExternalButton, CreateControllerIcon("Navegador externo", 16, _openExternalButton), size: 36);
        _openExternalButton.Margin = new Thickness(8, 0, 0, 0);
        _openExternalButton.Click += (_, _) => OpenCurrentInSystemBrowser();
        rightControls.Children.Add(_openExternalButton);
        DockPanel.SetDock(rightControls, Dock.Right);
        if (!_inGameOverlay) toolbar.Children.Add(rightControls);

        _addressBox.MinHeight = toolbarButtonSize;
        if (_inGameOverlay) _addressBox.Padding = new Thickness(8, 3, 8, 3);
        _addressBox.SetResourceReference(BackgroundProperty, "RaisedBrush");
        _addressBox.SetResourceReference(ForegroundProperty, "TextBrush");
        _addressBox.SetResourceReference(BorderBrushProperty, "LineBrush");
        _addressBox.KeyDown += AddressBox_KeyDown;
        _addressBox.TextChanged += (_, _) => UpdateAddressPlaceholder();
        _addressBox.GotKeyboardFocus += (_, _) =>
        {
            UpdateAddressPlaceholder();
            if (_inGameOverlay) AddressFocusChanged?.Invoke(true);
        };
        _addressBox.LostKeyboardFocus += (_, _) =>
        {
            UpdateAddressPlaceholder();
            if (_inGameOverlay) AddressFocusChanged?.Invoke(false);
        };
        if (_inGameOverlay)
        {
            _addressBox.PreviewMouseLeftButtonUp += (_, _) =>
            {
                if (_addressBox.IsKeyboardFocusWithin) AddressFocusChanged?.Invoke(true);
            };
        }
        _addressBox.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left) _addressBox.SelectAll();
        };

        _addressPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var addressHost = new Grid();
        addressHost.Children.Add(_addressBox);
        addressHost.Children.Add(_addressPlaceholder);
        toolbar.Children.Add(addressHost);

        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        // Row 2: Viewport & status card
        var viewportBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true
        };
        viewportBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        viewportBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var viewportGrid = new Grid { ClipToBounds = true };
        viewportGrid.Children.Add(_pagesHost);

        _statusOverlay.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        _statusOverlay.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        _retryButton.SetResourceReference(StyleProperty, "PrimaryButton");
        _retryButton.Padding = new Thickness(16, 8, 16, 8);
        _retryButton.MinHeight = 36;
        _retryButton.Click += (_, _) => RetryCurrent();

        _statusOpenExternalButton.SetResourceReference(StyleProperty, "SecondaryButton");
        _statusOpenExternalButton.Padding = new Thickness(14, 8, 14, 8);
        _statusOpenExternalButton.MinHeight = 36;
        _statusOpenExternalButton.Margin = new Thickness(8, 0, 0, 0);
        _statusOpenExternalButton.Click += (_, _) => OpenCurrentInSystemBrowser();

        Panel statusActions = _inGameOverlay ? new WrapPanel() : new StackPanel { Orientation = Orientation.Horizontal };
        statusActions.HorizontalAlignment = HorizontalAlignment.Center;
        if (_inGameOverlay)
        {
            _statusOverlay.Padding = new Thickness(12);
            _statusText.Margin = new Thickness(0, 0, 0, 7);
        }
        statusActions.Children.Add(_retryButton);
        statusActions.Children.Add(_statusOpenExternalButton);

        var statusStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        statusStack.Children.Add(_statusText);
        statusStack.Children.Add(statusActions);
        _statusOverlay.Child = statusStack;
        Panel.SetZIndex(_statusOverlay, 5);
        viewportGrid.Children.Add(_statusOverlay);

        viewportBorder.Child = viewportGrid;
        Grid.SetRow(viewportBorder, 2);
        root.Children.Add(viewportBorder);

        // Row 3: Notice bar
        _notice.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        Grid.SetRow(_notice, 3);
        root.Children.Add(_notice);

        Content = root;
    }

    private static void StyleIconButton(Button button, UIElement icon, double size)
    {
        button.SetResourceReference(StyleProperty, "SecondaryButton");
        button.Width = size;
        button.Height = size;
        button.MinWidth = size;
        button.MinHeight = size;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        button.Cursor = Cursors.Hand;
        button.Content = icon;
    }

    private static UIElement CreateControllerIcon(string iconName, double size, Control owner)
    {
        var path = ControllerIcons.Create(iconName, size);
        path.IsHitTestVisible = false;
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = owner });
        return path;
    }

    private static UIElement CreatePathIcon(string geometry, double size, Control owner)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            IsHitTestVisible = false
        };
        path.SetBinding(Shape.StrokeProperty, new Binding(nameof(Control.Foreground)) { Source = owner });
        return path;
    }

    private void ApplyLocalization()
    {
        SetButtonLabels(_newTabButton, LocalizationService.TranslateKey("DesktopBrowserNewTab"));
        SetButtonLabels(_backButton, LocalizationService.TranslateKey("DesktopBrowserBack"));
        SetButtonLabels(_forwardButton, LocalizationService.TranslateKey("DesktopBrowserForward"));
        SetButtonLabels(_homeButton, LocalizationService.TranslateKey("DesktopBrowserHome"));
        SetButtonLabels(_openExternalButton, LocalizationService.TranslateKey("DesktopBrowserOpenExternal"));

        var retryLabel = LocalizationService.TranslateKey("DesktopBrowserRetry");
        _retryButton.Content = retryLabel;
        AutomationProperties.SetName(_retryButton, retryLabel);

        var openExternalLabel = LocalizationService.TranslateKey("DesktopBrowserOpenExternal");
        _statusOpenExternalButton.Content = openExternalLabel;
        AutomationProperties.SetName(_statusOpenExternalButton, openExternalLabel);

        _addressPlaceholder.Text = LocalizationService.TranslateKey("DesktopBrowserAddressPlaceholder");
        AutomationProperties.SetName(_addressBox, LocalizationService.TranslateKey("DesktopBrowserAddressLabel"));

        foreach (var tab in _tabs)
        {
            if (tab.UsesDefaultTitle)
            {
                tab.Title = LocalizationService.TranslateKey("DesktopBrowserNewTab");
            }
            SetButtonLabels(tab.CloseButton, LocalizationService.TranslateKey("DesktopBrowserCloseTab"));
            UpdateTabVisual(tab);
        }

        UpdateReloadButtonVisual();
        UpdateStatusOverlay();
    }

    private static void SetButtonLabels(Button button, string label)
    {
        button.ToolTip = label;
        AutomationProperties.SetName(button, label);
    }

    private void LocalizationService_LanguageChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => LocalizationService_LanguageChanged(sender, e)));
            return;
        }
        ApplyLocalization();
    }

    private async Task InitializeBrowserAsync(int generation)
    {
        _ready = false;
        UpdateToolbarState();
        UpdateStatusOverlay();

        if (!_sessionLoaded)
        {
            await LoadSessionAndEnvironmentAsync(generation);
        }

        if (_disposed || generation != _initializationGeneration) return;

        if (_pendingUri is { } pending)
        {
            _pendingUri = null;
            if (_tabs.Count == 0)
            {
                await CreateTabAsync(pending, activate: true, isUntouchedHome: false, generation: generation);
            }
            else
            {
                await OpenOrReuseTabAsync(pending, generation);
            }
        }
        else if (_tabs.Count == 0)
        {
            await CreateTabAsync(null, activate: true, isUntouchedHome: true, generation: generation);
        }
        else if (_activeTab is { IsInitialized: false } tab && !DeferWebViewInitializationForTesting)
        {
            tab.IsLoading = true;
            UpdateStatusOverlay();
            await InitializeTabAsync(tab, generation);
        }

        if (_disposed || generation != _initializationGeneration) return;
        if (!_startupFailed)
        {
            _ready = true;
            UpdateToolbarState();
            UpdateStatusOverlay();
        }
    }

    private async Task LoadSessionAndEnvironmentAsync(int generation)
    {
        Directory.CreateDirectory(_profileRoot);
        Directory.CreateDirectory(_profilePath);

        if (!DeferWebViewInitializationForTesting)
        {
            _profileLease ??= WebProfileLifetime.AcquirePath(_profilePath);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: _profilePath);
            if (_disposed || generation != _initializationGeneration) return;
            _environment = environment;
        }

        _sessionLoaded = true;
        if (!File.Exists(_sessionPath)) return;

        _sessionRestores++;
        byte[] protectedBytes = [];
        byte[] clearBytes = [];
        try
        {
            protectedBytes = await File.ReadAllBytesAsync(_sessionPath);
            if (protectedBytes.Length is 0 or > 64 * 1024) return;
            clearBytes = ProtectedData.Unprotect(protectedBytes, SessionEntropy, DataProtectionScope.CurrentUser);
            var session = JsonSerializer.Deserialize<BrowserSession>(clearBytes);
            if (session is not { Version: 1, Urls.Count: > 0 } || session.Urls.Count > TabLimit) return;

            foreach (var rawUrl in session.Urls)
            {
                var uri = TryNormalizeBrowserUri(rawUrl, out var parsed) ? parsed : null;
                await CreateTabAsync(uri, activate: false, isUntouchedHome: IsDefaultHomeUri(uri), generation: generation);
                if (_disposed || generation != _initializationGeneration) return;
            }

            if (_tabs.Count > 0)
            {
                var index = Math.Clamp(session.ActiveIndex, 0, _tabs.Count - 1);
                SelectTab(_tabs[index], initializeIfNeeded: false);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        {
        }
        finally
        {
            _sessionRestores--;
            if (protectedBytes.Length > 0) CryptographicOperations.ZeroMemory(protectedBytes);
            if (clearBytes.Length > 0) CryptographicOperations.ZeroMemory(clearBytes);
        }
    }

    private async Task ConsumePendingAddressAsync()
    {
        if (_disposed || !_ready || _pendingUri is not { } uri) return;
        _pendingUri = null;
        await OpenOrReuseTabAsync(uri, _initializationGeneration);
    }

    private async Task OpenOrReuseTabAsync(Uri uri, int generation)
    {
        if (_disposed || generation != _initializationGeneration) return;

        var existing = _tabs.FirstOrDefault(tab =>
            string.Equals(tab.Url, uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            SelectTab(existing);
            return;
        }

        if (_tabs.Count == 1 && (_tabs[0].IsUntouchedHome || IsDefaultHomeUrl(_tabs[0].Url)))
        {
            var homeTab = _tabs[0];
            homeTab.IsUntouchedHome = false;
            SelectTab(homeTab, initializeIfNeeded: false);
            await NavigateTabAsync(homeTab, uri, generation);
            return;
        }

        if (_tabs.Count < TabLimit)
        {
            await CreateTabAsync(uri, activate: true, isUntouchedHome: false, generation: generation);
            return;
        }

        if (_activeTab is { } active)
        {
            await NavigateTabAsync(active, uri, generation);
        }
    }

    private async Task CreateTabAsync(Uri? address, bool activate, bool isUntouchedHome, int generation = 0)
    {
        if (_disposed) return;
        if (generation == 0) generation = _initializationGeneration;
        if (generation != _initializationGeneration) return;

        if (_tabs.Count >= TabLimit)
        {
            ShowNotice(LocalizationService.FormatKey("DesktopBrowserTabLimit", TabLimit));
            return;
        }

        var targetUrl = address?.AbsoluteUri ?? DefaultHomeUri.AbsoluteUri;
        var page = new Grid { Visibility = Visibility.Collapsed, ClipToBounds = true };
        var view = new WebView2CompositionControl { Focusable = true };
        view.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
        page.Children.Add(view);
        _pagesHost.Children.Add(page);

        var defaultTitle = LocalizationService.TranslateKey("DesktopBrowserNewTab");
        var label = new TextBlock
        {
            Text = defaultTitle,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var closeButton = new Button
        {
            Width = 22,
            Height = 22,
            MinWidth = 22,
            MinHeight = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0)
        };
        closeButton.SetResourceReference(StyleProperty, "NavigationButton");
        closeButton.Content = CreateControllerIcon("Cerrar pestaña", 10, closeButton);
        SetButtonLabels(closeButton, LocalizationService.TranslateKey("DesktopBrowserCloseTab"));

        var tabButton = new Button
        {
            MinWidth = _inGameOverlay ? 100 : 128,
            MaxWidth = 230,
            Height = _inGameOverlay ? 27 : 34,
            Padding = new Thickness(12, 0, 6, 0),
            Margin = new Thickness(0, 0, 4, 0),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand
        };
        tabButton.SetResourceReference(StyleProperty, "SecondaryButton");

        var tabContent = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(closeButton, Dock.Right);
        tabContent.Children.Add(closeButton);
        tabContent.Children.Add(label);
        tabButton.Content = tabContent;

        var tab = new BrowserTab
        {
            Id = Guid.NewGuid(),
            Url = targetUrl,
            Title = address is not null ? FallbackTitleForUrl(targetUrl) : defaultTitle,
            UsesDefaultTitle = address is null,
            IsUntouchedHome = isUntouchedHome,
            Page = page,
            View = view,
            TabChrome = tabButton,
            Label = label,
            CloseButton = closeButton
        };

        tabButton.Click += (_, _) => SelectTab(tab);
        tabButton.PreviewMouseDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                CloseTab(tab);
            }
        };
        closeButton.Click += (_, e) =>
        {
            e.Handled = true;
            CloseTab(tab);
        };

        _tabs.Add(tab);
        var insertIndex = _tabStrip.Children.IndexOf(_newTabButton);
        if (insertIndex >= 0) _tabStrip.Children.Insert(insertIndex, tabButton);
        else _tabStrip.Children.Add(tabButton);
        if (activate) _tabsScroll.ScrollToRightEnd();
        UpdateTabVisual(tab);
        UpdateToolbarState();

        if (activate)
        {
            SelectTab(tab, initializeIfNeeded: false);
        }

        try
        {
            if (activate && !DeferWebViewInitializationForTesting && _environment is not null)
            {
                tab.IsLoading = true;
                UpdateStatusOverlay();
                UpdateToolbarState();
                await InitializeTabAsync(tab, generation);
            }
            if (_disposed || generation != _initializationGeneration) return;
        }
        catch (Exception) when (!_disposed && generation == _initializationGeneration)
        {
            var wasActive = _activeTab == tab;
            _tabs.Remove(tab);
            _pagesHost.Children.Remove(tab.Page);
            _tabStrip.Children.Remove(tab.TabChrome);
            DisposeTab(tab);
            if (wasActive)
            {
                _activeTab = null;
                if (_tabs.Count > 0) SelectTab(_tabs[^1]);
            }
            ShowStartupFailure(LocalizationService.TranslateKey("DesktopBrowserStartupFailed"));
            return;
        }

        ScheduleSessionSave();
    }

    private async Task InitializeTabAsync(BrowserTab tab, int generation = 0)
    {
        if (!IsTabLive(tab) || tab.IsInitialized || _environment is null || DeferWebViewInitializationForTesting) return;
        var targetGeneration = generation == 0 ? _initializationGeneration : generation;
        var initialization = tab.Initialization ??= InitializeTabCoreAsync(tab, targetGeneration);
        try
        {
            await initialization;
        }
        finally
        {
            if (ReferenceEquals(tab.Initialization, initialization)) tab.Initialization = null;
        }
    }

    private async Task InitializeTabCoreAsync(BrowserTab tab, int generation)
    {
        tab.IsInitializing = true;
        tab.HasLoadError = false;
        UpdateStatusOverlay();
        UpdateToolbarState();

        try
        {
            var ensureTask = tab.View.EnsureCoreWebView2Async(_environment);
            ObserveTask(ensureTask);
            await ensureTask.WaitAsync(StartupTimeout, tab.Lifetime.Token);
            if (!IsTabLive(tab) || generation != _initializationGeneration) return;

            var core = tab.View.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = !_inGameOverlay;
            core.Settings.IsWebMessageEnabled = _inGameOverlay;
            core.Settings.AreHostObjectsAllowed = false;

            if (_inGameOverlay)
            {
                core.WebMessageReceived += (_, args) => HandleOverlayWebMessage(tab, args);
                core.FrameCreated += (_, args) => args.Frame.WebMessageReceived += (_, message) => HandleOverlayWebMessage(tab, message);
            }

            core.ProcessFailed += (_, args) =>
            {
                if (!IsTabLive(tab)) return;
                if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                {
                    foreach (var item in _tabs) item.IsInitialized = false;
                    ShowStartupFailure(LocalizationService.TranslateKey("DesktopBrowserStartupFailed"));
                }
                else if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                {
                    tab.IsLoading = false;
                    tab.HasLoadError = true;
                    UpdateToolbarState();
                    UpdateStatusOverlay();
                }
            };

            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;

            core.NavigationStarting += (sender, args) =>
            {
                if (!IsTabLive(tab)) { args.Cancel = true; return; }
                if (!TryNormalizeBrowserUri(args.Uri, out _))
                {
                    args.Cancel = true;
                    ShowNotice(LocalizationService.TranslateKey("DesktopBrowserHttpOnly"));
                    return;
                }
                tab.NavigationId = args.NavigationId;
                tab.HasLoadError = false;
                tab.IsLoading = true;
                if (!IsDefaultHomeUrl(args.Uri))
                {
                    tab.IsUntouchedHome = false;
                }
                ShowNotice("");
                UpdateToolbarState();
                UpdateStatusOverlay();
            };

            core.SourceChanged += (_, _) =>
            {
                if (!IsTabLive(tab)) return;
                if (TryNormalizeBrowserUri(core.Source, out var currentUri))
                {
                    tab.Url = currentUri.AbsoluteUri;
                    if (!IsDefaultHomeUri(currentUri))
                    {
                        tab.IsUntouchedHome = false;
                    }
                    if (_activeTab == tab && !_addressBox.IsKeyboardFocused)
                    {
                        _addressBox.Text = tab.Url;
                    }
                }
                UpdateToolbarState();
                ScheduleSessionSave();
            };

            core.DocumentTitleChanged += (_, _) =>
            {
                if (!IsTabLive(tab)) return;
                var title = core.DocumentTitle?.Trim();
                tab.UsesDefaultTitle = string.IsNullOrWhiteSpace(title);
                tab.Title = tab.UsesDefaultTitle ? FallbackTitleForUrl(tab.Url) : title!;
                UpdateTabVisual(tab);
            };

            core.NavigationCompleted += (_, args) =>
            {
                if (!IsTabLive(tab) || args.NavigationId != tab.NavigationId) return;
                tab.IsLoading = false;
                tab.HasLoadError = !args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled;
                if (_activeTab == tab && !_addressBox.IsKeyboardFocused && TryNormalizeBrowserUri(core.Source, out var currentUri))
                {
                    _addressBox.Text = currentUri.AbsoluteUri;
                }
                UpdateToolbarState();
                UpdateStatusOverlay();
                ScheduleSessionSave();
            };

            core.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (!IsTabLive(tab)) return;
                if (TryNormalizeBrowserUri(args.Uri, out var popupUri))
                {
                    if (_tabs.Count < TabLimit)
                    {
                        _ = CreateTabAsync(popupUri, activate: true, isUntouchedHome: false);
                    }
                    else
                    {
                        ShowNotice(LocalizationService.FormatKey("DesktopBrowserTabLimit", TabLimit));
                    }
                }
                else
                {
                    ShowNotice(LocalizationService.TranslateKey("DesktopBrowserPopupBlocked"));
                }
            };

            if (_inGameOverlay)
            {
                await core.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldFocusScript);
                await core.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldClickScript);
                if (!IsTabLive(tab) || generation != _initializationGeneration) return;
            }

            tab.IsInitialized = true;
            if (TryNormalizeBrowserUri(tab.Url, out var initialUri))
            {
                core.Navigate(initialUri.AbsoluteUri);
            }
            else
            {
                tab.IsLoading = false;
            }

            if (_activeTab == tab)
            {
                core.IsMuted = !_isActivePage;
                if (!_addressBox.IsKeyboardFocused) _addressBox.Text = tab.Url;
            }
            else
            {
                core.IsMuted = true;
                _ = WebViewPerformance.TrySuspendWhenHiddenAsync(tab.View);
            }

            if (!_isActivePage)
            {
                core.IsMuted = true;
                _ = WebViewPerformance.TrySuspendWhenHiddenAsync(tab.View);
            }

            UpdateToolbarState();
            UpdateStatusOverlay();
        }
        catch (Exception) when (!IsTabLive(tab) || generation != _initializationGeneration)
        {
        }
        finally
        {
            tab.IsInitializing = false;
        }
    }

    private void HandleOverlayWebMessage(BrowserTab tab, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (_disposed || !_inGameOverlay || _activeTab != tab || !TryNormalizeBrowserUri(args.Source, out _)) return;
        try
        {
            using var json = JsonDocument.Parse(args.TryGetWebMessageAsString());
            if (json.RootElement.ValueKind != JsonValueKind.Object) return;
            if (!json.RootElement.TryGetProperty("type", out var typeProp)) return;
            var type = typeProp.GetString();
            if (type == "textFieldTyping")
            {
                WebTextFieldTyping?.Invoke();
                return;
            }
            if (type == "textFieldFocus" && json.RootElement.TryGetProperty("value", out var valueProp)
                && valueProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                WebTextFieldFocusChanged?.Invoke(valueProp.GetBoolean());
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or COMException or ArgumentException)
        {
        }
    }

    private void SelectTab(BrowserTab tab, bool initializeIfNeeded = true)
    {
        if (!_tabs.Contains(tab)) return;

        if (_inGameOverlay && _activeTab != tab)
        {
            WebTextFieldFocusChanged?.Invoke(false);
        }

        if (_activeTab is not null && _activeTab != tab)
        {
            _activeTab.Page.Visibility = Visibility.Collapsed;
            if (_activeTab.IsInitialized && _activeTab.View.CoreWebView2 is { } prevCore)
            {
                prevCore.IsMuted = true;
            }
            if (_activeTab.IsInitialized)
            {
                _ = WebViewPerformance.TrySuspendWhenHiddenAsync(_activeTab.View);
            }
        }

        _activeTab = tab;
        tab.Page.Visibility = Visibility.Visible;

        if (tab.IsInitialized && tab.View.CoreWebView2 is { } core)
        {
            core.IsMuted = !_isActivePage;
            _addressBox.Text = TryNormalizeBrowserUri(core.Source, out var currentUri) ? currentUri.AbsoluteUri : tab.Url;
        }
        else
        {
            _addressBox.Text = tab.Url;
        }

        foreach (var item in _tabs) UpdateTabVisual(item);
        UpdateToolbarState();
        UpdateStatusOverlay();

        if (_isActivePage && _ready && initializeIfNeeded && !tab.IsInitialized && !DeferWebViewInitializationForTesting && _environment is not null)
        {
            tab.IsLoading = true;
            UpdateToolbarState();
            UpdateStatusOverlay();
            _ = InitializeSelectedTabAsync(tab);
        }

        ScheduleSessionSave();
    }

    private async Task InitializeSelectedTabAsync(BrowserTab tab)
    {
        try
        {
            await InitializeTabAsync(tab);
        }
        catch (Exception)
        {
            if (_disposed || _activeTab != tab) return;
            tab.IsLoading = false;
            tab.HasLoadError = true;
            UpdateToolbarState();
            UpdateStatusOverlay();
        }
    }

    private void CloseTab(BrowserTab tab)
    {
        var index = _tabs.IndexOf(tab);
        if (index < 0) return;

        var wasActive = _activeTab == tab;
        if (wasActive) _activeTab = null;

        _tabs.Remove(tab);
        _pagesHost.Children.Remove(tab.Page);
        _tabStrip.Children.Remove(tab.TabChrome);
        DisposeTab(tab);

        if (_tabs.Count == 0)
        {
            _ = CreateTabAsync(null, activate: true, isUntouchedHome: true);
        }
        else if (wasActive)
        {
            SelectTab(_tabs[Math.Min(index, _tabs.Count - 1)]);
        }

        UpdateToolbarState();
        ScheduleSessionSave();
    }

    private void NavigateAddressBar()
    {
        var raw = _addressBox.Text.Trim();
        if (raw.Length == 0) return;

        if (!TryResolveAddressInput(raw, out var target))
        {
            ShowNotice(LocalizationService.TranslateKey("DesktopBrowserHttpOnly"));
            return;
        }

        ShowNotice("");
        NavigateActiveTab(target);
        if (_activeTab is { IsInitialized: true })
        {
            _activeTab.View.Focus();
        }
    }

    private void NavigateActiveTab(Uri uri)
    {
        if (_disposed || !TryNormalizeBrowserUri(uri.AbsoluteUri, out var safe)) return;
        _ = NavigateActiveTabAsync(safe);
    }

    private async Task NavigateActiveTabAsync(Uri uri)
    {
        try
        {
            var tab = _activeTab;
            if (tab is null)
            {
                await CreateTabAsync(uri, activate: true, isUntouchedHome: false);
                return;
            }
            await NavigateTabAsync(tab, uri, _initializationGeneration);
        }
        catch (Exception) when (!_disposed)
        {
            ShowStartupFailure(LocalizationService.TranslateKey("DesktopBrowserStartupFailed"));
        }
    }

    private static bool IsDefaultHomeUrl(string? rawUrl) =>
        TryNormalizeBrowserUri(rawUrl, out var parsed) && IsDefaultHomeUri(parsed);

    private static bool IsDefaultHomeUri(Uri? uri)
    {
        if (uri is null) return true;
        var host = uri.Host;
        var path = uri.AbsolutePath;
        if (host.Equals("consent.google.com", StringComparison.OrdinalIgnoreCase))
            return true;
        var isGoogleHomeHost =
            host.Equals("www.google.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("google.com", StringComparison.OrdinalIgnoreCase)
            || (host.StartsWith("www.google.", StringComparison.OrdinalIgnoreCase) && host.Length <= 20);
        return isGoogleHomeHost && (string.IsNullOrEmpty(path) || path == "/");
    }

    private async Task NavigateTabAsync(BrowserTab tab, Uri uri, int generation)
    {
        if (!IsTabLive(tab) || generation != _initializationGeneration) return;
        tab.Url = uri.AbsoluteUri;
        tab.HasLoadError = false;
        tab.IsUntouchedHome = IsDefaultHomeUri(uri);
        tab.Title = FallbackTitleForUrl(tab.Url);
        tab.UsesDefaultTitle = false;
        UpdateTabVisual(tab);

        if (_activeTab == tab)
        {
            _addressBox.Text = tab.Url;
        }

        if (!DeferWebViewInitializationForTesting)
        {
            if (!tab.IsInitialized)
            {
                tab.IsLoading = true;
                UpdateToolbarState();
                UpdateStatusOverlay();
                await InitializeTabAsync(tab, generation);
            }
            else if (tab.View.CoreWebView2 is { } core)
            {
                core.Navigate(tab.Url);
            }
        }

        if (!IsTabLive(tab)) return;
        UpdateToolbarState();
        UpdateStatusOverlay();
        ScheduleSessionSave();
    }

    private void GoBack()
    {
        if (_activeTab is { IsInitialized: true, View.CoreWebView2: { CanGoBack: true } core })
        {
            core.GoBack();
        }
    }

    private void GoForward()
    {
        if (_activeTab is { IsInitialized: true, View.CoreWebView2: { CanGoForward: true } core })
        {
            core.GoForward();
        }
    }

    private void ReloadOrStop()
    {
        if (_startupFailed)
        {
            RetryCurrent();
            return;
        }
        if (_activeTab is not { } tab) return;
        if (!tab.IsInitialized && !tab.IsInitializing && !DeferWebViewInitializationForTesting && _environment is not null)
        {
            tab.IsLoading = true;
            UpdateToolbarState();
            UpdateStatusOverlay();
            _ = InitializeSelectedTabAsync(tab);
            return;
        }
        if (!tab.IsInitialized || tab.View.CoreWebView2 is not { } core) return;
        if (tab.IsLoading) core.Stop();
        else core.Reload();
    }

    private void RetryCurrent()
    {
        if (_startupFailed)
        {
            _ = RetryStartupAsync();
            return;
        }
        ReloadOrStop();
    }

    private async Task RetryStartupAsync()
    {
        if (_disposed) return;
        var currentUrl = _activeTab?.Url;
        if (currentUrl is not null && TryNormalizeBrowserUri(currentUrl, out var parsed) && _pendingUri is null)
        {
            _pendingUri = parsed;
        }
        ReleaseBrowserViews();
        await OnNavigatedToAsync();
    }

    private void OpenCurrentInSystemBrowser()
    {
        var candidate = _activeTab is { IsInitialized: true, View.CoreWebView2: { } core } && !string.IsNullOrWhiteSpace(core.Source)
            ? core.Source
            : _activeTab?.Url ?? _pendingUri?.AbsoluteUri;
        if (!TryNormalizeBrowserUri(candidate, out var uri)) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error)
        {
            ShowNotice(LocalizationService.Translate(error.Message));
        }
    }

    private void AddressBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateAddressBar();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (_activeTab is not null)
            {
                _addressBox.Text = _activeTab.Url;
            }
            if (_activeTab is { IsInitialized: true })
            {
                _activeTab.View.Focus();
            }
            e.Handled = true;
        }
    }

    private void DesktopBrowserView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_disposed) return;

        var mods = Keyboard.Modifiers;
        if ((e.Key == Key.L && mods == ModifierKeys.Control) || (e.Key == Key.D && mods == ModifierKeys.Alt))
        {
            _addressBox.Focus();
            _addressBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.T && mods == ModifierKeys.Control)
        {
            _ = CreateTabAsync(null, activate: true, isUntouchedHome: true);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.W && mods == ModifierKeys.Control && _activeTab is { } activeTab)
        {
            CloseTab(activeTab);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab && (mods == ModifierKeys.Control || mods == (ModifierKeys.Control | ModifierKeys.Shift)) && _tabs.Count > 1 && _activeTab is not null)
        {
            var delta = (mods & ModifierKeys.Shift) != 0 ? -1 : 1;
            var index = (_tabs.IndexOf(_activeTab) + delta + _tabs.Count) % _tabs.Count;
            SelectTab(_tabs[index]);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F5 || (e.Key == Key.R && mods == ModifierKeys.Control))
        {
            ReloadOrStop();
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && e.SystemKey == Key.Left)
        {
            GoBack();
            e.Handled = true;
            return;
        }

        if (mods == ModifierKeys.Alt && e.SystemKey == Key.Right)
        {
            GoForward();
            e.Handled = true;
        }
    }

    private void UpdateTabVisual(BrowserTab tab)
    {
        var isActive = _activeTab == tab;
        tab.Label.Text = tab.Title;
        tab.Label.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
        tab.TabChrome.ToolTip = tab.Title;
        AutomationProperties.SetName(tab.TabChrome, LocalizationService.FormatKey("DesktopBrowserTabFormat", tab.Title));

        if (isActive)
        {
            tab.TabChrome.SetResourceReference(BackgroundProperty, "SelectedBrush");
            tab.TabChrome.SetResourceReference(BorderBrushProperty, "AccentBrush");
            tab.TabChrome.SetResourceReference(ForegroundProperty, "AccentBrush");
        }
        else
        {
            tab.TabChrome.SetResourceReference(BackgroundProperty, "SurfaceBrush");
            tab.TabChrome.SetResourceReference(BorderBrushProperty, "LineBrush");
            tab.TabChrome.SetResourceReference(ForegroundProperty, "TextBrush");
        }
    }

    private void UpdateToolbarState()
    {
        var core = _activeTab is { IsInitialized: true } ? _activeTab.View.CoreWebView2 : null;
        _newTabButton.IsEnabled = _tabs.Count < TabLimit && !_startupFailed;
        _backButton.IsEnabled = core?.CanGoBack == true;
        _forwardButton.IsEnabled = core?.CanGoForward == true;
        _reloadButton.IsEnabled = _activeTab is not null || _startupFailed;
        _homeButton.IsEnabled = !_startupFailed;
        _openExternalButton.IsEnabled = TryNormalizeBrowserUri(_activeTab?.Url ?? _pendingUri?.AbsoluteUri, out _);
        UpdateReloadButtonVisual();
        UpdateAddressPlaceholder();
    }

    private void UpdateReloadButtonVisual()
    {
        var isLoading = _activeTab?.IsLoading == true;
        var label = LocalizationService.TranslateKey(isLoading ? "DesktopBrowserStop" : "DesktopBrowserReload");
        SetButtonLabels(_reloadButton, label);
        _reloadButton.Content = CreateControllerIcon(isLoading ? "Cerrar pestaña" : "Actualizar", 16, _reloadButton);
    }

    private void UpdateAddressPlaceholder()
    {
        _addressPlaceholder.Visibility = string.IsNullOrEmpty(_addressBox.Text) && !_addressBox.IsKeyboardFocused
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void UpdateStatusOverlay()
    {
        if (_startupFailed)
        {
            _retryButton.Visibility = Visibility.Visible;
            _statusOpenExternalButton.Visibility = TryNormalizeBrowserUri(_activeTab?.Url ?? _pendingUri?.AbsoluteUri, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _statusOverlay.Visibility = Visibility.Visible;
            return;
        }

        if (!_ready && _isActivePage && !DeferWebViewInitializationForTesting)
        {
            _statusText.Text = LocalizationService.TranslateKey("DesktopBrowserStarting");
            _retryButton.Visibility = Visibility.Collapsed;
            _statusOpenExternalButton.Visibility = Visibility.Collapsed;
            _statusOverlay.Visibility = Visibility.Visible;
            return;
        }

        if (_activeTab is { HasLoadError: true })
        {
            _statusText.Text = LocalizationService.TranslateKey("DesktopBrowserLoadFailed");
            _retryButton.Visibility = Visibility.Visible;
            _statusOpenExternalButton.Visibility = TryNormalizeBrowserUri(_activeTab.Url, out _)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _statusOverlay.Visibility = Visibility.Visible;
            return;
        }

        if (_activeTab is { IsInitialized: false, IsLoading: true } && !DeferWebViewInitializationForTesting)
        {
            _statusText.Text = LocalizationService.TranslateKey("DesktopBrowserLoading");
            _retryButton.Visibility = Visibility.Collapsed;
            _statusOpenExternalButton.Visibility = Visibility.Collapsed;
            _statusOverlay.Visibility = Visibility.Visible;
            return;
        }

        _statusOverlay.Visibility = Visibility.Collapsed;
    }

    private void ShowStartupFailure(string message)
    {
        _ready = false;
        _startupFailed = true;
        _statusText.Text = message;
        UpdateToolbarState();
        UpdateStatusOverlay();
    }

    private void ShowNotice(string message)
    {
        _notice.Text = message;
        _notice.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ScheduleSessionSave()
    {
        if (_sessionRestores > 0 || _sessionPath.Length == 0) return;
        if (_disposed)
        {
            FlushSession();
            return;
        }
        if (_sessionSaveTimer is null)
        {
            _sessionSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _sessionSaveTimer.Tick += (_, _) => FlushSession();
        }
        _sessionSaveTimer.Stop();
        _sessionSaveTimer.Start();
    }

    private void FlushSession()
    {
        _sessionSaveTimer?.Stop();
        if (_sessionPath.Length == 0 || _tabs.Count == 0) return;
        try
        {
            Directory.CreateDirectory(_profileRoot);
            var urls = _tabs.Take(TabLimit).Select(tab => tab.Url).ToList();
            var activeIndex = _activeTab is null ? 0 : Math.Max(0, _tabs.IndexOf(_activeTab));
            var json = JsonSerializer.SerializeToUtf8Bytes(new BrowserSession(1, urls, activeIndex));
            byte[] protectedBytes;
            try
            {
                protectedBytes = ProtectedData.Protect(json, SessionEntropy, DataProtectionScope.CurrentUser);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(json);
            }
            try
            {
                var tempPath = _sessionPath + ".tmp";
                File.WriteAllBytes(tempPath, protectedBytes);
                File.Move(tempPath, _sessionPath, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(protectedBytes);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
        }
    }

    private bool IsTabLive(BrowserTab tab) => !_disposed && !tab.IsDisposed && _tabs.Contains(tab);

    private static string FallbackTitleForUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        }
        return LocalizationService.TranslateKey("DesktopBrowserNewTab");
    }

    private static void ObserveTask(Task? task)
    {
        if (task is null) return;
        _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void DisposeTab(BrowserTab tab)
    {
        if (tab.IsDisposed) return;
        tab.IsDisposed = true;
        try { tab.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        tab.Lifetime.Dispose();
        try { tab.View.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        FlushSession();
        _disposed = true;
        _isActivePage = false;
        _initializationGeneration++;
        ObserveTask(_initialization);
        _initialization = null;
        _sessionSaveTimer?.Stop();
        _sessionSaveTimer = null;
        LocalizationService.LanguageChanged -= LocalizationService_LanguageChanged;
        PreviewKeyDown -= DesktopBrowserView_PreviewKeyDown;

        foreach (var tab in _tabs.ToArray())
        {
            _pagesHost.Children.Remove(tab.Page);
            _tabStrip.Children.Remove(tab.TabChrome);
            DisposeTab(tab);
        }
        _tabs.Clear();
        _activeTab = null;
        _environment = null;
        _profileLease?.Dispose();
        _profileLease = null;
    }

    private sealed record BrowserSession(int Version, List<string> Urls, int ActiveIndex);

    private sealed class BrowserTab
    {
        public required Guid Id { get; init; }
        public required string Url { get; set; }
        public required string Title { get; set; }
        public required bool UsesDefaultTitle { get; set; }
        public required bool IsUntouchedHome { get; set; }
        public required Grid Page { get; init; }
        public required WebView2CompositionControl View { get; init; }
        public required Button TabChrome { get; init; }
        public required TextBlock Label { get; init; }
        public required Button CloseButton { get; init; }
        public bool IsInitialized { get; set; }
        public bool IsInitializing { get; set; }
        public bool IsLoading { get; set; }
        public bool HasLoadError { get; set; }
        public bool IsDisposed { get; set; }
        public Task? Initialization { get; set; }
        public ulong NavigationId { get; set; }
        public CancellationTokenSource Lifetime { get; } = new();
    }
}
