using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.ViewModels;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private sealed record DesktopNewsFeedRow(string Url, string Name, string Description, string Action, string ActionName, bool IsFollowed);

    private IReadOnlyList<string> _desktopNewsFeeds = [];
    private bool _savingDesktopNewsFeeds;
    private DesktopNewsView? _desktopNewsView;
    private TabItem? _desktopNewsTab;
    private DesktopBrowserView? _desktopBrowserView;
    private TabItem? _desktopBrowserTab;
    private DispatcherTimer? _desktopMoreCloseTimer;
    private bool _desktopMoreOpenedByHover;

    internal void SurpriseInstalled_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.Installed);
    internal void SurpriseNoLocalSession_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.NoLocalSession);
    internal void SurpriseLibrary_Click(object sender, RoutedEventArgs e) => SurpriseFromCurrentLibrary(SurpriseGameScope.Library);

    internal async void OpenSurprisePicker_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SurprisePickerWindow(_viewModel, SurprisePoolKind.Installed, SurpriseDurationBucket.Short) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.SelectedWinnerToOpen is not { } winner) return;
        _viewModel.SelectLibraryGameCommand.Execute(winner);
        if (dialog.LaunchRequested && winner.IsInstalled)
        {
            try { await _viewModel.LaunchGameCommand.ExecuteAsync(); }
            catch (Exception ex) { _viewModel.SetStatusMessage(LocalizationService.Translate(ex.Message)); }
        }
    }

    private void SurpriseFromCurrentLibrary(SurpriseGameScope scope)
    {
        var game = _viewModel.ChooseSurprise(scope, _viewModel.Games);
        if (game is null)
        {
            _viewModel.SetStatusMessage(LocalizationService.TranslateKey("SurpriseEmpty"));
            return;
        }
        _viewModel.SelectLibraryGameCommand.Execute(game);
    }

    internal void ProfileActivityGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button) return;
        Game? target = button.Tag switch
        {
            Game game => _viewModel.FindLibraryGame(game.Id) ?? game,
            ProfilePlaytimeGame playtime => _viewModel.FindLibraryGame(playtime.Game.Id) ?? playtime.Game,
            ProfileAchievementGameSummary summary => _viewModel.FindLibraryGame(summary.Game.Id) ?? summary.Game,
            AchievementRecentUnlock unlock when unlock.GameId > 0 => _viewModel.FindLibraryGame(unlock.GameId),
            _ => null
        };
        if (target is not null)
            _viewModel.SelectLibraryGameCommand.Execute(target);
    }

    internal void NewsFeedSettingsPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && IsLoaded) RefreshDesktopNewsFeeds();
    }

    private void NewsFeedConfigurationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.NewsFeedUrlsText)) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(() => NewsFeedConfigurationChanged(sender, e)));
            return;
        }
        if (NewsFeedSettingsPanel.IsVisible) RefreshDesktopNewsFeeds();
    }

    private void RefreshDesktopNewsFeeds()
    {
        try { _desktopNewsFeeds = NewsFeedService.ParseFeedUrls(_viewModel.NewsFeedUrlsText); }
        catch (InvalidOperationException error)
        {
            _desktopNewsFeeds = [];
            if (NewsFeedAddressInput.Text.Length == 0) NewsFeedAddressInput.Text = _viewModel.NewsFeedUrlsText;
            ShowDesktopNewsFeedStatus(error.Message);
        }
        var followed = _desktopNewsFeeds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        NewsFeedCount.Text = LocalizationService.FormatKey("DesktopNewsFeedCount", followed.Count, NewsFeedService.MaximumFeeds);
        NewsFollowedFeeds.ItemsSource = _desktopNewsFeeds.Select(url => CreateDesktopNewsFeedRow(url, NewsFeedCatalog.Find(url), true)).ToArray();
        NewsSuggestedFeeds.ItemsSource = NewsFeedCatalog.For(LocalizationService.CurrentCode)
            .Where(source => !followed.Contains(source.Url))
            .Select(source => CreateDesktopNewsFeedRow(source.Url, source, false)).ToArray();
        UpdateDesktopNewsFeedControls();
    }

    private static DesktopNewsFeedRow CreateDesktopNewsFeedRow(string url, NewsFeedSource? source, bool followed)
    {
        var name = NewsFeedCatalog.DisplayName(url);
        var description = followed ? url : LocalizationService.TranslateKey(source?.Group switch
        {
            NewsFeedGroup.Official => "NewsGroupOfficial",
            NewsFeedGroup.Esports => "NewsGroupEsports",
            _ => "NewsGroupMedia"
        });
        var action = LocalizationService.TranslateKey(followed ? "NewsFeedRemove" : "NewsFeedFollow");
        var actionName = LocalizationService.FormatKey(followed ? "DesktopNewsRemoveNamed" : "DesktopNewsFollowNamed", name);
        return new(url, name, description, action, actionName, followed);
    }

    private void UpdateDesktopNewsFeedControls()
    {
        var canAdd = !_savingDesktopNewsFeeds && _desktopNewsFeeds.Count < NewsFeedService.MaximumFeeds;
        NewsFollowedFeeds.IsEnabled = !_savingDesktopNewsFeeds;
        NewsSuggestedFeeds.IsEnabled = canAdd;
        NewsFeedEntry.IsEnabled = canAdd;
        NewsFeedAddButton.IsEnabled = !string.IsNullOrWhiteSpace(NewsFeedAddressInput.Text);
    }

    internal void NewsFeedAddressInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateDesktopNewsFeedControls();
        ShowDesktopNewsFeedStatus("");
    }

    internal async void NewsFeedAddressInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        await AppDiagnosticsLog.RunSafelyAsync(AddDesktopNewsFeedsAsync, "NewsFeeds", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    internal async void AddNewsFeed_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(AddDesktopNewsFeedsAsync, "NewsFeeds", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private async Task AddDesktopNewsFeedsAsync()
    {
        if (_savingDesktopNewsFeeds || string.IsNullOrWhiteSpace(NewsFeedAddressInput.Text)) return;
        try
        {
            var additions = NewsFeedService.ParseFeedUrls(NewsFeedAddressInput.Text);
            var updated = NewsFeedService.ParseFeedUrls(string.Join(Environment.NewLine, _desktopNewsFeeds.Concat(additions)));
            if (updated.Count == _desktopNewsFeeds.Count)
            {
                ShowDesktopNewsFeedStatus(LocalizationService.TranslateKey("DesktopNewsAlreadyFollowing"));
                NewsFeedAddressInput.Focus();
                return;
            }
            if (!await SaveDesktopNewsFeedsAsync(updated)) return;
            NewsFeedAddressInput.Clear();
            RestoreDesktopNewsFeedFocus();
        }
        catch (InvalidOperationException error)
        {
            ShowDesktopNewsFeedStatus(error.Message);
            NewsFeedAddressInput.Focus();
        }
    }

    internal async void NewsFeedRowAction_Click(object sender, RoutedEventArgs e)
    {
        if (_savingDesktopNewsFeeds || sender is not Button { Tag: DesktopNewsFeedRow row }) return;
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            var list = row.IsFollowed ? NewsFollowedFeeds : NewsSuggestedFeeds;
            var index = list.Items.IndexOf(row);
            var updated = row.IsFollowed
                ? _desktopNewsFeeds.Where(url => !StringComparer.OrdinalIgnoreCase.Equals(url, row.Url))
                : _desktopNewsFeeds.Append(row.Url);
            if (!await SaveDesktopNewsFeedsAsync(updated)) return;
            RestoreDesktopNewsFeedFocus(list, index);
        }, "NewsFeeds", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    private void RestoreDesktopNewsFeedFocus(ItemsControl? list = null, int index = 0)
    {
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!NewsFeedSettingsPanel.IsVisible) return;
            if (list is { HasItems: true, IsEnabled: true }
                && list.ItemContainerGenerator.ContainerFromIndex(Math.Clamp(index, 0, list.Items.Count - 1)) is ContentPresenter item
                && item.ContentTemplate.FindName("FeedAction", item) is Button button)
                button.Focus();
            else if (NewsFeedAddressInput.IsEnabled) NewsFeedAddressInput.Focus();
            else NewsFollowedFeeds.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }, DispatcherPriority.Loaded);
    }

    private async Task<bool> SaveDesktopNewsFeedsAsync(IEnumerable<string> urls)
    {
        _savingDesktopNewsFeeds = true;
        UpdateDesktopNewsFeedControls();
        ShowDesktopNewsFeedStatus("");
        try
        {
            await _viewModel.SetNewsFeedsAsync(urls, _exitCancellation.Token);
            return true;
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { return false; }
        catch (Exception)
        {
            ShowDesktopNewsFeedStatus(LocalizationService.TranslateKey("DesktopNewsSaveFailed"));
            if (NewsFeedSettingsPanel.IsVisible) NewsFeedEditStatus.BringIntoView();
            return false;
        }
        finally
        {
            _savingDesktopNewsFeeds = false;
            UpdateDesktopNewsFeedControls();
        }
    }

    private void ShowDesktopNewsFeedStatus(string message)
    {
        NewsFeedEditStatus.Text = message;
        NewsFeedEditStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async void RefreshNews_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => _viewModel.RefreshNewsAsync(_exitCancellation.Token), "NewsFeeds", _viewModel.SetStatusMessage, _exitCancellation.Token);

    private void OpenNewsArticle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string rawUrl }) OpenNewsArticleUrl(rawUrl);
    }

    private void OpenNewsArticleUrl(string rawUrl)
    {
        if (!NewsFeedService.TryValidateArticleUrl(rawUrl, out var uri)) return;
        OpenDesktopBrowserAddress(uri);
    }

    private void OpenDesktopBrowserAddress(Uri uri)
    {
        if (_desktopBrowserView is null || !DesktopBrowserView.TryNormalizeBrowserUri(uri.AbsoluteUri, out var safe)) return;
        CloseDesktopMorePopup();
        _desktopBrowserView.OpenAddress(safe);
        if (_viewModel.SelectedPageIndex == 9)
            _ = _desktopBrowserView.OnNavigatedToAsync(_exitCancellation.Token);
        else
            _viewModel.NavigateCommand.Execute(9);
    }

    private void InitializeDesktopNews()
    {
        _desktopNewsView = new DesktopNewsView(_viewModel, _store.DatabasePath, OpenNewsArticleUrl, OpenDesktopNewsFeedSettings);
        _desktopNewsTab = new TabItem { Content = _desktopNewsView };
        MainPages.Items.Add(_desktopNewsTab);
        _desktopBrowserView = new DesktopBrowserView(_store.DatabasePath);
        _desktopBrowserTab = new TabItem { Content = _desktopBrowserView };
        MainPages.Items.Add(_desktopBrowserTab);
        MainPages.SelectionChanged += DesktopNews_SelectionChanged;
        _desktopMoreCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _desktopMoreCloseTimer.Tick += DesktopMoreCloseTimer_Tick;
        Deactivated += DesktopMore_WindowDismiss;
        LocationChanged += DesktopMore_WindowDismiss;
        SizeChanged += DesktopMore_WindowSizeChanged;
        PreviewMouseDown += DesktopMore_WindowPreviewMouseDown;
    }

    private void DesktopNews_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, MainPages)) return;
        CloseDesktopMorePopup();
        if (_viewModel.SelectedPageIndex != 9)
            _desktopBrowserView?.OnNavigatedFrom();
        if (_viewModel.SelectedPageIndex == 8 && _desktopNewsView is not null)
            _ = _desktopNewsView.OnNavigatedToAsync(_exitCancellation.Token);
        if (_viewModel.SelectedPageIndex == 9 && _desktopBrowserView is not null)
            _ = _desktopBrowserView.OnNavigatedToAsync(_exitCancellation.Token);
    }

    private void DisposeDesktopNews()
    {
        MainPages.SelectionChanged -= DesktopNews_SelectionChanged;
        Deactivated -= DesktopMore_WindowDismiss;
        LocationChanged -= DesktopMore_WindowDismiss;
        SizeChanged -= DesktopMore_WindowSizeChanged;
        PreviewMouseDown -= DesktopMore_WindowPreviewMouseDown;
        if (_desktopMoreCloseTimer is not null)
        {
            _desktopMoreCloseTimer.Stop();
            _desktopMoreCloseTimer.Tick -= DesktopMoreCloseTimer_Tick;
            _desktopMoreCloseTimer = null;
        }
        CloseDesktopMorePopup();
        if (_desktopBrowserView is not null)
        {
            _desktopBrowserView.Dispose();
            _desktopBrowserView = null;
        }
        _desktopBrowserTab = null;
        if (_desktopNewsView is not null)
        {
            _desktopNewsView.Dispose();
            _desktopNewsView = null;
        }
        _desktopNewsTab = null;
    }

    private void OpenDesktopNewsFeedSettings()
    {
        CloseDesktopMorePopup();
        _viewModel.SelectedPageIndex = 2;
        if (SettingsCategoryList.Items.OfType<ListBoxItem>().FirstOrDefault(item => Equals(item.Tag, "news")) is { } newsCategory)
            SettingsCategoryList.SelectedItem = newsCategory;
    }

    private void DesktopMoreButton_MouseEnter(object sender, MouseEventArgs e)
    {
        _desktopMoreCloseTimer?.Stop();
        if (DesktopMorePopup.IsOpen) return;
        _desktopMoreOpenedByHover = true;
        OpenDesktopMorePopup(focusItem: false);
    }

    private void DesktopMoreButton_MouseLeave(object sender, MouseEventArgs e) => ScheduleDesktopMorePopupClose();

    private void DesktopMorePopupSurface_MouseEnter(object sender, MouseEventArgs e) => _desktopMoreCloseTimer?.Stop();

    private void DesktopMorePopupSurface_MouseLeave(object sender, MouseEventArgs e) => ScheduleDesktopMorePopupClose();

    private void DesktopMoreButton_Click(object sender, RoutedEventArgs e)
    {
        _desktopMoreCloseTimer?.Stop();
        if (DesktopMorePopup.IsOpen)
        {
            if (_desktopMoreOpenedByHover && DesktopMoreButton.IsMouseOver)
            {
                _desktopMoreOpenedByHover = false;
                FocusDesktopMoreItem();
                return;
            }
            CloseDesktopMorePopup();
            return;
        }
        _desktopMoreOpenedByHover = false;
        OpenDesktopMorePopup(focusItem: true);
    }

    private void OpenDesktopMorePopup(bool focusItem)
    {
        _desktopMoreCloseTimer?.Stop();
        DesktopMorePopup.Placement = System.Windows.Controls.Primitives.PlacementMode.Right;
        DesktopMorePopup.HorizontalOffset = -6;
        DesktopMorePopup.VerticalOffset = -10;
        DesktopMorePopup.IsOpen = true;
        if (focusItem) FocusDesktopMoreItem();
    }

    private void FocusDesktopMoreItem()
    {
        var initialTarget = _viewModel.SelectedPageIndex switch
        {
            8 => DesktopMoreNewsButton,
            9 => DesktopMoreBrowserButton,
            _ => DesktopMoreCapturesButton
        };
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (DesktopMorePopup.IsOpen) initialTarget.Focus();
        }));
    }

    private void ScheduleDesktopMorePopupClose()
    {
        if (!DesktopMorePopup.IsOpen || _desktopMoreCloseTimer is null) return;
        _desktopMoreCloseTimer.Stop();
        _desktopMoreCloseTimer.Start();
    }

    private void DesktopMoreCloseTimer_Tick(object? sender, EventArgs e)
    {
        _desktopMoreCloseTimer?.Stop();
        if (!DesktopMorePopup.IsOpen) return;
        if (DesktopMoreButton.IsMouseOver || DesktopMorePopupSurface.IsMouseOver) return;
        if (!_desktopMoreOpenedByHover && DesktopMorePopupSurface.IsKeyboardFocusWithin) return;
        CloseDesktopMorePopup();
    }

    private void CloseDesktopMorePopup()
    {
        _desktopMoreCloseTimer?.Stop();
        _desktopMoreOpenedByHover = false;
        if (DesktopMorePopup is not null) DesktopMorePopup.IsOpen = false;
    }

    private void DesktopMore_WindowDismiss(object? sender, EventArgs e) => CloseDesktopMorePopup();

    private void DesktopMore_WindowSizeChanged(object sender, SizeChangedEventArgs e) => CloseDesktopMorePopup();

    private void DesktopMore_WindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!DesktopMorePopup.IsOpen) return;
        if (DesktopMoreButton.IsMouseOver || DesktopMorePopupSurface.IsMouseOver) return;
        CloseDesktopMorePopup();
    }

    private void DesktopMorePopup_Closed(object? sender, EventArgs e)
    {
        _desktopMoreCloseTimer?.Stop();
        _desktopMoreOpenedByHover = false;
    }

    private void DesktopMorePopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        CloseDesktopMorePopup();
        DesktopMoreButton.Focus();
        e.Handled = true;
    }

    private void DesktopMoreCaptures_Click(object sender, RoutedEventArgs e)
    {
        CloseDesktopMorePopup();
        _viewModel.NavigateCommand.Execute(7);
    }

    private void DesktopMoreNews_Click(object sender, RoutedEventArgs e)
    {
        CloseDesktopMorePopup();
        _viewModel.NavigateCommand.Execute(8);
    }

    private void DesktopMoreBrowser_Click(object sender, RoutedEventArgs e)
    {
        CloseDesktopMorePopup();
        _viewModel.NavigateCommand.Execute(9);
    }

    internal void OpenLinkedOfferGame_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: long gameId } || _viewModel.FindLibraryGame(gameId) is not { } game)
        {
            _viewModel.SetStatusMessage(LocalizationService.TranslateKey("LinkedOfferGameMissing"));
            return;
        }
        _viewModel.SelectLibraryGameCommand.Execute(game);
    }
}
