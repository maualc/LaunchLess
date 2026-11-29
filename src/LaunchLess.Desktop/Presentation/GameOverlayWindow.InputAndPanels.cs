using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using LaunchLess.Desktop.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LaunchLess.Desktop.Presentation;

internal partial class GameOverlayWindow
{
    // --- Audio Mixer ---

    private void AudioPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true) RefreshAudioMixer();
    }

    internal void RefreshAudioMixer()
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        _audioSnapshot = _audioMixer.Read(pid);
        _syncingAudioUi = true;
        try
        {
            var game = _audioSnapshot.Game;
            AudioGameSlider.IsEnabled = game.Available;
            AudioGameMuteButton.IsEnabled = game.Available;
            var gamePct = (int)Math.Round(game.Volume * 100);
            AudioGameSlider.Value = gamePct;
            AudioGamePercentText.Text = game.Available ? $"{gamePct}%" : "—";
            AudioGameStatusText.Text = game.Available ? "" : LocalizationService.TranslateKey("GameOverlayAudioUnavailable");
            AudioGameStatusText.Visibility = game.Available ? Visibility.Collapsed : Visibility.Visible;

            var system = _audioSnapshot.System;
            AudioSystemSlider.IsEnabled = system.Available;
            AudioSystemMuteButton.IsEnabled = system.Available;
            var sysPct = (int)Math.Round(system.Volume * 100);
            AudioSystemSlider.Value = sysPct;
            AudioSystemPercentText.Text = system.Available ? $"{sysPct}%" : "—";
            AudioSystemDeviceText.Text = system.Available
                ? (_audioSnapshot.OutputDeviceName ?? "")
                : LocalizationService.TranslateKey("GameOverlayAudioSystemUnavailable");
            AudioSystemDeviceText.Visibility = string.IsNullOrWhiteSpace(AudioSystemDeviceText.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        finally { _syncingAudioUi = false; }
        UpdateAudioMuteIcons();
    }

    private void UpdateAudioMuteIcons()
    {
        var gameMuted = _audioSnapshot.Game.IsMuted;
        AudioGameMuteButton.Content = CreateIcon(gameMuted ? "Muted" : "Unmuted", 16);
        AutomationProperties.SetName(AudioGameMuteButton,
            LocalizationService.TranslateKey(gameMuted ? "GameOverlayAudioUnmute" : "GameOverlayAudioMute"));

        var sysMuted = _audioSnapshot.System.IsMuted;
        AudioSystemMuteButton.Content = CreateIcon(sysMuted ? "Muted" : "Unmuted", 16);
        AutomationProperties.SetName(AudioSystemMuteButton,
            LocalizationService.TranslateKey(sysMuted ? "GameOverlayAudioUnmute" : "GameOverlayAudioMute"));
    }

    private void UpdateAudioRowHighlight()
    {
        var active = PresentationMode == GameOverlayPresentationMode.Controller
            && _focusScope == OverlayFocusScope.PanelContent
            && ReferenceEquals(_selectedPanel, AudioPanel);
        AudioGameRow.SetResourceReference(Border.BorderBrushProperty, active && _audioRowIndex == 0 ? "AccentBrush" : "LineBrush");
        AudioSystemRow.SetResourceReference(Border.BorderBrushProperty, active && _audioRowIndex == 1 ? "AccentBrush" : "LineBrush");
    }

    private void HandleAudioPanelControllerAction(ControllerAction action)
    {
        switch (action)
        {
            case ControllerAction.Up:
                _audioRowIndex = 0;
                UpdateAudioRowHighlight();
                break;
            case ControllerAction.Down:
                _audioRowIndex = 1;
                UpdateAudioRowHighlight();
                break;
            case ControllerAction.Left:
                StepAudioRow(_audioRowIndex, -5);
                break;
            case ControllerAction.Right:
                StepAudioRow(_audioRowIndex, +5);
                break;
            case ControllerAction.Confirm:
                ToggleMuteAudioRow(_audioRowIndex);
                break;
        }
    }

    private void StepAudioRow(int row, int deltaPercent)
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        if (row == 0)
        {
            if (!_audioSnapshot.Game.Available) return;
            var next = Math.Clamp((int)Math.Round(_audioSnapshot.Game.Volume * 100) + deltaPercent, 0, 100);
            var scalar = next / 100f;
            if (deltaPercent > 0 && _audioSnapshot.Game.IsMuted) _ = _audioMixer.SetGameMute(pid, false);
            _ = _audioMixer.SetGameVolume(pid, scalar);
        }
        else
        {
            if (!_audioSnapshot.System.Available) return;
            var next = Math.Clamp((int)Math.Round(_audioSnapshot.System.Volume * 100) + deltaPercent, 0, 100);
            var scalar = next / 100f;
            if (deltaPercent > 0 && _audioSnapshot.System.IsMuted) _ = _audioMixer.SetSystemMute(false);
            _ = _audioMixer.SetSystemVolume(scalar);
        }
        RefreshAudioMixer();
    }

    private void ToggleMuteAudioRow(int row)
    {
        var pid = _launch.Process?.ProcessId ?? 0;
        if (row == 0)
        {
            if (!_audioSnapshot.Game.Available) return;
            _ = _audioMixer.SetGameMute(pid, !_audioSnapshot.Game.IsMuted);
        }
        else
        {
            if (!_audioSnapshot.System.Available) return;
            _ = _audioMixer.SetSystemMute(!_audioSnapshot.System.IsMuted);
        }
        RefreshAudioMixer();
    }

    private void AudioGameSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingAudioUi || !_audioSnapshot.Game.Available) return;
        var pid = _launch.Process?.ProcessId ?? 0;
        var pct = (int)Math.Round(e.NewValue);
        _ = _audioMixer.SetGameVolume(pid, pct / 100f);
        if (pct > 0 && _audioSnapshot.Game.IsMuted) _ = _audioMixer.SetGameMute(pid, false);
        _audioSnapshot = _audioSnapshot with { Game = _audioSnapshot.Game with { Volume = pct / 100f, IsMuted = pct > 0 ? false : _audioSnapshot.Game.IsMuted } };
        AudioGamePercentText.Text = $"{pct}%";
        UpdateAudioMuteIcons();
    }

    private void AudioSystemSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncingAudioUi || !_audioSnapshot.System.Available) return;
        var pct = (int)Math.Round(e.NewValue);
        _ = _audioMixer.SetSystemVolume(pct / 100f);
        if (pct > 0 && _audioSnapshot.System.IsMuted) _ = _audioMixer.SetSystemMute(false);
        _audioSnapshot = _audioSnapshot with { System = _audioSnapshot.System with { Volume = pct / 100f, IsMuted = pct > 0 ? false : _audioSnapshot.System.IsMuted } };
        AudioSystemPercentText.Text = $"{pct}%";
        UpdateAudioMuteIcons();
    }

    private void AudioGameMute_Click(object sender, RoutedEventArgs e) => ToggleMuteAudioRow(0);
    private void AudioSystemMute_Click(object sender, RoutedEventArgs e) => ToggleMuteAudioRow(1);

    // --- Close Game Confirmation ---

    private void CloseGameCategory_Click(object sender, RoutedEventArgs e)
    {
        CloseGameCategory.IsChecked = false;
        OpenCloseGameConfirmation();
    }

    internal void OpenCloseGameConfirmation()
    {
        if (CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;
        HideVirtualKeyboard();
        _scopeBeforeCloseConfirm = _focusScope;
        _focusScope = OverlayFocusScope.CloseConfirm;
        _closeConfirmInProgress = false;
        _closeConfirmForceOffered = false;
        _closeConfirmButtonIndex = 0;

        CloseGameConfirmTitleText.Text = LocalizationService.FormatKey("GameOverlayCloseConfirmTitle", _launch.GameTitle);
        CloseGameConfirmBodyText.Text = LocalizationService.TranslateKey("GameOverlayCloseConfirmBody");
        CloseGameConfirmStatusText.Text = "";
        CloseGameConfirmStatusText.Visibility = Visibility.Collapsed;
        CloseGameCancelButton.IsEnabled = true;
        CloseGameConfirmButton.IsEnabled = true;
        CloseGameConfirmButton.Visibility = Visibility.Visible;
        CloseGameForceButton.Visibility = Visibility.Collapsed;
        CloseGameForceButton.IsEnabled = true;
        CloseGameConfirmOverlay.Visibility = Visibility.Visible;
        ApplyCloseConfirmButtonFocus();
        UpdateControllerHints();
    }

    private void DismissCloseGameConfirmation()
    {
        if (_closeConfirmInProgress) return;
        CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
        _focusScope = _scopeBeforeCloseConfirm;
        ApplyControllerFocusVisuals();
    }

    private void ApplyCloseConfirmButtonFocus()
    {
        var primary = _closeConfirmForceOffered ? CloseGameForceButton : CloseGameConfirmButton;
        if (_closeConfirmButtonIndex == 0) CloseGameCancelButton.Focus();
        else primary.Focus();
    }

    private void HandleCloseConfirmControllerAction(ControllerAction action)
    {
        if (_closeConfirmInProgress) return;
        switch (action)
        {
            case ControllerAction.Left:
                _closeConfirmButtonIndex = 0;
                ApplyCloseConfirmButtonFocus();
                break;
            case ControllerAction.Right:
                _closeConfirmButtonIndex = 1;
                ApplyCloseConfirmButtonFocus();
                break;
            case ControllerAction.Confirm:
                if (_closeConfirmButtonIndex == 0) DismissCloseGameConfirmation();
                else if (_closeConfirmForceOffered) CloseGameForce_Click(CloseGameForceButton, new RoutedEventArgs(ButtonBase.ClickEvent));
                else CloseGameConfirm_Click(CloseGameConfirmButton, new RoutedEventArgs(ButtonBase.ClickEvent));
                break;
            case ControllerAction.Back:
                DismissCloseGameConfirmation();
                break;
        }
    }

    private void CloseGameCancel_Click(object sender, RoutedEventArgs e) => DismissCloseGameConfirmation();

    private async void CloseGameConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_closeConfirmInProgress) return;
        if (_requestNormalClose is null)
        {
            ShowCloseGameError(GameCloseResult.Failed);
            return;
        }
        _closeConfirmInProgress = true;
        CloseGameCancelButton.IsEnabled = false;
        CloseGameConfirmButton.IsEnabled = false;
        CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey("GameOverlayCloseClosing");
        CloseGameConfirmStatusText.Visibility = Visibility.Visible;
        try
        {
            var result = await _requestNormalClose(_lifetime.Token);
            if (_lifetime.IsCancellationRequested) return;
            _closeConfirmInProgress = false;
            CloseGameCancelButton.IsEnabled = true;
            if (result == GameCloseResult.Closed)
            {
                CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
                Close();
                return;
            }
            if (result == GameCloseResult.StillRunning)
            {
                _closeConfirmForceOffered = true;
                CloseGameConfirmButton.Visibility = Visibility.Collapsed;
                CloseGameForceButton.Visibility = Visibility.Visible;
                CloseGameForceButton.IsEnabled = true;
                CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey("GameOverlayCloseStillRunning");
                CloseGameConfirmStatusText.Visibility = Visibility.Visible;
                _closeConfirmButtonIndex = 1;
                ApplyCloseConfirmButtonFocus();
                return;
            }
            ShowCloseGameError(result);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            AppDiagnosticsLog.Error("GameOverlay", "Failed while closing active game from overlay", error);
            if (!_lifetime.IsCancellationRequested)
            {
                _closeConfirmInProgress = false;
                CloseGameCancelButton.IsEnabled = true;
                ShowCloseGameError(GameCloseResult.Failed);
            }
        }
    }

    private void CloseGameForce_Click(object sender, RoutedEventArgs e)
    {
        if (_closeConfirmInProgress) return;
        var result = _forceClose?.Invoke() ?? GameCloseResult.Failed;
        if (result == GameCloseResult.Closed)
        {
            CloseGameConfirmOverlay.Visibility = Visibility.Collapsed;
            Close();
            return;
        }
        ShowCloseGameError(result);
    }

    private void ShowCloseGameError(GameCloseResult result)
    {
        CloseGameConfirmButton.IsEnabled = true;
        CloseGameForceButton.IsEnabled = true;
        CloseGameCancelButton.IsEnabled = true;
        CloseGameConfirmStatusText.Text = LocalizationService.TranslateKey(
            result == GameCloseResult.Elevated ? "GameOverlayCloseFailedElevated" : "GameOverlayCloseFailedGeneric");
        CloseGameConfirmStatusText.Visibility = Visibility.Visible;
        _closeConfirmButtonIndex = 0;
        ApplyCloseConfirmButtonFocus();
    }

    // --- Virtual Pointer for WebView Panels (Browser / Steam Chat) ---

    private bool IsWebPanel(HeaderedContentControl? panel) =>
        ReferenceEquals(panel, BrowserPanel) || ReferenceEquals(panel, SteamChatPanel);

    private void UpdateVirtualPointerVisibility()
    {
        var show = PresentationMode == GameOverlayPresentationMode.Controller
            && _focusScope == OverlayFocusScope.PanelContent
            && !IsVirtualKeyboardVisible
            && IsWebPanel(_selectedPanel)
            && _selectedPanel is { Visibility: Visibility.Visible };
        ControllerPointerCanvas.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show && _selectedPanel is not null) PositionVirtualPointerVisual();
    }

    private void CenterVirtualPointerOnPanel(HeaderedContentControl panel)
    {
        var rect = GetPanelBoundsInRoot(panel);
        _virtualPointerPosition = new Point(rect.Left + rect.Width / 2, rect.Top + Math.Min(rect.Height / 2, 120));
        _lastPointerTick = Environment.TickCount64;
        PositionVirtualPointerVisual();
    }

    private void PositionVirtualPointerVisual()
    {
        Canvas.SetLeft(ControllerPointerVisual, _virtualPointerPosition.X - ControllerPointerVisual.Width / 2);
        Canvas.SetTop(ControllerPointerVisual, _virtualPointerPosition.Y - ControllerPointerVisual.Height / 2);
    }

    private void HandleWebPanelControllerAction(HeaderedContentControl panel, ControllerAction action)
    {
        var bounds = GetPanelBoundsInRoot(panel);
        const double step = 24;
        switch (action)
        {
            case ControllerAction.Left:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X - step, _virtualPointerPosition.Y), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Right:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X + step, _virtualPointerPosition.Y), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Up:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X, _virtualPointerPosition.Y - step), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Down:
                _virtualPointerPosition = ClampToRect(new Point(_virtualPointerPosition.X, _virtualPointerPosition.Y + step), bounds);
                PositionVirtualPointerVisual();
                SendWebPointerMove(panel);
                break;
            case ControllerAction.Confirm:
                ClickVirtualPointer(panel);
                break;
            case ControllerAction.Search:
                if (ReferenceEquals(panel, BrowserPanel))
                {
                    if (_browserWebFieldFocused)
                        OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserPage);
                    else
                    {
                        _browser?.FocusAddressBarForVirtualKeyboard();
                        OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
                    }
                }
                else if (ReferenceEquals(panel, SteamChatPanel))
                {
                    _steamChat?.FocusChatWebView();
                    OpenVirtualKeyboard(OverlayKeyboardTarget.SteamChat);
                }
                break;
        }
    }

    internal void HandleControllerSample(ControllerSample sample)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || _focusScope != OverlayFocusScope.PanelContent
            || IsVirtualKeyboardVisible
            || !IsWebPanel(_selectedPanel)
            || _selectedPanel is null)
        {
            _virtualPointerDown = false;
            return;
        }

        var now = Environment.TickCount64;
        var dt = _lastPointerTick == 0 ? 0.016 : Math.Clamp((now - _lastPointerTick) / 1000.0, 0.004, 0.05);
        _lastPointerTick = now;

        var dx = WebViewInput.Axis(sample.LeftX);
        var dy = WebViewInput.Axis(sample.LeftY);
        var bounds = GetPanelBoundsInRoot(_selectedPanel);
        if (dx != 0 || dy != 0)
        {
            const double speed = 640;
            _virtualPointerPosition = ClampToRect(
                new Point(_virtualPointerPosition.X + dx * speed * dt, _virtualPointerPosition.Y + dy * speed * dt),
                bounds);
            PositionVirtualPointerVisual();
            SendWebPointerMove(_selectedPanel);
        }

        var scrollAxis = WebViewInput.Axis(sample.RightY);
        if (scrollAxis != 0)
        {
            _scrollAccumulator += -scrollAxis * 480 * dt;
            var delta = (int)_scrollAccumulator;
            if (Math.Abs(delta) >= 20)
            {
                _scrollAccumulator -= delta;
                SendWebWheel(_selectedPanel, delta);
            }
        }
        else _scrollAccumulator = 0;
    }

    private void ClickVirtualPointer(HeaderedContentControl panel)
    {
        DispatchVirtualPointerPress(panel, down: true);
        DispatchVirtualPointerPress(panel, down: false);
        if (ReferenceEquals(panel, BrowserPanel) && _browser is { IsAddressFocused: true } && !IsVirtualKeyboardVisible)
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
    }

    private void DispatchVirtualPointerPress(HeaderedContentControl panel, bool down)
    {
        if (panel.Content is not FrameworkElement content) return;
        var localInContent = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, content);
        if (_virtualPointer.Update(content, localInContent, down)) return;
        if (FindVisibleWebView(panel) is { CoreWebView2: not null } webView)
        {
            var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
            if (localInWeb.X >= 0 && localInWeb.Y >= 0 && localInWeb.X <= webView.ActualWidth && localInWeb.Y <= webView.ActualHeight)
            {
                try
                {
                    webView.Focus();
                    WebViewInput.Mouse(webView,
                        down ? CoreWebView2MouseEventKind.LeftButtonDown : CoreWebView2MouseEventKind.LeftButtonUp,
                        down ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None,
                        0, localInWeb);
                }
                catch (NotSupportedException) { }
            }
        }
    }

    private void SendWebPointerMove(HeaderedContentControl panel)
    {
        if (FindVisibleWebView(panel) is not { CoreWebView2: not null } webView) return;
        var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
        if (localInWeb.X < 0 || localInWeb.Y < 0 || localInWeb.X > webView.ActualWidth || localInWeb.Y > webView.ActualHeight) return;
        try
        {
            WebViewInput.Mouse(webView, CoreWebView2MouseEventKind.Move,
                _virtualPointerDown ? CoreWebView2MouseEventVirtualKeys.LeftButton : CoreWebView2MouseEventVirtualKeys.None,
                0, localInWeb);
        }
        catch (NotSupportedException) { }
    }

    private void SendWebWheel(HeaderedContentControl panel, int wheelDelta)
    {
        if (FindVisibleWebView(panel) is not { CoreWebView2: not null } webView) return;
        var localInWeb = ControllerPointerCanvas.TranslatePoint(_virtualPointerPosition, webView);
        if (localInWeb.X < 0 || localInWeb.Y < 0 || localInWeb.X > webView.ActualWidth || localInWeb.Y > webView.ActualHeight) return;
        try
        {
            WebViewInput.Mouse(webView, CoreWebView2MouseEventKind.Wheel,
                CoreWebView2MouseEventVirtualKeys.None, unchecked((uint)wheelDelta), localInWeb);
        }
        catch (NotSupportedException) { }
    }

    private static WebView2CompositionControl? FindVisibleWebView(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is WebView2CompositionControl webView && webView.Visibility == Visibility.Visible)
                return webView;
            if (FindVisibleWebView(child) is { } nested) return nested;
        }
        return null;
    }

    // --- Spatial Helpers ---

    private List<OverlaySpatialNode> GetVisibleSpatialNodes()
    {
        var nodes = new List<OverlaySpatialNode>();
        foreach (var controls in _panels)
        {
            if (controls.Panel.Visibility != Visibility.Visible) continue;
            nodes.Add(new OverlaySpatialNode(controls.Panel.Name, GetPanelRect(controls.Panel)));
        }
        return nodes;
    }

    private static Rect GetPanelRect(HeaderedContentControl panel)
    {
        var left = Canvas.GetLeft(panel);
        var top = Canvas.GetTop(panel);
        if (double.IsNaN(left)) left = 0;
        if (double.IsNaN(top)) top = 0;
        var width = double.IsNaN(panel.Width) || panel.Width <= 0 ? panel.ActualWidth : panel.Width;
        var height = double.IsNaN(panel.Height) || panel.Height <= 0 ? panel.ActualHeight : panel.Height;
        return new Rect(left, top, Math.Max(1, width), Math.Max(1, height));
    }

    private Rect GetPanelBoundsInRoot(HeaderedContentControl panel)
    {
        var rect = GetPanelRect(panel);
        var origin = PanelArea.TranslatePoint(new Point(rect.Left, rect.Top), ControllerPointerCanvas);
        return new Rect(origin.X, origin.Y, rect.Width, rect.Height);
    }

    private static Point ClampToRect(Point point, Rect bounds) =>
        new(Math.Clamp(point.X, bounds.Left + 6, Math.Max(bounds.Left + 6, bounds.Right - 6)),
            Math.Clamp(point.Y, bounds.Top + 6, Math.Max(bounds.Top + 6, bounds.Bottom - 6)));

    private HeaderedContentControl? FindPanelByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        return _panels.FirstOrDefault(item => string.Equals(item.Panel.Name, name, StringComparison.Ordinal))?.Panel;
    }

    // --- Compact Console Virtual Keyboard (Browser & Steam Chat) ---

    private void InitializeVirtualKeyboard()
    {
        if (_virtualKeyboard is not null) return;
        _virtualKeyboard = new ConsoleVirtualKeyboard
        {
            Visibility = Visibility.Collapsed,
            PlayStation = _playStationController,
            ShowBadges = true
        };
        _virtualKeyboard.ClearValue(StyleProperty);
        _virtualKeyboard.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        _virtualKeyboard.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        if (TryFindResource("AccentBrush") is Brush accent)
            _virtualKeyboard.SetFocusBrush(accent);
        _virtualKeyboard.Effect = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 18,
            ShadowDepth = 4,
            Opacity = 0.65
        };
        _virtualKeyboard.TextEntered += VirtualKeyboard_TextEntered;
        _virtualKeyboard.BackspaceRequested += VirtualKeyboard_BackspaceRequested;
        _virtualKeyboard.CursorLeftRequested += VirtualKeyboard_CursorLeftRequested;
        _virtualKeyboard.CursorRightRequested += VirtualKeyboard_CursorRightRequested;
        _virtualKeyboard.ClearRequested += VirtualKeyboard_ClearRequested;
        _virtualKeyboard.SubmitRequested += VirtualKeyboard_SubmitRequested;
        _virtualKeyboard.DismissRequested += HideVirtualKeyboard;
        ControllerKeyboardHost.Children.Add(_virtualKeyboard);
        if (_browser is not null) _browser.AttachVirtualKeyboardPhysicalTyping(_virtualKeyboard);
        UpdateVirtualKeyboardLayout();
    }

    private void AttachBrowserKeyboardHooks(DesktopBrowserView browser)
    {
        browser.AddressFocusChanged += OnBrowserAddressFocusChanged;
        browser.WebTextFieldFocusChanged += OnBrowserWebTextFieldFocusChanged;
        browser.WebTextFieldTyping += OnWebTextFieldTyping;
        if (_virtualKeyboard is not null) browser.AttachVirtualKeyboardPhysicalTyping(_virtualKeyboard);
    }

    private void DetachBrowserKeyboardHooks(DesktopBrowserView browser)
    {
        browser.AddressFocusChanged -= OnBrowserAddressFocusChanged;
        browser.WebTextFieldFocusChanged -= OnBrowserWebTextFieldFocusChanged;
        browser.WebTextFieldTyping -= OnWebTextFieldTyping;
    }

    private void AttachSteamChatKeyboardHooks(GameOverlaySteamChatView steamChat)
    {
        steamChat.WebTextFieldFocusChanged += OnSteamChatWebTextFieldFocusChanged;
        steamChat.WebTextFieldTyping += OnWebTextFieldTyping;
    }

    private void DetachSteamChatKeyboardHooks(GameOverlaySteamChatView steamChat)
    {
        steamChat.WebTextFieldFocusChanged -= OnSteamChatWebTextFieldFocusChanged;
        steamChat.WebTextFieldTyping -= OnWebTextFieldTyping;
    }

    private void OnBrowserAddressFocusChanged(bool focused)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (BrowserPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = BrowserPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(BrowserPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserAddress);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.BrowserAddress)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnBrowserWebTextFieldFocusChanged(bool focused)
    {
        _browserWebFieldFocused = focused;
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (BrowserPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = BrowserPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(BrowserPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.BrowserPage);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.BrowserPage)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnSteamChatWebTextFieldFocusChanged(bool focused)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller
            || CloseGameConfirmOverlay.Visibility == Visibility.Visible) return;

        if (focused)
        {
            if (SteamChatPanel.Visibility != Visibility.Visible) return;
            _selectedPanel = SteamChatPanel;
            _focusScope = OverlayFocusScope.PanelContent;
            BringPanelForward(SteamChatPanel);
            OpenVirtualKeyboard(OverlayKeyboardTarget.SteamChat);
        }
        else if (_keyboardTarget == OverlayKeyboardTarget.SteamChat)
        {
            HideVirtualKeyboard();
        }
    }

    private void OnWebTextFieldTyping() => _virtualKeyboard?.UsePhysicalTyping();

    internal void OpenVirtualKeyboard(OverlayKeyboardTarget target)
    {
        if (PresentationMode != GameOverlayPresentationMode.Controller || target == OverlayKeyboardTarget.None) return;
        InitializeVirtualKeyboard();
        if (_virtualKeyboard is null) return;
        if (IsVirtualKeyboardVisible && _keyboardTarget == target) return;

        _keyboardTarget = target;
        UpdateVirtualKeyboardLayout();
        if (TryFindResource("AccentBrush") is Brush accent)
            _virtualKeyboard.SetFocusBrush(accent);
        var (contextKey, submitKey) = target switch
        {
            OverlayKeyboardTarget.BrowserAddress => ("GameOverlayKeyboardAddress", "GameOverlayKeyboardGo"),
            OverlayKeyboardTarget.SteamChat => ("GameOverlayKeyboardSteamChat", "GameOverlayKeyboardSend"),
            _ => ("GameOverlayKeyboardBrowser", "GameOverlayKeyboardEnter")
        };
        _virtualKeyboard.Open(
            LocalizationService.TranslateKey(contextKey),
            LocalizationService.TranslateKey(submitKey),
            _playStationController);
        ControllerKeyboardHost.Visibility = Visibility.Visible;
        ApplyControllerFocusVisuals();
    }

    internal void HideVirtualKeyboard()
    {
        if (_keyboardTarget == OverlayKeyboardTarget.None && !IsVirtualKeyboardVisible) return;
        _keyboardTarget = OverlayKeyboardTarget.None;
        if (_virtualKeyboard is not null) _virtualKeyboard.Visibility = Visibility.Collapsed;
        ControllerKeyboardHost.Visibility = Visibility.Collapsed;
        if (PresentationMode == GameOverlayPresentationMode.Controller)
            ApplyControllerFocusVisuals();
    }

    private void HideVirtualKeyboardForPanel(HeaderedContentControl panel)
    {
        if (ReferenceEquals(panel, BrowserPanel))
        {
            _browserWebFieldFocused = false;
            if (_keyboardTarget is OverlayKeyboardTarget.BrowserAddress or OverlayKeyboardTarget.BrowserPage)
                HideVirtualKeyboard();
        }
        else if (ReferenceEquals(panel, SteamChatPanel))
        {
            if (_keyboardTarget == OverlayKeyboardTarget.SteamChat)
                HideVirtualKeyboard();
        }
    }

    private void UpdateVirtualKeyboardLayout()
    {
        if (_virtualKeyboard is null) return;
        var available = PanelArea.ActualWidth > 0 ? PanelArea.ActualWidth : (ActualWidth > 0 ? ActualWidth : 1280);
        var compactWidth = Math.Min(Math.Clamp(available * 0.44, 300, 470), Math.Max(220, available - 24));
        _virtualKeyboard.SetCompactLayout(compactWidth);
    }

    private bool HandleVirtualKeyboardPhysicalKey(KeyEventArgs e)
    {
        if (!IsVirtualKeyboardVisible || _virtualKeyboard is null) return false;
        if (e.Key == Key.CapsLock)
        {
            _virtualKeyboard.ToggleShift();
            e.Handled = true;
            return true;
        }
        return _virtualKeyboard.HandleNavigationKey(e, submitInHost: _keyboardTarget == OverlayKeyboardTarget.BrowserAddress);
    }

    private void VirtualKeyboard_TextEntered(string value)
    {
        if (string.IsNullOrEmpty(value)) return;
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.InsertAddressText(value);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebText(value);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebText(value);
                break;
        }
    }

    private void VirtualKeyboard_BackspaceRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.BackspaceAddressText();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x08);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x08);
                break;
        }
    }

    private void VirtualKeyboard_CursorLeftRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.MoveAddressCaret(-1);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x25);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x25);
                break;
        }
    }

    private void VirtualKeyboard_CursorRightRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.MoveAddressCaret(+1);
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x27);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x27);
                break;
        }
    }

    private void VirtualKeyboard_ClearRequested()
    {
        switch (_keyboardTarget)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.ClearAddressText();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x41, control: true);
                DispatchWebKey(0x08);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x41, control: true);
                DispatchWebKey(0x08);
                break;
        }
    }

    private void VirtualKeyboard_SubmitRequested()
    {
        var target = _keyboardTarget;
        HideVirtualKeyboard();
        switch (target)
        {
            case OverlayKeyboardTarget.BrowserAddress:
                _browser?.SubmitAddressFromVirtualKeyboard();
                break;
            case OverlayKeyboardTarget.BrowserPage:
                _browser?.FocusActiveWebView();
                DispatchWebKey(0x0D);
                break;
            case OverlayKeyboardTarget.SteamChat:
                _steamChat?.FocusChatWebView();
                DispatchWebKey(0x0D);
                break;
        }
    }

    private void DispatchWebText(string value)
    {
        if (SendWebTextForTesting is { } hook) hook(value);
        else WebViewInput.SendText(value);
    }

    private void DispatchWebKey(ushort key, bool shift = false, bool control = false)
    {
        if (SendWebKeyForTesting is { } hook) hook(key, shift, control);
        else WebViewInput.SendKey(key, shift, control);
    }

}
