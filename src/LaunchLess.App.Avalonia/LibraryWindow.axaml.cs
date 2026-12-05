using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed partial class LibraryWindow : Window
{
    private readonly LinuxGameLauncher _launcher = new();
    private readonly LinuxActivationRequest _startupRequest;
    private readonly CancellationTokenSource _closing = new();
    private readonly ListBox _gamesView;
    private readonly Button _play;
    private readonly TextBlock _status;
    private readonly DispatcherTimer _gamepadTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private SdlGamepadNavigation? _gamepad;
    private LinuxLibrarySession? _session;
    private LinuxGameCompatibility? _compatibility;
    private LibraryEntry[] _entries = [];
    private bool _busy;
    private bool _closed;
    private bool _gamepadBaseline = true;

    public LibraryWindow() : this(new LinuxActivationRequest()) { }

    public LibraryWindow(LinuxActivationRequest startupRequest)
    {
        _startupRequest = startupRequest;
        AvaloniaXamlLoader.Load(this);
        _gamesView = Control<ListBox>("GamesList");
        _play = Control<Button>("PlayButton");
        _status = Control<TextBlock>("StatusText");
        _gamepadTimer.Tick += PollGamepad;
        Activated += (_, _) => _gamepadBaseline = true;
        SetConsoleMode(startupRequest.ConsoleMode == true);
        UpdateSelection();
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _gamepad = SdlGamepadNavigation.TryOpen();
        if (_gamepad is not null) _gamepadTimer.Start();
        await RunLibraryOperationAsync(async () =>
        {
            var session = await LinuxLibrarySession.OpenOrActivateAsync(XdgPlatformPaths.Resolve(), _startupRequest,
                request => Dispatcher.UIThread.Post(() => ApplyActivation(request)), _closing.Token);
            if (session is null)
            {
                Close();
                return;
            }
            if (_closed)
            {
                session.Dispose();
                return;
            }

            _session = session;
            _compatibility = new LinuxGameCompatibility(session.DataRoot, session.Steam, _launcher);
            if (_startupRequest.Game is { } game && string.IsNullOrEmpty(Control<TextBox>("SearchBox").Text))
                Control<TextBox>("SearchBox").Text = game;
            await RefreshLibraryAsync();
        });
    }

    private void ApplyActivation(LinuxActivationRequest request)
    {
        if (_closed) return;
        if (request.ConsoleMode is { } mode) SetConsoleMode(mode);
        else if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (request.Game is { } game) Control<TextBox>("SearchBox").Text = game;
        Activate();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _gamepadTimer.Stop();
        _gamepad?.Dispose();
        _closing.Cancel();
        _session?.Dispose();
        _closing.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.F11 || (e.Key == Key.Escape && Classes.Contains("console")))
        {
            SetConsoleMode(!Classes.Contains("console"));
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && _gamesView.IsKeyboardFocusWithin)
        {
            PlayGame();
            e.Handled = true;
        }
    }

    private async Task RefreshLibraryAsync()
    {
        if (_session is not { } session) return;
        var cancellation = _closing.Token;
        var discovery = Task.Run(() => DiscoverSteamGames(session.Steam), cancellation);
        var library = session.Store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, cancellation);
        await Task.WhenAll(library, discovery);
        cancellation.ThrowIfCancellationRequested();

        var steam = await discovery;
        var entries = new List<LibraryEntry>();
        foreach (var game in await library)
        {
            var local = game.SourceCopies.FirstOrDefault(IsPlayableLocalCopy);
            var installedOnSteam = game.SourceCopies.FirstOrDefault(copy =>
                copy is { IsRetired: false, Store: "Steam" } && steam.ContainsKey(copy.ExternalId));
            if (installedOnSteam is not null && steam.Remove(installedOnSteam.ExternalId, out var discovered))
            {
                entries.Add(discovered with { Key = "library-" + game.Id, Title = game.Title, LocalCopy = local });
            }
            else
            {
                var store = local?.Store ?? game.SourceCopies.FirstOrDefault()?.Store;
                entries.Add(new("library-" + game.Id, game.Title, store is null ? game.Platform : GameCopy.StoreLabel(store),
                    local, null, null));
            }
        }

        entries.AddRange(steam.Values);
        _entries = entries.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        FilterGames();
        _status.Text = _entries.Length == 0 ? "Add a local game or install a game in Steam to get started."
            : $"{_entries.Length.ToString("N0", CultureInfo.CurrentCulture)} games";
    }

    private static Dictionary<string, LibraryEntry> DiscoverSteamGames(LinuxSteamInstallation scanner)
    {
        var result = new Dictionary<string, LibraryEntry>(StringComparer.Ordinal);
        foreach (var client in scanner.FindClients())
        {
            foreach (var game in scanner.ReadInstalledGames(client))
                result.TryAdd(game.AppId, new("steam-" + game.AppId, game.Title, "Steam", null, game.AppId, client.Distribution));
        }
        return result;
    }

    private static bool IsPlayableLocalCopy(GameCopy copy) =>
        !copy.IsRetired && copy.Store == "Equipo" && Path.IsPathFullyQualified(copy.LaunchTarget) && File.Exists(copy.LaunchTarget);

    private void FilterGames()
    {
        var search = Control<TextBox>("SearchBox").Text?.Trim();
        var previous = (_gamesView.SelectedItem as LibraryEntry)?.Key;
        var matches = string.IsNullOrEmpty(search) ? _entries
            : _entries.Where(item => item.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        _gamesView.ItemsSource = matches;
        _gamesView.SelectedItem = matches.FirstOrDefault(entry => entry.Key == previous) ?? matches.FirstOrDefault();
        UpdateSelection();
    }

    private void SetConsoleMode(bool enabled)
    {
        Classes.Set("console", enabled);
        WindowState = enabled ? WindowState.FullScreen : WindowState.Normal;
        Control<Button>("ModeButton").Content = enabled ? "Desktop" : "Console";
        if (enabled) _gamesView.Focus();
    }

    private void PollGamepad(object? sender, EventArgs e)
    {
        if (!IsActive) return;
        var action = _gamepad?.Poll(_gamepadBaseline);
        _gamepadBaseline = false;
        if (action == GamepadNavigationAction.ToggleConsole)
        {
            SetConsoleMode(!Classes.Contains("console"));
        }
        else if (Classes.Contains("console"))
        {
            switch (action)
            {
                case GamepadNavigationAction.Back:
                    SetConsoleMode(false);
                    break;
                case GamepadNavigationAction.Play:
                    PlayGame();
                    break;
                case GamepadNavigationAction.Up:
                    MoveSelection(-1);
                    break;
                case GamepadNavigationAction.Down:
                    MoveSelection(1);
                    break;
            }
        }
    }

    private void MoveSelection(int change)
    {
        if (_gamesView.ItemCount == 0) return;
        var index = Math.Clamp(_gamesView.SelectedIndex + change, 0, _gamesView.ItemCount - 1);
        _gamesView.SelectedIndex = index;
        _gamesView.ScrollIntoView(index);
    }

    private void UpdateSelection()
    {
        var entry = _gamesView.SelectedItem as LibraryEntry;
        Control<TextBlock>("GameTitle").Text = entry?.Title ?? "No game selected";
        Control<TextBlock>("GameSource").Text = entry?.Source;
        Control<TextBlock>("GameDetails").Text = entry switch
        {
            { SteamDistribution: SteamDistribution.Flatpak } => "Launch with Steam (Flatpak).",
            { SteamDistribution: SteamDistribution.Snap } => "Launch with Steam (Snap).",
            { SteamAppId: not null } => "Launch with Steam.",
            { LocalCopy: not null } => "Launch on this computer using the selected compatibility settings.",
            not null => "No supported local installation is available for this game.",
            _ => null
        };
        _play.IsEnabled = !_busy && entry?.CanPlay == true;
        Control<Button>("CompatibilityButton").IsEnabled = !_busy && entry is { SteamAppId: null, LocalCopy.StableId.Length: > 0 };
    }

    private async void PlayGame()
    {
        if (_busy || _gamesView.SelectedItem is not LibraryEntry { CanPlay: true } entry) return;
        await RunLibraryOperationAsync(async () =>
        {
            var command = entry is { SteamDistribution: { } distribution, SteamAppId: { } id }
                ? _launcher.PrepareSteamLaunch(distribution, id)
                : await PrepareLocalLaunchAsync(entry.LocalCopy!, _closing.Token);
            _closing.Token.ThrowIfCancellationRequested();
            using var process = Process.Start(command) ?? throw new InvalidOperationException("The game did not start.");
            _status.Text = $"Started {entry.Title}.";
        });
    }

    private async Task<ProcessStartInfo> PrepareLocalLaunchAsync(GameCopy copy, CancellationToken cancellationToken)
    {
        var store = _session!.Store;
        var configuration = copy.StableId is { Length: > 0 } id
            ? await store.GetLinuxRuntimeAsync(id, cancellationToken) : null;
        var defaultProton = await store.GetPreferenceAsync(LinuxGameCompatibility.DefaultProtonPreference, cancellationToken);
        return _compatibility!.PrepareLaunch(copy, configuration ?? new(), defaultProton);
    }

    private async void CompatibilityClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session || _compatibility is not { } compatibility
            || _gamesView.SelectedItem is not LibraryEntry { SteamAppId: null, LocalCopy: { StableId: { Length: > 0 } id } copy }) return;

        await RunLibraryOperationAsync(async () =>
        {
            var current = await session.Store.GetLinuxRuntimeAsync(id, _closing.Token) ?? new LinuxGameRuntime();
            var runtimes = await Task.Run(compatibility.FindProtonInstallations, _closing.Token);
            if (_closed) return;
            var dialog = new CompatibilityWindow(current, runtimes, prefix => compatibility.ResolvePrefix(copy, prefix));
            if (await dialog.ShowDialog<LinuxGameRuntime?>(this) is { } updated && !_closed)
                await session.Store.SaveLinuxRuntimeAsync(id, updated, _closing.Token);
        });
    }

    private async void AddGameClicked(object? sender, RoutedEventArgs e)
    {
        if (_session is not { } session) return;
        await RunLibraryOperationAsync(async () =>
        {
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a game executable",
                AllowMultiple = false
            });
            if (_closed || selected.Count == 0) return;
            if (selected[0].TryGetLocalPath() is not { } path)
                throw new InvalidOperationException("Choose a file on this computer.");

            var windowsGame = string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase);
            var title = windowsGame ? Path.GetFileNameWithoutExtension(path) : Path.GetFileName(path);
            await session.Store.SaveGameAsync(new GameDraft(title, windowsGame ? "Windows" : "Linux",
                path, "", "", null, "", ""), cancellationToken: _closing.Token);
            await RefreshLibraryAsync();
        });
    }

    private async Task RunLibraryOperationAsync(Func<Task> operation)
    {
        if (_busy || _closed) return;
        _busy = true;
        Control<Button>("AddButton").IsEnabled = false;
        Control<Button>("RefreshButton").IsEnabled = false;
        UpdateSelection();
        try { await operation(); }
        catch (OperationCanceledException) when (_closed) { }
        catch (Exception error) { if (!_closed) RecordError("Library", error); }
        finally
        {
            _busy = false;
            if (!_closed)
            {
                Control<Button>("AddButton").IsEnabled = _session is not null;
                Control<Button>("RefreshButton").IsEnabled = _session is not null;
                UpdateSelection();
            }
        }
    }

    private void RecordError(string category, Exception error)
    {
        AppDiagnosticsLog.Warning(category, "", error);
        _status.Text = error.Message;
    }

    private T Control<T>(string name) where T : Control => this.FindControl<T>(name)!;

    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await RunLibraryOperationAsync(RefreshLibraryAsync);
    private void SearchChanged(object? sender, TextChangedEventArgs e) { if (_gamesView is not null) FilterGames(); }
    private void SelectionChanged(object? sender, SelectionChangedEventArgs e) { if (_gamesView is not null) UpdateSelection(); }
    private void ModeClicked(object? sender, RoutedEventArgs e) => SetConsoleMode(!Classes.Contains("console"));
    private void PlayClicked(object? sender, RoutedEventArgs e) => PlayGame();
    private void GameDoubleTapped(object? sender, TappedEventArgs e) => PlayGame();
}
