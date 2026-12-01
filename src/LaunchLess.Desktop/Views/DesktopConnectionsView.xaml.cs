using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;

namespace LaunchLess.Desktop.Views;

public partial class DesktopConnectionsView : UserControl
{
    internal MainWindow? OwnerWindow { get; set; }

    private MainWindow? HostWindow => OwnerWindow ?? Window.GetWindow(this) as MainWindow;

    public DesktopConnectionsView()
    {
        InitializeComponent();
    }

    private void CancelAchievementQueue_Click(object sender, RoutedEventArgs e) => HostWindow?.CancelAchievementQueue_Click(sender, e);
    private void ConnectionsScroll_ScrollChanged(object sender, ScrollChangedEventArgs e) => HostWindow?.ConnectionsScroll_ScrollChanged(sender, e);
    private void ConnectionsScroll_SizeChanged(object sender, SizeChangedEventArgs e) => HostWindow?.ConnectionsScroll_SizeChanged(sender, e);
    private void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e) => HostWindow?.ConnectRetroAchievements_Click(sender, e);
    private void OpenEmulationManager_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenEmulationManager_Click(sender, e);
    private void ScanRomFolders_Click(object sender, RoutedEventArgs e) => HostWindow?.ScanRomFolders_Click(sender, e);
    private void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e) => HostWindow?.OpenRetroAchievementsKeyPage_Click(sender, e);
}
