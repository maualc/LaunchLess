using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;

namespace LaunchLess.App.Avalonia;

/// <summary>
/// Windows-parity Compare Steam libraries modal:
/// Steam-only friend picker + Add friend + horizontal participant pills (avatar, name, game count, remove),
/// Search games + Show filter (All games / Shared / Everyone / Exclusive) + Include my library toggle +
/// responsive portrait cover art grid (library_600x900.jpg with local library fallback).
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class SteamLibraryComparisonWindow : Window
{
    private sealed record SteamFriendChoice(string SteamId, string Name, string? AvatarPath)
    {
        public override string ToString() => Name;
    }

    private sealed class ParticipantState
    {
        public string? SteamId { get; init; }
        public required string Name { get; init; }
        public string? AvatarPath { get; init; }
        public bool CanRemove { get; init; }
        public bool IsLoading { get; set; } = true;
        public string StatusText { get; set; } = "Loading…";
        public Dictionary<uint, string>? Games { get; set; }
    }

    private sealed record MergedGame(uint AppId, string Title, string[] Owners);

    private readonly LibraryStore _store;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly ResolvedAppearancePalette _palette;
    private readonly CancellationTokenSource _lifetime = new();

    private readonly ComboBox _friendPicker;
    private readonly Button _addFriendBtn;
    private readonly StackPanel _participantsPanel;
    private readonly ScrollViewer _participantsScroll;
    private readonly TextBox _searchBox;
    private readonly ComboBox _filterCombo;
    private readonly CheckBox _includeOwnBox;
    private readonly TextBlock _resultCountText;
    private readonly ScrollViewer _gamesScroll;
    private readonly UniformGrid _gamesGrid;
    private readonly TextBlock _emptyMessageText;

    private readonly List<SteamFriendChoice> _allSteamFriends = [];
    private readonly List<ParticipantState> _participants = [];
    private readonly Dictionary<uint, Game> _localSteamGamesByAppId = [];
    private readonly Dictionary<string, Bitmap?> _avatarCache = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _resizeTimer;

    private string? _accessToken;
    private string? _apiKey;
    private string? _ownSteamId;
    private bool _credentialsLoaded;
    private int _gridColumns = 6;
    private bool _closed;

    public SteamLibraryComparisonWindow(
        LibraryStore store,
        AvaloniaCoreServices? coreServices = null,
        string? initialFriendSteamId = null,
        string? initialFriendName = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _coreServices = coreServices;
        _palette = AvaloniaAppearanceService.Current;

        Title = Loc.T("FriendsCompareLibraryTitle", "Compare Steam libraries");
        Width = 1060;
        Height = 760;
        MinWidth = 720;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#242A35");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            if (!_closed) UpdateGridColumns();
        };

        // Row 0: Header ("Compare Steam libraries" + X close button)
        var closeBtn = new Button
        {
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new global::Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse("M5,5 L15,15 M15,5 L5,15"),
                Width = 12,
                Height = 12,
                Margin = new Thickness(0),
                Stretch = Stretch.Uniform,
                Stroke = textBrush,
                StrokeThickness = 1.8,
                StrokeLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        ToolTip.SetTip(closeBtn, Loc.T("UiClose", "Close"));
        closeBtn.Click += (_, _) => Close();

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        header.Children.Add(new TextBlock
        {
            Text = Loc.T("FriendsCompareLibraryTitle", "Compare Steam libraries"),
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);

        // Row 1: Participants card (FriendPicker + Add friend | Horizontal participant pills)
        _friendPicker = new ComboBox
        {
            Width = 185,
            Height = 36,
            PlaceholderText = Loc.T("FriendsCompareLibraryPickFriend", "Select Steam friend")
        };

        _addFriendBtn = new Button
        {
            Content = Loc.T("FriendsCompareLibraryAddFriend", "Add friend"),
            Height = 36,
            Padding = new Thickness(14, 0),
            IsEnabled = false
        };
        _friendPicker.SelectionChanged += (_, _) => _addFriendBtn.IsEnabled = _friendPicker.SelectedItem is SteamFriendChoice;
        _addFriendBtn.Click += (_, _) => AddSelectedFriend();

        var pickerStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _friendPicker, _addFriendBtn }
        };

        _participantsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        _participantsScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _participantsPanel
        };

        var participantsGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 14
        };
        participantsGrid.Children.Add(pickerStack);
        Grid.SetColumn(_participantsScroll, 1);
        participantsGrid.Children.Add(_participantsScroll);

        var participantsCard = new Border
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 10),
            Child = participantsGrid
        };

        // Row 2: Filters & Result count
        _searchBox = new TextBox
        {
            Height = 36,
            PlaceholderText = ""
        };
        _searchBox.TextChanged += (_, _) => RebuildComparisonGrid();

        _filterCombo = new ComboBox
        {
            Width = 200,
            Height = 36,
            ItemsSource = new[]
            {
                Loc.T("FriendsCompareLibraryAll", "All games"),
                Loc.T("FriendsCompareLibraryShared", "Shared"),
                Loc.T("FriendsCompareLibraryEveryone", "Everyone"),
                Loc.T("FriendsCompareLibraryExclusive", "Exclusive")
            },
            SelectedIndex = 0
        };
        _filterCombo.SelectionChanged += (_, _) => RebuildComparisonGrid();

        _includeOwnBox = new CheckBox
        {
            Content = Loc.T("FriendsCompareLibraryIncludeOwn", "Include my library"),
            IsChecked = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        _includeOwnBox.IsCheckedChanged += (_, _) =>
        {
            RebuildParticipantPills();
            RebuildComparisonGrid();
        };

        var includeOwnPill = new Border
        {
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 0),
            Height = 36,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = _includeOwnBox
        };

        _resultCountText = new TextBlock
        {
            Foreground = mutedBrush,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(6, 0, 0, 8)
        };

        StackPanel LabeledField(string label, Control field) => new()
        {
            Spacing = 5,
            Children =
            {
                new TextBlock { Text = label, FontSize = 12, Foreground = mutedBrush },
                field
            }
        };

        var filtersGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"),
            ColumnSpacing = 12
        };
        var searchField = LabeledField(Loc.T("FriendsCompareLibrarySearch", "Search games"), _searchBox);
        var showField = LabeledField(Loc.T("FriendsCompareLibraryShow", "Show"), _filterCombo);
        filtersGrid.Children.Add(searchField);
        Grid.SetColumn(showField, 1);
        filtersGrid.Children.Add(showField);
        Grid.SetColumn(includeOwnPill, 2);
        filtersGrid.Children.Add(includeOwnPill);
        Grid.SetColumn(_resultCountText, 3);
        filtersGrid.Children.Add(_resultCountText);

        // Row 3: Portrait cover art grid
        _gamesGrid = new UniformGrid
        {
            Columns = _gridColumns,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 0, -12, 0)
        };
        _emptyMessageText = new TextBlock
        {
            Foreground = mutedBrush,
            FontSize = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(24)
        };

        var gamesHost = new Grid
        {
            Children = { _gamesGrid, _emptyMessageText }
        };

        _gamesScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = gamesHost
        };
        _gamesScroll.PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty && !_closed)
            {
                _resizeTimer.Stop();
                _resizeTimer.Start();
            }
        };

        var root = new Grid
        {
            Margin = new Thickness(22, 18, 22, 18),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*"),
            RowSpacing = 14
        };
        root.Children.Add(header);
        Grid.SetRow(participantsCard, 1);
        root.Children.Add(participantsCard);
        Grid.SetRow(filtersGrid, 2);
        root.Children.Add(filtersGrid);
        Grid.SetRow(_gamesScroll, 3);
        root.Children.Add(_gamesScroll);

        Content = root;

        // Populate Steam-only friends list from live FriendsService
        LoadSteamFriendChoices();

        // Add "You" participant
        _participants.Add(new ParticipantState
        {
            SteamId = null,
            Name = Loc.T("FriendsCompareLibraryYou", "You"),
            CanRemove = false
        });

        // Add initial friend if provided
        if (!string.IsNullOrWhiteSpace(initialFriendSteamId) && CoreSteamCredentialStore.IsValidSteamId64(initialFriendSteamId.Trim()))
        {
            var id = initialFriendSteamId.Trim();
            var match = _allSteamFriends.FirstOrDefault(f => string.Equals(f.SteamId, id, StringComparison.Ordinal));
            _participants.Add(new ParticipantState
            {
                SteamId = id,
                Name = !string.IsNullOrWhiteSpace(initialFriendName) ? initialFriendName : (match?.Name ?? id),
                AvatarPath = match?.AvatarPath,
                CanRemove = true
            });
        }

        RefreshFriendPicker();
        RebuildParticipantPills();

        Opened += async (_, _) => await InitializeAndLoadAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _resizeTimer.Stop();
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        foreach (var bmp in _avatarCache.Values)
            bmp?.Dispose();
        _avatarCache.Clear();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private void LoadSteamFriendChoices()
    {
        _allSteamFriends.Clear();
        var friends = _coreServices?.Friends.Friends ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in friends)
        {
            foreach (var acc in entry.Accounts)
            {
                if (!string.Equals(acc.Provider, "Steam", StringComparison.OrdinalIgnoreCase)) continue;
                var steamId = acc.ExternalId?.Trim();
                if (string.IsNullOrWhiteSpace(steamId) || !CoreSteamCredentialStore.IsValidSteamId64(steamId)) continue;
                if (!seen.Add(steamId)) continue;
                var display = !string.IsNullOrWhiteSpace(entry.Name) ? entry.Name : acc.DisplayName;
                _allSteamFriends.Add(new SteamFriendChoice(steamId, display, entry.AvatarPath ?? acc.AvatarPath));
            }
        }
        _allSteamFriends.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
    }

    private void RefreshFriendPicker()
    {
        var activeIds = _participants
            .Where(p => !string.IsNullOrWhiteSpace(p.SteamId))
            .Select(p => p.SteamId!)
            .ToHashSet(StringComparer.Ordinal);
        var available = _allSteamFriends.Where(f => !activeIds.Contains(f.SteamId)).ToArray();
        _friendPicker.ItemsSource = available;
        _friendPicker.SelectedIndex = available.Length > 0 ? 0 : -1;
        _addFriendBtn.IsEnabled = _friendPicker.SelectedItem is SteamFriendChoice;
    }

    private void AddSelectedFriend()
    {
        if (_friendPicker.SelectedItem is not SteamFriendChoice choice) return;
        if (_participants.Any(p => string.Equals(p.SteamId, choice.SteamId, StringComparison.Ordinal))) return;

        var participant = new ParticipantState
        {
            SteamId = choice.SteamId,
            Name = choice.Name,
            AvatarPath = choice.AvatarPath,
            CanRemove = true
        };
        _participants.Add(participant);
        RefreshFriendPicker();
        RebuildParticipantPills();
        _participantsScroll.Offset = new Vector(double.MaxValue, 0);
        _ = LoadParticipantLibraryAsync(participant);
    }

    private async Task InitializeAndLoadAsync()
    {
        if (_closed) return;
        try
        {
            var ct = _lifetime.Token;
            // Load local Steam games for artwork fallback and own library baseline
            var localGames = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct);
            _localSteamGamesByAppId.Clear();
            foreach (var game in localGames)
            {
                foreach (var copy in game.SourceCopies)
                {
                    if (!copy.IsRetired && copy.Store.Equals("Steam", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                    {
                        _localSteamGamesByAppId.TryAdd(appId, game);
                    }
                }
            }

            if (_coreServices is not null)
            {
                var webSession = await _coreServices.SteamCredentials.GetWebSessionAsync(ct);
                _accessToken = webSession?.AuthorizationToken;
                _ownSteamId = webSession?.AccountId;
                _apiKey = await _coreServices.SteamCredentials.GetApiKeyAsync(ct);
                _ownSteamId ??= await _coreServices.SteamCredentials.GetConnectedSteamIdAsync(ct);
            }
            _ownSteamId ??= await _store.GetPreferenceAsync("steam.id", ct);
            _credentialsLoaded = true;

            if (_closed) return;
            UpdateGridColumns();

            var tasks = _participants.Select(LoadParticipantLibraryAsync).ToArray();
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task LoadParticipantLibraryAsync(ParticipantState participant)
    {
        if (_closed) return;
        participant.IsLoading = true;
        participant.StatusText = "Loading…";
        RebuildParticipantPills();
        RebuildComparisonGrid();

        try
        {
            var ct = _lifetime.Token;
            if (!_credentialsLoaded)
                await Task.Delay(50, ct);

            if (participant.SteamId is null)
            {
                var ownGames = new Dictionary<uint, string>();
                foreach (var (appId, game) in _localSteamGamesByAppId)
                    ownGames.TryAdd(appId, game.Title);

                if ((!string.IsNullOrWhiteSpace(_accessToken) || !string.IsNullOrWhiteSpace(_apiKey))
                    && !string.IsNullOrWhiteSpace(_ownSteamId)
                    && CoreSteamCredentialStore.IsValidSteamId64(_ownSteamId))
                {
                    CoreSteamWebApiClient? ownedClient = null;
                    var client = _coreServices?.SteamWebApi ?? (ownedClient = new CoreSteamWebApiClient());
                    try
                    {
                        var remoteOwn = await client.GetComparisonLibraryAsync(_accessToken, _apiKey, _ownSteamId, ownLibrary: true, ct);
                        if (remoteOwn is not null)
                        {
                            foreach (var (appId, name) in remoteOwn)
                                ownGames.TryAdd(appId, string.IsNullOrWhiteSpace(name) ? $"Steam App {appId}" : name);
                        }
                    }
                    catch { }
                    finally { ownedClient?.Dispose(); }
                }

                participant.Games = ownGames;
                participant.StatusText = $"Games ({ownGames.Count})";
            }
            else
            {
                if (string.IsNullOrWhiteSpace(_accessToken) && string.IsNullOrWhiteSpace(_apiKey))
                {
                    participant.Games = null;
                    participant.StatusText = "Connect Steam";
                }
                else
                {
                    CoreSteamWebApiClient? ownedClient = null;
                    var client = _coreServices?.SteamWebApi ?? (ownedClient = new CoreSteamWebApiClient());
                    try
                    {
                        var friendLib = await client.GetComparisonLibraryAsync(_accessToken, _apiKey, participant.SteamId, ownLibrary: false, ct);
                        if (friendLib is null)
                        {
                            participant.Games = null;
                            participant.StatusText = "Private library";
                        }
                        else
                        {
                            participant.Games = friendLib.ToDictionary(
                                kv => kv.Key,
                                kv => string.IsNullOrWhiteSpace(kv.Value) ? $"Steam App {kv.Key}" : kv.Value);
                            participant.StatusText = $"Games ({participant.Games.Count})";
                        }
                    }
                    finally { ownedClient?.Dispose(); }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch
        {
            participant.Games = null;
            participant.StatusText = "Failed";
        }
        finally
        {
            participant.IsLoading = false;
            if (!_closed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    RebuildParticipantPills();
                    RebuildComparisonGrid();
                });
            }
        }
    }

    private void RebuildParticipantPills()
    {
        _participantsPanel.Children.Clear();
        var includeOwn = _includeOwnBox.IsChecked == true;
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#242A35");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        foreach (var p in _participants)
        {
            if (p.SteamId is null && !includeOwn) continue;
            var captured = p;

            var avatar = BuildCircularAvatar(captured.Name, captured.AvatarPath, 38, raisedBrush, lineBrush);
            var info = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 2,
                Children =
                {
                    new TextBlock
                    {
                        Text = captured.Name,
                        FontSize = 13,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = textBrush,
                        MaxWidth = 140,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    },
                    new TextBlock
                    {
                        Text = captured.StatusText,
                        FontSize = 11.5,
                        Foreground = mutedBrush
                    }
                }
            };

            var pillGrid = new Grid
            {
                ColumnDefinitions = captured.CanRemove
                    ? new ColumnDefinitions("Auto,*,Auto")
                    : new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 10
            };
            pillGrid.Children.Add(avatar);
            Grid.SetColumn(info, 1);
            pillGrid.Children.Add(info);

            if (captured.CanRemove)
            {
                var removeBtn = new Button
                {
                    Content = "×",
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    FontSize = 14,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = mutedBrush,
                    VerticalAlignment = VerticalAlignment.Top,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                removeBtn.Click += (_, _) =>
                {
                    _participants.Remove(captured);
                    RefreshFriendPicker();
                    RebuildParticipantPills();
                    RebuildComparisonGrid();
                };
                Grid.SetColumn(removeBtn, 2);
                pillGrid.Children.Add(removeBtn);
            }

            _participantsPanel.Children.Add(new Border
            {
                Background = raisedBrush,
                BorderBrush = lineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8),
                MinWidth = 156,
                Child = pillGrid
            });
        }
    }

    private Control BuildCircularAvatar(string name, string? avatarPath, double size, IBrush raised, IBrush line)
    {
        var initial = name.FirstOrDefault(char.IsLetterOrDigit);
        var fallback = new TextBlock
        {
            Text = initial == default ? "?" : char.ToUpperInvariant(initial).ToString(),
            FontSize = size * 0.4,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#67E48A"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(fallback);

        if (!string.IsNullOrWhiteSpace(avatarPath) && File.Exists(avatarPath))
        {
            if (!_avatarCache.TryGetValue(avatarPath, out var bmp))
            {
                try { bmp = new Bitmap(avatarPath); }
                catch { bmp = null; }
                _avatarCache[avatarPath] = bmp;
            }
            if (bmp is not null)
            {
                grid.Children.Add(new Image { Source = bmp, Stretch = Stretch.UniformToFill });
                fallback.IsVisible = false;
            }
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2),
            Background = raised,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = grid
        };
    }

    private void UpdateGridColumns()
    {
        var width = _gamesScroll.Bounds.Width;
        if (width < 160) return;
        var cols = Math.Clamp((int)Math.Floor((width + 12) / 168.0), 2, 6);
        if (cols != _gridColumns)
        {
            _gridColumns = cols;
            _gamesGrid.Columns = _gridColumns;
        }
    }

    private void RebuildComparisonGrid()
    {
        if (_closed) return;
        _gamesGrid.Children.Clear();

        var includeOwn = _includeOwnBox.IsChecked == true;
        var activeParticipants = _participants
            .Where(p => p.SteamId is not null || includeOwn)
            .ToArray();
        var loadedParticipants = activeParticipants
            .Where(p => p.Games is not null)
            .ToArray();
        var anyLoading = activeParticipants.Any(p => p.IsLoading);

        if (loadedParticipants.Length < 2)
        {
            _resultCountText.Text = "";
            _emptyMessageText.IsVisible = true;
            _emptyMessageText.Text = anyLoading
                ? "Reading Steam libraries…"
                : "Select a Steam friend and click Add friend to compare libraries.";
            return;
        }

        // Merge games across loaded participants by Steam AppId
        var byAppId = new Dictionary<uint, (string Title, List<string> Owners)>();
        foreach (var p in loadedParticipants)
        {
            foreach (var (appId, title) in p.Games!)
            {
                if (!byAppId.TryGetValue(appId, out var entry))
                {
                    var resolvedTitle = _localSteamGamesByAppId.TryGetValue(appId, out var local) && !string.IsNullOrWhiteSpace(local.Title)
                        ? local.Title
                        : title;
                    entry = (resolvedTitle, new List<string>(loadedParticipants.Length));
                    byAppId[appId] = entry;
                }
                entry.Owners.Add(p.Name);
            }
        }

        var query = _searchBox.Text?.Trim() ?? "";
        var filterIdx = _filterCombo.SelectedIndex;
        var totalLibs = loadedParticipants.Length;

        var merged = byAppId
            .Select(kv => new MergedGame(kv.Key, kv.Value.Title, kv.Value.Owners.ToArray()))
            .Where(g => string.IsNullOrEmpty(query) || g.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(g => filterIdx switch
            {
                1 => g.Owners.Length >= 2,        // Shared
                2 => g.Owners.Length == totalLibs, // Everyone
                3 => g.Owners.Length == 1,         // Exclusive
                _ => true                          // All games
            })
            .OrderBy(g => g.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

        _resultCountText.Text = $"Games ({merged.Length})";

        if (merged.Length == 0)
        {
            _emptyMessageText.IsVisible = true;
            _emptyMessageText.Text = "No Steam games match the current filter.";
            return;
        }

        _emptyMessageText.IsVisible = false;
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var raisedBrush = AvaloniaAppearanceService.Brush(_palette, "RaisedBrush", "#242A35");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        // Render portrait cover tiles (cap at 300 visible tiles for smooth UI performance on huge libraries)
        const int maxRendered = 300;
        var visible = merged.Length > maxRendered ? merged[..maxRendered] : merged;
        foreach (var game in visible)
            _gamesGrid.Children.Add(BuildCoverTile(game, raisedBrush, lineBrush, textBrush, mutedBrush));
    }

    private Control BuildCoverTile(MergedGame game, IBrush raisedBrush, IBrush lineBrush, IBrush textBrush, IBrush mutedBrush)
    {
        var ownersLabel = string.Join(" · ", game.Owners);
        var fallback = new TextBlock
        {
            Text = game.Title,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10)
        };

        var coverImg = new Image { Stretch = Stretch.UniformToFill };
        var candidates = new List<string>(4);
        if (_localSteamGamesByAppId.TryGetValue(game.AppId, out var local) && !string.IsNullOrWhiteSpace(local.CoverPath))
            candidates.Add(local.CoverPath);
        candidates.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{game.AppId}/library_600x900.jpg");
        candidates.Add($"https://cdn.cloudflare.steamstatic.com/steam/apps/{game.AppId}/library_600x900.jpg");
        candidates.Add($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{game.AppId}/header.jpg");

        AvaloniaArtworkCache.LoadIntoImage(
            coverImg,
            candidates,
            decodeWidth: 260,
            onLoaded: loaded =>
            {
                if (loaded && !_closed)
                    fallback.IsVisible = false;
            },
            _lifetime.Token);

        var coverBox = new Border
        {
            Height = 225,
            Background = raisedBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            Child = new Grid { Children = { fallback, coverImg } }
        };

        var tile = new StackPanel
        {
            Margin = new Thickness(0, 0, 12, 16),
            Spacing = 6,
            Children =
            {
                coverBox,
                new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = game.Title,
                            FontSize = 12.5,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = textBrush,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        },
                        new TextBlock
                        {
                            Text = ownersLabel,
                            FontSize = 11,
                            Foreground = mutedBrush,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxLines = 2,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            }
        };

        ToolTip.SetTip(tile, $"{game.Title}\n{ownersLabel}");
        return tile;
    }
}
