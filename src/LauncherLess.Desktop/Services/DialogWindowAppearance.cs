using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shell;

namespace LauncherLess.Desktop.Services;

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

    internal static void UseTitleBar(Window window)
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
        window.Loaded += (_, _) =>
        {
            if (window.Template?.FindName("DialogCloseButton", window) is Button close)
                close.ToolTip = LocalizationService.TranslateKey("CloseWindowLabel");
        };
        Apply(window);
    }
}
