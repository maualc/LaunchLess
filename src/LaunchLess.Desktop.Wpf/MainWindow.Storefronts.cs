using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Storefronts;
using System.Diagnostics;
using System.Windows;

namespace LaunchLess.Desktop;

public partial class MainWindow
{
    private StorefrontSessionManager _storefrontSessions = null!;
    private StorefrontBrowserView _storefrontView = null!;

    private void InitializeStorefronts()
    {
        _storefrontSessions = new(_store);
        _storefrontView = new(_storefrontSessions);
        DesktopStorefrontHost.Children.Add(_storefrontView);
    }

    private async Task OpenStorefrontAsync(string provider, Uri? destination = null, bool signIn = false)
    {
        if (_controllerWindow is { } controller) await controller.OpenStorefrontAsync(provider, destination, signIn);
        else
        {
            _viewModel.NavigateCommand.Execute(5);
            await _storefrontView.OpenAsync(provider, destination, signIn);
            _storefrontView.ActivatePresentation();
        }
    }

    private async void OpenStorefronts_Click(object sender, RoutedEventArgs e)
    {
        try { await OpenStorefrontAsync(_storefrontView.SelectedProvider); }
        catch { _viewModel.SetStatusMessage("No se pudieron abrir las tiendas. Comprueba WebView2 y vuelve a intentarlo."); }
    }

    private bool _connectingAccount;

    internal Window PrepareAuthDialog(Window dialog, string providerLabel)
    {
        if (_controllerWindow is { IsVisible: true } console)
            Presentation.ConsoleAuthBrowserHost.Attach(dialog, console, providerLabel);
        else
            dialog.Owner = this;
        return dialog;
    }

    private async Task<bool> ConnectProviderAsync(string provider, bool manualCode = false, bool changeAccount = false, Action<string>? progress = null)
    {
        if (_connectingAccount) return false;
        _connectingAccount = true;
        try
        {
            StorefrontValidation? validation = null;
            if (provider == "Steam")
            {
                var dialog = new SteamAuthenticationWindow(_steamApi, _exitCancellation.Token);
                PrepareAuthDialog(dialog, "Steam");
                if (dialog.ShowDialog() == true && dialog.VerifiedSession is { } steam)
                    validation = new() { Provider = provider, AccountId = steam.Candidate.AccountId, DisplayName = steam.Candidate.DisplayName, Steam = steam };
            }
            else if (provider == "Epic")
            {
                var dialog = new EpicAuthenticationWindow(_viewModel.EpicApi, _exitCancellation.Token, manualCode: manualCode, changeAccount: changeAccount);
                PrepareAuthDialog(dialog, "Epic Games");
                if (dialog.ShowDialog() == true && dialog.AuthenticationResult is { } epic)
                    validation = new() { Provider = provider, AccountId = epic.Session.AccountId, DisplayName = epic.Session.DisplayName, Epic = epic };
            }
            else if (Services.AccountLibraries.StoreAccountLibraryReader.Supports(provider))
            {
                if (changeAccount) await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                var dialog = new StoreAccountWindow(provider, autoImport: true, forceSignIn: changeAccount);
                PrepareAuthDialog(dialog, Services.Storefronts.ConnectionProviderRegistry.Find(provider)?.Name ?? provider);
                dialog.ProgressChanged += message => progress?.Invoke(message);
                if (dialog.ShowDialog() == true && dialog.Result is { } library)
                    validation = provider == "GOG"
                        ? new() { Provider = provider, AccountId = library.AccountId, DisplayName = library.DisplayName, Gog = library }
                        : new()
                        {
                            Provider = provider,
                            AccountId = library.AccountId,
                            DisplayName = library.DisplayName,
                            AccountLibrary = library,
                            UbisoftSession = dialog.CapturedUbisoftSession,
                            BattleNetCookies = dialog.CapturedBattleNetCookies
                        };
                else if (dialog.RequiresReauthentication)
                {
                    await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                    progress?.Invoke("ReauthenticationRequired");
                }
            }
            else if (provider == "Xbox")
            {
                if (changeAccount) await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                var dialog = new XboxAuthenticationWindow(changeAccount: changeAccount);
                PrepareAuthDialog(dialog, "Xbox");
                if (dialog.ShowDialog() == true && dialog.Snapshot is { } xboxLibrary && dialog.StoredSession is { } xboxSession)
                {
                    if (dialog.ActiveSession is { } activeXbox) CacheXboxSession(activeXbox);
                    validation = new()
                    {
                        Provider = provider,
                        AccountId = xboxLibrary.AccountId,
                        DisplayName = xboxLibrary.DisplayName,
                        AccountLibrary = xboxLibrary,
                        XboxSession = xboxSession
                    };
                }
            }
            else if (provider == "Itch")
            {
                if (changeAccount) await _viewModel.MarkAccountLibraryReconnectRequiredAsync(provider, _exitCancellation.Token);
                var existingItch = await new Services.AccountLibraries.ItchSessionStore(_store).GetAsync(_exitCancellation.Token);
                var dialog = new ItchAuthenticationWindow(defaultWindowsOnly: existingItch?.WindowsOnly ?? true);
                PrepareAuthDialog(dialog, "itch.io");
                if (dialog.ShowDialog() == true && dialog.Snapshot is { } itchLibrary && dialog.StoredSession is { } itchSession)
                {
                    validation = new()
                    {
                        Provider = provider,
                        AccountId = itchLibrary.AccountId,
                        DisplayName = itchLibrary.DisplayName,
                        AccountLibrary = itchLibrary,
                        ItchSession = itchSession
                    };
                }
            }
            else if (provider == "Amazon")
            {
                var previousProfile = await _store.GetDownloadEngineProfileAsync("Nile", _exitCancellation.Token);
                try
                {
                    var dialog = new AmazonAuthenticationWindow(_store);
                    PrepareAuthDialog(dialog, "Amazon Games");
                    if (dialog.ShowDialog() != true || dialog.Snapshot is not { } snapshot || dialog.ProtectedProfile is not { } profile)
                        return false;
                    try
                    {
                        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
                        await _viewModel.ActivateAmazonLibraryAsync(snapshot, profile, previousProfile, _exitCancellation.Token);
                    }
                    finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(profile); }
                    return true;
                }
                finally { if (previousProfile is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(previousProfile); }
            }
            if (validation is null) return false;
            if (provider == "EA") InvalidateEaWebAccessCache();
            if (provider == "Ubisoft") InvalidateUbisoftSessionCache();
            if (provider == "Rockstar") InvalidateRockstarBearerCache();
            if (provider == "Xbox" && validation.XboxSession is null) InvalidateXboxSessionCache();
            await ActivateStorefrontAccountAsync(validation, progress);
            if (_viewModel.Friends is not null && Services.Friends.FriendProviders.All.Contains(validation.Provider))
                _ = RefreshFriendsAfterConnectionAsync();
            return true;
        }
        finally { _connectingAccount = false; }
    }

