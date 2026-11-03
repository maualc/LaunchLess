using System.Windows;
using System.Windows.Controls;

namespace LauncherLess.Desktop.Presentation;

internal static class ConsoleComponents
{
    public static void StyleButton(Button button, bool modern, string legacyStyle = "SecondaryButton")
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleButton" : legacyStyle);
    }

    public static void StyleNavigationButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleNavigationButton" : "NavigationButton");
    }

    public static void StyleTopNavigationButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleTopNavigationButton" : "NavigationButton");
    }

    public static void StyleActionRow(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleActionRow" : "NavigationButton");
    }

    public static void StyleInfoRow(ContentControl row, bool modern)
    {
        if (modern) row.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleInfoRow");
    }

    public static void StyleCardButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsoleCardButton" : "NavigationButton");
    }

    public static void StylePrimaryButton(Button button, bool modern)
    {
        button.SetResourceReference(FrameworkElement.StyleProperty, modern ? "ConsolePrimaryButton" : "PrimaryButton");
    }

    public static void StyleComboBox(ComboBox combo, bool modern)
    {
        if (modern) combo.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleComboBox");
    }

    public static void StyleTextBox(TextBox textBox, bool modern)
    {
        if (modern) textBox.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleTextBox");
        else textBox.ClearValue(FrameworkElement.StyleProperty);
    }

    public static void StyleAchievementList(ListBox list, bool modern)
    {
        if (modern) list.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleAchievementList");
    }

    public static void StyleFilterCheckBox(CheckBox checkBox, bool modern)
    {
        if (modern) checkBox.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleFilterCheckBox");
    }

    public static void StyleSurface(Border border, bool modern)
    {
        if (!modern) return;
        border.CornerRadius = new CornerRadius(0);
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleSectionSurface");
    }

    public static void StyleDetailSurface(Border border, bool modern)
    {
        if (!modern) return;
        border.CornerRadius = new CornerRadius(0);
        border.SetResourceReference(FrameworkElement.StyleProperty, "ConsoleDetailSurface");
    }

    public static Grid CreateRowContent(FrameworkElement leading, FrameworkElement main, FrameworkElement? trailing)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leading.VerticalAlignment = VerticalAlignment.Center;
        leading.HorizontalAlignment = HorizontalAlignment.Left;
        Grid.SetColumn(leading, 0);
        grid.Children.Add(leading);
        main.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(main, 1);
        grid.Children.Add(main);
        if (trailing is not null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center;
            trailing.Margin = new Thickness(12, 0, 2, 0);
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        return grid;
    }
}
