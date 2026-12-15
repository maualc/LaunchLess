using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Friends;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace LaunchLess.Desktop;

// The friends of the desktop window: the list is created with the window, read once the library is up and asked for news only
// while the window (or Console) is on screen. It shows in the panel at the right, which opens collapsed on every start: a column
// of pictures with a dot for the state. Its button or a pull on its edge opens the whole list, with a card for each friend.
public partial class MainWindow
{
    private const double DesktopFriendsCollapsedWidth = 60, DesktopFriendsExpandedWidth = 300, DesktopFriendsDragThreshold = 24;
    private bool _desktopFriendsExpanded;
    private double _desktopFriendsDragStartX;
    private bool _desktopFriendsDragStartExpanded;
    private FriendEntry? _friendDetail;

    private static readonly System.Net.Http.HttpClient FriendsHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
    private const string FriendsNotificationPreference = "notifications.friendsPlaying";
    private XboxFriendSource? _xboxFriends;
    private PlayStationFriendSource? _playStationFriends;
    private RockstarFriendSource? _rockstarFriends;
    private bool _friendsNotify, _loadingFriendsSettings;
    private readonly Dictionary<long, DateTimeOffset> _friendNotifiedAt = [];

    private void InitializeFriends()
    {
        _viewModel.InitializeFriends(_steamApi);
        var credentials = new FriendCredentialStore(_store);
        _xboxFriends = new XboxFriendSource(credentials, FriendsHttp);
        _playStationFriends = new PlayStationFriendSource(credentials, FriendsHttp);
        _rockstarFriends = new RockstarFriendSource(credentials, FriendsHttp, ReadRockstarConnectionsBearerTokenAsync);
        _viewModel.Friends.AddSource(new GogFriendSource(ReadGogFriendsAccessAsync, FriendsHttp));
        _viewModel.Friends.AddSource(new EaFriendSource(ReadEaFriendsAccessAsync, FriendsHttp));
        _viewModel.Friends.AddSource(new UbisoftFriendSource(ReadUbisoftFriendsSessionAsync, FriendsHttp, SaveUbisoftSessionAsync, InvalidateUbisoftSessionAsync));
        _viewModel.Friends.AddSource(_rockstarFriends);
        _viewModel.Friends.AddSource(_xboxFriends);
        _viewModel.Friends.AddSource(_playStationFriends);
        _viewModel.Friends.PresenceChanged += FriendPresenceChanged;
        IsVisibleChanged += (_, _) => UpdateFriendsActivity();
        StateChanged += (_, _) => UpdateFriendsActivity();
        SetDesktopFriendsExpanded(false);
    }

    private async Task StartFriendsAsync(
        CancellationToken ct,
        bool waitForInitialRefresh,
        TimeSpan? initialRefreshTimeout = null,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        var notifyValue = prefetchedPreferences is not null
            ? prefetchedPreferences.GetValueOrDefault(FriendsNotificationPreference)
            : await _store.GetPreferenceAsync(FriendsNotificationPreference, ct);
        _friendsNotify = notifyValue == "true";
        _loadingFriendsSettings = true;
        FriendsNotificationsToggle.IsChecked = _friendsNotify;
        _loadingFriendsSettings = false;
        await _viewModel.Friends.StartAsync(ct, waitForInitialRefresh, initialRefreshTimeout, prefetchedPreferences);
        UpdateFriendsActivity();
    }

    // GOG, EA and Ubisoft friends and achievements reuse the access of their saved Connections sign-in, read from that browser profile without showing it.
    // CoreWebView2 and WindowInteropHelper require the WPF UI STA thread; marshal onto Dispatcher when called from background achievement syncs.
    private Task<T> RunOnUiAsync<T>(Func<Task<T>> action) =>
        Dispatcher.CheckAccess() ? action() : Dispatcher.InvokeAsync(action).Task.Unwrap();

    private async Task<GogWebAccess?> ReadGogFriendsAccessAsync(CancellationToken ct)
    {
        if (await _store.GetStorefrontAccountAsync("GOG", ct) is not { } account) return null;
        if (_viewModel.AccountLibraryNeedsReconnect("GOG")
            || await _store.GetPreferenceAsync("gog.libraryAuth.needsReconnect", ct) == "true")
            throw new ProviderConnectionRequiredException("Vuelve a conectar GOG.");
        if (_connectingAccount) throw new InvalidOperationException("Conexión en curso.");
        var profile = (await _storefrontSessions.GetAsync("GOG", ct)).ProfileId;
        return await RunOnUiAsync(() => CreateSavedStoreSessionReader().ReadGogWebAccessAsync(account.AccountId, ct, profile));
    }

