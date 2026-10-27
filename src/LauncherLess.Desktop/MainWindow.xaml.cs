using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows.Navigation;
using System.Windows;
using System.Windows.Media;

namespace LauncherLess.Desktop;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly SteamWebApiClient _steamApi;

    public MainWindow()
    {
        InitializeComponent();

        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LauncherLess");
        var databasePath = Path.Combine(dataDirectory, "library.db");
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
        if (_viewModel.IsLoading)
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
        if (_viewModel.IsLoading)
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
                ["CanvasBrush"] = "#F1F3F1",
                ["SidebarBrush"] = "#E5EAE6",
                ["SurfaceBrush"] = "#FFFFFF",
                ["RaisedBrush"] = "#F4F6F4",
                ["LineBrush"] = "#CAD2CC",
                ["TextBrush"] = "#17201D",
                ["MutedBrush"] = "#5D6963",
                ["AccentBrush"] = "#466D20",
                ["AccentTextBrush"] = "#FFFFFF",
                ["ErrorBrush"] = "#9A2424",
                ["HoverBrush"] = "#E8EEE8",
                ["SelectedBrush"] = "#DCE9D8"
            }
            : new Dictionary<string, string>
            {
                ["CanvasBrush"] = "#0C0F12",
                ["SidebarBrush"] = "#101419",
                ["SurfaceBrush"] = "#151B21",
                ["RaisedBrush"] = "#1C242B",
                ["LineBrush"] = "#28323A",
                ["TextBrush"] = "#F1F4F2",
                ["MutedBrush"] = "#96A29D",
                ["AccentBrush"] = "#B5E36A",
                ["AccentTextBrush"] = "#17200D",
                ["ErrorBrush"] = "#F28B82",
                ["HoverBrush"] = "#273139",
                ["SelectedBrush"] = "#26302F"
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
