using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Media;
using LauncherLess.Desktop.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

public partial class MainWindow
{
    private StackPanel? _desktopGameSidebar;
    private SteamGameNewsService? _desktopGameNews;
    private CancellationTokenSource? _desktopSidebarRequest;
    private CancellationTokenSource? _desktopFriendHistoryRequest;
    private int _desktopFriendHistoryOffset;

    private void DesktopGameSidebar_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not StackPanel sidebar || ReferenceEquals(_desktopGameSidebar, sidebar)) return;
        _desktopGameSidebar = sidebar;
        _viewModel.PropertyChanged += DesktopGameSidebar_PropertyChanged;
        _viewModel.MediaPolicy.Changed += DesktopSidebar_PolicyChanged;
        QueueDesktopGameSidebar();
    }

    private void DesktopGameSidebar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(_desktopGameSidebar, sender)) return;
        _viewModel.PropertyChanged -= DesktopGameSidebar_PropertyChanged;
        _viewModel.MediaPolicy.Changed -= DesktopSidebar_PolicyChanged;
        _desktopSidebarRequest?.Cancel();
        _desktopFriendHistoryRequest?.Cancel();
        _desktopGameNews?.Dispose();
        _desktopGameNews = null;
        _desktopGameSidebar = null;
    }

    private void DesktopSidebar_PolicyChanged(MediaSettingsSnapshot _) => QueueDesktopGameSidebar();

    private void DesktopGameSidebar_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.SelectedGame) or nameof(MainViewModel.SelectedGameCopy)
            or nameof(MainViewModel.SelectedGameMetadata)) QueueDesktopGameSidebar();
    }

    private void QueueDesktopGameSidebar() => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
        if (_desktopGameSidebar is { IsLoaded: true }) RefreshDesktopGameSidebar();
    }));

    private async void RefreshDesktopGameSidebar()
    {
        _desktopSidebarRequest?.Cancel();
        _desktopFriendHistoryRequest?.Cancel();
        _desktopFriendHistoryRequest = null;
        _desktopFriendHistoryOffset = 0;
        if (_viewModel.SelectedGame is not { } game || _desktopGameSidebar is not { } sidebar) return;
        var section = FindMediaGalleryControl<StackPanel>("DesktopGameNewsSection");
        var news = FindMediaGalleryControl<ItemsControl>("DesktopGameNewsList");
        var captures = FindMediaGalleryControl<StackPanel>("DesktopGameCapturesList");
        var history = FindMediaGalleryControl<StackPanel>("DesktopGameFriendHistory");
        var status = FindMediaGalleryControl<TextBlock>("DesktopGameFriendHistoryStatus");
        var historyList = FindMediaGalleryControl<ItemsControl>("DesktopGameFriendHistoryList");
        var historyButton = FindMediaGalleryControl<Button>("DesktopGameFriendHistoryButton");
        if (section is null || news is null || captures is null || history is null
            || status is null || historyList is null || historyButton is null) return;

        var appId = DesktopSteamAppId(game);
        section.Visibility = Visibility.Collapsed;
        news.ItemsSource = null;
        captures.Children.Clear();
        history.Visibility = appId.HasValue ? Visibility.Visible : Visibility.Collapsed;
        status.Text = "";
        historyList.ItemsSource = null;
        historyButton.IsEnabled = true;
        historyButton.Content = LocalizationService.TranslateKey("DesktopGameCheckFriendHistory");

        using var request = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _desktopSidebarRequest = request;
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && ReferenceEquals(sidebar, _desktopGameSidebar)
            && _viewModel.SelectedGame?.Id == game.Id;

        async Task NewsAsync()
        {
            if (appId is not { } id) return;
            var policy = await _viewModel.MediaPolicy.LoadAsync(token);
            if (policy.Images.NetworkMode != MediaNetworkMode.OnSelection || !Current()) return;
            _desktopGameNews ??= new SteamGameNewsService();
            var articles = await _desktopGameNews.GetAsync(id, LocalizationService.SteamLanguage, token);
            if (!Current() || articles.Count == 0) return;
            news.ItemsSource = articles.Take(4).ToArray();
            section.Visibility = Visibility.Visible;
        }

        async Task CapturesAsync()
        {
            if (_personalMediaCatalog is not { } catalog) return;
            var page = await catalog.GetPageAsync(new PersonalMediaQuery(GameId: game.Id), 0, 12, token);
            if (!Current()) return;
            var assets = page.Items.Select(entry => entry.Asset)
                .Where(asset => asset.Availability == MediaAvailability.LocalReady && File.Exists(asset.LocalPath)).ToArray();
            if (assets.Length == 0)
            {
                var empty = new TextBlock { Text = LocalizationService.TranslateKey("DesktopGameNoPersonalCaptures"), TextWrapping = TextWrapping.Wrap };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
                captures.Children.Add(empty);
                return;
            }
            foreach (var asset in assets)
            {
                var name = Path.GetFileName(asset.LocalPath);
                var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                if (asset.Kind == GameMediaKind.PersonalScreenshot && asset.LocalPath is { } path)
                {
                    try
                    {
                        if (LoadGalleryBitmap(path, 120) is { } image)
                            row.Children.Add(new Image { Source = image, Width = 52, Height = 32, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 6, 0) });
                    }
                    catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException) { }
                }
                row.Children.Add(label);
                var button = new Button { Content = row, ToolTip = name, Margin = new Thickness(0, 0, 0, 4) };
                button.SetResourceReference(StyleProperty, "SecondaryButton");
                System.Windows.Automation.AutomationProperties.SetName(button, name);
                button.Click += async (_, _) =>
                {
                    try { await OpenPersonalCaptureAsync(new PersonalCaptureOpenRequest(asset, assets, item => (Path.GetFileName(item.LocalPath) ?? game.Title, game.Title))); }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException) { }
                };
                captures.Children.Add(button);
            }
        }

        async Task LoadSafely(Func<Task> load)
        {
            try { await load(); }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or IOException
                or InvalidOperationException or System.Net.Http.HttpRequestException or Microsoft.Data.Sqlite.SqliteException) { }
        }

        try { await Task.WhenAll(LoadSafely(NewsAsync), LoadSafely(CapturesAsync)); }
        finally { if (ReferenceEquals(_desktopSidebarRequest, request)) _desktopSidebarRequest = null; }
    }

    private void DesktopGameNews_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string url } || !Uri.TryCreate(url, UriKind.Absolute, out var target)
            || target.Scheme != Uri.UriSchemeHttps) return;
        try { Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Win32Exception) { }
    }

    private void DesktopGameFriend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FriendEntry friend } anchor) ShowFriendDetail(friend, anchor);
    }

    private async void DesktopGameFriendHistory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel.SelectedGame is not { } game
            || DesktopSteamAppId(game) is not { } appId) return;
        var status = FindMediaGalleryControl<TextBlock>("DesktopGameFriendHistoryStatus");
        var list = FindMediaGalleryControl<ItemsControl>("DesktopGameFriendHistoryList");
        if (status is null || list is null) return;
        _desktopFriendHistoryRequest?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_exitCancellation.Token);
        _desktopFriendHistoryRequest = request;
        request.CancelAfter(TimeSpan.FromSeconds(20));
        button.IsEnabled = false;
        status.Text = LocalizationService.TranslateKey("DesktopGameLoadingFriendHistory");
        try
        {
            var (entries, count, hasMore) = await _viewModel.GetSteamFriendPlayHistoryAsync(
                _steamApi, appId, _desktopFriendHistoryOffset, request.Token);
            if (!ReferenceEquals(_desktopFriendHistoryRequest, request) || _viewModel.SelectedGame?.Id != game.Id) return;
            var previous = _desktopFriendHistoryOffset == 0 ? [] : (list.ItemsSource?.OfType<MainViewModel.FriendPlayHistory>() ?? []).ToArray();
            var all = previous.Concat(entries).OrderByDescending(item => item.Minutes).DistinctBy(item => item.Friend.PersonId).ToArray();
            list.ItemsSource = all;
            var checkedTotal = _desktopFriendHistoryOffset + count;
            _desktopFriendHistoryOffset = hasMore ? checkedTotal : 0;
            button.Content = LocalizationService.TranslateKey(hasMore ? "DesktopGameCheckMoreFriends" : "DesktopGameCheckFriendHistory");
            status.Text = all.Length == 0 && !hasMore ? LocalizationService.TranslateKey("DesktopGameNoFriendHistory")
                : LocalizationService.FormatKey("DesktopGameFriendHistorySummary", checkedTotal);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or Microsoft.Data.Sqlite.SqliteException
            or InvalidOperationException or System.Net.Http.HttpRequestException)
        {
            if (ReferenceEquals(_desktopFriendHistoryRequest, request))
                status.Text = LocalizationService.TranslateKey("DesktopGameNoFriendHistory");
        }
        finally
        {
            if (ReferenceEquals(_desktopFriendHistoryRequest, request))
            {
                _desktopFriendHistoryRequest = null;
                button.IsEnabled = true;
            }
        }
    }
}
