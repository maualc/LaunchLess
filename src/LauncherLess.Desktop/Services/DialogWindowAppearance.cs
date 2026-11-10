using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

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

    internal static FrameworkElement BrowserSurface(UIElement browser, string title, Action close)
    {
        var grid = new Grid { Margin = new Thickness(12) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = CreateHeader(title, close);
        grid.Children.Add(header); Grid.SetRow(browser, 1); grid.Children.Add(browser);
        return grid;
    }

    internal static DockPanel CreateHeader(string title, Action close)
    {
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var closeButton = new Button { Content = "×", Width = 38, Height = 32, ToolTip = LocalizationService.Translate("Cerrar ventana") };
        closeButton.SetResourceReference(FrameworkElement.StyleProperty, "CloseWindowButton");
        AutomationProperties.SetName(closeButton, LocalizationService.Translate("Cerrar ventana"));
        closeButton.Click += (_, _) => close();
        DockPanel.SetDock(closeButton, Dock.Right); header.Children.Add(closeButton);
        header.Children.Add(new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
        return header;
    }
}
