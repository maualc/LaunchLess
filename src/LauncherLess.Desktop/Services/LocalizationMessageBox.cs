using System.Windows;

namespace LauncherLess.Desktop.Services;

public static class LocalizationMessageBox
{
    public static MessageBoxResult Show(Window owner, string message) =>
        MessageBox.Show(owner, LocalizationService.Translate(message));

    public static MessageBoxResult Show(Window owner, string message, string caption) =>
        MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption));

    public static MessageBoxResult Show(Window owner, string message, string caption, MessageBoxButton buttons) =>
        MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons);

    public static MessageBoxResult Show(Window owner, string message, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
        MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons, image);

    public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
        MessageBox.Show(LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons, image);
}
