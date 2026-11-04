using System.Windows;

namespace LauncherLess.Desktop.Services;

public static class LocalizationMessageBox
{
    // The global MessageBox alias points here; qualify WPF calls to avoid recursion.
    public static MessageBoxResult Show(Window owner, string message) =>
        System.Windows.MessageBox.Show(owner, LocalizationService.Translate(message));

    public static MessageBoxResult Show(Window owner, string message, string caption) =>
        System.Windows.MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption));

    public static MessageBoxResult Show(Window owner, string message, string caption, MessageBoxButton buttons) =>
        System.Windows.MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons);

    public static MessageBoxResult Show(Window owner, string message, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
        System.Windows.MessageBox.Show(owner, LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons, image);

    public static MessageBoxResult Show(string message, string caption, MessageBoxButton buttons, MessageBoxImage image) =>
        System.Windows.MessageBox.Show(LocalizationService.Translate(message), LocalizationService.Translate(caption), buttons, image);
}
