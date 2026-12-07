using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class SteamLibraryComparisonWindow : Window
{
    private sealed record ComparisonEntry(uint AppId, string Title, double YourHours, double FriendHours);

    private readonly LibraryStore _store;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly ResolvedAppearancePalette _palette;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly TextBox _friendSteamIdBox;
    private readonly TextBox _searchBox;
    private readonly Button _compareBtn;
    private readonly TextBlock _summaryText;
    private readonly TextBlock _statusText;
    private readonly ListBox _sharedList;
    private readonly ListBox _onlyYouList;
    private readonly ListBox _onlyFriendList;
    private readonly TabItem _sharedTab;
    private readonly TabItem _onlyYouTab;
    private readonly TabItem _onlyFriendTab;

    private readonly string? _initialFriendName;
    private List<ComparisonEntry> _sharedGames = [];
    private List<ComparisonEntry> _onlyYouGames = [];
    private List<ComparisonEntry> _onlyFriendGames = [];
    private bool _busy;

    public SteamLibraryComparisonWindow(
        LibraryStore store,
        AvaloniaCoreServices? coreServices = null,
        string? initialFriendSteamId = null,
        string? initialFriendName = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _coreServices = coreServices;
        _initialFriendName = initialFriendName;
        _palette = AvaloniaAppearanceService.Current;

        Title = string.IsNullOrWhiteSpace(initialFriendName)
            ? "Compare Steam Library"
            : $"Compare Steam Library — {initialFriendName}";
        Width = 900;
        Height = 640;
        MinWidth = 640;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        _friendSteamIdBox = new TextBox
        {
            Text = initialFriendSteamId ?? "",
            PlaceholderText = "Friend SteamID64 (17 digits, e.g. 76561198000000000)",
            MinWidth = 280
        };

        _compareBtn = new Button { Content = "Compare Libraries", Classes = { "accent" } };
        _compareBtn.Click += async (_, _) => await RunComparisonAsync();

        _searchBox = new TextBox { PlaceholderText = "Filter games by title…", MinWidth = 220 };
        _searchBox.TextChanged += (_, _) => RenderLists();

        var topControls = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 6,
            Children = { _friendSteamIdBox, _compareBtn, _searchBox }
        };

        _summaryText = new TextBlock
        {
            Text = "Enter a friend's SteamID64 and click Compare Libraries.",
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            TextWrapping = TextWrapping.Wrap
        };

        _sharedList = CreateListBox(surfaceBrush, lineBrush);
        _onlyYouList = CreateListBox(surfaceBrush, lineBrush);
        _onlyFriendList = CreateListBox(surfaceBrush, lineBrush);

        _sharedTab = new TabItem { Header = "Shared Games (0)", Content = _sharedList };
        _onlyYouTab = new TabItem { Header = "Only You (0)", Content = _onlyYouList };
        _onlyFriendTab = new TabItem { Header = "Only Friend (0)", Content = _onlyFriendList };

        var tabs = new TabControl { ItemsSource = new[] { _sharedTab, _onlyYouTab, _onlyFriendTab } };

        _statusText = new TextBlock { Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        var footer = new DockPanel();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        footer.Children.Add(_statusText);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(18)
        };

        var heading = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(initialFriendName)
                ? "Steam Library Comparison"
                : $"Steam Library Comparison with {initialFriendName}",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        };

        Grid.SetRow(heading, 0);
        Grid.SetRow(topControls, 1);
        Grid.SetRow(_summaryText, 2);
        Grid.SetRow(tabs, 3);
        Grid.SetRow(footer, 4);

        root.Children.Add(heading);
        root.Children.Add(topControls);
        root.Children.Add(_summaryText);
        root.Children.Add(tabs);
        root.Children.Add(footer);
        Content = root;

        Opened += async (_, _) =>
        {
            if (CoreSteamCredentialStore.IsValidSteamId64(_friendSteamIdBox.Text?.Trim()))
                await RunComparisonAsync();
            else
                _friendSteamIdBox.Focus();
        };
    }

    private static ListBox CreateListBox(IBrush surface, IBrush line) => new()
    {
        Background = surface,
        BorderBrush = line,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Margin = new Thickness(0, 8, 0, 0)
    };

    protected override void OnClosed(EventArgs e)
    {
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private async Task RunComparisonAsync()
    {
        if (_busy) return;
        var friendSteamId = _friendSteamIdBox.Text?.Trim() ?? "";
        if (!CoreSteamCredentialStore.IsValidSteamId64(friendSteamId))
        {
            _statusText.Text = "Enter a valid 17-digit SteamID64 for the friend.";
            return;
        }

        _busy = true;
        _compareBtn.IsEnabled = false;
        _statusText.Text = "Fetching Steam libraries and playtime…";
        try
        {
            var ct = _lifetime.Token;
            string? accessToken = null;
            string? apiKey = null;
            string? ownSteamId = null;

            if (_coreServices is not null)
            {
                var webSession = await _coreServices.SteamCredentials.GetWebSessionAsync(ct);
                accessToken = webSession?.AuthorizationToken;
                ownSteamId = webSession?.AccountId;
                apiKey = await _coreServices.SteamCredentials.GetApiKeyAsync(ct);
                ownSteamId ??= await _coreServices.SteamCredentials.GetConnectedSteamIdAsync(ct);
            }
            ownSteamId ??= await _store.GetPreferenceAsync("steam.id", ct);

            if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(apiKey))
            {
                _statusText.Text = "Connect Steam (Web Session or Web API key) in Connections/Settings before comparing libraries.";
                return;
            }

            // Build own Steam library from local store first
            var localGames = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct);
            var ownByAppId = new Dictionary<uint, (string Title, double Hours)>();
            foreach (var game in localGames)
            {
                foreach (var copy in game.SourceCopies)
                {
                    if (!copy.IsRetired && copy.Store.Equals("Steam", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                    {
                        var hours = Math.Max(game.PlaytimeSeconds, copy.PlaytimeSeconds) / 3600d;
                        ownByAppId.TryAdd(appId, (game.Title, hours));
                    }
                }
            }

            CoreSteamWebApiClient? ownedClient = null;
            var client = _coreServices?.SteamWebApi ?? (ownedClient = new CoreSteamWebApiClient());
            try
            {
                if (!string.IsNullOrWhiteSpace(ownSteamId) && CoreSteamCredentialStore.IsValidSteamId64(ownSteamId))
                {
                    try
                    {
                        var remoteOwn = await client.GetComparisonLibraryAsync(accessToken, apiKey, ownSteamId, ownLibrary: true, ct);
                        if (remoteOwn is not null)
                        {
                            foreach (var (appId, name) in remoteOwn)
                                ownByAppId.TryAdd(appId, (string.IsNullOrWhiteSpace(name) ? $"Steam App {appId}" : name, 0));
                        }
                    }
                    catch
                    {
                        // Fall back to local library games if remote own library fails.
                    }
                }

                var friendLibrary = await client.GetComparisonLibraryAsync(accessToken, apiKey, friendSteamId, ownLibrary: false, ct);
                if (friendLibrary is null)
                {
                    _summaryText.Text = "This friend's Steam game details are private or hidden.";
                    _statusText.Text = "Steam returned a private library for this friend.";
                    _sharedGames = [];
                    _onlyYouGames = [];
                    _onlyFriendGames = [];
                    RenderLists();
                    return;
                }

                var sharedAppIds = ownByAppId.Keys.Intersect(friendLibrary.Keys).ToArray();
                IReadOnlyDictionary<uint, int> friendMinutes = new Dictionary<uint, int>();
                if (sharedAppIds.Length > 0)
                {
                    try
                    {
                        friendMinutes = await client.GetFriendPlaytimeAsync(accessToken, apiKey, friendSteamId, sharedAppIds, ct);
                    }
                    catch
                    {
                        // Playtime lookup is optional; keep 0h if unavailable.
                    }
                }

                _sharedGames = sharedAppIds
                    .Select(appId =>
                    {
                        var own = ownByAppId[appId];
                        var title = !string.IsNullOrWhiteSpace(own.Title) ? own.Title : friendLibrary[appId];
                        var fHours = friendMinutes.TryGetValue(appId, out var mins) ? mins / 60d : 0d;
                        return new ComparisonEntry(appId, string.IsNullOrWhiteSpace(title) ? $"Steam App {appId}" : title, own.Hours, fHours);
                    })
                    .OrderByDescending(e => e.YourHours + e.FriendHours)
                    .ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                _onlyYouGames = ownByAppId
                    .Where(kv => !friendLibrary.ContainsKey(kv.Key))
                    .Select(kv => new ComparisonEntry(kv.Key, kv.Value.Title, kv.Value.Hours, 0d))
                    .OrderByDescending(e => e.YourHours)
                    .ThenBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                _onlyFriendGames = friendLibrary
                    .Where(kv => !ownByAppId.ContainsKey(kv.Key))
                    .Select(kv => new ComparisonEntry(kv.Key, string.IsNullOrWhiteSpace(kv.Value) ? $"Steam App {kv.Key}" : kv.Value, 0d, 0d))
                    .OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();

                var yourSharedHours = _sharedGames.Sum(g => g.YourHours);
                var friendSharedHours = _sharedGames.Sum(g => g.FriendHours);
                var friendLabel = string.IsNullOrWhiteSpace(_initialFriendName) ? friendSteamId : _initialFriendName;

                _summaryText.Text =
                    $"Compared with {friendLabel}: {_sharedGames.Count} shared · {_onlyYouGames.Count} only you · {_onlyFriendGames.Count} only friend  " +
                    $"(Shared playtime — You: {yourSharedHours:0.#} h · Friend: {friendSharedHours:0.#} h)";
                _statusText.Text = "Comparison complete.";
                RenderLists();
            }
            finally
            {
                ownedClient?.Dispose();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _statusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            _compareBtn.IsEnabled = true;
        }
    }

    private void RenderLists()
    {
        var query = _searchBox.Text?.Trim() ?? "";
        bool Matches(ComparisonEntry e) => string.IsNullOrWhiteSpace(query)
            || e.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase);

        var shared = _sharedGames.Where(Matches).ToList();
        var onlyYou = _onlyYouGames.Where(Matches).ToList();
        var onlyFriend = _onlyFriendGames.Where(Matches).ToList();

        _sharedTab.Header = $"Shared Games ({shared.Count})";
        _onlyYouTab.Header = $"Only You ({onlyYou.Count})";
        _onlyFriendTab.Header = $"Only Friend ({onlyFriend.Count})";

        _sharedList.ItemsSource = shared.Count == 0
            ? new[] { "No shared games match the current filter." }
            : shared.Select(g => $"{g.Title}   —   You: {g.YourHours:0.#} h  |  Friend: {g.FriendHours:0.#} h").ToArray();

        _onlyYouList.ItemsSource = onlyYou.Count == 0
            ? new[] { "No exclusive games match the current filter." }
            : onlyYou.Select(g => g.YourHours > 0 ? $"{g.Title}   —   You: {g.YourHours:0.#} h" : g.Title).ToArray();

        _onlyFriendList.ItemsSource = onlyFriend.Count == 0
            ? new[] { "No friend-only games match the current filter." }
            : onlyFriend.Select(g => g.Title).ToArray();
    }
}
