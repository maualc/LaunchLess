using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Threading;

namespace LaunchLess.Desktop.Services.Friends;

/// <summary>The state of one platform in the friends list, for the panel and the settings.</summary>
public sealed class FriendProviderStatus(string provider, bool experimental) : INotifyPropertyChanged
{
    private FriendListState _state = FriendListState.Pending;
    private string _message = "";
    private int _count;
    private bool _enabled = true;
    private DateTimeOffset? _updatedAtUtc;

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Provider { get; } = provider;
    public string Name => FriendProviders.DisplayName(Provider);
    public bool Experimental { get; } = experimental;
    public FriendListState State { get => _state; set { if (Set(ref _state, value)) { Notify(nameof(StateText)); Notify(nameof(IsConnected)); Notify(nameof(HasProblem)); } } }
    public string Message { get => _message; set { if (Set(ref _message, value)) Notify(nameof(StateText)); } }
    public int Count { get => _count; set { if (Set(ref _count, value)) Notify(nameof(StateText)); } }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public DateTimeOffset? UpdatedAtUtc { get => _updatedAtUtc; set => Set(ref _updatedAtUtc, value); }
    public bool IsConnected => State is FriendListState.Complete or FriendListState.PrivateList or FriendListState.NoPermission
        or FriendListState.Unavailable or FriendListState.NeedsReconnect;
    public bool HasProblem => State is FriendListState.PrivateList or FriendListState.NoPermission or FriendListState.Unavailable or FriendListState.NeedsReconnect;

    public string StateText => State switch
    {
        FriendListState.Complete => Count == 1 ? LocalizationService.TranslateKey("FriendsStateOneFriend") : LocalizationService.FormatKey("FriendsStateFriends", Count),
        FriendListState.Pending => LocalizationService.TranslateKey("FriendsStatePending"),
        FriendListState.NotConnected => LocalizationService.TranslateKey("FriendsStateNotConnected"),
        FriendListState.Disabled => LocalizationService.TranslateKey("FriendsStateDisabled"),
        _ => string.IsNullOrWhiteSpace(Message) ? LocalizationService.TranslateKey("FriendsStateUnavailable") : Message
    };

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(property!);
        return true;
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>
/// The unified friends list of the open profile. It reads every connected platform, keeps the list in the library (nicknames,
/// favourites and joined accounts stay there) and the states in memory. While a window shows the friends it reads the states
/// every minute and the whole lists every ten minutes; a platform that fails waits a few minutes before it is asked again.
/// Shared by the desktop panel and Console, on the UI thread.
/// </summary>
public sealed class FriendsService : INotifyPropertyChanged, IDisposable
{
    public static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ListInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);
    private const string EnabledPreferencePrefix = "friends.provider.";

    private readonly LibraryStore _store;
    private readonly Dictionary<string, IFriendSource> _sources = new(StringComparer.Ordinal);
    private readonly FriendAvatarCache _avatars;
    private readonly Dictionary<(string Provider, string ExternalId), FriendPresence> _presence = [];
    private readonly Dictionary<long, FriendEntry> _entries = [];
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _disposed = new();
    private IReadOnlyList<StoredFriendPerson> _people = [];
    private Dictionary<(string Provider, string Owner), int>? _importedCounts;
    private IReadOnlyList<FriendGameLink> _links = [];
    private DateTimeOffset _lastList = DateTimeOffset.MinValue, _lastPresence = DateTimeOffset.MinValue;
    private Task? _refresh;
    private bool _pendingForcedRefresh;
    private FriendReadMode _pendingForcedMode;
    private bool _active, _started, _isRefreshing, _avatarsRunning;
    private int _playingCount, _onlineCount;

