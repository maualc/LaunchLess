using LauncherLess.Desktop.Services;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop;

public partial class UninstallConfirmationWindow : Window
{
    public UninstallConfirmationWindow(string gameTitle, string copyLabel, string installLocation, string actionDescription)
    {
        InitializeComponent();
        Title = LocalizationService.Translate("Uninstall Game");
        GameTitleText.Text = LocalizationService.Format("Uninstall {0}?", gameTitle);
        CopyLabelText.Text = copyLabel;
        LocationText.Text = installLocation;
        ActionDescriptionText.Text = LocalizationService.Translate(actionDescription);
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
