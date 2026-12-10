using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.App.Avalonia.ConsoleMode;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.App.Avalonia.Overlay;

/// <summary>
/// Stopwatch, countdown break reminder alarm, and pinnable HUD widget for <see cref="GameOverlayWindow"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayTimerPanel : UserControl
{
    private readonly TextBlock _stopwatchText;
    private readonly Button _stopwatchToggleBtn;
    private readonly StackPanel _lapsPanel;
    private readonly TextBlock _countdownText;
    private readonly Button _countdownToggleBtn;
    private readonly TextBox _customMinutesBox;
    private readonly Border _alarmBanner;
    private readonly TextBlock _alarmBannerText;
    private readonly ToggleSwitch _pinToggle;

    private TimeSpan _stopwatchAccumulated = TimeSpan.Zero;
    private DateTimeOffset? _stopwatchStartedUtc;
    private int _lapCount;

    private TimeSpan _countdownDuration = TimeSpan.FromMinutes(30);
    private TimeSpan _countdownRemaining = TimeSpan.FromMinutes(30);
    private DateTimeOffset? _countdownEndsUtc;
    private bool _alarmTriggered;

    public OverlayTimerPanel()
    {
        _pinToggle = new ToggleSwitch
        {
            OnContent = "Pinned to HUD",
            OffContent = "Pin to HUD"
        };
        _pinToggle.IsCheckedChanged += (_, _) => PinStateChanged?.Invoke(IsPinned);

        _stopwatchText = new TextBlock { Text = "00:00:00", FontSize = 26, FontWeight = FontWeight.Bold };
        _stopwatchToggleBtn = new Button { Content = "Start", Classes = { "accent" } };
        _stopwatchToggleBtn.Click += (_, _) => ToggleStopwatch();

        var lapBtn = new Button { Content = "Lap" };
        lapBtn.Click += (_, _) => RecordLap();

        var resetSwBtn = new Button { Content = "Reset" };
        resetSwBtn.Click += (_, _) => ResetStopwatch();

        _lapsPanel = new StackPanel { Spacing = 4 };

        _countdownText = new TextBlock { Text = "00:30:00", FontSize = 26, FontWeight = FontWeight.Bold };
        _countdownToggleBtn = new Button { Content = "Start reminder", Classes = { "accent" } };
        _countdownToggleBtn.Click += (_, _) => ToggleCountdown();

        var resetCdBtn = new Button { Content = "Reset" };
        resetCdBtn.Click += (_, _) => ResetCountdown();

        _customMinutesBox = new TextBox
        {
            Width = 76,
            Text = "30",
            PlaceholderText = "Min"
        };
        var setCustomBtn = new Button { Content = "Set min" };
        setCustomBtn.Click += (_, _) =>
        {
            if (int.TryParse(_customMinutesBox.Text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mins)
                && mins is >= 1 and <= 600)
            {
                SetCountdownMinutes(mins);
            }
            else
            {
                StatusChanged?.Invoke("Enter a break reminder duration between 1 and 600 minutes.");
            }
        };

        var presetsRow = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        foreach (var presetMin in new[] { 15, 30, 45, 60 })
        {
            var m = presetMin;
            var pill = new Button { Content = $"{m}m", Padding = new Thickness(10, 4) };
            pill.Click += (_, _) => SetCountdownMinutes(m);
            presetsRow.Children.Add(pill);
        }
        presetsRow.Children.Add(_customMinutesBox);
        presetsRow.Children.Add(setCustomBtn);

        _alarmBannerText = new TextBlock
        {
            Text = "Break reminder reached! Consider stretching or taking a short break.",
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var dismissAlarmBtn = new Button { Content = "Dismiss" };
        _alarmBanner = new Border
        {
            IsVisible = false,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8),
            Background = new SolidColorBrush(Color.FromArgb(65, 245, 158, 11)),
            BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B")),
            BorderThickness = new Thickness(1),
            Child = new WrapPanel { ItemSpacing = 10, LineSpacing = 6, Children = { _alarmBannerText, dismissAlarmBtn } }
        };
        dismissAlarmBtn.Click += (_, _) =>
        {
            _alarmTriggered = false;
            _alarmBanner.IsVisible = false;
        };

        var swCard = BuildCard("Stopwatch", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _stopwatchText,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _stopwatchToggleBtn, lapBtn, resetSwBtn } },
                _lapsPanel
            }
        });

        var cdCard = BuildCard("Break Reminder Alarm (Countdown)", new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _countdownText,
                presetsRow,
                new WrapPanel { ItemSpacing = 8, LineSpacing = 6, Children = { _countdownToggleBtn, resetCdBtn } }
            }
        });

        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                Spacing = 12,
                Margin = new Thickness(12),
                Children =
                {
                    new WrapPanel { ItemSpacing = 10, Children = { _pinToggle } },
                    _alarmBanner,
                    swCard,
                    cdCard
                }
            }
        };
    }

    public bool IsPinned
    {
        get => _pinToggle.IsChecked == true;
        set => _pinToggle.IsChecked = value;
    }

    public event Action<bool>? PinStateChanged;
    public event Action<string>? StatusChanged;

    public string GetCompactHudText()
    {
        var now = DateTimeOffset.UtcNow;
        var sw = GetStopwatchElapsed(now);
        var cd = GetCountdownRemaining(now);
        var parts = new List<string>(2);
        if (_stopwatchStartedUtc.HasValue || sw > TimeSpan.Zero)
            parts.Add($"SW {FormatSpan(sw)}");
        if (_countdownEndsUtc.HasValue || _alarmTriggered)
            parts.Add(_alarmTriggered ? "BREAK!" : $"Rem {FormatSpan(cd)}");
        return parts.Count > 0 ? string.Join(" · ", parts) : $"SW {FormatSpan(sw)}";
    }

    public void Tick()
    {
        var now = DateTimeOffset.UtcNow;
        _stopwatchText.Text = FormatSpan(GetStopwatchElapsed(now));

        if (_countdownEndsUtc is { } endsAt)
        {
            var left = endsAt - now;
            if (left <= TimeSpan.Zero)
            {
                _countdownEndsUtc = null;
                _countdownRemaining = TimeSpan.Zero;
                _countdownToggleBtn.Content = "Start reminder";
                _alarmTriggered = true;
                _alarmBanner.IsVisible = true;
                StatusChanged?.Invoke("Break reminder timer reached 00:00:00!");
                _ = LinuxShellIntegration.TryNotifyAsync("LaunchLess Break Reminder", "Your break reminder countdown finished.");
            }
            else
            {
                _countdownRemaining = left;
            }
        }
        _countdownText.Text = FormatSpan(GetCountdownRemaining(now));
    }

    private void ToggleStopwatch()
    {
        var now = DateTimeOffset.UtcNow;
        if (_stopwatchStartedUtc is { } started)
        {
            _stopwatchAccumulated += now - started;
            _stopwatchStartedUtc = null;
            _stopwatchToggleBtn.Content = "Resume";
        }
        else
        {
            _stopwatchStartedUtc = now;
            _stopwatchToggleBtn.Content = "Pause";
        }
        Tick();
    }

    private void RecordLap()
    {
        var elapsed = GetStopwatchElapsed(DateTimeOffset.UtcNow);
        _lapCount++;
        _lapsPanel.Children.Insert(0, new TextBlock
        {
            Text = $"Lap #{_lapCount} · {FormatSpan(elapsed)}",
            Classes = { "caption" }
        });
        while (_lapsPanel.Children.Count > 6)
            _lapsPanel.Children.RemoveAt(_lapsPanel.Children.Count - 1);
    }

    private void ResetStopwatch()
    {
        _stopwatchStartedUtc = null;
        _stopwatchAccumulated = TimeSpan.Zero;
        _lapCount = 0;
        _lapsPanel.Children.Clear();
        _stopwatchToggleBtn.Content = "Start";
        Tick();
    }

    private void SetCountdownMinutes(int minutes)
    {
        _countdownDuration = TimeSpan.FromMinutes(minutes);
        _countdownRemaining = _countdownDuration;
        _countdownEndsUtc = null;
        _alarmTriggered = false;
        _alarmBanner.IsVisible = false;
        _countdownToggleBtn.Content = "Start reminder";
        _customMinutesBox.Text = minutes.ToString(CultureInfo.InvariantCulture);
        Tick();
        StatusChanged?.Invoke($"Break reminder set to {minutes} minutes.");
    }

    private void ToggleCountdown()
    {
        var now = DateTimeOffset.UtcNow;
        if (_countdownEndsUtc is { } endsAt)
        {
            _countdownRemaining = endsAt > now ? endsAt - now : TimeSpan.Zero;
            _countdownEndsUtc = null;
            _countdownToggleBtn.Content = "Resume reminder";
        }
        else
        {
            var rem = _countdownRemaining > TimeSpan.Zero ? _countdownRemaining : _countdownDuration;
            _countdownRemaining = rem;
            _countdownEndsUtc = now + rem;
            _alarmTriggered = false;
            _alarmBanner.IsVisible = false;
            _countdownToggleBtn.Content = "Pause reminder";
        }
        Tick();
    }

    private void ResetCountdown()
    {
        _countdownEndsUtc = null;
        _countdownRemaining = _countdownDuration;
        _alarmTriggered = false;
        _alarmBanner.IsVisible = false;
        _countdownToggleBtn.Content = "Start reminder";
        Tick();
    }

    private TimeSpan GetStopwatchElapsed(DateTimeOffset now) =>
        _stopwatchStartedUtc is { } s ? _stopwatchAccumulated + (now - s) : _stopwatchAccumulated;

    private TimeSpan GetCountdownRemaining(DateTimeOffset now)
    {
        if (_countdownEndsUtc is not { } endsAt) return _countdownRemaining;
        var left = endsAt - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private static string FormatSpan(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}";
    }

    private Border BuildCard(string title, Control body)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 8,
                Children = { new TextBlock { Text = title, FontWeight = FontWeight.SemiBold }, body }
            }
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }
}

