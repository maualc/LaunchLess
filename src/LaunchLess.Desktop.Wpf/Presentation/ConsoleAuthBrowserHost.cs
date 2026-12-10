using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;
using LaunchLess.Desktop.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Forms = System.Windows.Forms;

namespace LaunchLess.Desktop.Presentation;

internal static class ConsoleAuthBrowserHost
{
    public static void Attach(Window dialog, ControllerWindow console, string providerLabel)
    {
        var originalContent = dialog.Content;
        dialog.Content = null;

        WindowChrome.SetWindowChrome(dialog, null);
        dialog.WindowStyle = WindowStyle.None;
        dialog.ResizeMode = ResizeMode.NoResize;
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.ShowInTaskbar = false;
        dialog.Cursor = Cursors.Arrow;

        // Compute monitor rect in DIPs and size the centered modal card (NOT fullscreen)
        var consoleHwnd = new WindowInteropHelper(console).Handle;
        var screen = consoleHwnd != IntPtr.Zero
            ? Forms.Screen.FromHandle(consoleHwnd)
            : Forms.Screen.PrimaryScreen!;
        var dpi = VisualTreeHelper.GetDpi(console);
        var screenDipLeft = screen.Bounds.Left / dpi.DpiScaleX;
        var screenDipTop = screen.Bounds.Top / dpi.DpiScaleY;
        var screenDipW = screen.Bounds.Width / dpi.DpiScaleX;
        var screenDipH = screen.Bounds.Height / dpi.DpiScaleY;

        var modalW = Math.Clamp(Math.Round(screenDipW * 0.78), 720, Math.Min(1080, screenDipW - 64));
        var modalH = Math.Clamp(Math.Round(screenDipH * 0.82), 540, Math.Min(780, screenDipH - 64));
        var modalLeft = screenDipLeft + Math.Round((screenDipW - modalW) / 2.0);
        var modalTop = screenDipTop + Math.Round((screenDipH - modalH) / 2.0);

        dialog.Left = modalLeft;
        dialog.Top = modalTop;
        dialog.Width = modalW;
        dialog.Height = modalH;
        dialog.MinWidth = 0;
        dialog.MinHeight = 0;

        // Pixel bounds of the centered card for clamping the joystick pointer
        var cardPxLeft = (int)Math.Round(modalLeft * dpi.DpiScaleX);
        var cardPxTop = (int)Math.Round(modalTop * dpi.DpiScaleY);
        var cardPxRight = (int)Math.Round((modalLeft + modalW) * dpi.DpiScaleX);
        var cardPxBottom = (int)Math.Round((modalTop + modalH) * dpi.DpiScaleY);

        // Separate dimmed backdrop window + blur on Console root (keeps dialog non-layered so WebView2 renders at full GPU speed)
        var consoleVisualRoot = console.Content as UIElement;
        var previousConsoleEffect = consoleVisualRoot?.Effect;

        var backdrop = new Window
        {
            Owner = console,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0)),
            ShowInTaskbar = false,
            ShowActivated = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = screenDipLeft,
            Top = screenDipTop,
            Width = screenDipW,
            Height = screenDipH
        };
        if (consoleVisualRoot is not null)
            consoleVisualRoot.Effect = new BlurEffect { Radius = 14, RenderingBias = RenderingBias.Performance };
        backdrop.Show();
        dialog.Owner = backdrop;

        // Floating click-through pointer window so the joystick cursor renders visibly above WebView2 HWND
        var pointerWindow = CreatePointerWindow();

        var outerFrame = new Border
        {
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(10)
        };
        outerFrame.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        outerFrame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var keyboard = new ConsoleVirtualKeyboard
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(10, 6, 10, 8)
        };

        var currentPlayStation = false;

        void ShowKeyboard()
        {
            if (keyboard.Visibility == Visibility.Visible) return;
            keyboard.Open(providerLabel, LocalizationService.Translate("Enviar"), currentPlayStation);
            keyboard.FitToViewport(dialog.ActualWidth > 0 ? dialog.ActualWidth - 16 : modalW - 16);
        }

        void HideKeyboard()
        {
            if (keyboard.Visibility != Visibility.Visible) return;
            keyboard.Visibility = Visibility.Collapsed;
        }

        void ToggleKeyboard()
        {
            if (keyboard.Visibility == Visibility.Visible) HideKeyboard();
            else ShowKeyboard();
        }

        keyboard.TextEntered += WebViewInput.SendText;
        keyboard.BackspaceRequested += () => WebViewInput.SendKey(0x08); // VK_BACK
        keyboard.CursorLeftRequested += () => WebViewInput.SendKey(0x25); // VK_LEFT
        keyboard.CursorRightRequested += () => WebViewInput.SendKey(0x27); // VK_RIGHT
        keyboard.SubmitRequested += () =>
        {
            HideKeyboard();
            WebViewInput.SendKey(0x0D); // VK_RETURN
        };
        keyboard.DismissRequested += HideKeyboard;

        // Top Console Browser bar
        var headerBorder = new Border
        {
            Padding = new Thickness(18, 10, 18, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(9, 9, 0, 0)
        };
        headerBorder.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
        headerBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var headerDock = new DockPanel { LastChildFill = true };
        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(rightControls, Dock.Right);

        var hint = new TextBlock
        {
            Text = LocalizationService.TranslateKey("ConsoleAuthBrowserHint"),
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 14, 0)
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        rightControls.Children.Add(hint);

        var kbButton = new Button
        {
            Content = LocalizationService.TranslateKey("ConsoleAuthBrowserKeyboard"),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0),
            Focusable = false
        };
        kbButton.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        kbButton.Click += (_, _) => ToggleKeyboard();
        rightControls.Children.Add(kbButton);

        var closeButton = new Button
        {
            Content = LocalizationService.Translate("Cerrar"),
            Padding = new Thickness(12, 5, 12, 5),
            Focusable = false
        };
        closeButton.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        closeButton.Click += (_, _) => dialog.Close();
        rightControls.Children.Add(closeButton);

        headerDock.Children.Add(rightControls);

        var titleText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(dialog.Title) ? providerLabel : dialog.Title,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        headerDock.Children.Add(titleText);

        headerBorder.Child = headerDock;
        Grid.SetRow(headerBorder, 0);
        root.Children.Add(headerBorder);

        var bodyHost = new ContentPresenter
        {
            Content = originalContent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(bodyHost, 1);
        root.Children.Add(bodyHost);

        Grid.SetRow(keyboard, 2);
        root.Children.Add(keyboard);

        outerFrame.Child = root;
        dialog.Content = outerFrame;

        // Auto-open virtual keyboard when focusing a WPF TextBox or PasswordBox inside the dialog
        dialog.AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, e) =>
        {
            if (e.NewFocus is TextBoxBase or PasswordBox)
                ShowKeyboard();
        }), handledEventsToo: true);

        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (keyboard.Visibility == Visibility.Visible)
                {
                    HideKeyboard();
                    e.Handled = true;
                }
                else
                {
                    dialog.Close();
                    e.Handled = true;
                }
            }
        };

        // Attach WebView2 text-field focus/click hooks so clicking ANY HTML input auto-shows the virtual keyboard
        WebView2? trackedWebView = null;
        var hookedCoreIds = new HashSet<int>();

        void HandleWebMessage(string raw)
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
                if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
                var type = typeProp.GetString();
                if (type == "textFieldTyping")
                {
                    keyboard.UsePhysicalTyping();
                    return;
                }
                if (type == "textFieldFocus" && doc.RootElement.TryGetProperty("value", out var valProp))
                {
                    if (valProp.GetBoolean()) ShowKeyboard();
                    else HideKeyboard();
                }
            }
            catch { }
        }

        async void HookCoreWebView(CoreWebView2 core)
        {
            if (!hookedCoreIds.Add(core.GetHashCode())) return;
            try
            {
                core.Settings.IsWebMessageEnabled = true;
                core.WebMessageReceived += (_, args) => HandleWebMessage(args.TryGetWebMessageAsString());
                core.FrameCreated += (_, args) =>
                {
                    args.Frame.WebMessageReceived += (_, msg) => HandleWebMessage(msg.TryGetWebMessageAsString());
                };
                await core.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldFocusScript);
                await core.AddScriptToExecuteOnDocumentCreatedAsync(WebViewInput.TextFieldClickScript);
                core.NavigationCompleted += async (_, _) =>
                {
                    try
                    {
                        core.Settings.IsWebMessageEnabled = true;
                        await core.ExecuteScriptAsync(WebViewInput.TextFieldFocusScript);
                        await core.ExecuteScriptAsync(WebViewInput.TextFieldClickScript);
                    }
                    catch { }
                };
            }
            catch { }
        }

        void TryAttachWebViewHooks()
        {
            trackedWebView ??= FindDescendant<WebView2>(dialog);
            if (trackedWebView is null) return;
            if (trackedWebView.CoreWebView2 is { } core)
            {
                HookCoreWebView(core);
                return;
            }
            trackedWebView.CoreWebView2InitializationCompleted += (_, args) =>
            {
                if (args.IsSuccess && trackedWebView.CoreWebView2 is { } readyCore)
                    HookCoreWebView(readyCore);
            };
        }

        async void ProbeWebViewEditableAfterClickAsync()
        {
            try
            {
                await Task.Delay(80);
                if (!dialog.IsVisible || keyboard.Visibility == Visibility.Visible) return;
                trackedWebView ??= FindDescendant<WebView2>(dialog);
                var core = trackedWebView?.CoreWebView2;
                if (core is null) return;
                const string checkJs = """
                    (() => {
                        const el = document.activeElement;
                        if (!el || el.disabled || el.readOnly) return false;
                        if (el.tagName === 'TEXTAREA') return true;
                        if (el.tagName === 'INPUT') return /^(text|search|email|password|tel|url|number)$/i.test(el.type || 'text');
                        return !!el.isContentEditable;
                    })()
                    """;
                var result = await core.ExecuteScriptAsync(checkJs);
                if (string.Equals(result?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                    ShowKeyboard();
            }
            catch { }
        }

        IGamepadBackend? gamepad = null;
        DispatcherTimer? timer = null;
        var prevActions = new HashSet<ControllerAction>();
        var repeatAt = DateTime.MinValue;
        var lastRepeatAction = (ControllerAction?)null;
        var lastTick = DateTime.UtcNow;
        double cursorX = (cardPxLeft + cardPxRight) / 2.0;
        double cursorY = (cardPxTop + cardPxBottom) / 2.0;
        double scrollAccum = 0;

        void PositionPointerVisual(double pxX, double pxY)
        {
            pointerWindow.Left = pxX / dpi.DpiScaleX;
            pointerWindow.Top = pxY / dpi.DpiScaleY;
            if (!pointerWindow.IsVisible)
            {
                if (pointerWindow.Owner is null && dialog.IsVisible) pointerWindow.Owner = dialog;
                pointerWindow.Show();
            }
            EnsureTopmostNoActivate(pointerWindow);
        }

        dialog.SourceInitialized += (_, _) =>
        {
            Mouse.OverrideCursor = null;
        };

        dialog.Loaded += (_, _) =>
        {
            Mouse.OverrideCursor = null;
            TryAttachWebViewHooks();
            SetCursorPos((int)cursorX, (int)cursorY);
            PositionPointerVisual(cursorX, cursorY);

            try { gamepad = SdlGamepadBackend.AcquireShared(); }
            catch { gamepad = null; }
            if (gamepad is null) return;

            lastTick = DateTime.UtcNow;
            timer = new DispatcherTimer(DispatcherPriority.Input, dialog.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(16)
            };
            timer.Tick += (_, _) =>
            {
                if (gamepad is null || !dialog.IsVisible) return;
                TryAttachWebViewHooks();
                var now = DateTime.UtcNow;
                var dt = Math.Clamp((now - lastTick).TotalSeconds, 0.005, 0.05);
                lastTick = now;

                var sample = gamepad.ReadSample();
                currentPlayStation = gamepad.PlayStation;
                var actions = sample.Actions;
                bool JustPressed(ControllerAction a) => actions.Contains(a) && !prevActions.Contains(a);

                if (keyboard.Visibility == Visibility.Visible)
                {
                    if (pointerWindow.IsVisible) pointerWindow.Hide();
                    keyboard.PlayStation = currentPlayStation;
                    var dir = new[] { ControllerAction.Up, ControllerAction.Down, ControllerAction.Left, ControllerAction.Right }
                        .FirstOrDefault(actions.Contains);
                    if (dir != default && actions.Contains(dir))
                    {
                        if (!prevActions.Contains(dir) || (lastRepeatAction == dir && now >= repeatAt))
                        {
                            keyboard.HandleAction(dir, actions.Contains(ControllerAction.LeftTrigger), actions.Contains(ControllerAction.Search));
                            repeatAt = now + TimeSpan.FromMilliseconds(prevActions.Contains(dir) ? 110 : 320);
                            lastRepeatAction = dir;
                        }
                    }
                    else
                    {
                        lastRepeatAction = null;
                    }

                    foreach (var btn in new[]
                    {
                        ControllerAction.Confirm, ControllerAction.Back, ControllerAction.Context,
                        ControllerAction.Search, ControllerAction.Previous, ControllerAction.Next,
                        ControllerAction.Menu, ControllerAction.LeftTrigger, ControllerAction.RightTrigger,
                        ControllerAction.RightStickClick
                    })
                    {
                        if (JustPressed(btn))
                            keyboard.HandleAction(btn, actions.Contains(ControllerAction.LeftTrigger), actions.Contains(ControllerAction.Search));
                    }
                    prevActions = [.. actions];
                    return;
                }

                // Keep cursor visible and synced with physical mouse OR left joystick
                if (Mouse.OverrideCursor is not null) Mouse.OverrideCursor = null;

                var lx = ApplyDeadzone(sample.LeftX, 7000);
                var ly = ApplyDeadzone(sample.LeftY, 7000);
                if (lx != 0 || ly != 0)
                {
                    if (GetCursorPos(out var pt))
                    {
                        cursorX = pt.X;
                        cursorY = pt.Y;
                    }
                    const double speedPxPerSec = 920.0;
                    cursorX = Math.Clamp(cursorX + lx * speedPxPerSec * dt, cardPxLeft + 4, cardPxRight - 4);
                    cursorY = Math.Clamp(cursorY + ly * speedPxPerSec * dt, cardPxTop + 4, cardPxBottom - 4);
                    SetCursorPos((int)Math.Round(cursorX), (int)Math.Round(cursorY));
                    PositionPointerVisual(cursorX, cursorY);
                }
                else if (GetCursorPos(out var pt))
                {
                    if (Math.Abs(pt.X - cursorX) > 1 || Math.Abs(pt.Y - cursorY) > 1)
                    {
                        cursorX = pt.X;
                        cursorY = pt.Y;
                        PositionPointerVisual(cursorX, cursorY);
                    }
                    else if (!pointerWindow.IsVisible)
                    {
                        PositionPointerVisual(cursorX, cursorY);
                    }
                }

                // Scroll with right stick
                var ry = ApplyDeadzone(sample.RightY, 8500);
                if (ry != 0)
                {
                    scrollAccum += -ry * 1200.0 * dt;
                    var delta = (int)scrollAccum;
                    if (Math.Abs(delta) >= 24)
                    {
                        mouse_event(MouseEventWheel, 0, 0, unchecked((uint)delta), 0);
                        scrollAccum -= delta;
                    }
                }
                else
                {
                    scrollAccum = 0;
                }

                if (JustPressed(ControllerAction.Confirm))
                {
                    mouse_event(MouseEventLeftDown, 0, 0, 0, 0);
                    mouse_event(MouseEventLeftUp, 0, 0, 0, 0);
                    ProbeWebViewEditableAfterClickAsync();
                }
                else if (JustPressed(ControllerAction.Search))
                {
                    ToggleKeyboard();
                }
                else if (JustPressed(ControllerAction.Back))
                {
                    dialog.Close();
                }

                prevActions = [.. actions];
            };
            timer.Start();
        };

        dialog.Closed += (_, _) =>
        {
            timer?.Stop();
            timer = null;
            gamepad?.Dispose();
            gamepad = null;
            try { pointerWindow.Close(); } catch { }
            try { backdrop.Close(); } catch { }
            if (consoleVisualRoot is not null)
                consoleVisualRoot.Effect = previousConsoleEffect;
            if (console.IsVisible) console.Activate();
        };
    }

    private static Window CreatePointerWindow()
    {
        var arrow = new System.Windows.Shapes.Path
        {
            Width = 22,
            Height = 27,
            Stretch = Stretch.Fill,
            Fill = Brushes.White,
            Stroke = Brushes.Black,
            StrokeThickness = 2,
            Data = Geometry.Parse("M2,1 L2,23 L8,17 L12,26 L16,24 L12,15 L21,15 Z"),
            IsHitTestVisible = false
        };
        var win = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            Topmost = true,
            ShowInTaskbar = false,
            ShowActivated = false,
            IsHitTestVisible = false,
            Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = 28,
            Height = 32,
            Content = arrow
        };
        win.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(win).Handle;
            if (hwnd == 0) return;
            const int gwlExStyle = -20;
            const nint wsExTransparent = 0x00000020;
            const nint wsExToolWindow = 0x00000080;
            const nint wsExNoActivate = 0x08000000;
            var exStyle = GetWindowLongPtr(hwnd, gwlExStyle);
            _ = SetWindowLongPtr(hwnd, gwlExStyle, exStyle | wsExTransparent | wsExToolWindow | wsExNoActivate);
        };
        return win;
    }

    private static void EnsureTopmostNoActivate(Window win)
    {
        var hwnd = new WindowInteropHelper(win).Handle;
        if (hwnd == 0) return;
        const uint swpNoSize = 0x0001;
        const uint swpNoMove = 0x0002;
        const uint swpNoActivate = 0x0010;
        _ = SetWindowPos(hwnd, new nint(-1), 0, 0, 0, 0, swpNoMove | swpNoSize | swpNoActivate);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }

    private static double ApplyDeadzone(short axis, int deadzone)
    {
        var abs = Math.Abs((int)axis);
        if (abs <= deadzone) return 0;
        var norm = (abs - deadzone) / (32767.0 - deadzone);
        var curved = norm * norm;
        return axis < 0 ? -curved : curved;
    }

    private const uint MouseEventLeftDown = 0x0002;
    private const uint MouseEventLeftUp = 0x0004;
    private const uint MouseEventWheel = 0x0800;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out POINT pt);
    [DllImport("user32.dll")] private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, nuint dwExtraInfo);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
}
