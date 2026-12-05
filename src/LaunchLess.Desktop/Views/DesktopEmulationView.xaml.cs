using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Navigation;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;

namespace LaunchLess.Desktop.Views;

public partial class DesktopEmulationView : UserControl
{
    private const int GameBatchSize = 30;
    private IReadOnlyList<GameTile> _games = [];
    private int _visibleGameLimit = GameBatchSize;

    private MainWindow? HostWindow => Window.GetWindow(this) as MainWindow;

    public DesktopEmulationView()
    {
        InitializeComponent();
    }

    internal void UpdateOverview(
        IReadOnlyList<Game> games,
        IReadOnlyList<EmulatorProfile> profiles,
        IReadOnlyList<RomScanFolder> folders,
        IReadOnlyList<RomCopyMetadata> romMetadata,
        IReadOnlyCollection<long>? dirtyFolderIds = null)
    {
        var metadataByCopy = romMetadata.ToDictionary(rom => rom.GameCopyId);
        _games = games.Where(game => !game.IsHidden)
            .SelectMany(game => game.Copies.Where(copy => copy.Store == "Emulador" && !copy.IsRetired)
                .Select(copy =>
                {
                    var rom = metadataByCopy.GetValueOrDefault(copy.Id);
                    return new GameTile(game, copy, ResolveSystem(rom?.SystemKey, rom?.RaConsoleId, game.Platform));
                }))
            .GroupBy(tile => (tile.Game.Id, tile.System.Key))
            .Select(group => group.Count() == 1 ? group.First() : group.FirstOrDefault(tile => tile.Copy.IsInstalled) ?? group.First())
            .OrderBy(tile => tile.Game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        var dirtySet = dirtyFolderIds is { Count: > 0 } ? dirtyFolderIds.ToHashSet() : new HashSet<long>();
        var profileNames = profiles.ToDictionary(profile => profile.Id, profile => profile.Name);
        var folderTiles = folders.Select(folder =>
        {
            var status = !folder.IsEnabled ? LocalizationService.TranslateKey("DesktopEmulationRomFolderDisabled")
                : !Directory.Exists(folder.FolderPath) ? LocalizationService.TranslateKey("DesktopEmulationRomFolderMissing")
                : folder.EmulatorProfileId is { } id && profileNames.TryGetValue(id, out var name)
                    ? name : LocalizationService.TranslateKey("DesktopEmulationAutomaticProfile");
            var isDirty = dirtySet.Contains(folder.Id);
            return new FolderTile(folder, ResolveSystem(folder.SystemKey, folder.RaConsoleId), status, isDirty);
        }).ToArray();
        FoldersList.ItemsSource = folderTiles;
        _pluginRomFolders = folders;
        EmulatorsList.ItemsSource = profiles.Select(profile =>
        {
            var system = ResolveSystem(profile.SystemKey, fallback: LocalizationService.TranslateKey("DesktopEmulationMultiSystem"));
            var statusKey = !profile.IsEnabled ? "DesktopEmulationProfileDisabled"
                : File.Exists(profile.ExecutablePath) ? "DesktopEmulationProfileReady" : "DesktopEmulationExecutableMissing";
            return new ProfileTile(profile, system, LocalizationService.TranslateKey(statusKey));
        }).ToArray();

        GameCount.Text = FormatCount(_games.Count);
        EmulatorCount.Text = FormatCount(profiles.Count);
        FolderCount.Text = FormatCount(folders.Count);
        NoEmulators.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoFolders.Visibility = folders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var gameCounts = _games.GroupBy(tile => tile.System.Key).ToDictionary(group => group.Key, group => group.Count());
        var systems = _games.Select(tile => tile.System).Concat(folderTiles.Select(tile => tile.System))
            .DistinctBy(system => system.Key)
            .OrderBy(system => system.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(system => new SystemChoice(system.Key, system.Name, system.Icon, gameCounts.GetValueOrDefault(system.Key)))
            .ToList();
        if (systems.Count > 0)
            systems.Insert(0, new SystemChoice(null, LocalizationService.TranslateKey("DesktopEmulationAllSystems"),
                (Geometry)Resources["CartridgeIcon"], _games.Count));

        var selectedKey = (SystemsList.SelectedItem as SystemChoice)?.Key;
        var limit = _visibleGameLimit;
        SystemsList.ItemsSource = systems;
        SystemsList.SelectedItem = systems.FirstOrDefault(system => system.Key == selectedKey) ?? systems.FirstOrDefault();
        _visibleGameLimit = limit;
        RenderGames();
    }

    internal void SetStatus(string? message)
    {
        OverviewStatus.Text = message;
        OverviewStatus.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void SetScanning(bool scanning)
    {
        ScanButton.IsEnabled = !scanning;
        GuidedSetupButton.IsEnabled = !scanning;
        AddRomFileButton.IsEnabled = !scanning;
        QuickAddEmulatorButton.IsEnabled = !scanning;
        EmptyAddRomButton.IsEnabled = !scanning;
        EmptyManageFoldersButton.IsEnabled = !scanning;
        ConfigureEmulatorsButton.IsEnabled = !scanning;
        EmulatorsList.IsEnabled = !scanning;
        FoldersContent.IsEnabled = !scanning;
    }

    private SystemDisplay ResolveSystem(string? key, int? consoleId = null, string? fallback = null)
    {
        var name = !string.IsNullOrWhiteSpace(fallback) ? fallback.Trim()
            : !string.IsNullOrWhiteSpace(key) ? key.Trim()
            : LocalizationService.TranslateKey("DesktopEmulationUnknownSystem");
        var system = EmulationSystemCatalog.FindByKey(key)
            ?? (consoleId is { } id ? EmulationSystemCatalog.FindByRaConsoleId(id) : null)
            ?? EmulationSystemCatalog.FindByKey(name)
            ?? EmulationSystemCatalog.All.FirstOrDefault(definition =>
                string.Equals(definition.DisplayName, name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(definition.ShortName, name, StringComparison.OrdinalIgnoreCase));
        var icon = system?.Family switch
        {
            EmulationSystemFamily.Handheld => "HandheldIcon",
            EmulationSystemFamily.OpticalConsole => "DiscIcon",
            EmulationSystemFamily.Arcade => "ArcadeIcon",
            EmulationSystemFamily.HomeComputer => "ComputerIcon",
            EmulationSystemFamily.FantasyConsole => "FantasyIcon",
            _ => system?.SupportsOpticalDiscs == true ? "DiscIcon" : "CartridgeIcon"
        };
        return new SystemDisplay(system?.Key ?? name.ToLowerInvariant(), system?.DisplayName ?? name, (Geometry)Resources[icon]);
    }

    private void SystemsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SystemsList.SelectedItem is not SystemChoice || GamesList is null) return;
        _visibleGameLimit = GameBatchSize;
        RenderGames();
    }

    private void RenderGames()
    {
        var key = (SystemsList.SelectedItem as SystemChoice)?.Key;
        var games = key is null ? _games : _games.Where(tile => tile.System.Key == key).ToArray();
        GamesList.ItemsSource = games.Take(_visibleGameLimit).ToArray();
        NoGames.Visibility = games.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoGamesMessage.Text = LocalizationService.TranslateKey(key is null
            ? "DesktopEmulationNoGames" : "DesktopEmulationNoSystemGames");
        MoreGamesButton.Visibility = games.Count > _visibleGameLimit ? Visibility.Visible : Visibility.Collapsed;
    }

    private void MoreGames_Click(object sender, RoutedEventArgs e)
    {
        _visibleGameLimit += GameBatchSize;
        RenderGames();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) await window.ScanDesktopRomFoldersAsync();
    }

    private async void GuidedSetup_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) await window.OpenDesktopEmulationWizardAsync();
    }

    private void AddRomFile_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) _ = window.AddSingleDesktopRomAsync();
    }

    private void QuickAddEmulator_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) _ = window.QuickAddDesktopEmulatorAsync();
    }

    private void OpenEmulationTools_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) _ = window.OpenDesktopEmulationToolsAsync();
    }

    private async void ConfigureEmulators_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) await window.OpenDesktopEmulationManagerAsync(showEmulators: true);
    }

    private async void ManageFolders_Click(object sender, RoutedEventArgs e)
    {
        if (HostWindow is { } window) await window.OpenDesktopEmulationManagerAsync();
    }

    private async void OpenProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProfileTile tile } && HostWindow is { } window)
            await window.OpenDesktopEmulationManagerAsync(showEmulators: true, profileId: tile.Profile.Id);
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FolderTile tile } && HostWindow is { } window)
            await window.OpenDesktopEmulationManagerAsync(folderId: tile.Folder.Id);
    }

    private void OpenGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GameTile tile })
            HostWindow?.OpenDesktopRom(tile.Game.Id, tile.Copy.Id);
    }

    private void ConnectRetroAchievements_Click(object sender, RoutedEventArgs e) =>
        HostWindow?.ConnectRetroAchievements_Click(sender, e);

    private void OpenRetroAchievementsKeyPage_Click(object sender, RequestNavigateEventArgs e) =>
        HostWindow?.OpenRetroAchievementsKeyPage_Click(sender, e);

    private static string FormatCount(int count) => count.ToString("N0", CultureInfo.CurrentCulture);

    private sealed record SystemDisplay(string Key, string Name, Geometry Icon);

    private sealed record SystemChoice(string? Key, string Name, Geometry Icon, int GameCount)
    {
        public string GameCountLabel => LocalizationService.FormatKey(
            GameCount == 1 ? "DesktopEmulationOneGame" : "DesktopEmulationGameCount", GameCount);
    }

    private sealed record GameTile(Game Game, GameCopy Copy, SystemDisplay System)
    {
        public string? Artwork => Game.CoverPath ?? GameArtworkResolver.StoreCover(Copy) ?? Game.ArtworkSource;
    }

    private sealed record ProfileTile(EmulatorProfile Profile, SystemDisplay System, string Status);
    private sealed record FolderTile(RomScanFolder Folder, SystemDisplay System, string Status, bool IsDirty = false)
    {
        public string DirtyBadgeText => IsDirty ? LocalizationService.TranslateKey("EmulationFolderChangesDetected") : "";
        public Visibility DirtyBadgeVisibility => IsDirty ? Visibility.Visible : Visibility.Collapsed;
    }
}
