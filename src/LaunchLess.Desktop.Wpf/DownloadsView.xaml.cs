using System.Windows.Controls;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.ViewModels;

namespace LaunchLess.Desktop;

public partial class DownloadsView : UserControl
{
    public DownloadsView() => InitializeComponent();

    private async void SelectDownloads_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Window.GetWindow(this) is MainWindow window)
                await window.OpenDownloadSelectionAsync();
        }
        catch (Exception diagnosticError) { LaunchLess.Desktop.Services.AppDiagnosticsLog.Warning("DownloadsView", "DownloadsView suppressed exception", diagnosticError); }
    }

    private void ActiveMenu_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { ContextMenu: { } menu })
        {
            menu.PlacementTarget = (System.Windows.UIElement)sender;
            menu.IsOpen = true;
        }
    }

    private void PriorityPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: DownloadJob job, SelectedValue: DownloadPriority priority }
            || job.Priority == priority || DataContext is not MainViewModel viewModel) return;
        viewModel.SetDownloadPriorityCommand.Execute(new DownloadPriorityRequest(job.Id, priority));
    }
}