/// <summary>
/// Unified Friends presence list (In-Game → Online → Away → Offline with avatars) + embedded Steam Chat (CEF OSR).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayFriendsPanel : UserControl, IAsyncDisposable
{
    private const string SteamChatUrl = "https://steamcommunity.com/chat/";

    private readonly LibraryStore _store;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly TabControl _subTabs;
    private readonly TextBox _searchBox;
    private readonly TextBlock _summaryText;
    private readonly Button _refreshBtn;
    private readonly StackPanel _friendsList;
    private readonly Border _chatHost;
    private readonly TextBlock _chatStatusText;

    private CefOffscreenRuntime? _ownedCefRuntime;
    private LinuxWebViewControl? _steamChatView;
    private IReadOnlyList<StoredFriendPerson> _fallbackPeople = [];
    private bool _subscribed;
    private bool _disposed;

    public OverlayFriendsPanel(LibraryStore store, AvaloniaCoreServices? coreServices = null)
    {
        _store = store;
        _coreServices = coreServices;

        _summaryText = new TextBlock { Text = "Friends", FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        _searchBox = new TextBox { PlaceholderText = "Filter friends…", MinWidth = 170 };
        _searchBox.TextChanged += (_, _) => RenderFriends();

        _refreshBtn = new Button { Content = "Refresh" };
        _refreshBtn.Click += async (_, _) => await RefreshFriendsAsync();

        var openChatQuickBtn = new Button { Content = "Open Steam Chat", Classes = { "accent" } };
        openChatQuickBtn.Click += (_, _) =>
        {
            if (_subTabs is not null) _subTabs.SelectedIndex = 1;
        };

        _friendsList = new StackPanel { Spacing = 6 };

        var presenceTab = new TabItem
        {
            Header = "Friends",
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                RowSpacing = 10,
                Margin = new Thickness(10),
                Children =
                {
                    new WrapPanel
                    {
                        ItemSpacing = 8,
                        LineSpacing = 8,
                        Children = { _summaryText, _searchBox, _refreshBtn, openChatQuickBtn }
                    },
                    SetRow(new ScrollViewer { Content = _friendsList }, 1)
                }
            }
        };

        _chatStatusText = new TextBlock
        {
            Text = "Embedded Steam Chat (https://steamcommunity.com/chat/) powered by CEF OSR.",
            Classes = { "caption" },
            VerticalAlignment = VerticalAlignment.Center
        };
        var reloadChatBtn = new Button { Content = "Reload" };
        reloadChatBtn.Click += (_, _) => _steamChatView?.Reload();
        var homeChatBtn = new Button { Content = "Chat Home" };
        homeChatBtn.Click += (_, _) => _steamChatView?.Navigate(SteamChatUrl);

        _chatHost = new Border
        {
            MinHeight = 360,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "Switch to this tab to load Steam Chat…",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "caption" }
            }
        };
        _chatHost[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        var chatTab = new TabItem
        {
            Header = "Steam Chat",
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*"),
                RowSpacing = 8,
                Margin = new Thickness(10),
                Children =
                {
                    new WrapPanel
                    {
                        ItemSpacing = 8,
                        LineSpacing = 6,
                        Children = { reloadChatBtn, homeChatBtn, _chatStatusText }
                    },
                    SetRow(_chatHost, 1)
                }
            }
        };

        _subTabs = new TabControl { ItemsSource = new[] { presenceTab, chatTab } };
        _subTabs.SelectionChanged += (_, _) =>
        {
            if (_subTabs.SelectedIndex == 1)
                EnsureSteamChatCreated();
        };

        Content = _subTabs;
    }

    public event Action<string>? StatusChanged;

    public async Task InitializeAsync()
    {
        if (_coreServices?.Friends is { } friends && !_subscribed)
        {
            _subscribed = true;
            friends.Changed += OnCoreFriendsChanged;
            friends.SetActive(true);
            RenderFriends();
            if (!friends.IsStarted)
            {
                try { await friends.StartAsync(); } catch { }
            }
        }
        else
        {
            await LoadFallbackFriendsAsync();
        }
    }

    private void OnCoreFriendsChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(RenderFriends);

    private async Task RefreshFriendsAsync()
    {
        _refreshBtn.IsEnabled = false;
        try
        {
            if (_coreServices?.Friends is { } friends)
            {
                await friends.RefreshAsync(lists: true);
                RenderFriends();
                StatusChanged?.Invoke($"Friends refreshed ({friends.OnlineCount} online / {friends.TotalCount} total).");
            }
            else
            {
                await LoadFallbackFriendsAsync();
                StatusChanged?.Invoke("Loaded saved friends from profile store.");
            }
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke($"Friends refresh failed: {ex.Message}");
        }
        finally
        {
            _refreshBtn.IsEnabled = true;
        }
    }

    private async Task LoadFallbackFriendsAsync()
    {
        try
        {
            _fallbackPeople = await _store.GetFriendPeopleAsync();
        }
        catch
        {
            _fallbackPeople = [];
        }
        RenderFriends();
    }

    private void RenderFriends()
    {
        _friendsList.Children.Clear();
        var query = _searchBox.Text?.Trim() ?? "";

        if (_coreServices?.Friends is { } service)
        {
            var sorted = service.Friends
                .Where(f => f.Matches(query))
                .OrderBy(f => PresenceRank(f.Availability))
                .ThenByDescending(f => f.IsFavorite)
                .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();

            _summaryText.Text = $"{service.PlayingCount} in-game · {service.OnlineCount} online · {service.TotalCount} total";

            if (sorted.Length == 0)
            {
                _friendsList.Children.Add(new TextBlock
                {
                    Text = service.TotalCount == 0
                        ? "No friends loaded yet. Connect Steam, Epic, or GOG in Connections to see live friend presence."
                        : "No friends match the current filter.",
                    Classes = { "caption" },
                    TextWrapping = TextWrapping.Wrap
                });
                return;
            }

            foreach (var friend in sorted)
                _friendsList.Children.Add(BuildFriendRow(
                    friend.Name,
                    friend.Initials,
                    friend.AvatarPath,
                    friend.Availability,
                    friend.ActivityText,
                    string.Join(" · ", friend.Providers),
                    friend.IsFavorite));
            return;
        }

        // Graceful fallback when AvaloniaCoreServices was not passed
        var visible = _fallbackPeople
            .Where(p => !p.IsHidden)
            .Select(p =>
            {
                var name = string.IsNullOrWhiteSpace(p.Nickname)
                    ? (p.Accounts.FirstOrDefault()?.DisplayName ?? "Friend")
                    : p.Nickname!;
                var avatar = p.Accounts.FirstOrDefault(a => !string.IsNullOrWhiteSpace(a.AvatarPath))?.AvatarPath;
                var providers = string.Join(" · ", p.Accounts.Select(a => a.Provider).Distinct());
                return (Name: name, Avatar: avatar, Providers: providers, p.IsFavorite);
            })
            .Where(x => string.IsNullOrEmpty(query) || x.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(x => x.IsFavorite)
            .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        _summaryText.Text = $"{visible.Length} saved friends";
        if (visible.Length == 0)
        {
            _friendsList.Children.Add(new TextBlock
            {
                Text = "No saved friends yet. Connect Steam, Epic, or GOG in Connections, or open the Steam Chat tab.",
                Classes = { "caption" },
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var f in visible)
            _friendsList.Children.Add(BuildFriendRow(
                f.Name,
                FriendEntry.InitialsOf(f.Name),
                f.Avatar,
                FriendAvailability.Offline,
                "Saved friend",
                f.Providers,
                f.IsFavorite));
    }

    private Control BuildFriendRow(
        string name,
        string initials,
        string? avatarPath,
        FriendAvailability availability,
        string activityText,
        string providers,
        bool isFavorite)
    {
        var dotColor = availability switch
        {
            FriendAvailability.Playing => "#22C55E",
            FriendAvailability.Online => "#3B82F6",
            FriendAvailability.Busy => "#EF4444",
            FriendAvailability.Away => "#F59E0B",
            _ => "#6B7280"
        };

        var avatarControl = CreateAvatarControl(initials, avatarPath, dotColor);

        var statusPillLabel = availability switch
        {
            FriendAvailability.Playing => "In-Game",
            FriendAvailability.Online => "Online",
            FriendAvailability.Busy => "Busy",
            FriendAvailability.Away => "Away",
            _ => "Offline"
        };

        var titleLine = new TextBlock
        {
            Text = isFavorite ? $"★ {name}" : name,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var subLine = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(activityText) ? statusPillLabel : activityText,
            Classes = { "caption" },
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var rightBadge = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(Color.FromArgb(40, Color.Parse(dotColor).R, Color.Parse(dotColor).G, Color.Parse(dotColor).B)),
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(providers) ? statusPillLabel : $"{statusPillLabel} · {providers}",
                FontSize = 11,
                FontWeight = FontWeight.Medium
            }
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10
        };
        Grid.SetColumn(avatarControl, 0);
        var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { titleLine, subLine } };
        Grid.SetColumn(info, 1);
        Grid.SetColumn(rightBadge, 2);
        grid.Children.Add(avatarControl);
        grid.Children.Add(info);
        grid.Children.Add(rightBadge);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private static Control CreateAvatarControl(string initials, string? avatarPath, string dotHex)
    {
        Control inner;
        if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath))
        {
            try
            {
                using var fs = File.OpenRead(avatarPath);
                inner = new Image { Source = new Bitmap(fs), Stretch = Stretch.UniformToFill };
            }
            catch
            {
                inner = MakeInitialsText(initials);
            }
        }
        else
        {
            inner = MakeInitialsText(initials);
        }

        var avatarCircle = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(17),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.Parse("#2B313D")),
            Child = inner
        };
        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.Parse(dotHex)),
            BorderBrush = new SolidColorBrush(Color.Parse("#14161A")),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        return new Grid { Width = 36, Height = 36, Children = { avatarCircle, dot } };
    }

    private static TextBlock MakeInitialsText(string initials) => new()
    {
        Text = initials,
        FontWeight = FontWeight.Bold,
        FontSize = 12,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static int PresenceRank(FriendAvailability availability) => availability switch
    {
        FriendAvailability.Playing => 0,
        FriendAvailability.Online => 1,
        FriendAvailability.Busy => 2,
        FriendAvailability.Away => 3,
        FriendAvailability.Offline => 4,
        _ => 5
    };

    private void EnsureSteamChatCreated()
    {
        if (_disposed || _steamChatView is not null) return;

        CefOffscreenRuntime runtime;
        XdgPlatformPaths paths;
        if (_coreServices is not null)
        {
            runtime = _coreServices.CefRuntime;
            paths = _coreServices.Platform.Paths as XdgPlatformPaths ?? XdgPlatformPaths.Resolve();
        }
        else
        {
            paths = XdgPlatformPaths.Resolve();
            _ownedCefRuntime = new CefOffscreenRuntime(paths);
            runtime = _ownedCefRuntime;
        }

        _steamChatView = new LinuxWebViewControl(runtime, paths, profileKey: "steam-chat", initialUrl: SteamChatUrl);
        _steamChatView.NavigationStateChanged += (_, args) =>
        {
            _chatStatusText.Text = args.IsLoading ? $"Loading {args.CurrentUrl}…" : (string.IsNullOrWhiteSpace(args.Title) ? args.CurrentUrl : args.Title);
        };
        _chatHost.Child = _steamChatView;
    }

    private static T SetRow<T>(T control, int row) where T : Control
    {
        Grid.SetRow(control, row);
        return control;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subscribed && _coreServices?.Friends is { } friends)
        {
            friends.Changed -= OnCoreFriendsChanged;
            friends.SetActive(false);
        }
        if (_steamChatView is not null)
        {
            try { await _steamChatView.DisposeAsync(); } catch { }
        }
        if (_ownedCefRuntime is not null)
        {
            try { await _ownedCefRuntime.ShutdownAsync(); } catch { }
        }
    }
}

