using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Authentication;
using Microsoft.Web.WebView2.Core;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LauncherLess.Desktop;

/// <summary>
/// The official sign-in page of a platform connected for its friends (Xbox, PlayStation), in a browser of its own that is
/// thrown away afterwards. It ends with the code the platform returns to its own app or, for PlayStation, with the session
/// cookie of sony.com once signed in; neither is shown or kept by the window.
/// </summary>
internal sealed class FriendsSignInWindow : Window
{
    private readonly string _profileId = "friends-sign-in-" + Guid.NewGuid().ToString("N");
    private readonly string _provider;
    private readonly Uri _loginUri;
    private readonly Func<Uri, bool> _isCallback;
    private readonly StoreWebViewHost _browser;
    private readonly TextBlock _status;
    private bool _closed;

    public string? AuthorizationCode { get; private set; }
    public Uri? AuthorizationCallback { get; private set; }
    public string? SessionCookie { get; private set; }

    public FriendsSignInWindow(string provider, Uri loginUri, Func<Uri, bool> isCallback)
    {
        _provider = provider;
        _loginUri = loginUri;
        _isCallback = isCallback;
        var name = Services.Friends.FriendProviders.DisplayName(provider);
        Title = LocalizationService.FormatKey("FriendsSignInTitle", name);
        Width = 920; Height = 720; MinWidth = 700; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");

        var grid = new Grid { Margin = new Thickness(20) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _status = new TextBlock { Text = LocalizationService.FormatKey("FriendsSignInHint", name), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 0, 2, 12) };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        grid.Children.Add(_status);
        _browser = new StoreWebViewHost(provider, _profileId);
        Grid.SetRow(_browser, 1);
        grid.Children.Add(_browser);
        var cancel = new Button
        {
            Content = LocalizationService.TranslateKey("FriendsSignInCancel"), HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 110,
            Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(14, 8, 14, 8), IsCancel = true
        };
        cancel.SetResourceReference(StyleProperty, "SecondaryButton");
        Grid.SetRow(cancel, 2);
        grid.Children.Add(cancel);
        Content = grid;

        _browser.AuthorizationRedirected += AuthorizationRedirected;
        _browser.NavigationRejected += () => { if (!_closed) _status.Text = LocalizationService.TranslateKey("FriendsSignInBlocked"); };
        if (provider == Services.Friends.FriendProviders.PlayStation) _browser.OfficialPageCompleted += core => _ = ReadSessionCookieAsync(core);
        Loaded += InitializeBrowser;
        Closed += (_, _) => { _closed = true; _browser.Dispose(); WebProfileLifetime.Retire(_provider, _profileId); };
    }

    private async void InitializeBrowser(object sender, RoutedEventArgs e)
    {
        try { await _browser.InitializeAsync(_loginUri, _isCallback, null, CancellationToken.None, clearSession: true); }
        catch (Exception) when (!_closed) { _status.Text = LocalizationService.TranslateKey("FriendsSignInFailedToOpen"); }
    }

    private void AuthorizationRedirected(Uri uri)
    {
        if (_closed || DialogResult is not null) return;
        AuthorizationCallback = uri;
        _status.Text = LocalizationService.TranslateKey("FriendsSignInSaving");
        DialogResult = true;
    }

    // Once signed in, sony.com keeps its session in a cookie; with it the sign-in can finish even when the page does not hand
    // back the PlayStation app's code.
    private async Task ReadSessionCookieAsync(CoreWebView2 core)
    {
        if (_closed || DialogResult is not null) return;
        try
        {
            foreach (var cookie in await core.CookieManager.GetCookiesAsync("https://ca.account.sony.com/"))
            {
                if (cookie.Name != "npsso" || cookie.Value.Length is < 32 or > 256) continue;
                if (_closed || DialogResult is not null) return;
                SessionCookie = cookie.Value;
                _status.Text = LocalizationService.TranslateKey("FriendsSignInSaving");
                DialogResult = true;
                return;
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }
}
