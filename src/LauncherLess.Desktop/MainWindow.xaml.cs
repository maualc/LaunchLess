using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Input;

namespace LauncherLess.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly SteamWebApiClient _steamApi;

    public MainWindow() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess", "library.db"))
    {
    }

    public MainWindow(string databasePath)
    {
        InitializeComponent();
        var store = new LibraryStore(databasePath);
        _steamApi = new SteamWebApiClient();
        var steam = new SteamIntegrationService(store, _steamApi);
        var steamCredentials = new SteamCredentialStore(store);
        _viewModel = new MainViewModel(store, new GameLaunchService(store), steam, steamCredentials, databasePath);
        _viewModel.AddGameRequested += AddGameRequested;
        _viewModel.EditGameRequested += EditGameRequested;
        _viewModel.ThemeChanged += ApplyTheme;
        DataContext = _viewModel;
        Loaded += Window_Loaded;
        Closed += (_, _) =>
        {
            _viewModel.Dispose();
            _steamApi.Dispose();
        };
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadAsync();
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void SearchLibrary_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        _viewModel.SelectedPageIndex = 0;
        _viewModel.IsLibraryHome = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
        {
            LibrarySearchInput.Focus();
            LibrarySearchInput.SelectAll();
        }));
    }

    private void RecentGamesScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not System.Windows.Controls.ScrollViewer recent) return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && recent.ScrollableWidth > 0)
            recent.ScrollToHorizontalOffset(recent.HorizontalOffset - e.Delta);
        else
            LibraryHomeScroll.ScrollToVerticalOffset(LibraryHomeScroll.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    private async void AddGameRequested(object? sender, EventArgs e)
    {
        var dialog = new AddGameWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Draft is null)
        {
            return;
        }

        await SaveFromDialogAsync(dialog);
    }

    private async void EditGameRequested(object? sender, EventArgs e)
    {
        if (_viewModel.SelectedGame is null)
        {
            return;
        }

        var dialog = new AddGameWindow(_viewModel.SelectedGame) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Draft is null)
        {
            return;
        }

        await SaveFromDialogAsync(dialog);
    }

    private async Task SaveFromDialogAsync(AddGameWindow dialog)
    {
        try
        {
            await _viewModel.SaveGameAsync(dialog.Draft!, dialog.GameId);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "No se pudo guardar el juego", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ComingSoon_Click(object sender, RoutedEventArgs e)
    {
        var section = (sender as FrameworkElement)?.Tag?.ToString();
        var release = section == "Emuladores" ? "0.5.0-beta.1" : "0.3.0-alpha.1";
        _viewModel.SetStatusMessage($"{section} se incorporará progresivamente. Primera versión prevista: {release}.");
    }

    private async void SyncSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy)
        {
            return;
        }

        SyncSteamButton.IsEnabled = false;
        try
        {
            await _viewModel.SyncSteamLibraryAsync(SteamApiKeyInput.Password, _viewModel.SteamProfileId.Trim());
            SteamApiKeyInput.Clear();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "No se pudo conectar con Steam", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            SyncSteamButton.IsEnabled = true;
        }
    }

    private async void DisconnectSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading)
        {
            return;
        }

        await _viewModel.DisconnectSteamAsync();
    }

    private async void ScanInstalledStores_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy)
        {
            return;
        }

        ScanInstalledStoresButton.IsEnabled = false;
        try
        {
            await _viewModel.ScanInstalledStoreGamesAsync();
        }
        finally
        {
            ScanInstalledStoresButton.IsEnabled = true;
        }
    }

    private void OpenSteamKeyPage_Click(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private async void ConnectEpic_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsEpicBusy || _viewModel.IsLoading) return;
        var dialog = new EpicAuthenticationWindow(_viewModel.EpicApi) { Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        if (dialog.ShowDialog() != true || dialog.AuthenticationResult is not { } result) return;
        try { await _viewModel.ConnectEpicAsync(result); }
        catch { _viewModel.SetStatusMessage("No se pudo guardar la conexión Epic. Vuelve a conectar la cuenta."); }
    }
    private async void ConnectAccountStore_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading || _viewModel.IsEpicBusy || sender is not System.Windows.Controls.Button { Tag: string provider }) return;
        var dialog = new StoreAccountWindow(provider) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is { } snapshot) await _viewModel.ImportAccountLibraryAsync(snapshot);
    }

    private async void SyncEpic_Click(object sender, RoutedEventArgs e) => await _viewModel.SyncEpicAsync();
    private void CancelEpic_Click(object sender, RoutedEventArgs e) => _viewModel.CancelEpicSync();
    private void CancelAchievementQueue_Click(object sender, RoutedEventArgs e) => _viewModel.CancelAchievementQueue();
    private async void DisconnectEpic_Click(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.DisconnectEpicAsync(); }
        catch { _viewModel.SetStatusMessage("No se pudo desconectar Epic. Vuelve a intentarlo."); }
    }

    private static void ApplyTheme(string theme)
    {
        var useLight = theme switch
        {
            "Claro" => true,
            "Sistema" => IsWindowsLightTheme(),
            _ => false
        };

        var palette = useLight
            ? new Dictionary<string, string>
            {
                ["CanvasBrush"] = "#EDF1F6",
                ["SidebarBrush"] = "#E1E7EF",
                ["SurfaceBrush"] = "#FFFFFF",
                ["RaisedBrush"] = "#F6F8FB",
                ["LineBrush"] = "#BAC6D4",
                ["TextBrush"] = "#182B40",
                ["MutedBrush"] = "#50627A",
                ["AccentBrush"] = "#0B5F98",
                ["AccentTextBrush"] = "#FFFFFF",
                ["PlayBrush"] = "#426F16",
                ["PlayTextBrush"] = "#FFFFFF",
                ["ErrorBrush"] = "#9A2424",
                ["HoverBrush"] = "#D6E2EE",
                ["SelectedBrush"] = "#C7DFF0"
            }
            : new Dictionary<string, string>
            {
                ["CanvasBrush"] = "#1B2838",
                ["SidebarBrush"] = "#171D25",
                ["SurfaceBrush"] = "#202B3B",
                ["RaisedBrush"] = "#2A3749",
                ["LineBrush"] = "#3C4B5F",
                ["TextBrush"] = "#E7ECF2",
                ["MutedBrush"] = "#ADBACA",
                ["AccentBrush"] = "#66C0F4",
                ["AccentTextBrush"] = "#10283C",
                ["PlayBrush"] = "#4C8018",
                ["PlayTextBrush"] = "#FFFFFF",
                ["ErrorBrush"] = "#F28B82",
                ["HoverBrush"] = "#35465C",
                ["SelectedBrush"] = "#324D69"
            };

        foreach (var (key, color) in palette)
        {
            Application.Current.Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        }
    }

    private static bool IsWindowsLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value == 1;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