/// <summary>
/// Full per-achievement list for the current game with icons from <see cref="AchievementIconCache"/>,
/// rarity %, unlocked/locked filter, refresh button, and "Pin Next Achievements" HUD tracker.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayAchievementsPanel : UserControl
{
    private readonly LibraryStore _store;
    private readonly Game? _game;
    private readonly LinuxGameSession? _session;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly HashSet<string> _pinnedIds = new(StringComparer.Ordinal);

    private readonly TextBlock _summaryText;
    private readonly ProgressBar _progressBar;
    private readonly Button _filterAllBtn;
    private readonly Button _filterUnlockedBtn;
    private readonly Button _filterLockedBtn;
    private readonly Button _refreshBtn;
    private readonly Button _pinNextBtn;
    private readonly StackPanel _rowsPanel;

    private List<GameAchievement> _allAchievements = [];
    private string _filterMode = "all"; // all | unlocked | locked

    public OverlayAchievementsPanel(
        LibraryStore store,
        Game? game,
        LinuxGameSession? session = null,
        AvaloniaCoreServices? coreServices = null)
    {
        _store = store;
        _game = game;
        _session = session;
        _coreServices = coreServices;

        _summaryText = new TextBlock { Text = "Loading achievements…", FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
        _progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 8 };

        _filterAllBtn = new Button { Content = "All", Classes = { "accent" } };
        _filterUnlockedBtn = new Button { Content = "Unlocked" };
        _filterLockedBtn = new Button { Content = "Locked" };
        _filterAllBtn.Click += (_, _) => SetFilter("all");
        _filterUnlockedBtn.Click += (_, _) => SetFilter("unlocked");
        _filterLockedBtn.Click += (_, _) => SetFilter("locked");

        _refreshBtn = new Button { Content = "Refresh" };
        _refreshBtn.Click += async (_, _) => await RefreshAsync(syncFromProvider: true);

        _pinNextBtn = new Button { Content = "Pin Next Achievements" };
        _pinNextBtn.Click += (_, _) => PinNextLockedAchievements();

        _rowsPanel = new StackPanel { Spacing = 6 };

        var header = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _summaryText,
                _progressBar,
                new WrapPanel
                {
                    ItemSpacing = 6,
                    LineSpacing = 6,
                    Children = { _filterAllBtn, _filterUnlockedBtn, _filterLockedBtn, _refreshBtn, _pinNextBtn }
                }
            }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 10,
            Margin = new Thickness(12)
        };
        Grid.SetRow(header, 0);
        var scroller = new ScrollViewer { Content = _rowsPanel };
        Grid.SetRow(scroller, 1);
        root.Children.Add(header);
        root.Children.Add(scroller);
        Content = root;
    }

    public event Action<IReadOnlyList<GameAchievement>>? PinnedAchievementsChanged;
    public event Action<string>? StatusChanged;

    public IReadOnlyList<GameAchievement> GetPinnedAchievements() =>
        _allAchievements.Where(a => _pinnedIds.Contains(a.ExternalId)).ToArray();

    public async Task RefreshAsync(bool syncFromProvider = false)
    {
        if (_game is null)
        {
            _summaryText.Text = "No active game selected for achievements.";
            _rowsPanel.Children.Clear();
            return;
        }

        _refreshBtn.IsEnabled = false;
        try
        {
            var preferredCopy = ResolvePrimaryCopy();
            if (syncFromProvider && _coreServices is not null && preferredCopy is not null)
            {
                try
                {
                    if (string.Equals(preferredCopy.Store, "Emulador", StringComparison.OrdinalIgnoreCase))
                    {
                        var mode = await _coreServices.RetroAchievements.GetPreferredModeAsync();
                        await _coreServices.AchievementSync.SyncBoundEmulatorCopyAsync(preferredCopy, mode, forceRefresh: true);
                    }
                    else
                    {
                        await _coreServices.AchievementSync.SyncAsync(preferredCopy, forceRefresh: true);
                    }
                    StatusChanged?.Invoke("Achievements synced.");
                }
                catch (Exception syncEx)
                {
                    StatusChanged?.Invoke($"Sync warning (showing cached): {syncEx.Message}");
                }
            }

            var collected = new List<GameAchievement>();
            var copiesToCheck = preferredCopy is not null
                ? _game.SourceCopies.OrderByDescending(c => c.Id == preferredCopy.Id).ToArray()
                : _game.SourceCopies.ToArray();

            foreach (var copy in copiesToCheck)
            {
                try
                {
                    var view = await _store.GetAchievementViewAsync(copy.Id);
                    if (view.Achievements.Count > 0)
                    {
                        collected.AddRange(view.Achievements);
                        break;
                    }
                }
                catch { }
            }

            _allAchievements = collected;
            var total = _allAchievements.Count;
            var unlocked = _allAchievements.Count(a => a.IsUnlocked);
            var pct = total > 0 ? 100.0 * unlocked / total : 0;

            _progressBar.Value = pct;
            if (total > 0)
            {
                _summaryText.Text = $"{_game.Title}: {unlocked}/{total} unlocked ({pct:0}%)";
            }
            else
            {
                var summaries = await _store.GetAchievementCardSummariesAsync();
                var copyForSummary = ResolvePrimaryCopy();
                var matchedSummary = copyForSummary is not null && summaries.TryGetValue(copyForSummary.Id, out var sPrimary) && sPrimary.Total > 0
                    ? sPrimary
                    : _game.SourceCopies
                        .Where(c => !c.IsRetired && c.Id > 0 && summaries.TryGetValue(c.Id, out var sc) && sc.Total > 0)
                        .Select(c => summaries[c.Id])
                        .OrderByDescending(sc => sc.Percent)
                        .ThenByDescending(sc => sc.Total)
                        .FirstOrDefault();
                if (matchedSummary.Total > 0)
                {
                    var normPct = Math.Clamp(matchedSummary.Percent >= 0 ? matchedSummary.Percent : 100d * matchedSummary.Unlocked / matchedSummary.Total, 0d, 100d);
                    _progressBar.Value = normPct;
                    _summaryText.Text = $"{_game.Title}: {matchedSummary.Unlocked}/{matchedSummary.Total} unlocked ({normPct:0}%)";
                }
                else
                {
                    _summaryText.Text = $"{_game.Title}: No synced achievements recorded yet.";
                }
            }

            RenderList();
            NotifyPinnedChanged();
        }
        catch (Exception ex)
        {
            _summaryText.Text = $"Could not load achievements: {ex.Message}";
        }
        finally
        {
            _refreshBtn.IsEnabled = true;
        }
    }

    private GameCopy? ResolvePrimaryCopy()
    {
        if (_game is null) return null;
        if (_session is not null)
        {
            var match = _game.SourceCopies.FirstOrDefault(c => c.Id == _session.GameCopyId);
            if (match is not null) return match;
        }
        return _game.SourceCopies.FirstOrDefault();
    }

    private void SetFilter(string mode)
    {
        _filterMode = mode;
        SetAccent(_filterAllBtn, mode == "all");
        SetAccent(_filterUnlockedBtn, mode == "unlocked");
        SetAccent(_filterLockedBtn, mode == "locked");
        RenderList();
    }

    private void PinNextLockedAchievements()
    {
        var next = _allAchievements
            .Where(a => !a.IsUnlocked)
            .OrderByDescending(a => a.RarityPercent ?? -1)
            .Take(3)
            .ToArray();

        if (next.Length == 0)
        {
            StatusChanged?.Invoke("No locked achievements remaining to pin.");
            return;
        }

        _pinnedIds.Clear();
        foreach (var item in next)
            _pinnedIds.Add(item.ExternalId);

        RenderList();
        NotifyPinnedChanged();
        StatusChanged?.Invoke($"Pinned {next.Length} next unlockable achievements to the overlay HUD.");
    }

    private void RenderList()
    {
        _rowsPanel.Children.Clear();
        IEnumerable<GameAchievement> items = _allAchievements;
        items = _filterMode switch
        {
            "unlocked" => items.Where(a => a.IsUnlocked),
            "locked" => items.Where(a => !a.IsUnlocked),
            _ => items
        };

        var ordered = items
            .OrderByDescending(a => _pinnedIds.Contains(a.ExternalId))
            .ThenByDescending(a => a.IsUnlocked)
            .ThenByDescending(a => a.RarityPercent ?? -1)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        if (ordered.Length == 0)
        {
            _rowsPanel.Children.Add(new TextBlock
            {
                Text = _allAchievements.Count == 0
                    ? "No individual achievement entries cached yet. Click Refresh after connecting your store or RetroAchievements."
                    : "No achievements match this filter.",
                Classes = { "caption" },
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        var iconCache = _coreServices?.AchievementIcons;
        foreach (var ach in ordered)
            _rowsPanel.Children.Add(BuildAchievementRow(ach, iconCache));
    }

    private Control BuildAchievementRow(GameAchievement ach, AchievementIconCache? iconCache)
    {
        var icon = OverlayRetroArchPanel.CreateAchievementIconControl(ach, iconCache, size: 36);
        var isPinned = _pinnedIds.Contains(ach.ExternalId);

        var descText = ach.IsSecret && !ach.IsUnlocked && string.IsNullOrWhiteSpace(ach.Description)
            ? "Secret achievement"
            : ach.Description;

        var rarityLabel = ach.RarityPercent is >= 0 and <= 100
            ? $"{ach.RarityPercent.Value:0.#}% players{(ach.RarityPercent.Value < 10 ? " · Rare" : "")}"
            : null;
        var pointsLabel = ach.ScoreValue is > 0 ? $"{ach.ScoreValue} {ach.ScoreUnit ?? "pts"}"
            : ach.ExperiencePoints is > 0 ? $"{ach.ExperiencePoints} XP" : null;
        var statusLabel = ach.IsUnlocked ? "Unlocked" : "Locked";
        var meta = string.Join(" · ", new[] { statusLabel, rarityLabel, pointsLabel }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var textStack = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock { Text = ach.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = descText, Classes = { "caption" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = meta, FontSize = 11, Opacity = 0.8 }
            }
        };

        var pinBtn = new Button
        {
            Content = isPinned ? "Pinned" : "Pin",
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(9, 4)
        };
        if (isPinned) pinBtn.Classes.Add("accent");
        pinBtn.Click += (_, _) =>
        {
            if (_pinnedIds.Contains(ach.ExternalId))
                _pinnedIds.Remove(ach.ExternalId);
            else
                _pinnedIds.Add(ach.ExternalId);
            RenderList();
            NotifyPinnedChanged();
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(pinBtn, 2);
        grid.Children.Add(icon);
        grid.Children.Add(textStack);
        grid.Children.Add(pinBtn);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            BorderThickness = new Thickness(1),
            Child = grid
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private void NotifyPinnedChanged() => PinnedAchievementsChanged?.Invoke(GetPinnedAchievements());

    private static void SetAccent(Button btn, bool active)
    {
        if (active)
        {
            if (!btn.Classes.Contains("accent")) btn.Classes.Add("accent");
        }
        else
        {
            btn.Classes.Remove("accent");
        }
    }
}

/// <summary>
/// Integrated Overlay Browser (CEF OSR) with PCGamingWiki, HowLongToBeat, Steam Guides quick-links,
/// custom URL bar, virtual pointer / gamepad scroll controls, and on-screen keyboard (<see cref="ConsoleSearchPanel"/>).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayBrowserPanel : UserControl, IAsyncDisposable
{
    private readonly Game? _game;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly TextBox _urlBox;
    private readonly Button _backBtn;
    private readonly Button _forwardBtn;
    private readonly Button _pointerModeBtn;
    private readonly Border _webHost;
    private readonly VirtualPointerOverlay _virtualPointer;
    private readonly ConsoleSearchPanel _oskPanel;
    private readonly TextBlock _pageStatusText;

    private CefOffscreenRuntime? _ownedCefRuntime;
    private LinuxWebViewControl? _webView;
    private bool _virtualPointerMode;
    private bool _oskForUrl = true;
    private bool _disposed;

    public OverlayBrowserPanel(Game? game, AvaloniaCoreServices? coreServices = null)
    {
        _game = game;
        _coreServices = coreServices;

        var gameQuery = Uri.EscapeDataString(game?.Title ?? "PC gaming");
        var steamAppId = game?.SourceCopies
            .FirstOrDefault(c => string.Equals(c.Store, "Steam", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(c.ExternalId))
            ?.ExternalId;

        var pcgwUrl = $"https://www.pcgamingwiki.com/w/index.php?search={gameQuery}";
        var hltbUrl = $"https://howlongtobeat.com/?q={gameQuery}";
        var guidesUrl = !string.IsNullOrWhiteSpace(steamAppId)
            ? $"https://steamcommunity.com/app/{Uri.EscapeDataString(steamAppId)}/guides/"
            : $"https://steamcommunity.com/search/groups/?text={gameQuery}";

        _backBtn = new Button { Content = "←", Padding = new Thickness(8, 5), IsEnabled = false };
        _backBtn.Click += (_, _) => _webView?.GoBack();

        _forwardBtn = new Button { Content = "→", Padding = new Thickness(8, 5), IsEnabled = false };
        _forwardBtn.Click += (_, _) => _webView?.GoForward();

        var reloadBtn = new Button { Content = "↻", Padding = new Thickness(8, 5) };
        reloadBtn.Click += (_, _) => _webView?.Reload();

        _urlBox = new TextBox
        {
            Text = pcgwUrl,
            PlaceholderText = "Enter URL or search query…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _urlBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                NavigateTo(_urlBox.Text ?? "");
            }
        };

        var goBtn = new Button { Content = "Go", Classes = { "accent" } };
        goBtn.Click += (_, _) => NavigateTo(_urlBox.Text ?? "");

        var oskUrlBtn = new Button { Content = "OSK URL" };
        oskUrlBtn.Click += (_, _) => OpenOsk(forUrl: true);

        var oskTypeBtn = new Button { Content = "OSK Type" };
        oskTypeBtn.Click += (_, _) => OpenOsk(forUrl: false);

        _pointerModeBtn = new Button { Content = "Pointer: Off" };
        _pointerModeBtn.Click += (_, _) => ToggleVirtualPointerMode();

        var scrollUpBtn = new Button { Content = "Scroll ↑" };
        scrollUpBtn.Click += (_, _) => ScrollPage(+360);

        var scrollDownBtn = new Button { Content = "Scroll ↓" };
        scrollDownBtn.Click += (_, _) => ScrollPage(-360);

        var quickLinks = new WrapPanel
        {
            ItemSpacing = 6,
            LineSpacing = 6,
            Children =
            {
                MakeQuickLinkPill("PCGamingWiki", pcgwUrl),
                MakeQuickLinkPill("HowLongToBeat", hltbUrl),
                MakeQuickLinkPill("Steam Guides", guidesUrl),
                _pointerModeBtn,
                scrollUpBtn,
                scrollDownBtn,
                oskUrlBtn,
                oskTypeBtn
            }
        };

        var navRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto"),
            ColumnSpacing = 6
        };
        Grid.SetColumn(_backBtn, 0);
        Grid.SetColumn(_forwardBtn, 1);
        Grid.SetColumn(reloadBtn, 2);
        Grid.SetColumn(_urlBox, 3);
        Grid.SetColumn(goBtn, 4);
        navRow.Children.Add(_backBtn);
        navRow.Children.Add(_forwardBtn);
        navRow.Children.Add(reloadBtn);
        navRow.Children.Add(_urlBox);
        navRow.Children.Add(goBtn);

        _pageStatusText = new TextBlock { Text = "Pick a quick link or press Go to start the embedded browser.", Classes = { "caption" } };

        _webHost = new Border
        {
            MinHeight = 330,
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = "Select PCGamingWiki, HowLongToBeat, Steam Guides, or enter any URL above.",
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Classes = { "caption" },
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16)
            }
        };
        _webHost[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();

        _virtualPointer = new VirtualPointerOverlay();
        _oskPanel = new ConsoleSearchPanel { IsVisible = false };
        _oskPanel.Closed += OnOskClosed;

        var viewportLayer = new Grid { Children = { _webHost, _virtualPointer, _oskPanel } };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"),
            RowSpacing = 8,
            Margin = new Thickness(10)
        };
        Grid.SetRow(navRow, 0);
        Grid.SetRow(quickLinks, 1);
        Grid.SetRow(viewportLayer, 2);
        Grid.SetRow(_pageStatusText, 3);
        root.Children.Add(navRow);
        root.Children.Add(quickLinks);
        root.Children.Add(viewportLayer);
        root.Children.Add(_pageStatusText);
        Content = root;
    }

    public bool IsOskOpen => _oskPanel.IsVisible;
    public bool IsVirtualPointerActive => _virtualPointerMode;

    public void EnsureActivated()
    {
        if (_webView is null)
            NavigateTo(_urlBox.Text ?? "https://www.pcgamingwiki.com/");
    }

    public bool HandleGamepad(GamepadNavigationAction action)
    {
        if (_oskPanel.IsVisible)
        {
            _oskPanel.HandleGamepad(action);
            return true;
        }

        if (action == GamepadNavigationAction.Search)
        {
            OpenOsk(forUrl: true);
            return true;
        }

        if (!_virtualPointerMode) return false;

        const double step = 36;
        switch (action)
        {
            case GamepadNavigationAction.Up:
                _virtualPointer.MoveBy(0, -step, _webHost.Bounds.Size);
                _webView?.InjectVirtualPointerMove(_virtualPointer.PointerPosition.X, _virtualPointer.PointerPosition.Y);
                return true;
            case GamepadNavigationAction.Down:
                _virtualPointer.MoveBy(0, step, _webHost.Bounds.Size);
                _webView?.InjectVirtualPointerMove(_virtualPointer.PointerPosition.X, _virtualPointer.PointerPosition.Y);
                return true;
            case GamepadNavigationAction.Left:
                _virtualPointer.MoveBy(-step, 0, _webHost.Bounds.Size);
                _webView?.InjectVirtualPointerMove(_virtualPointer.PointerPosition.X, _virtualPointer.PointerPosition.Y);
                return true;
            case GamepadNavigationAction.Right:
                _virtualPointer.MoveBy(step, 0, _webHost.Bounds.Size);
                _webView?.InjectVirtualPointerMove(_virtualPointer.PointerPosition.X, _virtualPointer.PointerPosition.Y);
                return true;
            case GamepadNavigationAction.Play:
                _webView?.InjectVirtualClick(_virtualPointer.PointerPosition.X, _virtualPointer.PointerPosition.Y);
                return true;
            default:
                return false;
        }
    }

    public void ScrollPage(int deltaY)
    {
        if (_webView is null) return;
        var x = Math.Max(40, _webHost.Bounds.Width / 2);
        var y = Math.Max(40, _webHost.Bounds.Height / 2);
        _webView.InjectVirtualScroll(x, y, 0, deltaY);
    }

    private Button MakeQuickLinkPill(string label, string url)
    {
        var btn = new Button { Content = label, Padding = new Thickness(10, 4) };
        btn.Click += (_, _) => NavigateTo(url);
        return btn;
    }

    private void NavigateTo(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || _disposed) return;
        _urlBox.Text = url.Trim();
        EnsureWebViewCreated(url.Trim());
        _webView?.Navigate(url.Trim());
    }

    private void ToggleVirtualPointerMode()
    {
        _virtualPointerMode = !_virtualPointerMode;
        _pointerModeBtn.Content = _virtualPointerMode ? "Pointer: On" : "Pointer: Off";
        if (_virtualPointerMode)
        {
            if (!_pointerModeBtn.Classes.Contains("accent")) _pointerModeBtn.Classes.Add("accent");
            _virtualPointer.MoveBy(1, 1, _webHost.Bounds.Size);
        }
        else
        {
            _pointerModeBtn.Classes.Remove("accent");
            _virtualPointer.Hide();
        }
    }

    private void OpenOsk(bool forUrl)
    {
        _oskForUrl = forUrl;
        _oskPanel.Open(
            forUrl ? (_urlBox.Text ?? "https://") : "",
            prompt: forUrl ? "Enter URL or search" : "Type into page",
            maxLength: 512,
            extended: true);
    }

    private void OnOskClosed(string? value)
    {
        _oskPanel.IsVisible = false;
        if (value is null) return;
        if (_oskForUrl)
            NavigateTo(value);
        else
            _webView?.InjectText(value);
    }

    private void EnsureWebViewCreated(string initialUrl)
    {
        if (_disposed || _webView is not null) return;

        CefOffscreenRuntime runtime;
        XdgPlatformPaths paths;
        if (_coreServices is not null)
        {
            runtime = _coreServices.CefRuntime;
            paths = _coreServices.Platform.Paths as XdgPlatformPaths ?? XdgPlatformPaths.Resolve();
        }
        else
        {
            paths = XdgPlatformPaths.Resolve();
            _ownedCefRuntime = new CefOffscreenRuntime(paths);
            runtime = _ownedCefRuntime;
        }

        _webView = new LinuxWebViewControl(runtime, paths, profileKey: "overlay-browser", initialUrl: initialUrl);
        _webView.NavigationStateChanged += (_, args) =>
        {
            _backBtn.IsEnabled = args.CanGoBack;
            _forwardBtn.IsEnabled = args.CanGoForward;
            if (!string.IsNullOrWhiteSpace(args.CurrentUrl) && !_urlBox.IsFocused)
                _urlBox.Text = args.CurrentUrl;
            _pageStatusText.Text = args.IsLoading
                ? $"Loading {args.CurrentUrl}…"
                : (string.IsNullOrWhiteSpace(args.Title) ? args.CurrentUrl : $"{args.Title} · {args.CurrentUrl}");
        };
        _webHost.Child = _webView;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_webView is not null)
        {
            try { await _webView.DisposeAsync(); } catch { }
        }
        if (_ownedCefRuntime is not null)
        {
            try { await _ownedCefRuntime.ShutdownAsync(); } catch { }
        }
    }
}