    public FriendsService(LibraryStore store, IEnumerable<IFriendSource> sources, FriendAvatarCache avatars)
    {
        _store = store;
        _avatars = avatars;
        foreach (var source in sources) _sources[source.Provider] = source;
        foreach (var provider in FriendProviders.All)
            Providers.Add(new FriendProviderStatus(provider, FriendProviders.IsExperimental(provider))
            { State = _sources.ContainsKey(provider) ? FriendListState.Pending : FriendListState.NotConnected });
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = PresenceInterval };
        _timer.Tick += (_, _) => { if (_active) _ = RefreshSafelyAsync(DueMode()); };
    }

    public void SetPluginSources(IEnumerable<IFriendSource> pluginSources)
    {
        foreach (var existing in _sources.Keys.Where(k => k.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            _sources.Remove(existing);
            var status = Providers.FirstOrDefault(p => string.Equals(p.Provider, existing, StringComparison.OrdinalIgnoreCase));
            if (status is not null) Providers.Remove(status);
        }

        foreach (var source in pluginSources)
        {
            if (!source.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)) continue;
            _sources[source.Provider] = source;
            Providers.Add(new FriendProviderStatus(source.Provider, source.Experimental)
            {
                State = FriendListState.Pending
            });
        }
        Notify(nameof(HasAnySource));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    /// <summary>Raised after the lists changed: a refresh, a nickname, a join.</summary>
    public event EventHandler? Changed;
    /// <summary>Raised for each friend whose state changed in a refresh, with the state before.</summary>
    public event Action<FriendEntry, FriendAvailability>? PresenceChanged;

    /// <summary>Every friend: playing first, then online, then the rest; favourites first within each.</summary>
    public ResettableObservableCollection<FriendEntry> Friends { get; } = [];
    public ResettableObservableCollection<FriendEntry> PlayingFriends { get; } = [];
    public ResettableObservableCollection<FriendEntry> OnlineFriends { get; } = [];
    public ResettableObservableCollection<FriendEntry> OfflineFriends { get; } = [];
    public ObservableCollection<FriendProviderStatus> Providers { get; } = [];

    public int PlayingCount { get => _playingCount; private set => Set(ref _playingCount, value); }
    /// <summary>Online or playing.</summary>
    public int OnlineCount { get => _onlineCount; private set => Set(ref _onlineCount, value); }
    public int TotalCount => Friends.Count;
    public bool HasFriends => Friends.Count > 0;
    public bool IsRefreshing { get => _isRefreshing; private set => Set(ref _isRefreshing, value); }
    public bool HasAnySource => Providers.Any(status => status.IsConnected);
    public DateTimeOffset? LastUpdatedUtc => _lastPresence == DateTimeOffset.MinValue ? null : _lastPresence;

    /// <summary>"3 online · 12 friends", for headers.</summary>
    public string SummaryText => TotalCount == 0
        ? LocalizationService.TranslateKey("FriendsSummaryNone")
        : LocalizationService.FormatKey("FriendsSummary", OnlineCount, TotalCount);

    public void AddSource(IFriendSource source)
    {
        _sources[source.Provider] = source;
        if (Status(source.Provider) is { State: FriendListState.NotConnected } status) status.State = FriendListState.Pending;
    }

    public FriendProviderStatus? Status(string provider) => Providers.FirstOrDefault(status => status.Provider == provider);

    public IFriendSource? Source(string provider) => _sources.GetValueOrDefault(provider);

    internal int? CountImported(string provider, string ownerAccountId) =>
        _sources.ContainsKey(provider) ? _importedCounts?.GetValueOrDefault((provider, ownerAccountId)) : null;

    /// <summary>Loads the saved friends and optionally waits for the first platform refresh before presentation.</summary>
    public async Task StartAsync(
        CancellationToken ct = default,
        bool waitForInitialRefresh = false,
        TimeSpan? initialRefreshTimeout = null,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        if (_started) return;
        _started = true;
        foreach (var status in Providers)
        {
            var key = EnabledPreferencePrefix + status.Provider + ".enabled";
            var value = prefetchedPreferences is not null
                ? prefetchedPreferences.GetValueOrDefault(key)
                : await _store.GetPreferenceAsync(key, ct);
            status.Enabled = value != "false";
        }
        var initial = await Task.Run(async () => (
            People: await _store.GetFriendPeopleAsync(ct).ConfigureAwait(false),
            Links: await _store.GetFriendGameLinksAsync(ct).ConfigureAwait(false)), ct);
        _people = initial.People;
        _links = initial.Links;
        Rebuild();
        _timer.Start();
        if (_active || waitForInitialRefresh)
        {
            var refresh = RefreshSafelyAsync(FriendReadMode.Full);
            if (waitForInitialRefresh)
            {
                if (initialRefreshTimeout is { } timeout)
                {
                    await Task.WhenAny(refresh, Task.Delay(timeout, ct));
                    ct.ThrowIfCancellationRequested();
                }
                else
                {
                    await refresh.WaitAsync(ct);
                }
            }
        }
    }

    /// <summary>True while a window shows the friends: only then are the platforms asked.</summary>
    public void SetActive(bool active)
    {
        if (_active == active) return;
        _active = active;
        if (active && _started && DateTimeOffset.UtcNow - _lastPresence > PresenceInterval) _ = RefreshSafelyAsync(DueMode());
    }

    public Task RefreshAsync(bool lists = true) => RefreshSafelyAsync(lists ? FriendReadMode.Full : FriendReadMode.Presence, force: true);

    /// <summary>Clears any stale error/private state for a provider right after a new sign-in or credential update.</summary>
    public void ResetProviderForReconnect(string provider)
    {
        _retryAfter.Remove(provider);
        if (Status(provider) is { } status && status.State is FriendListState.PrivateList or FriendListState.NeedsReconnect
            or FriendListState.NoPermission or FriendListState.Unavailable or FriendListState.NotConnected)
        {
            status.State = FriendListState.Pending;
            status.Message = "";
        }
    }

    private FriendReadMode DueMode() => DateTimeOffset.UtcNow - _lastList >= ListInterval ? FriendReadMode.Full : FriendReadMode.Presence;

    private Task RefreshSafelyAsync(FriendReadMode mode, bool force = false)
    {
        if (!_started || _disposed.IsCancellationRequested) return Task.CompletedTask;
        if (_refresh is { IsCompleted: false } running)
        {
            if (force)
            {
                _pendingForcedRefresh = true;
                if (mode == FriendReadMode.Full) _pendingForcedMode = FriendReadMode.Full;
            }
            return running;
        }
        return _refresh = RunRefreshLoopAsync(mode, force);
    }

    private async Task RunRefreshLoopAsync(FriendReadMode mode, bool force)
    {
        await RunRefreshAsync(mode, force);
        while (_pendingForcedRefresh && !_disposed.IsCancellationRequested)
        {
            var nextMode = _pendingForcedMode;
            _pendingForcedRefresh = false;
            _pendingForcedMode = FriendReadMode.Presence;
            await RunRefreshAsync(nextMode, force: true);
        }
    }

    private async Task RunRefreshAsync(FriendReadMode mode, bool force)
    {
        IsRefreshing = true;
        var ct = _disposed.Token;
        try
        {
            var known = _people.SelectMany(person => person.Accounts).GroupBy(account => account.Provider)
                .ToDictionary(group => group.Key, group => (IReadOnlyCollection<StoredFriendAccount>)group.ToArray(), StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            var pending = new List<(IFriendSource Source, Task<FriendSourceResult> Read)>();
            foreach (var status in Providers)
            {
                if (!_sources.TryGetValue(status.Provider, out var source)) { status.State = FriendListState.NotConnected; continue; }
                if (!status.Enabled) { status.State = FriendListState.Disabled; ClearPresence(status.Provider); continue; }
                if (!force && _retryAfter.TryGetValue(status.Provider, out var retry) && retry > now) continue;
                // A presence-only read can succeed while Steam is still refusing the friend list.
                var providerMode = mode == FriendReadMode.Full || !known.ContainsKey(status.Provider)
                    || (status.Provider == FriendProviders.Steam && status.HasProblem)
                    ? FriendReadMode.Full : FriendReadMode.Presence;
                pending.Add((source, ReadSourceAsync(source, providerMode, known.GetValueOrDefault(status.Provider) ?? [], ct)));
            }
            if (mode == FriendReadMode.Full)
                _links = await Task.Run(() => _store.GetFriendGameLinksAsync(ct), ct);
            var rebuilt = false;
            while (pending.Count > 0)
            {
                var finishedTask = await Task.WhenAny(pending.Select(item => item.Read));
                var finishedIndex = pending.FindIndex(item => ReferenceEquals(item.Read, finishedTask));
                var (source, read) = pending[finishedIndex];
                pending.RemoveAt(finishedIndex);
                var result = await read;
                ct.ThrowIfCancellationRequested();
                await ApplyAsync(source, result, ct);
                _people = await Task.Run(() => _store.GetFriendPeopleAsync(ct), ct);
                _lastPresence = DateTimeOffset.UtcNow;
                Rebuild(notifyPresence: true);
                Notify(nameof(LastUpdatedUtc));
                rebuilt = true;
            }
            if (mode == FriendReadMode.Full) _lastList = now;
            if (!rebuilt)
            {
                _lastPresence = now;
                _people = await Task.Run(() => _store.GetFriendPeopleAsync(ct), ct);
                Rebuild(notifyPresence: true);
                Notify(nameof(LastUpdatedUtc));
            }
            if (mode == FriendReadMode.Full) _ = DownloadAvatarsAsync(tidy: true);
            else _ = DownloadAvatarsAsync(tidy: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsRefreshing = false; }
    }

    private static async Task<FriendSourceResult> ReadSourceAsync(IFriendSource source, FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        try { return await source.ReadAsync(mode, known, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) { return FriendSourceResult.Failed(source.Provider, FriendListState.Unavailable, error.Message); }
    }

    private async Task ApplyAsync(IFriendSource source, FriendSourceResult result, CancellationToken ct)
    {
        var status = Status(source.Provider)!;
        status.State = result.State;
        status.Message = result.Message ?? "";
        if (result.State != FriendListState.Complete || string.IsNullOrWhiteSpace(result.OwnerAccountId))
        {
            ClearPresence(source.Provider);
            if (result.State is FriendListState.Unavailable or FriendListState.NoPermission) _retryAfter[source.Provider] = DateTimeOffset.UtcNow + FailureBackoff;
            return;
        }
        _retryAfter.Remove(source.Provider);
        if (result.ListIncluded) await _store.ApplyFriendListAsync(source.Provider, result.OwnerAccountId, result.Friends, ct);
        else await _store.UpdateFriendIdentitiesAsync(source.Provider, result.Friends, ct);
        ClearPresence(source.Provider);
        foreach (var presence in result.Presence) _presence[(presence.Provider, presence.ExternalId)] = presence;
        var seen = result.Presence.Where(presence => presence.LastOnlineUtc is not null)
            .GroupBy(presence => presence.ExternalId).ToDictionary(group => group.Key, group => group.Max(presence => presence.LastOnlineUtc!.Value));
        await _store.SetFriendLastOnlineAsync(source.Provider, seen, ct);
        status.UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    private void ClearPresence(string provider)
    {
        foreach (var key in _presence.Keys.Where(key => key.Provider == provider).ToArray()) _presence.Remove(key);
    }

    // ---- the lists ----

    private void Rebuild(bool notifyPresence = false)
    {
        _importedCounts = _people.SelectMany(person => person.Accounts)
            .CountBy(account => (account.Provider, account.OwnerAccountId))
            .ToDictionary();
        var shownProviders = Providers.Where(status => status.Enabled && status.State is not (FriendListState.NotConnected or FriendListState.Disabled))
            .Select(status => status.Provider).ToHashSet(StringComparer.Ordinal);
        var titles = _links.GroupBy(link => NormalizeTitle(link.Title)).Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.First().GameId, StringComparer.Ordinal);
        var alive = new HashSet<long>();
        var changes = new List<(FriendEntry Entry, FriendAvailability Before)>();
        foreach (var status in Providers) status.Count = 0;
        foreach (var person in _people)
        {
            if (person.IsHidden) continue;
            var accounts = person.Accounts.Where(account => shownProviders.Contains(account.Provider) || !_started)
                .OrderBy(account => ProviderOrder(account.Provider)).ThenBy(account => account.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(account => BuildAccount(account, titles)).ToArray();
            if (accounts.Length == 0) continue;
            foreach (var account in accounts) if (Status(account.Provider) is { } status) status.Count++;
            alive.Add(person.Id);
            if (!_entries.TryGetValue(person.Id, out var entry)) _entries[person.Id] = entry = new FriendEntry(person.Id);
            var best = accounts.OrderByDescending(account => account.Availability).ThenBy(account => ProviderOrder(account.Provider)).First();
            var before = entry.Availability;
            entry.Nickname = string.IsNullOrWhiteSpace(person.Nickname) ? null : person.Nickname;
            entry.PrimaryName = accounts[0].DisplayName;
            var names = accounts.Select(account => account.DisplayName).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray();
            entry.OtherNames = entry.HasNickname ? string.Join(" · ", names) : string.Join(" · ", names.Skip(1));
            var customAvatarPath = !string.IsNullOrWhiteSpace(person.CustomAvatarPath) && File.Exists(person.CustomAvatarPath)
                ? person.CustomAvatarPath
                : null;
            entry.CustomAvatarPath = customAvatarPath;
            entry.AvatarPath = customAvatarPath
                ?? accounts.OrderByDescending(account => account.Availability >= FriendAvailability.Away && account.AvatarPath is not null)
                    .Select(account => account.AvatarPath).FirstOrDefault(path => path is not null && File.Exists(path));
            entry.Availability = best.Availability;
            entry.ActivityText = best.ActivityText;
            entry.GameTitle = best.GameTitle;
            entry.LinkedGameId = best.LinkedGameId;
            entry.IsFavorite = person.IsFavorite;
            var providers = accounts.Select(account => account.Provider).Distinct(StringComparer.Ordinal).ToArray();
            if (!entry.Providers.SequenceEqual(providers)) entry.Providers = providers;
            if (!entry.Accounts.SequenceEqual(accounts)) entry.Accounts = accounts;
            if (notifyPresence && before != entry.Availability) changes.Add((entry, before));
        }
        foreach (var id in _entries.Keys.Where(id => !alive.Contains(id)).ToArray()) _entries.Remove(id);
        var ordered = _entries.Values
            .OrderByDescending(entry => entry.IsOnline ? entry.Availability : FriendAvailability.Unknown)
            .ThenByDescending(entry => entry.IsFavorite).ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Friends.ReplaceWith(ordered);
        PlayingFriends.ReplaceWith(ordered.Where(entry => entry.IsPlaying));
        OnlineFriends.ReplaceWith(ordered.Where(entry => entry.IsOnline && !entry.IsPlaying));
        OfflineFriends.ReplaceWith(ordered.Where(entry => !entry.IsOnline));
        PlayingCount = PlayingFriends.Count;
        OnlineCount = PlayingFriends.Count + OnlineFriends.Count;
        Notify(nameof(TotalCount));
        Notify(nameof(HasFriends));
        Notify(nameof(SummaryText));
        Notify(nameof(HasAnySource));
        Notify(nameof(HasHiddenFriends));
        Changed?.Invoke(this, EventArgs.Empty);
        foreach (var (entry, before) in changes) PresenceChanged?.Invoke(entry, before);
    }

    private FriendAccountEntry BuildAccount(StoredFriendAccount account, IReadOnlyDictionary<string, long> titles)
    {
        _presence.TryGetValue((account.Provider, account.ExternalId), out var presence);
        var availability = presence?.Availability ?? FriendAvailability.Unknown;
        var gameTitle = availability == FriendAvailability.Playing ? presence?.GameTitle : null;
        var linked = availability == FriendAvailability.Playing ? ResolveGame(account.Provider, presence!.GameId, gameTitle ?? "", titles) : null;
        // a platform that names the game only by its id: the library's title, when the game is in it
        gameTitle ??= linked is { } linkedId ? _links.FirstOrDefault(link => link.GameId == linkedId)?.Title : null;
        var lastOnline = new[] { presence?.LastOnlineUtc, account.LastOnlineUtc }.Where(value => value is not null).Max();
        var path = account.AvatarPath is not null && File.Exists(account.AvatarPath) ? account.AvatarPath : null;
        return new FriendAccountEntry(account.Id, account.Provider, FriendProviders.DisplayName(account.Provider), account.DisplayName,
            account.ExternalId, path, availability, ActivityText(availability, gameTitle, presence?.Detail, presence?.Platform, lastOnline),
            gameTitle, linked, FriendProviders.ProfileUri(account.Provider, account.ExternalId, account.DisplayName, account.ProfileUrl),
            FriendProviders.ChatUri(account.Provider, account.ExternalId), FriendProviders.IsExperimental(account.Provider));
    }

    private long? ResolveGame(string provider, string? gameId, string title, IReadOnlyDictionary<string, long> titles)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            var store = provider switch
            {
                FriendProviders.Steam => "Steam",
                FriendProviders.Epic => "Epic",
                FriendProviders.Gog => "GOG",
                FriendProviders.EA => "EA",
                FriendProviders.Ubisoft => "Ubisoft",
                FriendProviders.Rockstar => "Rockstar",
                _ => null
            };
            if (store is not null && _links.FirstOrDefault(link => link.Store == store
                    && (string.Equals(link.ExternalId, gameId, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(link.ProviderNamespace, gameId, StringComparison.OrdinalIgnoreCase))) is { } exact)
                return exact.GameId;
        }
        return titles.TryGetValue(NormalizeTitle(title), out var byTitle) ? byTitle : null;
    }

    /// <summary>A title reduced to letters and digits, for matching a friend's game with the library by name.</summary>
    public static string NormalizeTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "";
        var builder = new StringBuilder(title.Length);
        foreach (var character in title.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(character)) builder.Append(char.ToLowerInvariant(character));
        }
        return builder.ToString();
    }

    public static string ActivityText(FriendAvailability availability, string? gameTitle, string? detail, string? platform, DateTimeOffset? lastOnline)
    {
        var text = availability switch
        {
            FriendAvailability.Playing when !string.IsNullOrWhiteSpace(gameTitle) => LocalizationService.FormatKey("FriendsActivityPlaying", gameTitle),
            FriendAvailability.Playing or FriendAvailability.Online => LocalizationService.TranslateKey("FriendsActivityOnline"),
            FriendAvailability.Busy => LocalizationService.TranslateKey("FriendsActivityBusy"),
            FriendAvailability.Away => LocalizationService.TranslateKey("FriendsActivityAway"),
            FriendAvailability.Offline => LastSeenText(lastOnline),
            _ => lastOnline is null ? LocalizationService.TranslateKey("FriendsActivityUnknown") : LastSeenText(lastOnline)
        };
        if (availability == FriendAvailability.Playing && !string.IsNullOrWhiteSpace(detail)) text += " · " + detail.Trim();
        if (availability >= FriendAvailability.Online && !string.IsNullOrWhiteSpace(platform)) text += " · " + platform.Trim();
        return text;
    }

    public static string LastSeenText(DateTimeOffset? lastOnline, DateTimeOffset? now = null)
    {
        if (lastOnline is not { } seen) return LocalizationService.TranslateKey("FriendsActivityOffline");
        var elapsed = (now ?? DateTimeOffset.UtcNow) - seen;
        if (elapsed < TimeSpan.FromMinutes(1)) return LocalizationService.TranslateKey("FriendsLastSeenNow");
        if (elapsed < TimeSpan.FromHours(1)) return LocalizationService.FormatKey("FriendsLastSeenMinutes", (int)elapsed.TotalMinutes);
        if (elapsed < TimeSpan.FromDays(1)) return LocalizationService.FormatKey("FriendsLastSeenHours", (int)elapsed.TotalHours);
        if (elapsed < TimeSpan.FromDays(2)) return LocalizationService.TranslateKey("FriendsLastSeenOneDay");
        if (elapsed < TimeSpan.FromDays(30)) return LocalizationService.FormatKey("FriendsLastSeenDays", (int)elapsed.TotalDays);
        return LocalizationService.FormatKey("FriendsLastSeenDate", seen.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture));
    }

    private static int ProviderOrder(string provider)
    {
        var index = FriendProviders.All.ToList().IndexOf(provider);
        return index < 0 ? int.MaxValue : index;
    }

    // ---- pictures ----

    private async Task DownloadAvatarsAsync(bool tidy)
    {
        if (_avatarsRunning) return;
        _avatarsRunning = true;
        var ct = _disposed.Token;
        try
        {
            var changed = false;
            foreach (var account in _people.SelectMany(person => person.Accounts)
                .Where(account => account.AvatarUrl is not null && (account.AvatarPath is null || !File.Exists(account.AvatarPath)))
                .OrderByDescending(account => _presence.TryGetValue((account.Provider, account.ExternalId), out var presence)
                    && presence.Availability >= FriendAvailability.Away).ToArray())
            {
                var path = await _avatars.EnsureAsync(account.AvatarUrl, ct);
                if (path is null || path == account.AvatarPath) continue;
                await _store.SetFriendAvatarPathAsync(account.Id, account.AvatarUrl, path, ct);
                changed = true;
            }
            if (changed)
            {
                _people = await _store.GetFriendPeopleAsync(ct);
                Rebuild();
            }
            if (tidy)
            {
                var inUse = _people.SelectMany(person => person.Accounts).Select(account => account.AvatarPath).ToArray();
                await Task.Run(() => _avatars.RemoveUnused(inUse), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally { _avatarsRunning = false; }
    }

    // ---- what the user changes ----

    public bool HasHiddenFriends => _people.Any(person => person.IsHidden);

    public async Task HideAsync(long personId, CancellationToken ct = default)
    {
        await _store.HideFriendAsync(personId, ct);
        await ReloadAsync(ct);
    }

    public async Task RestoreHiddenAsync(CancellationToken ct = default)
    {
        await _store.RestoreHiddenFriendsAsync(ct);
        await ReloadAsync(ct);
    }

    public async Task SetNicknameAsync(long personId, string? nickname, CancellationToken ct = default)
    {
        await _store.SetFriendNicknameAsync(personId, string.IsNullOrWhiteSpace(nickname) ? null : nickname.Trim(), ct);
        await ReloadAsync(ct);
    }

    public async Task SetFavoriteAsync(long personId, bool favorite, CancellationToken ct = default)
    {
        await _store.SetFriendFavoriteAsync(personId, favorite, ct);
        await ReloadAsync(ct);
    }

    public async Task SetCustomAvatarAsync(long personId, string? customAvatarPath, CancellationToken ct = default)
    {
        var previous = _people.FirstOrDefault(p => p.Id == personId)?.CustomAvatarPath;
        var normalized = string.IsNullOrWhiteSpace(customAvatarPath) ? null : customAvatarPath.Trim();
        await _store.SetFriendCustomAvatarPathAsync(personId, normalized, ct);
        if (normalized is null && !string.IsNullOrWhiteSpace(previous))
            LaunchLess.Core.Services.Friends.FriendCustomAvatarStorage.DeleteIfOwned(_store, previous);
        await ReloadAsync(ct);
    }

    public async Task MergeAsync(long targetPersonId, long sourcePersonId, CancellationToken ct = default)
    {
        await _store.MergeFriendPeopleAsync(targetPersonId, sourcePersonId, ct);
        await ReloadAsync(ct);
    }

    public async Task SeparateAsync(long accountId, CancellationToken ct = default)
    {
        await _store.SeparateFriendAccountAsync(accountId, ct);
        await ReloadAsync(ct);
    }

    public async Task SetProviderEnabledAsync(string provider, bool enabled, CancellationToken ct = default)
    {
        await _store.SetPreferenceAsync(EnabledPreferencePrefix + provider + ".enabled", enabled ? "true" : "false", ct);
        if (Status(provider) is { } status)
        {
            status.Enabled = enabled;
            status.State = !_sources.ContainsKey(provider) ? FriendListState.NotConnected : enabled ? FriendListState.Pending : FriendListState.Disabled;
        }
        if (!enabled) ClearPresence(provider);
        Rebuild();
        if (enabled) _ = RefreshSafelyAsync(FriendReadMode.Full, force: true);
    }

    /// <summary>Forgets the friends kept for one platform, or for all of them; nicknames and joins of those friends go too.</summary>
    public async Task ForgetAsync(string? provider = null, CancellationToken ct = default)
    {
        await _store.RemoveFriendsAsync(provider, ct);
        if (provider is null) _presence.Clear(); else ClearPresence(provider);
        await ReloadAsync(ct);
        var inUse = _people.SelectMany(person => person.Accounts).Select(account => account.AvatarPath).ToArray();
        await Task.Run(() => _avatars.RemoveUnused(inUse), ct);
    }

    /// <summary>Called when a platform was disconnected: its friends leave the list until it is connected again.</summary>
    public void SourceDisconnected(string provider)
    {
        ClearPresence(provider);
        if (Status(provider) is { } status) status.State = FriendListState.NotConnected;
        Rebuild();
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        _people = await _store.GetFriendPeopleAsync(ct);
        Rebuild();
    }

    public FriendEntry? Find(long personId) => _entries.GetValueOrDefault(personId);

    /// <summary>The friends playing a game of the library right now, favourites first.</summary>
    public IReadOnlyList<FriendEntry> PlayingIn(long gameId) => PlayingFriends.Where(friend => friend.LinkedGameId == gameId).ToArray();

    public void Dispose()
    {
        _timer.Stop();
        _disposed.Cancel();
        _disposed.Dispose();
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Notify(property!);
        return true;
    }

    private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
