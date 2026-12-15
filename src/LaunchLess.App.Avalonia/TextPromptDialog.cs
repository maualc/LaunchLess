using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LaunchLess-themed modal text input dialog (e.g. friend nickname prompt).
/// Returns the entered string when confirmed, or null when cancelled.
/// </summary>
internal sealed class TextPromptDialog : Window
{
    private readonly TextBox _input;

    public TextPromptDialog(string title, string message, string initialValue = "", int maxLength = 40, string? confirmLabel = null, string? cancelLabel = null)
    {
        Title = title;
        Width = 460;
        MinWidth = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        AvaloniaAppearanceService.ApplyToWindow(this, AvaloniaAppearanceService.Current);

        _input = new TextBox
        {
            Text = initialValue,
            MaxLength = maxLength,
            Height = 36,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        _input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Close(_input.Text ?? "");
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(null);
            }
        };

        var cancelButton = new Button
        {
            Content = cancelLabel ?? LocalizationService.Translate("Cancelar"),
            IsCancel = true,
            MinWidth = 96
        };
        cancelButton.Click += (_, _) => Close(null);

        var confirmButton = new Button
        {
            Content = confirmLabel ?? LocalizationService.Translate("Guardar"),
            IsDefault = true,
            MinWidth = 104,
            Classes = { "accent" }
        };
        confirmButton.Click += (_, _) => Close(_input.Text ?? "");

        Content = new Border
        {
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.88 },
                    _input,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 10,
                        Margin = new Thickness(0, 4, 0, 0),
                        Children = { cancelButton, confirmButton }
                    }
                }
            }
        };

        Opened += (_, _) =>
        {
            _input.Focus();
            _input.SelectAll();
        };
    }

    public static Task<string?> ShowAsync(Window owner, string title, string message, string initialValue = "", int maxLength = 40)
    {
        var dialog = new TextPromptDialog(title, message, initialValue, maxLength);
        return dialog.ShowDialog<string?>(owner);
    }
}
