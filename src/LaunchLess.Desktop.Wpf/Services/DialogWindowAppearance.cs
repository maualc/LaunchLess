using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;

namespace LaunchLess.Desktop.Services;

internal static class DialogWindowAppearance
{
    internal static void Apply(Window window)
    {
        var area = SystemParameters.WorkArea;
        window.MaxWidth = Math.Min(window.MaxWidth, area.Width); window.MaxHeight = Math.Min(window.MaxHeight, area.Height);
        window.MinWidth = Math.Min(window.MinWidth, window.MaxWidth); window.MinHeight = Math.Min(window.MinHeight, window.MaxHeight);
        window.Width = Math.Min(window.Width, window.MaxWidth); window.Height = Math.Min(window.Height, window.MaxHeight);
        if (window.ReadLocalValue(Window.BackgroundProperty) == DependencyProperty.UnsetValue)
            window.SetResourceReference(Window.BackgroundProperty, "CanvasBrush");
        if (window.ReadLocalValue(Window.ForegroundProperty) == DependencyProperty.UnsetValue)
            window.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        if (window.Owner is ControllerWindow console) console.ApplyPopupAppearance(window);
        else DesktopAccessibilityService.ApplyToSecondaryWindow(window, window.Owner);
    }

    internal static void UseTitleBar(Window window, bool allowMinimize = false, bool allowMaximize = false)
    {
        window.WindowStyle = WindowStyle.None;
        var resizeBorder = window.ResizeMode is ResizeMode.CanResize or ResizeMode.CanResizeWithGrip ? 6 : 0;
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 36 - resizeBorder,
            ResizeBorderThickness = new Thickness(resizeBorder),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false
        });
        window.SetResourceReference(Control.TemplateProperty, "DialogWindowTemplate");
        window.CommandBindings.Add(new CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => window.Close()));
        if (allowMinimize)
            window.CommandBindings.Add(new CommandBinding(SystemCommands.MinimizeWindowCommand, (_, _) => SystemCommands.MinimizeWindow(window)));
        if (allowMaximize)
        {
            window.CommandBindings.Add(new CommandBinding(SystemCommands.MaximizeWindowCommand, (_, _) =>
            {
                if (window.WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(window);
                else SystemCommands.MaximizeWindow(window);
            }));
            window.CommandBindings.Add(new CommandBinding(SystemCommands.RestoreWindowCommand, (_, _) => SystemCommands.RestoreWindow(window)));
        }

        void SyncMaximizeButton()
        {
            if (!allowMaximize || window.Template?.FindName("DialogMaximizeButton", window) is not Button maximize) return;
            var maximized = window.WindowState == WindowState.Maximized;
            maximize.ToolTip = LocalizationService.Translate(maximized ? "Restore" : "Maximize");
            if (window.Template.FindName("DialogMaximizeIcon", window) is System.Windows.Shapes.Path icon)
                icon.Data = System.Windows.Media.Geometry.Parse(maximized ? "M2,2 V0 H10 V8 H8 M0,2 H8 V10 H0 Z" : "M0,0 H10 V10 H0 Z");
        }

        if (allowMaximize) window.StateChanged += (_, _) => SyncMaximizeButton();
        window.Loaded += (_, _) =>
        {
            if (window.Template?.FindName("DialogCloseButton", window) is Button close)
                close.ToolTip = LocalizationService.TranslateKey("CloseWindowLabel");
            if (allowMinimize && window.Template?.FindName("DialogMinimizeButton", window) is Button minimize)
            {
                minimize.Visibility = Visibility.Visible;
                minimize.ToolTip = LocalizationService.Translate("Minimize");
            }
            if (allowMaximize && window.Template?.FindName("DialogMaximizeButton", window) is Button maximize)
            {
                maximize.Visibility = Visibility.Visible;
                SyncMaximizeButton();
            }
        };
        Apply(window);
    }
}
