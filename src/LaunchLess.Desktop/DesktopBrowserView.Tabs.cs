using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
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
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LaunchLess.Desktop;

public sealed partial class DesktopBrowserView
{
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
            clearBytes = LaunchLess.Desktop.Infrastructure.DataProtectionHelper.Unprotect(protectedBytes, SessionEntropyScope);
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

}
