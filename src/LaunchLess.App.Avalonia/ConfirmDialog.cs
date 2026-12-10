using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// LaunchLess-themed modal confirmation dialog (replaces native message boxes per AGENTS.md).
/// </summary>
public sealed class ConfirmDialog : Window
{
    private readonly Button _confirmButton;
    private readonly Button _cancelButton;
    private int _focusIndex;

    public ConfirmDialog(string title, string message, string confirmLabel = "Confirm", string cancelLabel = "Cancel", bool isDestructive = false)
    {
        Title = title;
        Width = 460;
        MinWidth = 380;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        CanResize = false;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _cancelButton = new Button { Content = cancelLabel, IsCancel = true, MinWidth = 96 };
        _cancelButton.Click += (_, _) => Close(false);

        _confirmButton = new Button { Content = confirmLabel, IsDefault = !isDestructive, MinWidth = 104 };
        if (!isDestructive) _confirmButton.Classes.Add("accent");
        else _confirmButton[!ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        _confirmButton.Click += (_, _) => Close(true);

        Content = new Border
        {
            Padding = new Thickness(24),
            Child = new StackPanel
            {
                Spacing = 16,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Opacity = 0.88 },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 10,
                        Children = { _cancelButton, _confirmButton }
                    }
                }
            }
        };
    }

    public static async Task<bool> ShowAsync(Window owner, string title, string message, string confirmLabel = "Confirm", string cancelLabel = "Cancel", bool isDestructive = false)
    {
        var dialog = new ConfirmDialog(title, message, confirmLabel, cancelLabel, isDestructive);
        return await dialog.ShowDialog<bool>(owner);
    }

    internal void HandleGamepad(GamepadNavigationAction action)
    {
        switch (action)
        {
            case GamepadNavigationAction.Left:
            case GamepadNavigationAction.Right:
                _focusIndex = _focusIndex == 0 ? 1 : 0;
                (_focusIndex == 0 ? _cancelButton : _confirmButton).Focus();
                break;
            case GamepadNavigationAction.Play:
                Close(_focusIndex == 1);
                break;
            case GamepadNavigationAction.Back:
                Close(false);
                break;
        }
    }
}
