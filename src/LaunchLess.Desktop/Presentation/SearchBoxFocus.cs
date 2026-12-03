using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace LaunchLess.Desktop.Presentation;

/// <summary>
/// Clears keyboard and logical focus from search boxes when the user clicks anywhere outside them
/// (both inside the window client area and on non-client chrome such as the title bar).
/// </summary>
public static class SearchBoxFocus
{
    private const int WmNcLeftButtonDown = 0x00A1;
    private const int WmNcRightButtonDown = 0x00A4;
    private const int WmNcMiddleButtonDown = 0x00A7;

    private static int _registered;

    public static readonly DependencyProperty ClearFocusOnOutsideClickProperty = DependencyProperty.RegisterAttached(
        "ClearFocusOnOutsideClick",
        typeof(bool),
        typeof(SearchBoxFocus),
        new PropertyMetadata(false, OnClearFocusOnOutsideClickChanged));

    private static readonly DependencyProperty NonClientHookSourceProperty = DependencyProperty.RegisterAttached(
        "NonClientHookSource",
        typeof(HwndSource),
        typeof(SearchBoxFocus),
        new PropertyMetadata(null));

    private static readonly DependencyProperty NonClientHookDelegateProperty = DependencyProperty.RegisterAttached(
        "NonClientHookDelegate",
        typeof(HwndSourceHook),
        typeof(SearchBoxFocus),
        new PropertyMetadata(null));

    static SearchBoxFocus() => EnsureRegistered();

    public static void EnsureRegistered()
    {
        if (Interlocked.Exchange(ref _registered, 1) != 0) return;
        EventManager.RegisterClassHandler(
            typeof(Window),
            UIElement.PreviewMouseDownEvent,
            new MouseButtonEventHandler(OnWindowPreviewMouseDown),
            handledEventsToo: true);
    }

    public static bool GetClearFocusOnOutsideClick(DependencyObject element) =>
        (bool)element.GetValue(ClearFocusOnOutsideClickProperty);

    public static void SetClearFocusOnOutsideClick(DependencyObject element, bool value) =>
        element.SetValue(ClearFocusOnOutsideClickProperty, value);

    private static void OnClearFocusOnOutsideClickChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        EnsureRegistered();
        if (target is not TextBox searchBox) return;

        if ((bool)args.NewValue)
        {
            searchBox.GotKeyboardFocus += OnSearchBoxGotKeyboardFocus;
            searchBox.LostKeyboardFocus += OnSearchBoxLostKeyboardFocus;
            searchBox.Unloaded += OnSearchBoxUnloaded;
            if (searchBox.IsKeyboardFocused) AttachNonClientHook(searchBox);
        }
        else
        {
            searchBox.GotKeyboardFocus -= OnSearchBoxGotKeyboardFocus;
            searchBox.LostKeyboardFocus -= OnSearchBoxLostKeyboardFocus;
            searchBox.Unloaded -= OnSearchBoxUnloaded;
            DetachNonClientHook(searchBox);
        }
    }

    private static void OnSearchBoxGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox searchBox && GetClearFocusOnOutsideClick(searchBox))
            AttachNonClientHook(searchBox);
    }

    private static void OnSearchBoxLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox searchBox) DetachNonClientHook(searchBox);
    }

    private static void OnSearchBoxUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox searchBox) DetachNonClientHook(searchBox);
    }

    private static void AttachNonClientHook(TextBox searchBox)
    {
        if (PresentationSource.FromVisual(searchBox) is not HwndSource source || source.IsDisposed) return;
        if (ReferenceEquals(searchBox.GetValue(NonClientHookSourceProperty), source)) return;
        DetachNonClientHook(searchBox);

        HwndSourceHook hook = (IntPtr _, int msg, IntPtr _, IntPtr _, ref bool _) =>
        {
            if (IsNonClientMouseDown(msg)
                && ReferenceEquals(Keyboard.FocusedElement, searchBox)
                && GetClearFocusOnOutsideClick(searchBox))
            {
                ClearFocus(searchBox);
            }
            return IntPtr.Zero;
        };

        source.AddHook(hook);
        searchBox.SetValue(NonClientHookSourceProperty, source);
        searchBox.SetValue(NonClientHookDelegateProperty, hook);
    }

    private static void DetachNonClientHook(TextBox searchBox)
    {
        if (searchBox.GetValue(NonClientHookSourceProperty) is HwndSource source
            && searchBox.GetValue(NonClientHookDelegateProperty) is HwndSourceHook hook
            && !source.IsDisposed)
        {
            source.RemoveHook(hook);
        }
        searchBox.ClearValue(NonClientHookSourceProperty);
        searchBox.ClearValue(NonClientHookDelegateProperty);
    }

    private static void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Window window) return;
        HandleOutsideClick(window, e.OriginalSource as DependencyObject);
    }

    internal static bool HandleOutsideClick(Window window, DependencyObject? originalSource)
    {
        if (Keyboard.FocusedElement is not TextBox focused || !GetClearFocusOnOutsideClick(focused)) return false;
        if (!ReferenceEquals(Window.GetWindow(focused), window)) return false;
        if (IsInsideElement(originalSource, focused)) return false;
        ClearFocus(focused);
        return true;
    }

    internal static bool IsNonClientMouseDown(int msg) =>
        msg is WmNcLeftButtonDown or WmNcRightButtonDown or WmNcMiddleButtonDown;

    internal static void ClearFocus(TextBox focused)
    {
        DetachNonClientHook(focused);
        if (focused.SelectionLength > 0) focused.SelectionLength = 0;
        if (FocusManager.GetFocusScope(focused) is { } scope && ReferenceEquals(FocusManager.GetFocusedElement(scope), focused))
            FocusManager.SetFocusedElement(scope, null);
        if (Window.GetWindow(focused) is { } hostWindow && ReferenceEquals(FocusManager.GetFocusedElement(hostWindow), focused))
            FocusManager.SetFocusedElement(hostWindow, null);
        if (ReferenceEquals(Keyboard.FocusedElement, focused))
            Keyboard.ClearFocus();
    }

    internal static bool IsInsideElement(DependencyObject? source, DependencyObject ancestor)
    {
        for (var current = source; current is not null; current = GetParent(current))
        {
            if (ReferenceEquals(current, ancestor)) return true;
        }
        return false;
    }

    private static DependencyObject? GetParent(DependencyObject element) => element switch
    {
        Visual or Visual3D => VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element),
        _ => LogicalTreeHelper.GetParent(element)
    };
}
