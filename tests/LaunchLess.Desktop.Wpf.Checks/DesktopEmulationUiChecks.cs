using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.ViewModels;
using LaunchLess.Desktop.Views;

internal static partial class Program
{
    private static async Task CheckDesktopEmulationAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.Store.SetPreferencesAsync(new Dictionary<string, string>
        {
            [LocalizationService.PreferenceKey] = "es-ES",
            ["sync.enabled"] = "false",
            ["offers.autoRefresh"] = "false",
            ["startup.closeToTray"] = "false"
        });
        var executable = Path.Combine(library.Root, "emulator.exe");
        var manualRom = Path.Combine(library.Root, "manual.sfc");
        var cover = Path.Combine(library.Root, "cover.png");
        var folders = Directory.CreateDirectory(Path.Combine(library.Root, "Game Boy")).FullName;
        await File.WriteAllBytesAsync(executable, []);
        await File.WriteAllBytesAsync(manualRom, [42]);
        await File.WriteAllBytesAsync(cover, CreateSolidPngBytes(150, 200, System.Windows.Media.Colors.RoyalBlue));
        var profile = await library.Store.SaveEmulatorProfileAsync(
            new EmulatorProfile(0, "Test emulator", "custom", executable, "\"{rom}\"", library.Root, "", "gb", false, true, DateTimeOffset.UtcNow));
        await library.Store.SaveRomScanFolderAsync(new RomScanFolder(0, folders, "gb", 4, profile.Id, true, "", true, null));
        var manualGameId = await library.Store.SaveGameAsync(new GameDraft("Manual adventure", "SNES", executable, "", library.Root, cover, "", "",
            IsEmulated: true, RomPath: manualRom));
        await library.Store.SaveGameAsync(new GameDraft("PC game", "Windows", executable, "", library.Root, null, "", ""));

