using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Services;

internal static class DialogWindowAppearance
{
    internal static void Apply(Window window)
    {
        var area = SystemParameters.WorkArea;
        window.MaxWidth = area.Width; window.MaxHeight = area.Height;
        window.MinWidth = Math.Min(window.MinWidth, area.Width); window.MinHeight = Math.Min(window.MinHeight, area.Height);
        window.Width = Math.Min(window.Width, area.Width); window.Height = Math.Min(window.Height, area.Height);
        window.SetResourceReference(Window.BackgroundProperty, "CanvasBrush");
        window.SetResourceReference(Window.ForegroundProperty, "TextBrush");
        if (window.Owner is ControllerWindow console) console.ApplyPopupAppearance(window);
        else DesktopAccessibilityService.ApplyToSecondaryWindow(window, window.Owner);
    }

    internal static FrameworkElement BrowserSurface(UIElement browser, string title, Action close)
    {
        var grid = new Grid { Margin = new Thickness(12) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var closeButton = new Button { Content = LocalizationService.Translate("Cerrar ventana"), Padding = new Thickness(12, 6, 12, 6) };
        closeButton.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryButton");
        AutomationProperties.SetName(closeButton, LocalizationService.Translate("Cerrar ventana de acceso o pago"));
        closeButton.Click += (_, _) => close();
        DockPanel.SetDock(closeButton, Dock.Right); header.Children.Add(closeButton);
        header.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        grid.Children.Add(header); Grid.SetRow(browser, 1); grid.Children.Add(browser);
        return grid;
    }
}
