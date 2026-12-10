using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Navigation;

namespace LaunchLess.Desktop.Views;

public partial class DesktopProfileView : UserControl
{
    internal MainWindow? OwnerWindow { get; set; }

    private MainWindow? HostWindow => OwnerWindow ?? Window.GetWindow(this) as MainWindow;

    public DesktopProfileView()
    {
        InitializeComponent();
    }

    private void EditActiveProfile_Click(object sender, RoutedEventArgs e) => HostWindow?.EditActiveProfile_Click(sender, e);
    private void OpenLocalProfiles_Click(object sender, RoutedEventArgs e) => HostWindow?.OpenLocalProfiles_Click(sender, e);
    private void ProfileActivityGame_Click(object sender, RoutedEventArgs e) => HostWindow?.ProfileActivityGame_Click(sender, e);
    private void SurpriseInstalled_Click(object sender, RoutedEventArgs e) => HostWindow?.SurpriseInstalled_Click(sender, e);
    private void SurpriseLibrary_Click(object sender, RoutedEventArgs e) => HostWindow?.SurpriseLibrary_Click(sender, e);
    private void SurpriseNoLocalSession_Click(object sender, RoutedEventArgs e) => HostWindow?.SurpriseNoLocalSession_Click(sender, e);
}
