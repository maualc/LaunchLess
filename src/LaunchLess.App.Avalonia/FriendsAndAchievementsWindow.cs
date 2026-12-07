using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class FriendsAndAchievementsWindow : Window
{
    private readonly LibraryStore _store;
    private readonly ListBox _friendsList;
    private readonly ListBox _achievementsList;
    private readonly TextBlock _steamAccountText;
    private readonly TextBlock _status;

    public FriendsAndAchievementsWindow(LibraryStore store)
    {
        _store = store;
        Title = "Friends & Achievements";
        Width = 760;
        Height = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        _steamAccountText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
        _friendsList = new ListBox { MinHeight = 260 };
        _achievementsList = new ListBox { MinHeight = 260 };

        var steamSignInBtn = new Button { Content = "Sign in to Steam (OpenID loopback)", Classes = { "accent" } };
        steamSignInBtn.Click += async (_, _) => await SignInSteamAsync();
        var closeBtn = new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right };
        closeBtn.Click += (_, _) => Close();

        var friendsTab = new TabItem
        {
            Header = "Friends & Steam Account",
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    _steamAccountText,
                    steamSignInBtn,
                    new TextBlock { Text = "Saved friends & activity", FontWeight = FontWeight.SemiBold },
                    _friendsList
                }
            }
        };

        var achievementsTab = new TabItem
        {
            Header = "Global Achievements",
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    new TextBlock { Text = "Unlocked & tracked achievements across your library", FontWeight = FontWeight.SemiBold },
                    _achievementsList
                }
            }
        };

        var tabs = new TabControl { ItemsSource = new[] { friendsTab, achievementsTab } };
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto"), RowSpacing = 10, Margin = new Thickness(16) };
        Grid.SetRow(tabs, 0);
        Grid.SetRow(_status, 1);
        Grid.SetRow(closeBtn, 2);
        root.Children.Add(tabs);
        root.Children.Add(_status);
        root.Children.Add(closeBtn);
        Content = root;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        var steamId = await _store.GetPreferenceAsync("steam.id");
        _steamAccountText.Text = string.IsNullOrWhiteSpace(steamId)
            ? "Steam account not linked yet. Click below to sign in via Steam OpenID loopback."
            : $"Connected SteamID64: {steamId}";

        var friends = await _store.GetFriendPeopleAsync();
        _friendsList.ItemsSource = friends.Count == 0
            ? new[] { "No cached friends yet. Link a Steam/Epic/Xbox account to populate friends." }
            : friends.Select(f =>
            {
                var name = !string.IsNullOrWhiteSpace(f.Nickname)
                    ? f.Nickname
                    : f.Accounts.FirstOrDefault()?.DisplayName ?? $"Friend #{f.Id}";
                var providers = string.Join(", ", f.Accounts.Select(a => a.Provider).Distinct(StringComparer.OrdinalIgnoreCase));
                return $"{name}{(string.IsNullOrEmpty(providers) ? "" : $" · {providers}")}{(f.IsFavorite ? " ★" : "")}";
            }).ToArray();

        var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var summaries = await _store.GetAchievementCardSummariesAsync();
        var rows = new List<string>();
        foreach (var game in games)
        {
            if (summaries.TryGetValue(game.Id, out var summary) && summary.Total > 0)
                rows.Add($"{game.Title} — {summary.Unlocked}/{summary.Total} ({summary.Percent:0}%)");
        }
        _achievementsList.ItemsSource = rows.Count == 0
            ? new[] { "No synced achievement summaries yet." }
            : rows.ToArray();
    }

    private async Task SignInSteamAsync()
    {
        try
        {
            _status.Text = "Opening Steam OpenID login in your browser (listening on 127.0.0.1)…";
            var listener = new LinuxLoopbackOAuthListener();
            var steamId = await listener.AuthenticateSteamOpenIdAsync();
            if (string.IsNullOrWhiteSpace(steamId))
            {
                _status.Text = "Steam sign-in was cancelled or timed out.";
                return;
            }
            await _store.SetPreferenceAsync("steam.id", steamId);
            await _store.SetPreferenceAsync("steam.libraryAuth.method", "openid");
            _status.Text = $"Connected Steam account {steamId}.";
            await ReloadAsync();
        }
        catch (Exception ex) { _status.Text = $"Steam OpenID sign-in failed: {ex.Message}"; }
    }
}