    private readonly SemaphoreSlim _eaWebAccessGate = new(1, 1);
    private EaWebAccess? _eaWebAccessCache;

    internal void InvalidateEaWebAccessCache() => _eaWebAccessCache = null;

    private async Task<EaWebAccess?> ReadEaFriendsAccessAsync(CancellationToken ct)
    {
        if (await _store.GetStorefrontAccountAsync("EA", ct) is not { } account)
        {
            _eaWebAccessCache = null;
            return null;
        }
        if (_viewModel.AccountLibraryNeedsReconnect("EA")
            || await _store.GetPreferenceAsync(Infrastructure.LibraryStore.AccountLibraryReconnectKey("EA"), ct) == "true")
            throw new ProviderConnectionRequiredException("Vuelve a conectar EA.");
        if (_connectingAccount) throw new InvalidOperationException("Conexión en curso.");

        await _eaWebAccessGate.WaitAsync(ct);
        try
        {
            if (_eaWebAccessCache is { } cached
                && string.Equals(cached.AccountId, account.AccountId, StringComparison.OrdinalIgnoreCase)
                && cached.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
                return cached;

            var fresh = await RunOnUiAsync(() => CreateSavedStoreSessionReader().ReadEaWebAccessAsync(account.AccountId, ct));
            _eaWebAccessCache = fresh;
            return fresh;
        }
        finally
        {
            _eaWebAccessGate.Release();
        }
    }

    private readonly SemaphoreSlim _rockstarBearerGate = new(1, 1);
    private string? _rockstarBearerCache;
    private DateTimeOffset _rockstarBearerExpiresAtUtc;

    internal void InvalidateRockstarBearerCache()
    {
        _rockstarBearerCache = null;
        _rockstarBearerExpiresAtUtc = default;
    }

    private async Task<string?> ReadRockstarConnectionsBearerTokenAsync(bool forceRefresh, CancellationToken ct)
    {
        var hasConnection = await _store.GetStorefrontAccountAsync("Rockstar", ct) is not null;
        if (hasConnection && (_viewModel.AccountLibraryNeedsReconnect("Rockstar")
            || await _store.GetPreferenceAsync(Infrastructure.LibraryStore.AccountLibraryReconnectKey("Rockstar"), ct) == "true"))
            throw new ProviderConnectionRequiredException("Vuelve a conectar Rockstar Games.");
        if (_connectingAccount) throw new InvalidOperationException("Conexión en curso.");

        var webProfilesRoot = Infrastructure.AppDataPaths.WebProfilesFor(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        var profilePath = Services.Storefronts.StorefrontSessionManager.ProfilePath("Rockstar", "library-sign-in", webProfilesRoot);
        if (!hasConnection && !Directory.Exists(profilePath))
        {
            InvalidateRockstarBearerCache();
            return null;
        }

        await _rockstarBearerGate.WaitAsync(ct);
        try
        {
            if (!forceRefresh && _rockstarBearerCache is not null && _rockstarBearerExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(1))
                return _rockstarBearerCache;

            var fresh = await RunOnUiAsync(() => CreateSavedStoreSessionReader().ReadRockstarBearerTokenAsync(ct, forceRefresh));
            if (string.IsNullOrWhiteSpace(fresh))
            {
                InvalidateRockstarBearerCache();
                if (hasConnection) throw new ProviderConnectionRequiredException("Vuelve a conectar Rockstar Games.");
                return null;
            }

            var (_, _, exp) = RockstarFriendSource.ParseJwtMetadata(fresh);
            _rockstarBearerCache = fresh;
            _rockstarBearerExpiresAtUtc = exp ?? DateTimeOffset.UtcNow.AddMinutes(5);
            return fresh;
        }
        finally
        {
            _rockstarBearerGate.Release();
        }
    }

    private readonly SemaphoreSlim _ubisoftSessionGate = new(1, 1);
    private Services.AccountLibraries.UbisoftWebSession? _ubisoftSessionCache;

    internal void InvalidateUbisoftSessionCache() => _ubisoftSessionCache = null;

    internal async Task SaveUbisoftSessionAsync(Services.AccountLibraries.UbisoftWebSession session, CancellationToken ct)
    {
        _ubisoftSessionCache = session;
        try { await new Services.AccountLibraries.UbisoftSessionStore(_store).SaveAsync(session, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { AppDiagnosticsLog.Warning("UbisoftSession", "Failed to save Ubisoft session", error); }
    }

    internal async Task InvalidateUbisoftSessionAsync(CancellationToken ct)
    {
        await _ubisoftSessionGate.WaitAsync(ct);
        try
        {
            _ubisoftSessionCache = null;
            await new Services.AccountLibraries.UbisoftSessionStore(_store).ClearAsync(ct);
            AppDiagnosticsLog.Info("UbisoftSession", "Invalidated cached Ubisoft session for WebView2 fallback");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { AppDiagnosticsLog.Warning("UbisoftSession", "Failed to clear Ubisoft session", error); }
        finally { _ubisoftSessionGate.Release(); }
    }

    private async Task<Services.AccountLibraries.UbisoftWebSession?> ReadUbisoftFriendsSessionAsync(CancellationToken ct)
    {
        if (await _store.GetStorefrontAccountAsync("Ubisoft", ct) is not { } account)
        {
            _ubisoftSessionCache = null;
            return null;
        }
        if (_viewModel.AccountLibraryNeedsReconnect("Ubisoft")
            || await _store.GetPreferenceAsync(Infrastructure.LibraryStore.AccountLibraryReconnectKey("Ubisoft"), ct) == "true")
            throw new ProviderConnectionRequiredException("Vuelve a conectar Ubisoft Connect.");
        if (_connectingAccount) throw new InvalidOperationException("Conexión en curso.");

        await _ubisoftSessionGate.WaitAsync(ct);
        try
        {
            var nowUtc = DateTimeOffset.UtcNow;
            if (_ubisoftSessionCache is { } cached
                && string.Equals(cached.UserId, account.AccountId, StringComparison.OrdinalIgnoreCase)
                && (cached.IsTicketFresh(nowUtc, TimeSpan.FromMinutes(2)) || !string.IsNullOrWhiteSpace(cached.RememberMeTicket)))
                return cached;

            var stored = await new Services.AccountLibraries.UbisoftSessionStore(_store).GetAsync(ct);
            if (stored is not null
                && string.Equals(stored.UserId, account.AccountId, StringComparison.OrdinalIgnoreCase)
                && (stored.IsTicketFresh(nowUtc, TimeSpan.FromMinutes(2)) || !string.IsNullOrWhiteSpace(stored.RememberMeTicket)))
            {
                _ubisoftSessionCache = stored;
                return stored;
            }

            var fresh = await RunOnUiAsync(() => CreateSavedStoreSessionReader().ReadUbisoftSessionAsync(account.AccountId, ct));
            await SaveUbisoftSessionAsync(fresh, ct);
            return fresh;
        }
        finally
        {
            _ubisoftSessionGate.Release();
        }
    }

    private Services.Authentication.SavedStoreSessionReader CreateSavedStoreSessionReader()
    {
        var webProfilesRoot = Infrastructure.AppDataPaths.WebProfilesFor(Path.GetDirectoryName(Path.GetFullPath(_store.DatabasePath))!);
        return new Services.Authentication.SavedStoreSessionReader(() => new System.Windows.Interop.WindowInteropHelper(this).Handle, webProfilesRoot);
    }

    // ---- a notice when a friend starts playing ----

    private void FriendPresenceChanged(FriendEntry friend, FriendAvailability before)
    {
        // nothing at the first read (the states were unknown), and one notice per friend every ten minutes at most
        if (!_friendsNotify || before == FriendAvailability.Unknown || before == FriendAvailability.Playing || !friend.IsPlaying) return;
        var now = DateTimeOffset.UtcNow;
        if (_friendNotifiedAt.TryGetValue(friend.PersonId, out var last) && now - last < TimeSpan.FromMinutes(10)) return;
        _friendNotifiedAt[friend.PersonId] = now;
        _viewModel.Notifications.Enqueue(new InAppNotification("friend:" + friend.PersonId + ":" + friend.GameTitle, InAppNotificationKind.Notice,
            LocalizationService.FormatKey("FriendsNoticePlaying", friend.Name), friend.GameTitle, friend.LinkedGameId), now);
    }

    internal async void FriendsNotifications_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingFriendsSettings || !IsLoaded) return;
        _friendsNotify = FriendsNotificationsToggle.IsChecked == true;
        try { await _store.SetPreferenceAsync(FriendsNotificationPreference, _friendsNotify ? "true" : "false", _exitCancellation.Token); }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { }
    }

    // ---- the platforms in Settings › Friends ----

    internal void FriendsOpenConnections_Click(object sender, RoutedEventArgs e) => _viewModel.NavigateCommand.Execute(3);

    internal async void FriendsProviderEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string provider } check) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => RunFriendChangeAsync(() => _viewModel.Friends.SetProviderEnabledAsync(provider, check.IsChecked == true)), "Friends");
    }

    internal async void FriendsProviderConnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var (loginUri, isCallback) = provider switch
        {
            FriendProviders.Xbox => (XboxAuthorization.LoginUri, (Func<Uri, bool>)(uri => XboxAuthorization.TryGetCode(uri, out _))),
            FriendProviders.PlayStation => (PlayStationAuthorization.LoginUri, uri => PlayStationAuthorization.TryGetCode(uri, out _)),
            FriendProviders.Rockstar => (RockstarAuthorization.LoginUri, _ => false),
            _ => (null, null)
        };
        if (loginUri is null || isCallback is null) return;
        var window = new FriendsSignInWindow(provider, loginUri, isCallback);
        PrepareAuthDialog(window, provider);
        if (window.ShowDialog() != true) return;
        try
        {
            if (provider == FriendProviders.Xbox && window.AuthorizationCallback is { } callback && XboxAuthorization.TryGetCode(callback, out var code))
                await _xboxFriends!.ConnectAsync(code, _exitCancellation.Token);
            else if (provider == FriendProviders.PlayStation && window.AuthorizationCallback is { } psCallback && PlayStationAuthorization.TryGetCode(psCallback, out var psCode))
                await _playStationFriends!.ConnectWithCodeAsync(psCode, _exitCancellation.Token);
            else if (provider == FriendProviders.PlayStation && window.SessionCookie is { } psCookie)
                await _playStationFriends!.ConnectWithNpssoAsync(psCookie, _exitCancellation.Token);
            else if (provider == FriendProviders.Rockstar && window.SessionCookie is { } rockstarCookie)
                await _rockstarFriends!.ConnectWithBearerTokenAsync(rockstarCookie, _exitCancellation.Token);
            else throw new System.Net.Http.HttpRequestException();
            await _viewModel.Friends.RefreshAsync();
        }
        catch (OperationCanceledException) when (_exitCancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is System.Net.Http.HttpRequestException or System.Text.Json.JsonException or InvalidOperationException
            or System.Security.Cryptography.CryptographicException or KeyNotFoundException)
        {
            DialogService.Show(this, LocalizationService.FormatKey("FriendsConnectFailed", FriendProviders.DisplayName(provider)),
                LocalizationService.TranslateKey("FriendsTitle"), AppDialogButtons.OK, AppDialogKind.Warning);
        }
    }

    internal async void FriendsProviderDisconnect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string provider }) return;
        var name = FriendProviders.DisplayName(provider);
        if (!DialogService.Confirm(this, LocalizationService.FormatKey("FriendsDisconnectConfirm", name), LocalizationService.TranslateKey("FriendsTitle"),
            LocalizationService.TranslateKey("FriendsDisconnectAccount"))) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => RunFriendChangeAsync(async () =>
        {
            if (provider == FriendProviders.Xbox) await _xboxFriends!.DisconnectAsync(_exitCancellation.Token);
            else if (provider == FriendProviders.PlayStation) await _playStationFriends!.DisconnectAsync(_exitCancellation.Token);
            else if (provider == FriendProviders.Rockstar) await _rockstarFriends!.DisconnectAsync(_exitCancellation.Token);
            await _viewModel.Friends.ForgetAsync(provider);
            _viewModel.Friends.SourceDisconnected(provider);
        }), "Friends", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    internal async void FriendsForget_Click(object sender, RoutedEventArgs e)
    {
        if (!DialogService.Confirm(this, LocalizationService.TranslateKey("FriendsForgetConfirm"), LocalizationService.TranslateKey("FriendsTitle"),
            LocalizationService.TranslateKey("FriendsForget"))) return;
        await AppDiagnosticsLog.RunSafelyAsync(() => RunFriendChangeAsync(async () =>
        {
            await _viewModel.Friends.ForgetAsync();
            _ = _viewModel.Friends.RefreshAsync();
        }), "Friends", _viewModel.SetStatusMessage, _exitCancellation.Token);
    }

    internal async void FriendsRestoreHidden_Click(object sender, RoutedEventArgs e) =>
        await AppDiagnosticsLog.RunSafelyAsync(() => RunFriendChangeAsync(() => _viewModel.Friends.RestoreHiddenAsync()), "Friends");

    internal void UpdateFriendsActivity()
    {
        if (_viewModel?.Friends is not { } friends) return;
        var desktopShown = IsVisible && WindowState != WindowState.Minimized;
        var consoleShown = _controllerWindow is { IsVisible: true } console && console.WindowState != WindowState.Minimized;
        friends.SetActive(desktopShown || consoleShown || _gameOverlay?.ShowsFriends == true);
    }

    // ---- collapsed and expanded ----

    private void SetDesktopFriendsExpanded(bool expanded)
    {
        _desktopFriendsExpanded = expanded;
        DesktopFriendsColumn.Width = new GridLength(expanded ? DesktopFriendsExpandedWidth : DesktopFriendsCollapsedWidth);
        DesktopFriendsCollapsed.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        DesktopFriendsExpanded.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        FriendDetailPopup.IsOpen = false;
    }

    private void DesktopFriendsToggle_Click(object sender, RoutedEventArgs e)
    {
        CloseFriendHoverPreview();
        SetDesktopFriendsExpanded(!_desktopFriendsExpanded);
        if (_desktopFriendsExpanded) DesktopFriendsSearchInput.Focus();
        else DesktopFriendsExpandButton.Focus();
    }

    // Like the sidebar at the left, a short pull on the edge switches the panel between its two widths: to the left opens it.
    private void DesktopFriendsResize_DragStarted(object sender, DragStartedEventArgs e)
    {
        _desktopFriendsDragStartX = Mouse.GetPosition(this).X;
        _desktopFriendsDragStartExpanded = _desktopFriendsExpanded;
    }

    private void DesktopFriendsResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var pull = _desktopFriendsDragStartX - Mouse.GetPosition(this).X;
        var expand = DesktopFriendsDragExpands(_desktopFriendsDragStartExpanded, pull);
        if (expand != _desktopFriendsExpanded) SetDesktopFriendsExpanded(expand);
    }

    internal static bool DesktopFriendsDragExpands(bool startExpanded, double pullToLeft) =>
        startExpanded ? pullToLeft > -DesktopFriendsDragThreshold : pullToLeft >= DesktopFriendsDragThreshold;

    private void DesktopFriendsRefresh_Click(object sender, RoutedEventArgs e) => _ = _viewModel.Friends.RefreshAsync();

    private void DesktopFriendsSettings_Click(object sender, RoutedEventArgs e) => OpenFriendsSettings();

    private void OpenFriendsSettings()
    {
        FriendDetailPopup.IsOpen = false;
        MainPages.SelectedItem = SettingsTab;
        SettingsCategoryList.SelectedItem = SettingsCategoryList.Items.OfType<ListBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, "friends", StringComparison.Ordinal));
    }

    // ---- search ----

    private void DesktopFriendsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = DesktopFriendsSearchInput.Text;
        DesktopFriendsSearchPlaceholder.Visibility = search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Predicate<object>? filter = string.IsNullOrWhiteSpace(search) ? null : item => item is FriendEntry friend && friend.Matches(search);
        foreach (var list in new[] { _viewModel.Friends.PlayingFriends, _viewModel.Friends.OnlineFriends, _viewModel.Friends.OfflineFriends })
            CollectionViewSource.GetDefaultView(list).Filter = filter;
    }

    // ---- a friend's card ----

    internal void DesktopFriendRow_Click(object sender, RoutedEventArgs e)
    {
        CloseFriendHoverPreview();
        if (sender is not FrameworkElement { Tag: FriendEntry friend } row) return;
        if (FriendDetailPopup.IsOpen && ReferenceEquals(_friendDetail, friend)) { FriendDetailPopup.IsOpen = false; return; }
        ShowFriendDetail(friend, row);
    }

    private void ShowFriendDetail(FriendEntry friend, FrameworkElement anchor)
    {
        _friendDetail = friend;
        FriendDetailContent.DataContext = friend;
        RefreshFriendDetailButtons();
        FriendDetailPopup.PlacementTarget = anchor;
        FriendDetailPopup.IsOpen = true;
    }

    private void RefreshFriendDetailButtons()
    {
        if (_friendDetail is not { } friend) return;
        FriendDetailNicknameButton.Content = LocalizationService.TranslateKey(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname");
        FriendDetailFavoriteButton.Content = LocalizationService.TranslateKey(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite");
        FriendDetailJoinButton.IsEnabled = _viewModel.Friends.TotalCount > 1;
        if (friend.LinkedGameId is { } gameId && _viewModel.FindLibraryGame(gameId) is { } game)
            FriendDetailGameButton.Content = new TextBlock { Text = LocalizationService.FormatKey("FriendsOpenGame", game.Title), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 290 };
        FriendDetailCompareLibraryButton.Visibility = friend.Accounts.Any(account => account.Provider == FriendProviders.Steam)
            ? Visibility.Visible : Visibility.Collapsed;

        // achievements can be compared in the Steam game the friend is playing, when it is in the library
        var target = FriendAchievementTarget(friend);
        FriendDetailAchievements.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        FriendDetailCompareText.Visibility = Visibility.Collapsed;
        FriendDetailCompareButton.IsEnabled = true;
        if (target is { } found)
            FriendDetailCompareButton.Content = new TextBlock { Text = LocalizationService.FormatKey("FriendsCompareAchievements", found.Game.Title), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 290 };
    }

    private (FriendAccountEntry Account, Models.Game Game, Models.GameCopy Copy, uint AppId)? FriendAchievementTarget(FriendEntry friend)
    {
        if (friend.Accounts.FirstOrDefault(account => account.Provider == FriendProviders.Steam) is not { } steam
            || steam.LinkedGameId is not { } gameId || _viewModel.FindLibraryGame(gameId) is not { } game
            || game.SourceCopies.FirstOrDefault(copy => copy.Store == "Steam") is not { } copy
            || !uint.TryParse(copy.ExternalId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var appId)) return null;
        return (steam, game, copy, appId);
    }

    private async void FriendDetailCompare_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend || FriendAchievementTarget(friend) is not { } target
            || _viewModel.Friends.Source(FriendProviders.Steam) is not SteamFriendSource steam) return;
        FriendDetailCompareButton.IsEnabled = false;
        FriendDetailCompareText.Text = LocalizationService.TranslateKey("FriendsCompareReading");
        FriendDetailCompareText.Visibility = Visibility.Visible;
        try
        {
            var theirs = await steam.GetFriendAchievementsAsync(target.Account.ExternalId, target.AppId, _exitCancellation.Token);
            var summaries = await _viewModel.AchievementReads.GetCardSummariesAsync(_exitCancellation.Token);
            var mine = summaries.TryGetValue(target.Copy.Id, out var own) && own.Total > 0 ? own : ((int Unlocked, int Total, double Percent)?)null;
            if (!ReferenceEquals(_friendDetail, friend)) return;
            FriendDetailCompareText.Text = theirs is not { } friendCount
                ? LocalizationService.TranslateKey("FriendsCompareHidden")
                : mine is { } myCount
                    ? LocalizationService.FormatKey("FriendsCompareResult", target.Account.DisplayName, friendCount.Unlocked, friendCount.Total, myCount.Unlocked, myCount.Total)
                    : LocalizationService.FormatKey("FriendsCompareTheirs", target.Account.DisplayName, friendCount.Unlocked, friendCount.Total);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { FriendDetailCompareText.Text = LocalizationService.TranslateKey("FriendsCompareHidden"); }
        finally { FriendDetailCompareButton.IsEnabled = true; }
    }

    private void FriendDetailCompareLibrary_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is { } friend) OpenFriendLibraryComparison(friend, FriendDetailPopup.PlacementTarget as FrameworkElement);
    }

    private void OpenFriendLibraryComparison(FriendEntry friend, FrameworkElement? opener)
    {
        if (friend.Accounts.FirstOrDefault(account => account.Provider == FriendProviders.Steam) is not { } account
            || _viewModel.Friends.Source(FriendProviders.Steam) is not SteamFriendSource steam) return;

        FriendDetailPopup.IsOpen = false;
        ShowDesktopBlurredDialog(new DesktopSteamLibraryComparisonWindow(this, steam, friend, account,
            _viewModel.Friends.Friends, _viewModel.AllLibraryGames, _exitCancellation.Token));
        opener?.Focus();
    }

    private void FriendDetailPopup_Closed(object? sender, EventArgs e) => _friendDetail = null;

    private void FriendDetailOpenGame_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail?.LinkedGameId is { } id) OpenFriendGame(id);
    }

    private void OpenFriendGame(long gameId)
    {
        FriendDetailPopup.IsOpen = false;
        if (_viewModel.FindLibraryGame(gameId) is { } game) _viewModel.SelectLibraryGameCommand.Execute(game);
    }

    private void FriendDetailChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FriendAccountEntry account }) OpenFriendChat(account);
    }

    private void OpenFriendChat(FriendAccountEntry account)
    {
        if (account.ChatUri is not { } chat) return;
        if (account.Provider != FriendProviders.Steam)
        {
            OpenFriendAddress(chat);
            return;
        }

        FriendDetailPopup.IsOpen = false;
        new SteamFriendChatWindow(this, _viewModel, account).ShowDialog();
    }

    private void FriendDetailProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FriendAccountEntry { ProfileUri: { } profile } }) OpenFriendAddress(profile);
    }

    private void OpenFriendAddress(Uri address)
    {
        // only the platforms' web pages and Steam's own client
        if (address.Scheme != Uri.UriSchemeHttps && address.Scheme != "steam") return;
        try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("FriendsOpenFailed")); }
    }

    private async void FriendDetailSeparate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FriendAccountEntry account }) return;
        FriendDetailPopup.IsOpen = false;
        await AppDiagnosticsLog.RunSafelyAsync(() => RunFriendChangeAsync(() => _viewModel.Friends.SeparateAsync(account.AccountId)), "Friends");
    }

    private async void FriendDetailNickname_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend) return;
        FriendDetailPopup.IsOpen = false;
        await AppDiagnosticsLog.RunSafelyAsync(() => EditFriendNicknameAsync(friend), "Friends");
    }

    private async Task EditFriendNicknameAsync(FriendEntry friend)
    {
        var nickname = DialogService.PromptText(this, LocalizationService.FormatKey("FriendsNicknamePrompt", friend.PrimaryName),
            LocalizationService.TranslateKey("FriendsNicknameCaption"), friend.Nickname ?? "", 40);
        if (nickname is null) return;
        await RunFriendChangeAsync(() => _viewModel.Friends.SetNicknameAsync(friend.PersonId, nickname));
    }

    private async void FriendDetailAvatar_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend) return;
        FriendDetailPopup.IsOpen = false;
        await AppDiagnosticsLog.RunSafelyAsync(() => EditFriendAvatarAsync(friend), "Friends");
    }

    private async Task EditFriendAvatarAsync(FriendEntry friend)
    {
        var result = FriendAvatarPickerDialog.Show(this, _store, friend);
        if (result is null) return;

        if (result.ResetToPlatform)
        {
            await RunFriendChangeAsync(() => _viewModel.Friends.SetCustomAvatarAsync(friend.PersonId, null));
            return;
        }

        if (result.SelectedBytes is { Length: > 0 } bytes)
        {
            var savedPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveBytesAsync(
                _store, friend.PersonId, bytes, result.Extension ?? ".png", friend.CustomAvatarPath, _exitCancellation.Token);
            await RunFriendChangeAsync(() => _viewModel.Friends.SetCustomAvatarAsync(friend.PersonId, savedPath));
        }
        else if (!string.IsNullOrWhiteSpace(result.SourceFilePath) && File.Exists(result.SourceFilePath))
        {
            var savedPath = await LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.SaveFileAsync(
                _store, friend.PersonId, result.SourceFilePath, friend.CustomAvatarPath, _exitCancellation.Token);
            await RunFriendChangeAsync(() => _viewModel.Friends.SetCustomAvatarAsync(friend.PersonId, savedPath));
        }
    }

    private async void FriendDetailFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend) return;
        await AppDiagnosticsLog.RunSafelyAsync(async () =>
        {
            await RunFriendChangeAsync(() => _viewModel.Friends.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite));
            RefreshFriendDetailButtons();
        }, "Friends");
    }

    private void FriendDetailJoin_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        AddFriendJoinItems(menu.Items, friend);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void AddFriendJoinItems(ItemCollection items, FriendEntry friend)
    {
        foreach (var other in _viewModel.Friends.Friends.Where(other => other.PersonId != friend.PersonId)
            .OrderBy(other => other.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var target = other;
            var item = new CompactMenuItem(other.Name + "  ·  " + string.Join(", ", other.Providers.Select(FriendProviders.DisplayName)), "\uE77B");
            item.Click += async (_, _) =>
            {
                FriendDetailPopup.IsOpen = false;
                await RunFriendChangeAsync(() => _viewModel.Friends.MergeAsync(friend.PersonId, target.PersonId));
            };
            items.Add(item);
        }
    }

    // ---- the menu of a friend ----

    internal void DesktopFriendRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FriendEntry friend } row || row.ContextMenu is not { } menu) { e.Handled = true; return; }
        menu.Items.Clear();
        menu.Items.Add(FriendMenuItem(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname", "\uE70F", () => _ = EditFriendNicknameAsync(friend)));
        if (friend.HasNickname)
            menu.Items.Add(FriendMenuItem("FriendsRemoveNickname", "\uE711", () => _ = RunFriendChangeAsync(() => _viewModel.Friends.SetNicknameAsync(friend.PersonId, null))));
        menu.Items.Add(FriendMenuItem("FriendsSetAvatar", "\uE8B9", () => _ = EditFriendAvatarAsync(friend)));
        if (friend.HasCustomAvatar)
            menu.Items.Add(FriendMenuItem("FriendsResetAvatar", "\uE7A7", () => _ = RunFriendChangeAsync(() => _viewModel.Friends.SetCustomAvatarAsync(friend.PersonId, null))));
        menu.Items.Add(FriendMenuItem(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite",
            friend.IsFavorite ? "\uE735" : "\uE734",
            () => _ = RunFriendChangeAsync(() => _viewModel.Friends.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite))));
        if (friend.LinkedGameId is { } gameId && _viewModel.FindLibraryGame(gameId) is { } game)
        {
            var open = new CompactMenuItem(LocalizationService.FormatKey("FriendsOpenGame", game.Title), "\uE7FC");
            open.Click += (_, _) => OpenFriendGame(gameId);
            menu.Items.Add(open);
        }
        var hasSteam = friend.Accounts.Any(account => account.Provider == FriendProviders.Steam);
        if (hasSteam || friend.Accounts.Any(account => account.ChatUri is not null || account.ProfileUri is not null))
            menu.Items.Add(new Separator { Style = (Style)FindResource("ContextMenuSeparator") });
        if (hasSteam)
            menu.Items.Add(FriendMenuItem("FriendsCompareLibrary", "\uE8FD", () => OpenFriendLibraryComparison(friend, row)));
        foreach (var account in friend.Accounts)
        {
            if (account.ChatUri is not null)
            {
                var item = new CompactMenuItem(LocalizationService.FormatKey("FriendsOpenChatOn", account.ProviderName), "\uE8BD");
                item.Click += (_, _) => OpenFriendChat(account);
                menu.Items.Add(item);
            }
            if (account.ProfileUri is { } profile)
            {
                var item = new CompactMenuItem(LocalizationService.FormatKey("FriendsOpenProfile", account.ProviderName), "\uE77B");
                item.Click += (_, _) => OpenFriendAddress(profile);
                menu.Items.Add(item);
            }
        }
        if (_viewModel.Friends.TotalCount > 1)
        {
            menu.Items.Add(new Separator { Style = (Style)FindResource("ContextMenuSeparator") });
            var join = new CompactMenuItem(LocalizationService.TranslateKey("FriendsJoinWith"), "\uE71B");
            AddFriendJoinItems(join.Items, friend);
            menu.Items.Add(join);
        }
        if (friend.HasSeveralAccounts)
            foreach (var account in friend.Accounts)
            {
                var separate = new CompactMenuItem(LocalizationService.FormatKey("FriendsSeparate", account.ProviderName), "\uE8D8");
                separate.Click += async (_, _) => await RunFriendChangeAsync(() => _viewModel.Friends.SeparateAsync(account.AccountId));
                menu.Items.Add(separate);
            }
        menu.Items.Add(new Separator { Style = (Style)FindResource("ContextMenuSeparator") });
        menu.Items.Add(FriendMenuItem("FriendsHideFromList", "\uE738", () => _ = HideFriendAsync(friend)));
    }

    private async Task HideFriendAsync(FriendEntry friend)
    {
        if (!DialogService.Confirm(this, LocalizationService.FormatKey("FriendsHideConfirm", friend.Name),
            LocalizationService.TranslateKey("FriendsTitle"), LocalizationService.TranslateKey("FriendsHideAction"))) return;
        FriendDetailPopup.IsOpen = false;
        await RunFriendChangeAsync(() => _viewModel.Friends.HideAsync(friend.PersonId));
    }

    private static MenuItem FriendMenuItem(string key, string glyph, Action action)
    {
        var item = new CompactMenuItem(LocalizationService.TranslateKey(key), glyph);
        item.Click += (_, _) => action();
        return item;
    }

    private async Task RunFriendChangeAsync(Func<Task> change)
    {
        try { await change(); }
        catch (Exception error) when (error is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("FriendsChangeFailed")); }
    }
}
