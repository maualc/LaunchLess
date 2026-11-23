using LauncherLess.Desktop.ViewModels;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace LauncherLess.Desktop;

public partial class DesktopAchievementsWindow : Window
{
    public System.Windows.Controls.Primitives.ToggleButton GlobalStatsToggle => GlobalStatsSwitch;

    internal DesktopAchievementsWindow(Window owner, MainViewModel viewModel)
    {
        InitializeComponent();
        GlobalStatsSwitch.Tag = SystemParameters.ClientAreaAnimation ? "True" : "False";
        Owner = owner;
        DataContext = viewModel;
        var work = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(owner).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(owner);
        Width = Math.Min(1080, Math.Min(owner.ActualWidth - 30, work.Width / dpi.DpiScaleX - 32));
        Height = Math.Min(820, Math.Min(owner.ActualHeight - 30, work.Height / dpi.DpiScaleY - 32));
        Loaded += (_, _) => CloseButton.Focus();
    }
}
