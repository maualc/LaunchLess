using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop;

public partial class DeleteCategoryConfirmationWindow : Window
{
    public DeleteCategoryConfirmationWindow(string categoryName)
    {
        InitializeComponent();
        Title = LocalizationService.Translate("Delete category");
        ConfirmationMessage.Text = LocalizationService.Format(
            "Delete category “{0}”? Games will remain in your library.", categoryName);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e) => CancelButton.Focus();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        DialogResult = false;
        e.Handled = true;
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement { TemplatedParent: Button }) DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Confirm_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
