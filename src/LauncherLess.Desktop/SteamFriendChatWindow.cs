using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using LauncherLess.Desktop.Services.Friends;
using LauncherLess.Desktop.Services.Storefronts;
using LauncherLess.Desktop.ViewModels;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace LauncherLess.Desktop;

internal sealed class SteamFriendChatWindow : Window
{
    private const ulong IndividualSteamIdBase = 76561197960265728;
    private static readonly Uri Community = new("https://steamcommunity.com/");
    private static readonly Uri LaunchPage = new(Community, "updates/chatupdate");
    private static readonly Uri ChatPage = new(Community, "chat/");

    private readonly CancellationTokenSource _lifetime = new();
    private readonly WebView2 _opener = new() { Visibility = Visibility.Hidden };
    private readonly WebView2 _chat = new() { Visibility = Visibility.Hidden };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(16) };
    private IDisposable? _profileLease;

    internal SteamFriendChatWindow(Window owner, MainViewModel viewModel, FriendAccountEntry friend)
    {
        Owner = owner;
        Title = LocalizationService.FormatKey("FriendsSteamChatTitle", friend.DisplayName);
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Width = 1050;
        Height = 760;
        MinWidth = 520;
        MinHeight = 360;

        var surface = new Grid();
        surface.Children.Add(_opener);
        surface.Children.Add(_chat);
        surface.Children.Add(_status);
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_chat, Title);
        SetStatus("FriendsSteamChatLoading");
        Content = DialogWindowAppearance.BrowserSurface(surface, Title, Close);
        DialogWindowAppearance.Apply(this);

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Loaded += async (_, _) => await OpenAsync(viewModel, friend);
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _chat.Dispose();
            _opener.Dispose();
            _profileLease?.Dispose();
            _lifetime.Dispose();
        };
    }

    private async Task OpenAsync(MainViewModel viewModel, FriendAccountEntry friend)
    {
        var ct = _lifetime.Token;
        try
        {
            if (!ulong.TryParse(friend.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var steamId)
                || steamId <= IndividualSteamIdBase || steamId - IndividualSteamIdBase > uint.MaxValue)
            {
                SetStatus("FriendsSteamChatUnavailable");
                return;
            }

            var session = await viewModel.GetSteamFriendChatSessionAsync(friend, ct);
            if (session is null)
            {
                SetStatus("FriendsSteamChatSignIn");
                return;
            }
            var path = StorefrontSessionManager.ProfilePath(FriendProviders.Steam, session.ProfileId);
            if (!Directory.Exists(path))
            {
                SetStatus("FriendsSteamChatSignIn");
                return;
            }

            _profileLease = WebProfileLifetime.AcquirePath(path);
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: path);
            ct.ThrowIfCancellationRequested();
            await _opener.EnsureCoreWebView2Async(environment);
            ct.ThrowIfCancellationRequested();
            var opener = _opener.CoreWebView2;
            Configure(opener);
            opener.NavigationStarting += (_, e) => e.Cancel = !IsCommunityPath(e.Uri, LaunchPage.AbsolutePath);
            var cookies = await opener.CookieManager.GetCookiesAsync(ChatPage.AbsoluteUri);
            ct.ThrowIfCancellationRequested();
            if (!cookies.Any(cookie => cookie.Name == "steamLoginSecure"
                && Uri.UnescapeDataString(cookie.Value).StartsWith(session.AccountId + "||", StringComparison.Ordinal)))
            {
                SetStatus("FriendsSteamChatSignIn");
                return;
            }

            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requested = false;
            var launchRequested = false;
            opener.NewWindowRequested += async (_, e) =>
            {
                e.Handled = true;
                if (ct.IsCancellationRequested || !launchRequested || requested || e.Name != "SteamWebChat"
                    || e.Uri is not ("about:blank" or "")) return;
                requested = true;
                using var deferral = e.GetDeferral();
                try
                {
                    await _chat.EnsureCoreWebView2Async(environment);
                    ct.ThrowIfCancellationRequested();
                    var chat = _chat.CoreWebView2;
                    Configure(chat);
                    chat.NewWindowRequested += (_, popup) => popup.Handled = true;
                    chat.NavigationStarting += (_, navigation) =>
                    {
                        if (navigation.Uri == "about:blank" || IsCommunityPath(navigation.Uri, ChatPage.AbsolutePath)) return;
                        navigation.Cancel = true;
                        if (IsCommunityPath(navigation.Uri, "/login/home/"))
                        {
                            SetStatus("FriendsSteamChatSignIn");
                            loaded.TrySetCanceled();
                        }
                    };
                    chat.NavigationCompleted += (_, navigation) =>
                    {
                        if (navigation.IsSuccess && IsCommunityPath(chat.Source, ChatPage.AbsolutePath))
                            loaded.TrySetResult();
                        else if (!navigation.IsSuccess)
                            loaded.TrySetException(new InvalidOperationException());
                    };
                    chat.WindowCloseRequested += (_, _) => Dispatcher.BeginInvoke(new Action(() => { if (!ct.IsCancellationRequested) Close(); }));
                    e.NewWindow = chat;
                }
                catch (Exception error) when (error is not OutOfMemoryException) { loaded.TrySetException(error); }
            };

            await StorefrontAccountService.NavigateAsync(opener, LaunchPage, ct);
            // Steam's own launcher sets the startup contact and routes FriendsUIReady to the chat popup.
            var accountId = (steamId - IndividualSteamIdBase).ToString(CultureInfo.InvariantCulture);
            launchRequested = true;
            var opened = await opener.ExecuteScriptAsync(
                $"typeof OpenFriendChatInWebChat === 'function' && (OpenFriendChatInWebChat('{steamId.ToString(CultureInfo.InvariantCulture)}', {accountId}), true)");
            if (opened != "true") throw new InvalidOperationException();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            _status.Visibility = Visibility.Collapsed;
            _chat.Visibility = Visibility.Visible;
            _chat.Focus();
        }
        catch (OperationCanceledException) { }
        catch (System.Security.Cryptography.CryptographicException) { SetStatus("FriendsSteamChatSignIn"); }
        catch (Exception error) when (error is not OutOfMemoryException) { SetStatus("FriendsSteamChatUnavailable"); }
    }

    private static bool IsCommunityPath(string address, string path) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri)
        && uri.Scheme == Community.Scheme && uri.Host == Community.Host
        && uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.AbsolutePath == path;

    private static void Configure(CoreWebView2 browser)
    {
        browser.Settings.AreDevToolsEnabled = false;
        browser.Settings.AreDefaultContextMenusEnabled = false;
        browser.Settings.IsWebMessageEnabled = false;
        browser.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        browser.DownloadStarting += (_, e) => e.Cancel = true;
    }

    private void SetStatus(string key)
    {
        if (_lifetime.IsCancellationRequested) return;
        _chat.Visibility = Visibility.Hidden;
        _status.Visibility = Visibility.Visible;
        _status.Text = LocalizationService.TranslateKey(key);
    }
}
