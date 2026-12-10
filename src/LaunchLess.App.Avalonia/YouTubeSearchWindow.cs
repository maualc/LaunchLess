using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class YouTubeSearchWindow : Window
{
    private const string ApiKeyEntropyScope = "YouTubeApiKey/v1";
    private const string ApiKeyPreferenceKey = "youtube.apiKey.protected";
    private const string PrivacyConsentPreferenceKey = "youtube.privacyConsentAccepted";

    private readonly LibraryStore? _store;
    private readonly ISecretProtector? _secrets;
    private readonly XdgPlatformPaths? _paths;
    private readonly Game? _targetGame;
    private readonly LinuxYouTubeToolInstaller? _toolInstaller;

    private readonly TextBox _urlBox;
    private readonly TextBlock _status;
    private readonly ListBox _resultsList;
    private readonly VideoSurface _surface;

    // Tools status & verified installer controls
    private readonly TextBlock _toolsStatusText;
    private readonly TextBlock _ffmpegGuidanceText;
    private readonly Button _installToolsButton;
    private readonly ProgressBar _installProgress;

    // Privacy & API key panel controls
    private readonly Border _privacyPanel;
    private readonly CheckBox _privacyConsentCheck;
    private readonly TextBox _apiKeyInput;
    private readonly TextBlock _apiKeyStatus;
    private readonly Button _saveApiKeyButton;
    private readonly Button _clearApiKeyButton;

    // Save as Game Trailer controls
    private readonly Button _saveTrailerButton;
    private readonly TextBlock _savedTrailerHint;

    private LinuxYouTubeStreamResolver _resolver;
    private IReadOnlyList<YouTubeSearchResult> _results = [];
    private string? _activeYouTubeUrl;
    private CancellationTokenSource? _installCts;

    public string? SavedTrailerUrl { get; private set; }
    public bool IsPrivacyPanelVisible => _privacyPanel.IsVisible;

    public YouTubeSearchWindow(
        string? initialQueryOrUrl = null,
        LibraryStore? store = null,
        ISecretProtector? secrets = null,
        XdgPlatformPaths? paths = null,
        Game? targetGame = null)
    {
        _store = store;
        _secrets = secrets;
        _paths = paths ?? TryResolvePaths();
        _targetGame = targetGame;
        _toolInstaller = _paths is not null ? new LinuxYouTubeToolInstaller(_paths) : null;
        _resolver = _toolInstaller is not null
            ? new LinuxYouTubeStreamResolver(_toolInstaller.CreateAwareLauncher())
            : new LinuxYouTubeStreamResolver();

        Title = targetGame is not null
            ? $"YouTube Trailer Search & Player — {targetGame.Title}"
            : "YouTube Trailer Search & Player";
        Width = 920;
        Height = 700;
        MinWidth = 680;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        this[!BackgroundProperty] = this.GetResourceObservable("CanvasBrush").ToBinding();
        this[!ForegroundProperty] = this.GetResourceObservable("TextBrush").ToBinding();

        // Row 0: Search / manual URL bar + buttons
        _urlBox = new TextBox
        {
            PlaceholderText = "Search trailers (e.g. 'Hollow Knight trailer') or paste YouTube URL / 11-char ID",
            Text = initialQueryOrUrl ?? ""
        };
        _urlBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SearchOrPlayAsync();
            }
        };

        var searchBtn = new Button { Content = "Search / Play", Classes = { "accent" } };
        searchBtn.Click += async (_, _) => await SearchOrPlayAsync();

        var privacyToggleBtn = new Button { Content = "Privacy & API Key" };
        privacyToggleBtn.Click += (_, _) => TogglePrivacyPanel();

        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_urlBox, 0);
        Grid.SetColumn(searchBtn, 1);
        Grid.SetColumn(privacyToggleBtn, 2);
        Grid.SetColumn(closeBtn, 3);
        topRow.Children.Add(_urlBox);
        topRow.Children.Add(searchBtn);
        topRow.Children.Add(privacyToggleBtn);
        topRow.Children.Add(closeBtn);

        // Row 1: Tools Status & Verified Installer Bar
        _toolsStatusText = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        _ffmpegGuidanceText = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        _installToolsButton = new Button { Content = "Install Verified Tools" };
        _installToolsButton.Click += async (_, _) => await InstallVerifiedToolsAsync();
        _installProgress = new ProgressBar
        {
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Height = 6,
            IsVisible = false
        };

        var toolsHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(_toolsStatusText, 0);
        Grid.SetColumn(_installToolsButton, 1);
        toolsHeader.Children.Add(_toolsStatusText);
        toolsHeader.Children.Add(_installToolsButton);

        var toolsStack = new StackPanel { Spacing = 6 };
        toolsStack.Children.Add(toolsHeader);
        toolsStack.Children.Add(_ffmpegGuidanceText);
        toolsStack.Children.Add(_installProgress);

        var toolsBar = new Border
        {
            Padding = new Thickness(12, 8),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = toolsStack
        };
        toolsBar[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        toolsBar[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        // Row 2: Collapsible YouTube Privacy & API Key Panel
        var privacyNotice = new TextBlock
        {
            Text = "Searching and playing trailers connects to YouTube / Google services. Your optional YouTube Data API v3 key is encrypted locally via the system secret protector and never shared with third parties.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.9
        };

        var termsLink = CreateExternalLinkButton("YouTube Terms of Service", "https://www.youtube.com/t/terms");
        var googlePrivacyLink = CreateExternalLinkButton("Google Privacy Policy", "https://policies.google.com/privacy");
        var linksRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        linksRow.Children.Add(termsLink);
        linksRow.Children.Add(googlePrivacyLink);

        _privacyConsentCheck = new CheckBox
        {
            Content = "I acknowledge YouTube's Terms of Service and Google's Privacy Policy for trailer lookups.",
            FontSize = 12
        };
        _privacyConsentCheck.IsCheckedChanged += async (_, _) => await PersistPrivacyConsentAsync();

        _apiKeyInput = new TextBox
        {
            PlaceholderText = "Optional YouTube Data API v3 key (encrypted at rest)",
            PasswordChar = '•'
        };
        _saveApiKeyButton = new Button { Content = "Save API Key", Classes = { "accent" } };
        _saveApiKeyButton.Click += async (_, _) => await SaveApiKeyAsync();
        _clearApiKeyButton = new Button { Content = "Clear Key" };
        _clearApiKeyButton.Click += async (_, _) => await ClearApiKeyAsync();
        _apiKeyStatus = new TextBlock { Text = "API key: Not configured", FontSize = 12, Opacity = 0.8, TextWrapping = TextWrapping.Wrap };

        var apiKeyRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_apiKeyInput, 0);
        Grid.SetColumn(_saveApiKeyButton, 1);
        Grid.SetColumn(_clearApiKeyButton, 2);
        apiKeyRow.Children.Add(_apiKeyInput);
        apiKeyRow.Children.Add(_saveApiKeyButton);
        apiKeyRow.Children.Add(_clearApiKeyButton);

        var privacyStack = new StackPanel { Spacing = 8 };
        privacyStack.Children.Add(new TextBlock { Text = "YouTube Privacy & API Key", FontWeight = FontWeight.SemiBold, FontSize = 13 });
        privacyStack.Children.Add(privacyNotice);
        privacyStack.Children.Add(linksRow);
        privacyStack.Children.Add(_privacyConsentCheck);
        privacyStack.Children.Add(apiKeyRow);
        privacyStack.Children.Add(_apiKeyStatus);

        _privacyPanel = new Border
        {
            Padding = new Thickness(14, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            IsVisible = false,
            Child = privacyStack
        };
        _privacyPanel[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        _privacyPanel[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        // Row 3: Status + Save as Game Trailer action row
        _status = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.85
        };

        _saveTrailerButton = new Button
        {
            Content = targetGame is not null ? $"Save as Trailer for {targetGame.Title}" : "Save as Game Trailer",
            IsVisible = targetGame is not null && store is not null
        };
        _saveTrailerButton.Click += async (_, _) => await SaveSelectedTrailerForGameAsync();

        _savedTrailerHint = new TextBlock
        {
            FontSize = 11,
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };

        var statusRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(_status, 0);
        Grid.SetColumn(_saveTrailerButton, 1);
        statusRow.Children.Add(_status);
        statusRow.Children.Add(_saveTrailerButton);

        var statusStack = new StackPanel { Spacing = 4 };
        statusStack.Children.Add(statusRow);
        statusStack.Children.Add(_savedTrailerHint);

        // Row 4: Search Results List
        _resultsList = new ListBox { MaxHeight = 140, IsVisible = false };
        _resultsList.SelectionChanged += async (_, _) =>
        {
            var idx = _resultsList.SelectedIndex;
            if (idx >= 0 && idx < _results.Count)
                await PlayTargetAsync(_results[idx].VideoId, _results[idx].Title);
        };

        // Row 5: Video Surface
        _surface = new VideoSurface { MinHeight = 280 };
        var surfaceBorder = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#08090B")),
            CornerRadius = new CornerRadius(10),
            ClipToBounds = true,
            Child = _surface
        };

        var layout = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(20)
        };
        Grid.SetRow(topRow, 0);
        Grid.SetRow(toolsBar, 1);
        Grid.SetRow(_privacyPanel, 2);
        Grid.SetRow(statusStack, 3);
        Grid.SetRow(_resultsList, 4);
        Grid.SetRow(surfaceBorder, 5);
        layout.Children.Add(topRow);
        layout.Children.Add(toolsBar);
        layout.Children.Add(_privacyPanel);
        layout.Children.Add(statusStack);
        layout.Children.Add(_resultsList);
        layout.Children.Add(surfaceBorder);
        Content = layout;

        RefreshToolsStatus();
        Opened += async (_, _) => await LoadPersistedStateAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        base.OnClosed(e);
    }

    private void RefreshToolsStatus()
    {
        if (_toolInstaller is null)
        {
            _toolsStatusText.Text = _resolver.IsYtDlpAvailable
                ? "yt-dlp: Ready (system)"
                : "yt-dlp: Missing (install yt-dlp to search and play trailers)";
            _installToolsButton.IsVisible = false;
            _ffmpegGuidanceText.IsVisible = false;
        }
        else
        {
            var st = _toolInstaller.InspectStatus();
            _toolsStatusText.Text = $"{st.YtDlp.StatusLabel}   •   {st.Deno.StatusLabel}   •   {st.Ffmpeg.StatusLabel}";
            _installToolsButton.IsVisible = !st.AllManagedToolsReady;
            _installToolsButton.IsEnabled = !st.AllManagedToolsReady;
            _ffmpegGuidanceText.IsVisible = !st.Ffmpeg.IsAvailable;
            _ffmpegGuidanceText.Text = $"Optional ffmpeg install command: {st.FfmpegInstallGuidance}";
        }

        _status.Text = _resolver.IsYtDlpAvailable
            ? "yt-dlp detected. Enter a search query, YouTube URL, or video ID to play inline via libmpv."
            : "yt-dlp was not found. Click 'Install Verified Tools' above or install yt-dlp on PATH.";
    }

    private async Task InstallVerifiedToolsAsync()
    {
        if (_toolInstaller is null) return;
        _installToolsButton.IsEnabled = false;
        _installProgress.IsVisible = true;
        _installProgress.IsIndeterminate = true;
        _installProgress.Value = 0;

        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = new CancellationTokenSource();

        var progress = new Progress<YouTubeToolInstallProgress>(update =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _status.Text = update.Message;
                if (update.Percent is { } pct)
                {
                    _installProgress.IsIndeterminate = false;
                    _installProgress.Value = Math.Clamp(pct, 0, 100);
                }
                else
                {
                    _installProgress.IsIndeterminate = true;
                }
            });
        });

        try
        {
            var result = await _toolInstaller.InstallManagedToolsAsync(progress, _installCts.Token);
            _resolver = new LinuxYouTubeStreamResolver(_toolInstaller.CreateAwareLauncher());
            RefreshToolsStatus();
            _status.Text = result.AllManagedToolsReady
                ? "Verified YouTube tools (yt-dlp & deno) are installed and ready."
                : "Tool installation finished with remaining missing dependencies.";
        }
        catch (OperationCanceledException)
        {
            _status.Text = "YouTube tool installation cancelled.";
        }
        catch (Exception error)
        {
            _status.Text = $"Verified tool install failed: {error.Message}";
            _installToolsButton.IsEnabled = true;
        }
        finally
        {
            _installProgress.IsVisible = false;
            _installProgress.IsIndeterminate = false;
        }
    }

    private async Task LoadPersistedStateAsync()
    {
        try
        {
            if (_store is not null)
            {
                var consent = await _store.GetPreferenceAsync(PrivacyConsentPreferenceKey);
                _privacyConsentCheck.IsChecked = string.Equals(consent, "true", StringComparison.OrdinalIgnoreCase);

                var protectedKey = await _store.GetPreferenceAsync(ApiKeyPreferenceKey);
                _apiKeyStatus.Text = !string.IsNullOrWhiteSpace(protectedKey)
                    ? "API key: Configured (encrypted)"
                    : "API key: Not configured";

                if (_targetGame is not null)
                {
                    var savedUrl = await _store.GetPreferenceAsync(GetGameTrailerPreferenceKey(_targetGame.Id));
                    if (!string.IsNullOrWhiteSpace(savedUrl))
                    {
                        SavedTrailerUrl = savedUrl;
                        _savedTrailerHint.Text = $"Saved trailer for {_targetGame.Title}: {savedUrl}";
                        _savedTrailerHint.IsVisible = true;
                    }
                }
            }
            else if (_paths is not null)
            {
                var filePath = GetFallbackApiKeyFilePath(_paths);
                _apiKeyStatus.Text = File.Exists(filePath)
                    ? "API key: Configured (encrypted file)"
                    : "API key: Not configured";
            }
        }
        catch
        {
            // Non-fatal UI initialization
        }
    }

    private async Task PersistPrivacyConsentAsync()
    {
        if (_store is null) return;
        try
        {
            await _store.SetPreferenceAsync(
                PrivacyConsentPreferenceKey,
                _privacyConsentCheck.IsChecked == true ? "true" : "false");
        }
        catch { }
    }

    private void TogglePrivacyPanel() => _privacyPanel.IsVisible = !_privacyPanel.IsVisible;

    private async Task SaveApiKeyAsync()
    {
        var raw = _apiKeyInput.Text?.Trim() ?? "";
        if (raw.Length is < 8 or > 256 || raw.Any(char.IsControl))
        {
            _apiKeyStatus.Text = "API key must be 8–256 printable characters.";
            return;
        }

        var protector = _secrets ?? (_paths is not null ? new LinuxSecretProtector(_paths) : null);
        if (protector is null)
        {
            _apiKeyStatus.Text = "Secret protector is unavailable in this environment.";
            return;
        }

        var plain = Encoding.UTF8.GetBytes(raw);
        byte[] encrypted;
        try
        {
            encrypted = await protector.ProtectAsync(plain, ApiKeyEntropyScope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        try
        {
            if (_store is not null)
            {
                await _store.SetPreferenceAsync(ApiKeyPreferenceKey, Convert.ToBase64String(encrypted));
            }
            else if (_paths is not null)
            {
                var path = GetFallbackApiKeyFilePath(_paths);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(tmp, encrypted);
                    File.Move(tmp, path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
            }

            _apiKeyInput.Text = "";
            _apiKeyStatus.Text = "API key saved securely (encrypted).";
        }
        catch (Exception error)
        {
            _apiKeyStatus.Text = $"Could not save API key: {error.Message}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private async Task ClearApiKeyAsync()
    {
        try
        {
            if (_store is not null)
                await _store.DeletePreferencesAsync([ApiKeyPreferenceKey]);
            if (_paths is not null)
            {
                var path = GetFallbackApiKeyFilePath(_paths);
                if (File.Exists(path)) File.Delete(path);
            }
            _apiKeyInput.Text = "";
            _apiKeyStatus.Text = "API key cleared.";
        }
        catch (Exception error)
        {
            _apiKeyStatus.Text = $"Could not clear API key: {error.Message}";
        }
    }

    private async Task SaveSelectedTrailerForGameAsync()
    {
        if (_store is null || _targetGame is null)
            return;

        var candidate = ResolveCurrentTrailerCandidate();
        if (candidate is null || !LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl(candidate, out var normalized) || normalized is null)
        {
            _status.Text = "Select a search result or enter a valid YouTube URL / 11-character video ID first.";
            return;
        }

        try
        {
            var url = normalized.AbsoluteUri;
            await _store.SetPreferenceAsync(GetGameTrailerPreferenceKey(_targetGame.Id), url);
            SavedTrailerUrl = url;
            _savedTrailerHint.Text = $"Saved trailer for {_targetGame.Title}: {url}";
            _savedTrailerHint.IsVisible = true;
            _status.Text = $"Saved YouTube trailer for {_targetGame.Title}.";
        }
        catch (Exception error)
        {
            _status.Text = $"Could not save game trailer: {error.Message}";
        }
    }

    private string? ResolveCurrentTrailerCandidate()
    {
        if (!string.IsNullOrWhiteSpace(_activeYouTubeUrl))
            return _activeYouTubeUrl;
        var idx = _resultsList.SelectedIndex;
        if (idx >= 0 && idx < _results.Count)
            return _results[idx].VideoId;
        var typed = _urlBox.Text?.Trim();
        return string.IsNullOrWhiteSpace(typed) ? null : typed;
    }

    private async Task SearchOrPlayAsync()
    {
        var input = _urlBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(input))
        {
            _status.Text = "Enter a YouTube search query, URL, or 11-character video ID.";
            return;
        }
        if (LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl(input, out var normalized) && normalized is not null)
        {
            _activeYouTubeUrl = normalized.AbsoluteUri;
            await PlayTargetAsync(input, input);
            return;
        }

        _status.Text = $"Searching YouTube for \"{input}\" via yt-dlp…";
        _results = await _resolver.SearchAsync(input, 8);
        _resultsList.ItemsSource = _results.Select(r => r.DisplayLine).ToArray();
        _resultsList.IsVisible = _results.Count > 0;
        if (_results.Count == 0)
        {
            _status.Text = _resolver.IsYtDlpAvailable
                ? "No YouTube trailer results found for this query."
                : "Click 'Install Verified Tools' or install yt-dlp on PATH to search YouTube trailers.";
            return;
        }
        _status.Text = $"Found {_results.Count} results. Select one to play inline via libmpv.";
        _resultsList.SelectedIndex = 0;
    }

    private async Task PlayTargetAsync(string urlOrId, string label)
    {
        if (LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl(urlOrId, out var normalized) && normalized is not null)
            _activeYouTubeUrl = normalized.AbsoluteUri;

        _status.Text = $"Resolving stream for {label}…";
        var stream = await _resolver.ResolvePlayableStreamAsync(urlOrId);
        if (stream is null)
        {
            _status.Text = _resolver.IsYtDlpAvailable
                ? "Could not resolve a playable video stream for this YouTube link."
                : "Click 'Install Verified Tools' or install yt-dlp on PATH to resolve YouTube streams.";
            return;
        }
        _status.Text = $"Playing: {label}";
        _surface.SetSource(stream.AbsoluteUri);
    }

    private static Button CreateExternalLinkButton(string label, string url)
    {
        var button = new Button
        {
            Content = label,
            Padding = new Thickness(10, 4),
            FontSize = 12
        };
        button.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("xdg-open", url) { UseShellExecute = false })?.Dispose();
            }
            catch { }
        };
        return button;
    }

    public static string GetGameTrailerPreferenceKey(long gameId) => $"game.youtubeTrailer.{gameId}";

    private static string GetFallbackApiKeyFilePath(XdgPlatformPaths paths) =>
        Path.Combine(paths.DataDirectory, "Credentials", "youtube-api-key.bin");

    private static XdgPlatformPaths? TryResolvePaths()
    {
        try { return XdgPlatformPaths.Resolve(); }
        catch { return null; }
    }
}