/// <summary>
/// Multi-Game Quick Resume switcher backed by <see cref="LinuxGameSessionRegistry"/> and
/// <see cref="LinuxSuspensionGuard"/> anti-cheat protection (EAC, BattlEye, Vanguard, etc.).
/// Shared by both <see cref="GameOverlayWindow"/> and <see cref="QuickMenuWindow"/>.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class OverlayQuickResumePanel : UserControl
{
    private readonly LibraryStore? _store;
    private readonly LinuxGameSession? _primarySession;
    private readonly LinuxGameSessionRegistry? _registry;
    private readonly Window _ownerWindow;
    private readonly Dictionary<long, string> _gameTitles = [];

    private readonly TextBlock _headerInfoText;
    private readonly Button _suspendCurrentBtn;
    private readonly StackPanel _sessionsPanel;
    private bool _subscribed;
    private bool _busy;

    public OverlayQuickResumePanel(
        Window ownerWindow,
        LibraryStore? store,
        LinuxGameSession? primarySession,
        LinuxGameSessionRegistry? registry = null,
        Game? currentGame = null)
    {
        _ownerWindow = ownerWindow;
        _store = store;
        _primarySession = primarySession;
        _registry = registry;

        if (currentGame is not null)
            _gameTitles[currentGame.Id] = currentGame.Title;

        _headerInfoText = new TextBlock { Text = "Quick Resume (Multi-Game)", FontWeight = FontWeight.SemiBold };
        _suspendCurrentBtn = new Button { Content = "Suspend Current", Classes = { "accent" } };
        _suspendCurrentBtn.Click += async (_, _) => await SuspendCurrentAsync();

        var refreshBtn = new Button { Content = "Refresh Sessions" };
        refreshBtn.Click += async (_, _) => await RefreshAsync();

        _sessionsPanel = new StackPanel { Spacing = 8 };

        Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new WrapPanel
                {
                    ItemSpacing = 8,
                    LineSpacing = 6,
                    Children = { _headerInfoText, _suspendCurrentBtn, refreshBtn }
                },
                _sessionsPanel
            }
        };

        if (_registry is not null)
        {
            _registry.SessionsChanged += OnRegistrySessionsChanged;
            _subscribed = true;
        }
    }

    public event Action<string>? StatusChanged;
    public event Action? SessionStateChanged;

    public async Task RefreshAsync()
    {
        await ResolveMissingTitlesAsync();
        RenderSessions();
    }

    public void Detach()
    {
        if (_subscribed && _registry is not null)
        {
            _registry.SessionsChanged -= OnRegistrySessionsChanged;
            _subscribed = false;
        }
    }

    private void OnRegistrySessionsChanged() =>
        Dispatcher.UIThread.Post(() => _ = RefreshAsync());

    private IReadOnlyList<LinuxGameSession> CollectSessions()
    {
        var list = new List<LinuxGameSession>();
        var seen = new HashSet<long>();
        if (_registry is not null)
        {
            foreach (var s in _registry.ActiveSessions)
            {
                if (seen.Add(s.GameCopyId))
                    list.Add(s);
            }
        }
        if (_primarySession is not null && !_primarySession.Completion.IsCompleted && seen.Add(_primarySession.GameCopyId))
            list.Add(_primarySession);
        return list;
    }

    private async Task ResolveMissingTitlesAsync()
    {
        if (_store is null) return;
        var sessions = CollectSessions();
        if (sessions.All(s => _gameTitles.ContainsKey(s.GameId))) return;
        try
        {
            var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            foreach (var g in games)
                _gameTitles[g.Id] = g.Title;
        }
        catch { }
    }

    public void RenderSessions()
    {
        _sessionsPanel.Children.Clear();
        var sessions = CollectSessions();

        var runningUnpaused = sessions.FirstOrDefault(s => !s.IsPaused);
        if (runningUnpaused is not null)
        {
            var blocked = CheckAntiCheatSafe(runningUnpaused, out var acName);
            _suspendCurrentBtn.IsEnabled = runningUnpaused.CanPause && !blocked;
            _suspendCurrentBtn.Content = blocked
                ? $"Suspend Blocked ({acName})"
                : "Suspend Current";
        }
        else
        {
            _suspendCurrentBtn.IsEnabled = false;
            _suspendCurrentBtn.Content = "Suspend Current";
        }

        _headerInfoText.Text = sessions.Count switch
        {
            0 => "Quick Resume · No active game sessions",
            1 => $"Quick Resume · 1 active session ({sessions.Count(s => s.IsPaused)} suspended)",
            _ => $"Quick Resume · {sessions.Count} sessions ({sessions.Count(s => s.IsPaused)} suspended)"
        };

        if (sessions.Count == 0)
        {
            _sessionsPanel.Children.Add(new TextBlock
            {
                Text = "Launch a game from LaunchLess to pause/resume in RAM or switch between multiple running titles.",
                Classes = { "caption" },
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        foreach (var session in sessions.OrderBy(s => s.IsPaused ? 1 : 0))
            _sessionsPanel.Children.Add(BuildSessionCard(session, sessions.Count > 1));
    }

    private Control BuildSessionCard(LinuxGameSession session, bool isMultiGame)
    {
        var title = _gameTitles.TryGetValue(session.GameId, out var resolved)
            ? resolved
            : $"Game #{session.GameId}";
        var elapsed = session.ElapsedPlayed;
        var timeLabel = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        string? antiCheatName = null;
        var antiCheatBlocked = !session.IsPaused && CheckAntiCheatSafe(session, out antiCheatName);

        var statusPill = new Border
        {
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(8, 2),
            Background = new SolidColorBrush(Color.Parse(session.IsPaused ? "#B45309" : "#15803D")),
            Child = new TextBlock
            {
                Text = session.IsPaused ? "SUSPENDED" : "RUNNING",
                FontSize = 10.5,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White
            }
        };

        var headerRow = new WrapPanel
        {
            ItemSpacing = 8,
            LineSpacing = 4,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                statusPill,
                new TextBlock { Text = timeLabel, Classes = { "caption" }, VerticalAlignment = VerticalAlignment.Center }
            }
        };

        if (antiCheatBlocked)
        {
            headerRow.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(8, 2),
                Background = new SolidColorBrush(Color.Parse("#B91C1C")),
                Child = new TextBlock
                {
                    Text = $"Anti-Cheat Protected ({antiCheatName})",
                    FontSize = 10.5,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brushes.White
                }
            });
        }

        var actions = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };

        if (session.IsPaused)
        {
            var resumeBtn = new Button
            {
                Content = isMultiGame ? "Switch To Game" : "Resume Selected",
                Classes = { "accent" }
            };
            resumeBtn.Click += async (_, _) => await ResumeOrSwitchAsync(session);
            actions.Children.Add(resumeBtn);
        }
        else
        {
            var pauseBtn = new Button
            {
                Content = antiCheatBlocked ? "Suspend Disabled (Anti-Cheat)" : "Suspend",
                IsEnabled = session.CanPause && !antiCheatBlocked
            };
            pauseBtn.Click += async (_, _) => await PauseSessionAsync(session);
            actions.Children.Add(pauseBtn);
        }

        var terminateBtn = new Button { Content = "Terminate Safely" };
        terminateBtn[!Button.ForegroundProperty] = this.GetResourceObservable("ErrorBrush").ToBinding();
        terminateBtn.Click += async (_, _) => await TerminateSessionAsync(session, title);
        actions.Children.Add(terminateBtn);

        var body = new StackPanel { Spacing = 6, Children = { headerRow } };
        if (antiCheatBlocked)
        {
            body.Children.Add(new TextBlock
            {
                Text = $"Suspension is blocked while {antiCheatName} is active to prevent anti-cheat disconnects or account bans.",
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.Parse("#F59E0B"))
            });
        }
        body.Children.Add(actions);

        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 8),
            BorderThickness = new Thickness(1),
            Child = body
        };
        card[!Border.BackgroundProperty] = this.GetResourceObservable("SurfaceBrush").ToBinding();
        card[!Border.BorderBrushProperty] = this.GetResourceObservable("LineBrush").ToBinding();
        return card;
    }

    private static bool CheckAntiCheatSafe(LinuxGameSession session, out string? antiCheatName)
    {
        antiCheatName = null;
        try
        {
            return session.IsQuickResumeBlockedByAntiCheat(out antiCheatName);
        }
        catch
        {
            return false;
        }
    }

    private async Task SuspendCurrentAsync()
    {
        var target = CollectSessions().FirstOrDefault(s => !s.IsPaused);
        if (target is null) return;
        await PauseSessionAsync(target);
    }

    private async Task PauseSessionAsync(LinuxGameSession session)
    {
        if (_busy) return;
        if (CheckAntiCheatSafe(session, out var ac))
        {
            StatusChanged?.Invoke($"Quick Resume blocked: anti-cheat ({ac}) is running to prevent bans.");
            RenderSessions();
            return;
        }

        _busy = true;
        try
        {
            await session.SetPausedAsync(true);
            StatusChanged?.Invoke("Game suspended cleanly in RAM.");
            SessionStateChanged?.Invoke();
            RenderSessions();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(ex.Message);
        }
        finally { _busy = false; }
    }

    private async Task ResumeOrSwitchAsync(LinuxGameSession session)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (_registry is not null && _registry.TryGetSession(session.GameCopyId, out _))
            {
                // Pause any other running unprotected games before resuming the selected game
                foreach (var other in _registry.ActiveSessions)
                {
                    if (other.GameCopyId == session.GameCopyId || other.IsPaused || !other.CanPause) continue;
                    if (CheckAntiCheatSafe(other, out var ac))
                    {
                        StatusChanged?.Invoke($"Left another game running because anti-cheat ({ac}) blocks suspension.");
                        continue;
                    }
                    await other.SetPausedAsync(true);
                }
                await _registry.ResumeSessionAsync(session.GameCopyId, pauseOthers: false);
            }
            else
            {
                await session.SetPausedAsync(false);
            }
            StatusChanged?.Invoke("Game resumed.");
            SessionStateChanged?.Invoke();
            RenderSessions();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(ex.Message);
        }
        finally { _busy = false; }
    }

    private async Task TerminateSessionAsync(LinuxGameSession session, string title)
    {
        if (_busy) return;
        var confirmed = await ConfirmDialog.ShowAsync(
            _ownerWindow,
            "Terminate game session",
            $"Send SIGTERM to '{title}' (escalating to SIGKILL if unresponsive)? Unsaved progress will be lost.",
            "Terminate",
            "Cancel",
            isDestructive: true);
        if (!confirmed) return;

        _busy = true;
        try
        {
            StatusChanged?.Invoke($"Terminating {title}…");
            if (_registry is not null && _registry.TryGetSession(session.GameCopyId, out _))
                await _registry.ForceQuitSessionAsync(session.GameCopyId);
            else
                await session.ForceQuitAsync();
            StatusChanged?.Invoke($"{title} terminated.");
            SessionStateChanged?.Invoke();
            RenderSessions();
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(ex.Message);
        }
        finally { _busy = false; }
    }
}
