using System.Windows.Controls;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.ViewModels;

namespace LauncherLess.Desktop;

public partial class DownloadsView : UserControl
{
    public DownloadsView() => InitializeComponent();

    private void GogMenu_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { ContextMenu: { } menu })
        {
            menu.PlacementTarget = (System.Windows.UIElement)sender;
            menu.IsOpen = true;
        }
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
