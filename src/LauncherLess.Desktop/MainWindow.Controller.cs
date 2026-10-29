using System.Windows;
using System.Windows.Input;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private ControllerWindow? _controllerWindow;
    public void ActivatePresentation()
    {
        if (_controllerWindow is not null) { _controllerWindow.Activate(); return; }
        Show(); if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; Activate();
    }
    private void SavedFilters_Click(object sender, RoutedEventArgs e) => new SavedFiltersWindow(_store, _viewModel) { Owner = this }.ShowDialog();
    private void ControllerMode_Click(object sender, RoutedEventArgs e) => OpenControllerMode();
    private void OpenControllerMode()
    {
        if (_controllerWindow is not null) { _controllerWindow.Activate(); return; }
        _controllerWindow = new ControllerWindow(_store, _viewModel, _offersCache, page =>
        {
            _controllerWindow?.Close(); _viewModel.NavigateCommand.Execute(page);
        }, OpenTrustedOfferFromController);
        _controllerWindow.Closed += (_, _) => { _controllerWindow = null; if (!_allowExit) { Show(); Activate(); } };
        _controllerWindow.Show(); Hide();
    }
}