        var window = new MainWindow(library.DatabasePath)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        window.Show();
        try
        {
            await window.Initialization.WaitAsync(TimeSpan.FromSeconds(20));
            var pages = (TabControl)window.FindName("MainPages");
            var entry = (Button)window.FindName("DesktopEmulationButton");
            var label = (TextBlock)window.FindName("DesktopEmulationLabel");
            Check(label.Text == "EMULADORES", "The Spanish emulation entry matches the uppercase sidebar labels");
            LocalizationService.SetLanguage("en-US");
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            Check(label.Text == "EMULATION", "The English emulation entry matches the uppercase sidebar labels");
            LocalizationService.SetLanguage("es-ES");
            entry.Command.Execute(entry.CommandParameter);
            Check(pages.SelectedIndex == MainViewModel.DesktopEmulationPageIndex, "Emuladores opens from the desktop sidebar");

            var view = (DesktopEmulationView)((TabItem)pages.SelectedItem).Content;
            Check(Equals(((Button)view.FindName("ConfigureEmulatorsButton")).Content, "Configurar emuladores"),
                "The desktop action identifies emulator configuration");
            var systems = (ListBox)view.FindName("SystemsList");
            var gameList = (ItemsControl)view.FindName("GamesList");
            var emulatorList = (ItemsControl)view.FindName("EmulatorsList");
            var folderList = (ItemsControl)view.FindName("FoldersList");
            await WaitForUiAsync(() => systems.Items.Count == 3 && gameList.Items.Count == 1, TimeSpan.FromSeconds(5));
            Check(emulatorList.Items.Count == 1 && folderList.Items.Count == 1, "The overview reads the configured emulator and ROM folder");
            Check(((TextBlock)view.FindName("GameCount")).Text == "1", "The emulation overview counts the legacy ROM and excludes the PC game");
            var connections = (DesktopConnectionsView)((TabItem)pages.Items[3]).Content;
            var sections = (TabControl)view.FindName("EmulationSections");
            await CheckEmulationManagerEmptyStateAsync();
            Check(view.FindName("EmulatorDownloadResults") is null && view.FindName("OnlineRomSearchForm") is null
                && typeof(DesktopEmulationView).Assembly.GetType("LaunchLess.Desktop.Services.Emulation.EmulatorDownloadCatalog") is null
                && typeof(DesktopEmulationView).Assembly.GetType("LaunchLess.Desktop.Services.Emulation.HomebrewRomCatalog") is null,
                "The desktop app excludes the online emulation catalogs and their entry points");
            sections.SelectedIndex = 3;
            window.UpdateLayout();
            Check(view.FindName("RetroAchievementsApiKeyInput") is PasswordBox { IsVisible: true } && connections.FindName("RetroAchievementsApiKeyInput") is null,
                "The RetroAchievements account panel lives in Emuladores");
            systems.SelectedIndex = 1;
            Check(gameList.Items.Count == 0, "The Game Boy filter shows an empty state before import");
            var localRom = Path.Combine(folders, "Local adventure.gb");
            await File.WriteAllBytesAsync(localRom, [11, 42]);
            sections.SelectedIndex = 2;
            var scan = (Button)view.FindName("ScanButton");
            scan.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await WaitForUiAsync(() => scan.IsEnabled && gameList.Items.Count == 1, TimeSpan.FromSeconds(10));
            Check(systems.SelectedIndex == 1 && ((TextBlock)view.FindName("GameCount")).Text == "2",
                "Scanning imports a local ROM and refreshes the selected console");
            var romMetadata = await library.Store.GetAllRomCopyMetadataAsync();
            Check(romMetadata.Any(rom => rom.RomPathNormalized == LibraryStore.NormalizeRomPath(localRom)),
                "The imported game references the user's original local ROM");

            systems.SelectedIndex = 2;
            sections.SelectedIndex = 0;
            await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.Loaded);
            var manualGame = VisualDescendants<Button>(gameList).Single(button => Equals(button.ToolTip, "Manual adventure"));
            Check(VisualDescendants<Image>(manualGame).Any(image => image.Source is not null), "The game tile renders its saved cover");
            manualGame.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var viewModel = (MainViewModel)window.DataContext;
            Check(viewModel.SelectedPageIndex == 0 && viewModel.SelectedGame?.Id == manualGameId && viewModel.SelectedGameCopy?.Store == "Emulador",
                "Opening the legacy ROM card selects its emulator copy in the game details");
        }
        finally { window.Close(); }
    }

    private static async Task CheckEmulationManagerEmptyStateAsync()
    {
        using var emptyLibrary = new TemporaryLibrary();
        await emptyLibrary.Store.InitializeAsync();
        var dialog = new EmulationManagerWindow(emptyLibrary.Store, new EmulatorDetectorService(),
            new RomScannerService(emptyLibrary.Store, new RomHashCalculator()), showEmulators: true)
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        dialog.Show();
        try
        {
            dialog.UpdateLayout();
            Check(VisualDescendants<TextBlock>(dialog).Any(text => text.IsVisible
                    && text.Text == LocalizationService.TranslateKey("DesktopEmulationNoEmulators"))
                && VisualDescendants<ListBox>(dialog).All(list => !list.IsVisible),
                "The empty emulator manager displays guidance without a blank list");
            var searchLocations = VisualDescendants<Expander>(dialog).Single();
            searchLocations.IsExpanded = true;
            dialog.UpdateLayout();
            Check(VisualDescendants<TextBlock>(searchLocations).Any(text => text.IsVisible
                && text.Text.Split(Environment.NewLine).SequenceEqual(EmulatorDetectorService.GetDefaultSearchRoots())),
                "The locations panel lists the same directories that the emulator detector uses");
            VisualDescendants<TabControl>(dialog).Single().SelectedIndex = 0;
            dialog.UpdateLayout();
            Check(VisualDescendants<TextBlock>(dialog).Any(text => text.IsVisible
                    && text.Text == LocalizationService.TranslateKey("DesktopEmulationRomScanLocations")),
                "The ROM manager explains that scanning uses folders added by the user");
        }
        finally { dialog.Close(); }
    }
}