    private async Task RefreshFriendsAfterConnectionAsync()
    {
        try
        {
            await Task.Delay(2000, _exitCancellation.Token);
            if (_viewModel.Friends is { } friends && !_connectingAccount)
                await friends.RefreshAsync();
        }
        catch (OperationCanceledException) { }
    }

    internal async void ConnectEpicWithCode_Click(object sender, RoutedEventArgs e)
    {
        try { await ConnectProviderAsync("Epic", manualCode: true); }
        catch { _viewModel.SetStatusMessage("No se pudo completar el acceso de Epic con código. La conexión anterior se conserva."); }
    }

    private async Task ActivateStorefrontAccountAsync(StorefrontValidation validation, Action<string>? connectionProgress = null)
    {
        await using var attempt = _storeAuthenticationCoordinator.TryBegin(validation.Provider, _exitCancellation.Token)
            ?? throw new InvalidOperationException("Ya hay una conexión de esta tienda en curso.");
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(attempt.Token);
        var previous = await _store.CaptureStorefrontConnectionAsync(validation.Provider, attempt.Token);
        try
        {
            if (validation.Steam is { } steam)
            {
                var report = await _viewModel.ActivateSteamWebSessionAsync(steam, attempt.Token);
                if (_viewModel.Friends is { } friends)
                {
                    friends.ResetProviderForReconnect(Services.Friends.FriendProviders.Steam);
                    _ = friends.RefreshAsync();
                }
                var total = await _viewModel.CompleteSteamWebImportAsync(report, attempt.Token, connectionProgress);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Steam", total, attempt.Token);
            }
            else if (validation.Epic is { } epic)
            {
                await _viewModel.ActivateEpicSessionAsync(epic, attempt.Token);
                if (_viewModel.Friends is { } friends)
                {
                    friends.ResetProviderForReconnect(Services.Friends.FriendProviders.Epic);
                    _ = friends.RefreshAsync();
                }
                if (await _viewModel.SyncEpicAsync(attempt.Token, epic.Items, connectionProgress) is not { } total)
                    throw new InvalidOperationException("La cuenta se guardó, pero la biblioteca Epic no se pudo actualizar. Reintenta la activación.");
                await _syncCoordinator.RecordManualLibrarySuccessAsync("Epic", total, attempt.Token);
            }
            else if (validation.Gog is { } gog)
            {
                await _viewModel.ImportAccountLibraryAsync(gog, attempt.Token, throwOnFailure: true);
                await _syncCoordinator.RecordManualLibrarySuccessAsync("GOG", gog.Games.Count, attempt.Token);
            }
            else if (validation.AccountLibrary is { } library)
            {
                await _viewModel.ImportAccountLibraryAsync(library, attempt.Token, throwOnFailure: true);
                if (library.Provider == "Ubisoft" && validation.UbisoftSession is { } ubiSession)
                    await SaveUbisoftSessionAsync(ubiSession, attempt.Token);
                else if (library.Provider == "BattleNet" && validation.BattleNetCookies is { Count: > 0 } bnetCookies)
                    await new Services.AccountLibraries.BattleNetSessionStore(_store).SaveAsync(library.AccountId, bnetCookies, attempt.Token);
                else if (library.Provider == "Xbox" && validation.XboxSession is { } xboxSession)
                    await new Services.AccountLibraries.XboxSessionStore(_store).SaveAsync(xboxSession, attempt.Token);
                else if (library.Provider == "Itch" && validation.ItchSession is { } itchSession)
                    await new Services.AccountLibraries.ItchSessionStore(_store).SaveAsync(itchSession, attempt.Token);
                await _syncCoordinator.RecordManualLibrarySuccessAsync(library.Provider, library.Games.Count, attempt.Token);
            }
        }
        catch
        {
            await _store.RestoreStorefrontConnectionAsync(previous, CancellationToken.None);
            await _viewModel.ReloadStorefrontConnectionAsync(validation.Provider);
            await _viewModel.RefreshConnectionCardsAsync(CancellationToken.None);
            throw;
        }
        await _viewModel.RefreshConnectionCardsAsync(attempt.Token);
        _viewModel.NavigateCommand.Execute(3);
    }

    private async Task DisconnectStorefrontAccountAsync(string provider)
    {
        await using var maintenance = await _syncCoordinator.EnterMaintenanceAsync(_exitCancellation.Token);
        if (provider == "Steam") await _viewModel.DisconnectSteamAsync(_exitCancellation.Token);
        else if (provider == "Epic") await _viewModel.DisconnectEpicAsync();
        else if (provider == "Amazon") await _viewModel.DisconnectAmazonLibraryAsync(_exitCancellation.Token);
        else if (provider is "EA" or "Ubisoft" or "BattleNet" or "Rockstar" or "Xbox" or "Itch")
        {
            if (provider == "EA") InvalidateEaWebAccessCache();
            if (provider == "Ubisoft") InvalidateUbisoftSessionCache();
            if (provider == "Xbox") InvalidateXboxSessionCache();
            if (provider == "Rockstar")
            {
                InvalidateRockstarBearerCache();
                if (_rockstarFriends is not null) await _rockstarFriends.DisconnectAsync(_exitCancellation.Token);
            }
            await _viewModel.DisconnectAccountLibraryAsync(provider, _exitCancellation.Token);
        }
        else
        {
            await _viewModel.DisconnectGogForStorefrontDisconnectAsync(_exitCancellation.Token);
            await _store.DisconnectGogAccountAsync(_exitCancellation.Token);
            _viewModel.MarkGogDisconnected();
            await _viewModel.ReloadStorefrontConnectionAsync(provider);
        }
    }

    private static Task OpenOfficialStoreClientAsync(string provider)
    {
        if (provider == "Xbox" && Services.AccountLibraries.XboxInstalledGameScanner.IsXboxAppInstalled())
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"shell:AppsFolder\\{Services.AccountLibraries.XboxInstalledGameScanner.XboxAppAumid}") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        }

        var launcher = provider switch
        {
            "Steam" => ExternalClientAvailability.FindProtocolExecutable("steam"),
            "Epic" => ExternalClientAvailability.FindProtocolExecutable("com.epicgames.launcher"),
            "EA" => Services.AccountLibraries.InstalledLauncherScanner.FindEaClient(),
            "Ubisoft" => Services.AccountLibraries.UbisoftInstalledGameScanner.FindClient(),
            "Rockstar" => Services.AccountLibraries.InstalledLauncherScanner.FindRockstarLauncher(),
            "BattleNet" => Services.AccountLibraries.BattleNetInstalledGameScanner.FindClient(),
            "Itch" => Services.AccountLibraries.ItchInstalledGameScanner.FindClient(),
            _ => null
        };
        if (!string.IsNullOrWhiteSpace(launcher) && File.Exists(launcher))
        {
            Process.Start(new ProcessStartInfo(launcher)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(launcher) ?? Environment.CurrentDirectory
            })?.Dispose();
            return Task.CompletedTask;
        }

        var downloadPage = ExternalClientAvailability.TryGetClientInfo(provider)?.DownloadUrl.AbsoluteUri
            ?? throw new ArgumentException("Cliente oficial no compatible.", nameof(provider));
        Process.Start(new ProcessStartInfo(downloadPage) { UseShellExecute = true })?.Dispose();
        return Task.CompletedTask;
    }

}
