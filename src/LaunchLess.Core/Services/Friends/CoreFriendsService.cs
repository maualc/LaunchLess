using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Plugins;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Observable status of one platform/plugin in the cross-platform friends list, for panels and settings.
/// </summary>
public sealed class CoreFriendProviderStatus(string provider, bool experimental, string? displayName = null) : INotifyPropertyChanged
{
    private readonly string? _customDisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
    private FriendListState _state = FriendListState.Pending;
    private string _message = "";
    private int _count;
    private bool _enabled = true;
    private DateTimeOffset? _updatedAtUtc;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Provider { get; } = provider;
    public string Name => _customDisplayName ?? CoreFriendProviders.DisplayName(Provider);
    public bool Experimental { get; } = experimental;

    public FriendListState State
    {
        get => _state;
        set
        {
            if (Set(ref _state, value))
            {
                Notify(nameof(StateText));
                Notify(nameof(IsConnected));
                Notify(nameof(HasProblem));
                Notify(nameof(LastError));
            }
        }
    }

    public string Message
    {
        get => _message;
        set
        {
            if (Set(ref _message, value))
            {
                Notify(nameof(StateText));
                Notify(nameof(LastError));
            }
        }
    }

    public int Count
    {
        get => _count;
        set
        {
            if (Set(ref _count, value))
                Notify(nameof(StateText));
        }
    }

    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public DateTimeOffset? UpdatedAtUtc { get => _updatedAtUtc; set => Set(ref _updatedAtUtc, value); }

    public bool IsConnected => State is FriendListState.Complete
        or FriendListState.PrivateList
        or FriendListState.NoPermission
        or FriendListState.Unavailable
        or FriendListState.NeedsReconnect;

    public bool HasProblem => State is FriendListState.PrivateList
        or FriendListState.NoPermission
        or FriendListState.Unavailable
        or FriendListState.NeedsReconnect;

    public string? LastError => HasProblem
        ? (string.IsNullOrWhiteSpace(Message) ? StateText : Message)
        : null;

    public string StateText => State switch
    {
        FriendListState.Complete => Count == 1
            ? LocalizationService.TranslateKey("FriendsStateOneFriend")
            : LocalizationService.FormatKey("FriendsStateFriends", Count),
        FriendListState.Pending => LocalizationService.TranslateKey("FriendsStatePending"),
        FriendListState.NotConnected => LocalizationService.TranslateKey("FriendsStateNotConnected"),
        FriendListState.Disabled => LocalizationService.TranslateKey("FriendsStateDisabled"),
        _ => string.IsNullOrWhiteSpace(Message)
            ? LocalizationService.TranslateKey("FriendsStateUnavailable")
            : Message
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
/// Cross-platform unified friends service for the open profile.
/// Aggregates <see cref="ICoreFriendSource"/> implementations (Steam, Epic, GOG, plus dynamic plugin friend sources),
/// persists friend identities, nicknames, favorites, and merged accounts in <see cref="LibraryStore"/>,
/// caches avatars with <see cref="CoreFriendAvatarCache"/>, keeps live presence in memory, and exposes
/// status-sorted observable collections and per-provider diagnostics.
/// </summary>
public sealed class CoreFriendsService : INotifyPropertyChanged, IDisposable
{
    public static readonly TimeSpan PresenceInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan ListInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultFailureBackoff = TimeSpan.FromMinutes(5);
    private const string EnabledPreferencePrefix = "friends.provider.";

    private readonly LibraryStore _store;
    private readonly CoreFriendAvatarCache _avatars;
    private readonly IUiDispatcher? _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _presenceInterval;
    private readonly TimeSpan _listInterval;
    private readonly TimeSpan _failureBackoff;

    private readonly object _gate = new();
    private readonly Dictionary<string, ICoreFriendSource> _sources = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Provider, string ExternalId), FriendPresence> _presence = [];
    private readonly Dictionary<long, FriendEntry> _entries = [];
    private readonly Dictionary<string, DateTimeOffset> _retryAfter = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _disposed = new();
    private readonly IPlatformTimer? _uiTimer;

    private CrossPlatformPluginRuntimeCoordinator? _attachedPluginCoordinator;
    private Action? _pluginProvidersChangedHandler;
    private Task? _backgroundTimerTask;
    private IReadOnlyList<StoredFriendPerson> _people = [];
    private Dictionary<(string Provider, string Owner), int>? _importedCounts;
    private IReadOnlyList<FriendGameLink> _links = [];
    private DateTimeOffset _lastList = DateTimeOffset.MinValue;
    private DateTimeOffset _lastPresence = DateTimeOffset.MinValue;
    private Task? _refresh;
    private Task? _avatarDownloadTask;
    private bool _pendingForcedRefresh;
    private FriendReadMode _pendingForcedMode;
    private bool _active;
    private bool _started;
    private bool _isRefreshing;
    private bool _avatarsRunning;
    private bool _isDisposed;
    private int _playingCount;
    private int _onlineCount;
    private int _offlineCount;

    public CoreFriendsService(
        LibraryStore store,
        IEnumerable<ICoreFriendSource> sources,
        CoreFriendAvatarCache avatars,
        IUiDispatcher? dispatcher = null,
        TimeProvider? timeProvider = null,
        TimeSpan? presenceInterval = null,
        TimeSpan? listInterval = null,
        TimeSpan? failureBackoff = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _avatars = avatars ?? throw new ArgumentNullException(nameof(avatars));
        _dispatcher = dispatcher;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _presenceInterval = presenceInterval is { } pi && pi > TimeSpan.Zero ? pi : PresenceInterval;
        _listInterval = listInterval is { } li && li > TimeSpan.Zero ? li : ListInterval;
        _failureBackoff = failureBackoff is { } fb && fb >= TimeSpan.Zero ? fb : DefaultFailureBackoff;

        foreach (var source in sources ?? [])
        {
            if (source is not null && !string.IsNullOrWhiteSpace(source.Provider))
                _sources[source.Provider] = source;
        }

        foreach (var provider in CoreFriendProviders.All)
        {
            Providers.Add(new CoreFriendProviderStatus(provider, CoreFriendProviders.IsExperimental(provider))
            {
                State = _sources.ContainsKey(provider) ? FriendListState.Pending : FriendListState.NotConnected
            });
        }

        foreach (var source in _sources.Values)
        {
            if (Providers.Any(p => string.Equals(p.Provider, source.Provider, StringComparison.Ordinal)))
                continue;
            var displayName = source is PluginFriendSourceBridge bridge ? bridge.DisplayName : null;
            Providers.Add(new CoreFriendProviderStatus(source.Provider, source.Experimental, displayName)
            {
                State = FriendListState.Pending
            });
        }

        if (_dispatcher is not null)
        {
            _uiTimer = _dispatcher.CreateTimer(_presenceInterval, OnTimerTick);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised after the lists changed: a refresh, a nickname, a favorite, or a merge.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised for each friend whose availability changed in a refresh, with the previous availability.</summary>
    public event Action<FriendEntry, FriendAvailability>? PresenceChanged;

    /// <summary>Raised when a provider fails to refresh (private list, no permission, needs reconnect, or unavailable).</summary>
    public event Action<string, FriendListState, string?>? ProviderError;

    /// <summary>Every visible friend: in-game first, then online, busy, away, and offline; favorites first within each tier.</summary>
    public ResettableObservableCollection<FriendEntry> Friends { get; } = [];
    public ResettableObservableCollection<FriendEntry> PlayingFriends { get; } = [];
    public ResettableObservableCollection<FriendEntry> OnlineFriends { get; } = [];
    public ResettableObservableCollection<FriendEntry> OfflineFriends { get; } = [];
    public ObservableCollection<CoreFriendProviderStatus> Providers { get; } = [];

    public int PlayingCount { get => _playingCount; private set => Set(ref _playingCount, value); }

    /// <summary>Online, busy, away, or playing (matches <see cref="FriendEntry.IsOnline"/>).</summary>
    public int OnlineCount { get => _onlineCount; private set => Set(ref _onlineCount, value); }

    public int OfflineCount { get => _offlineCount; private set => Set(ref _offlineCount, value); }
    public int TotalCount => Friends.Count;
    public bool HasFriends => Friends.Count > 0;
    public bool IsStarted => _started;
    public bool IsRefreshing { get => _isRefreshing; private set => Set(ref _isRefreshing, value); }
    public bool HasAnySource => Providers.Any(status => status.IsConnected);
    public bool HasHiddenFriends => _people.Any(person => person.IsHidden);
    public DateTimeOffset? LastUpdatedUtc => _lastPresence == DateTimeOffset.MinValue ? null : _lastPresence;

    /// <summary>"3 online · 12 friends", for headers.</summary>
    public string SummaryText => TotalCount == 0
        ? LocalizationService.TranslateKey("FriendsSummaryNone")
        : LocalizationService.FormatKey("FriendsSummary", OnlineCount, TotalCount);

    public void AddSource(ICoreFriendSource source, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        RunOnUiSync(() =>
        {
            lock (_gate)
                _sources[source.Provider] = source;

            var status = Status(source.Provider);
            if (status is null)
            {
                Providers.Add(new CoreFriendProviderStatus(source.Provider, source.Experimental, displayName)
                {
                    State = FriendListState.Pending
                });
            }
            else if (status.State == FriendListState.NotConnected)
            {
                status.State = FriendListState.Pending;
            }
            Notify(nameof(HasAnySource));
        });
    }

    public void RemoveSource(string provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return;
        RunOnUiSync(() =>
        {
            lock (_gate)
            {
                _sources.Remove(provider);
                _retryAfter.Remove(provider);
            }
            ClearPresence(provider);
            if (Status(provider) is { } status)
            {
                if (provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
                    Providers.Remove(status);
                else
                    status.State = FriendListState.NotConnected;
            }
            RebuildInternal();
        });
    }

    public void SetPluginSources(IEnumerable<ICoreFriendSource> pluginSources)
    {
        var items = (pluginSources ?? [])
            .Where(s => s is not null && s.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        RunOnUiSync(() => ApplyPluginSourcesCore(items));
    }

    public void SetPluginSources(IEnumerable<ICorePluginFriendSource> pluginSources)
    {
        var wrapped = (pluginSources ?? [])
            .Where(s => s is not null && s.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .Select(s => (ICoreFriendSource)new PluginFriendSourceBridge(s))
            .ToArray();

        RunOnUiSync(() => ApplyPluginSourcesCore(wrapped));
    }

    /// <summary>
    /// Attaches a <see cref="CrossPlatformPluginRuntimeCoordinator"/> so dynamic plugin friend sources
    /// are synchronized immediately and updated whenever <see cref="CrossPlatformPluginRuntimeCoordinator.ProvidersChanged"/> fires.
    /// </summary>
    public void AttachPluginCoordinator(CrossPlatformPluginRuntimeCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        DetachPluginCoordinator();
        _attachedPluginCoordinator = coordinator;
        _pluginProvidersChangedHandler = () =>
        {
            if (!_isDisposed)
                SetPluginSources(coordinator.GetFriendSources());
        };
        coordinator.ProvidersChanged += _pluginProvidersChangedHandler;
        SetPluginSources(coordinator.GetFriendSources());
    }

    public void DetachPluginCoordinator()
    {
        if (_attachedPluginCoordinator is not null && _pluginProvidersChangedHandler is not null)
            _attachedPluginCoordinator.ProvidersChanged -= _pluginProvidersChangedHandler;
        _attachedPluginCoordinator = null;
        _pluginProvidersChangedHandler = null;
    }

    public CoreFriendProviderStatus? Status(string provider) =>
        Providers.FirstOrDefault(status => string.Equals(status.Provider, provider, StringComparison.Ordinal));

    public ICoreFriendSource? Source(string provider)
    {
        lock (_gate) return _sources.GetValueOrDefault(provider);
    }

    public IReadOnlyDictionary<string, string> GetProviderErrors()
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var status in Providers)
        {
            if (status.HasProblem && status.LastError is { } error)
                errors[status.Provider] = error;
        }
        return errors;
    }

    public int? CountImported(string provider, string ownerAccountId)
    {
        lock (_gate)
            return _sources.ContainsKey(provider) ? _importedCounts?.GetValueOrDefault((provider, ownerAccountId)) : null;
    }

    /// <summary>Loads the saved friends and optionally waits for the first platform refresh before presentation.</summary>
    public async Task StartAsync(
        CancellationToken ct = default,
        bool waitForInitialRefresh = false,
        TimeSpan? initialRefreshTimeout = null,
        IReadOnlyDictionary<string, string>? prefetchedPreferences = null)
    {
        if (_started || _disposed.IsCancellationRequested) return;
        _started = true;

        var providerSnapshot = Providers.ToArray();
        var enabledStates = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var status in providerSnapshot)
        {
            var key = EnabledPreferencePrefix + status.Provider + ".enabled";
            var value = prefetchedPreferences is not null
                ? prefetchedPreferences.GetValueOrDefault(key)
                : await _store.GetPreferenceAsync(key, ct).ConfigureAwait(false);
            enabledStates[status.Provider] = !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);
        }

        var people = await _store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
        var links = await _store.GetFriendGameLinksAsync(ct).ConfigureAwait(false);

        await RunOnUiAsync(() =>
        {
            foreach (var status in Providers)
            {
                if (enabledStates.TryGetValue(status.Provider, out var enabled))
                    status.Enabled = enabled;
            }
            _people = people;
            _links = links;
            RebuildInternal();
            StartTimer();
        }, ct).ConfigureAwait(false);

        if (_active || waitForInitialRefresh)
        {
            var refresh = RefreshSafelyAsync(FriendReadMode.Full);
            if (waitForInitialRefresh)
            {
                if (initialRefreshTimeout is { } timeout)
                {
                    await Task.WhenAny(refresh, Task.Delay(timeout, _timeProvider, ct)).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }
                else
                {
                    await refresh.WaitAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>True while a view is displaying friends: periodic refreshes run only while active.</summary>
    public void SetActive(bool active)
    {
        var shouldRefresh = false;
        lock (_gate)
        {
            if (_active == active) return;
            _active = active;
            shouldRefresh = active && _started && _timeProvider.GetUtcNow() - _lastPresence > _presenceInterval;
        }
        if (shouldRefresh)
            _ = RefreshSafelyAsync(DueMode());
    }

    public async Task RefreshAsync(bool lists = true, CancellationToken ct = default)
    {
        var task = RefreshSafelyAsync(lists ? FriendReadMode.Full : FriendReadMode.Presence, force: true);
        if (ct.CanBeCanceled)
            await task.WaitAsync(ct).ConfigureAwait(false);
        else
            await task.ConfigureAwait(false);
    }

    /// <summary>Clears any stale error/private state for a provider right after a new sign-in or credential update.</summary>
    public void ResetProviderForReconnect(string provider)
    {
        RunOnUiSync(() =>
        {
            lock (_gate) _retryAfter.Remove(provider);
            if (Status(provider) is { } status && status.State is FriendListState.PrivateList
                or FriendListState.NeedsReconnect
                or FriendListState.NoPermission
                or FriendListState.Unavailable
                or FriendListState.NotConnected)
            {
                status.State = FriendListState.Pending;
                status.Message = "";
            }
        });
    }

    /// <summary>Awaits any in-flight background avatar caching pass, or runs one explicitly if idle.</summary>
    public async Task DownloadPendingAvatarsAsync(bool tidy = false, CancellationToken ct = default)
    {
        Task? running;
        lock (_gate) running = _avatarDownloadTask is { IsCompleted: false } active ? active : null;
        if (running is not null)
        {
            await running.WaitAsync(ct).ConfigureAwait(false);
            return;
        }
        await DownloadAvatarsCoreAsync(tidy, ct).ConfigureAwait(false);
    }

    public async Task HideAsync(long personId, CancellationToken ct = default)
    {
        await _store.HideFriendAsync(personId, ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task RestoreHiddenAsync(CancellationToken ct = default)
    {
        await _store.RestoreHiddenFriendsAsync(ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task SetNicknameAsync(long personId, string? nickname, CancellationToken ct = default)
    {
        await _store.SetFriendNicknameAsync(personId, string.IsNullOrWhiteSpace(nickname) ? null : nickname.Trim(), ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task SetFavoriteAsync(long personId, bool favorite, CancellationToken ct = default)
    {
        await _store.SetFriendFavoriteAsync(personId, favorite, ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task SetCustomAvatarAsync(long personId, string? customAvatarPath, CancellationToken ct = default)
    {
        var previous = _people.FirstOrDefault(p => p.Id == personId)?.CustomAvatarPath;
        var normalized = string.IsNullOrWhiteSpace(customAvatarPath) ? null : customAvatarPath.Trim();
        await _store.SetFriendCustomAvatarPathAsync(personId, normalized, ct).ConfigureAwait(false);
        if (normalized is null && !string.IsNullOrWhiteSpace(previous))
            FriendCustomAvatarStorage.DeleteIfOwned(_store, previous);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task MergeAsync(long targetPersonId, long sourcePersonId, CancellationToken ct = default)
    {
        await _store.MergeFriendPeopleAsync(targetPersonId, sourcePersonId, ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task SeparateAsync(long accountId, CancellationToken ct = default)
    {
        await _store.SeparateFriendAccountAsync(accountId, ct).ConfigureAwait(false);
        await ReloadAsync(ct).ConfigureAwait(false);
    }

    public async Task SetProviderEnabledAsync(string provider, bool enabled, CancellationToken ct = default)
    {
        await _store.SetPreferenceAsync(EnabledPreferencePrefix + provider + ".enabled", enabled ? "true" : "false", ct).ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            if (Status(provider) is { } status)
            {
                bool hasSource;
                lock (_gate) hasSource = _sources.ContainsKey(provider);
                status.Enabled = enabled;
                status.State = !hasSource ? FriendListState.NotConnected : enabled ? FriendListState.Pending : FriendListState.Disabled;
            }
            if (!enabled) ClearPresence(provider);
            RebuildInternal();
        }, ct).ConfigureAwait(false);

        if (enabled)
            _ = RefreshSafelyAsync(FriendReadMode.Full, force: true);
    }

    /// <summary>Forgets the friends kept for one platform, or for all of them when <paramref name="provider"/> is null.</summary>
    public async Task ForgetAsync(string? provider = null, CancellationToken ct = default)
    {
        await _store.RemoveFriendsAsync(provider, ct).ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            if (provider is null)
            {
                lock (_gate) _presence.Clear();
            }
            else
            {
                ClearPresence(provider);
            }
        }, ct).ConfigureAwait(false);

        await ReloadAsync(ct).ConfigureAwait(false);
        var inUse = _people.SelectMany(person => person.Accounts).Select(account => account.AvatarPath).ToArray();
        await Task.Run(() => _avatars.RemoveUnused(inUse), ct).ConfigureAwait(false);
    }

    /// <summary>Called when a platform was disconnected: its friends leave the list until it is connected again.</summary>
    public void SourceDisconnected(string provider)
    {
        RunOnUiSync(() =>
        {
            ClearPresence(provider);
            if (Status(provider) is { } status) status.State = FriendListState.NotConnected;
            RebuildInternal();
        });
    }

    public FriendEntry? Find(long personId)
    {
        lock (_gate) return _entries.GetValueOrDefault(personId);
    }

    /// <summary>The friends playing a game of the library right now, favorites first.</summary>
    public IReadOnlyList<FriendEntry> PlayingIn(long gameId) =>
        PlayingFriends.Where(friend => friend.LinkedGameId == gameId).ToArray();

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

    public static string ActivityText(
        FriendAvailability availability,
        string? gameTitle,
        string? detail,
        string? platform,
        DateTimeOffset? lastOnline,
        DateTimeOffset? now = null)
    {
        var text = availability switch
        {
            FriendAvailability.Playing when !string.IsNullOrWhiteSpace(gameTitle) => LocalizationService.FormatKey("FriendsActivityPlaying", gameTitle),
            FriendAvailability.Playing or FriendAvailability.Online => LocalizationService.TranslateKey("FriendsActivityOnline"),
            FriendAvailability.Busy => LocalizationService.TranslateKey("FriendsActivityBusy"),
            FriendAvailability.Away => LocalizationService.TranslateKey("FriendsActivityAway"),
            FriendAvailability.Offline => LastSeenText(lastOnline, now),
            _ => lastOnline is null ? LocalizationService.TranslateKey("FriendsActivityUnknown") : LastSeenText(lastOnline, now)
        };
        if (availability == FriendAvailability.Playing && !string.IsNullOrWhiteSpace(detail))
            text += " · " + detail.Trim();
        if (availability >= FriendAvailability.Online && !string.IsNullOrWhiteSpace(platform))
            text += " · " + platform.Trim();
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

    private void ApplyPluginSourcesCore(ICoreFriendSource[] pluginSources)
    {
        var removedProviders = new List<string>();
        lock (_gate)
        {
            foreach (var existing in _sources.Keys.Where(k => k.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _sources.Remove(existing);
                _retryAfter.Remove(existing);
                removedProviders.Add(existing);
            }
        }

        foreach (var provider in removedProviders)
        {
            ClearPresence(provider);
            var status = Providers.FirstOrDefault(p => string.Equals(p.Provider, provider, StringComparison.OrdinalIgnoreCase));
            if (status is not null)
                Providers.Remove(status);
        }

        foreach (var source in pluginSources)
        {
            lock (_gate)
                _sources[source.Provider] = source;

            var displayName = source is PluginFriendSourceBridge bridge ? bridge.DisplayName : null;
            Providers.Add(new CoreFriendProviderStatus(source.Provider, source.Experimental, displayName)
            {
                State = FriendListState.Pending
            });
        }

        Notify(nameof(HasAnySource));
    }

    private void StartTimer()
    {
        if (_uiTimer is not null)
        {
            _uiTimer.Start();
            return;
        }

        if (_backgroundTimerTask is null)
            _backgroundTimerTask = RunBackgroundTimerLoopAsync(_disposed.Token);
    }

    private async Task RunBackgroundTimerLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_presenceInterval, _timeProvider, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                OnTimerTick();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void OnTimerTick()
    {
        bool isActive;
        lock (_gate) isActive = _active;
        if (isActive && !_disposed.IsCancellationRequested)
            _ = RefreshSafelyAsync(DueMode());
    }

    private FriendReadMode DueMode() =>
        _timeProvider.GetUtcNow() - _lastList >= _listInterval ? FriendReadMode.Full : FriendReadMode.Presence;

    private Task RefreshSafelyAsync(FriendReadMode mode, bool force = false)
    {
        lock (_gate)
        {
            if (!_started || _disposed.IsCancellationRequested) return Task.CompletedTask;
            if (_refresh is { IsCompleted: false } running)
            {
                if (force)
                {
                    _pendingForcedRefresh = true;
                    if (mode == FriendReadMode.Full)
                        _pendingForcedMode = FriendReadMode.Full;
                }
                return running;
            }
            return _refresh = RunRefreshLoopAsync(mode, force);
        }
    }

    private async Task RunRefreshLoopAsync(FriendReadMode mode, bool force)
    {
        await RunRefreshAsync(mode, force).ConfigureAwait(false);
        while (true)
        {
            FriendReadMode nextMode;
            lock (_gate)
            {
                if (!_pendingForcedRefresh || _disposed.IsCancellationRequested) break;
                nextMode = _pendingForcedMode;
                _pendingForcedRefresh = false;
                _pendingForcedMode = FriendReadMode.Presence;
            }
            await RunRefreshAsync(nextMode, force: true).ConfigureAwait(false);
        }
    }

    private async Task RunRefreshAsync(FriendReadMode mode, bool force)
    {
        var ct = _disposed.Token;
        await RunOnUiAsync(() => IsRefreshing = true, ct).ConfigureAwait(false);
        try
        {
            var known = _people.SelectMany(person => person.Accounts)
                .GroupBy(account => account.Provider)
                .ToDictionary(group => group.Key, group => (IReadOnlyCollection<StoredFriendAccount>)group.ToArray(), StringComparer.Ordinal);
            var now = _timeProvider.GetUtcNow();
            var pending = new List<(ICoreFriendSource Source, Task<FriendSourceResult> Read)>();

            await RunOnUiAsync(() =>
            {
                foreach (var status in Providers)
                {
                    ICoreFriendSource? source;
                    DateTimeOffset retry;
                    bool hasRetry;
                    lock (_gate)
                    {
                        _sources.TryGetValue(status.Provider, out source);
                        hasRetry = _retryAfter.TryGetValue(status.Provider, out retry);
                    }

                    if (source is null)
                    {
                        status.State = FriendListState.NotConnected;
                        continue;
                    }
                    if (!status.Enabled)
                    {
                        status.State = FriendListState.Disabled;
                        ClearPresence(status.Provider);
                        continue;
                    }
                    if (!force && hasRetry && retry > now)
                        continue;

                    // A presence-only read can succeed while Steam is still refusing the friend list.
                    var providerMode = mode == FriendReadMode.Full
                        || !known.ContainsKey(status.Provider)
                        || (status.Provider == CoreFriendProviders.Steam && status.HasProblem)
                        ? FriendReadMode.Full
                        : FriendReadMode.Presence;
                    pending.Add((source, ReadSourceAsync(source, providerMode, known.GetValueOrDefault(status.Provider) ?? [], ct)));
                }
            }, ct).ConfigureAwait(false);

            if (mode == FriendReadMode.Full)
                _links = await _store.GetFriendGameLinksAsync(ct).ConfigureAwait(false);

            var rebuilt = false;
            while (pending.Count > 0)
            {
                var finishedTask = await Task.WhenAny(pending.Select(item => item.Read)).ConfigureAwait(false);
                var finishedIndex = pending.FindIndex(item => ReferenceEquals(item.Read, finishedTask));
                var (source, read) = pending[finishedIndex];
                pending.RemoveAt(finishedIndex);

                var result = await read.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                await ApplyAsync(source, result, ct).ConfigureAwait(false);
                var freshPeople = await _store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
                var updatedNow = _timeProvider.GetUtcNow();

                await RunOnUiAsync(() =>
                {
                    _people = freshPeople;
                    _lastPresence = updatedNow;
                    RebuildInternal(notifyPresence: true);
                    Notify(nameof(LastUpdatedUtc));
                }, ct).ConfigureAwait(false);
                rebuilt = true;
            }

            if (mode == FriendReadMode.Full)
                _lastList = now;

            if (!rebuilt)
            {
                var freshPeople = await _store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    _lastPresence = now;
                    _people = freshPeople;
                    RebuildInternal(notifyPresence: true);
                    Notify(nameof(LastUpdatedUtc));
                }, ct).ConfigureAwait(false);
            }

            _avatarDownloadTask = DownloadAvatarsCoreAsync(tidy: mode == FriendReadMode.Full, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (!_disposed.IsCancellationRequested)
                await RunOnUiAsync(() => IsRefreshing = false, CancellationToken.None).ConfigureAwait(false);
            else
                _isRefreshing = false;
        }
    }

    private static async Task<FriendSourceResult> ReadSourceAsync(
        ICoreFriendSource source,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        try
        {
            return await source.ReadAsync(mode, known, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            return FriendSourceResult.Failed(source.Provider, FriendListState.Unavailable, error.Message);
        }
    }

    private async Task ApplyAsync(ICoreFriendSource source, FriendSourceResult result, CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();
        if (result.State != FriendListState.Complete || string.IsNullOrWhiteSpace(result.OwnerAccountId))
        {
            await RunOnUiAsync(() =>
            {
                if (Status(source.Provider) is { } status)
                {
                    status.State = result.State;
                    status.Message = result.Message ?? "";
                }
                ClearPresence(source.Provider);
                if (result.State is FriendListState.Unavailable or FriendListState.NoPermission)
                {
                    lock (_gate) _retryAfter[source.Provider] = now + _failureBackoff;
                }
            }, ct).ConfigureAwait(false);

            if (result.State is FriendListState.PrivateList
                or FriendListState.NoPermission
                or FriendListState.Unavailable
                or FriendListState.NeedsReconnect)
            {
                RaiseProviderError(source.Provider, result.State, result.Message);
            }
            return;
        }

        lock (_gate) _retryAfter.Remove(source.Provider);

        if (result.ListIncluded)
            await _store.ApplyFriendListAsync(source.Provider, result.OwnerAccountId, result.Friends, ct).ConfigureAwait(false);
        else
            await _store.UpdateFriendIdentitiesAsync(source.Provider, result.Friends, ct).ConfigureAwait(false);

        var seen = result.Presence
            .Where(presence => presence.LastOnlineUtc is not null)
            .GroupBy(presence => presence.ExternalId)
            .ToDictionary(group => group.Key, group => group.Max(presence => presence.LastOnlineUtc!.Value));
        await _store.SetFriendLastOnlineAsync(source.Provider, seen, ct).ConfigureAwait(false);

        var completedAt = _timeProvider.GetUtcNow();
        await RunOnUiAsync(() =>
        {
            if (Status(source.Provider) is { } status)
            {
                status.State = result.State;
                status.Message = result.Message ?? "";
                status.UpdatedAtUtc = completedAt;
            }
            ClearPresence(source.Provider);
            lock (_gate)
            {
                foreach (var presence in result.Presence)
                    _presence[(presence.Provider, presence.ExternalId)] = presence;
            }
        }, ct).ConfigureAwait(false);
    }

    private void ClearPresence(string provider)
    {
        lock (_gate)
        {
            foreach (var key in _presence.Keys.Where(key => string.Equals(key.Provider, provider, StringComparison.Ordinal)).ToArray())
                _presence.Remove(key);
        }
    }

    private void RebuildInternal(bool notifyPresence = false)
    {
        var imported = _people.SelectMany(person => person.Accounts)
            .CountBy(account => (account.Provider, account.OwnerAccountId))
            .ToDictionary();
        lock (_gate) _importedCounts = imported;

        var shownProviders = Providers
            .Where(status => status.Enabled && status.State is not (FriendListState.NotConnected or FriendListState.Disabled))
            .Select(status => status.Provider)
            .ToHashSet(StringComparer.Ordinal);

        var titles = _links
            .GroupBy(link => NormalizeTitle(link.Title))
            .Where(group => group.Key.Length > 0)
            .ToDictionary(group => group.Key, group => group.First().GameId, StringComparer.Ordinal);

        var alive = new HashSet<long>();
        var changes = new List<(FriendEntry Entry, FriendAvailability Before)>();
        var now = _timeProvider.GetUtcNow();

        foreach (var status in Providers)
            status.Count = 0;

        foreach (var person in _people)
        {
            if (person.IsHidden) continue;
            var accounts = person.Accounts
                .Where(account => shownProviders.Contains(account.Provider) || !_started)
                .OrderBy(account => ProviderOrder(account.Provider))
                .ThenBy(account => account.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(account => BuildAccount(account, titles, now))
                .ToArray();

            if (accounts.Length == 0) continue;

            foreach (var account in accounts)
            {
                if (Status(account.Provider) is { } status)
                    status.Count++;
            }

            alive.Add(person.Id);
            FriendEntry entry;
            lock (_gate)
            {
                if (!_entries.TryGetValue(person.Id, out entry!))
                    _entries[person.Id] = entry = new FriendEntry(person.Id);
            }

            var best = accounts
                .OrderByDescending(account => account.Availability)
                .ThenBy(account => ProviderOrder(account.Provider))
                .First();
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
                ?? accounts
                    .OrderByDescending(account => account.Availability >= FriendAvailability.Away && account.AvatarPath is not null)
                    .Select(account => account.AvatarPath)
                    .FirstOrDefault(path => path is not null && File.Exists(path));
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

        FriendEntry[] ordered;
        lock (_gate)
        {
            foreach (var id in _entries.Keys.Where(id => !alive.Contains(id)).ToArray())
                _entries.Remove(id);

            // In-game (5) -> Online (4) -> Busy (3) -> Away (2) -> Offline/Unknown (0); favorites first within each tier.
            ordered = _entries.Values
                .OrderByDescending(entry => entry.IsOnline ? entry.Availability : FriendAvailability.Unknown)
                .ThenByDescending(entry => entry.IsFavorite)
                .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }

        Friends.ReplaceWith(ordered);
        PlayingFriends.ReplaceWith(ordered.Where(entry => entry.IsPlaying));
        OnlineFriends.ReplaceWith(ordered.Where(entry => entry.IsOnline && !entry.IsPlaying));
        OfflineFriends.ReplaceWith(ordered.Where(entry => !entry.IsOnline));

        PlayingCount = PlayingFriends.Count;
        OnlineCount = PlayingFriends.Count + OnlineFriends.Count;
        OfflineCount = OfflineFriends.Count;
        Notify(nameof(TotalCount));
        Notify(nameof(HasFriends));
        Notify(nameof(SummaryText));
        Notify(nameof(HasAnySource));
        Notify(nameof(HasHiddenFriends));

        Changed?.Invoke(this, EventArgs.Empty);
        foreach (var (entry, before) in changes)
            PresenceChanged?.Invoke(entry, before);
    }

    private FriendAccountEntry BuildAccount(
        StoredFriendAccount account,
        IReadOnlyDictionary<string, long> titles,
        DateTimeOffset now)
    {
        FriendPresence? presence;
        lock (_gate)
            _presence.TryGetValue((account.Provider, account.ExternalId), out presence);

        var availability = presence?.Availability ?? FriendAvailability.Unknown;
        var gameTitle = availability == FriendAvailability.Playing ? presence?.GameTitle : null;
        var linked = availability == FriendAvailability.Playing
            ? ResolveGame(account.Provider, presence!.GameId, gameTitle ?? "", titles)
            : null;

        // If a platform names the game only by ID, fall back to the matched library title.
        gameTitle ??= linked is { } linkedId ? _links.FirstOrDefault(link => link.GameId == linkedId)?.Title : null;
        var lastOnline = new[] { presence?.LastOnlineUtc, account.LastOnlineUtc }.Where(value => value is not null).Max();
        var path = account.AvatarPath is not null && File.Exists(account.AvatarPath) ? account.AvatarPath : null;
        var providerName = Status(account.Provider)?.Name ?? CoreFriendProviders.DisplayName(account.Provider);
        var experimental = Status(account.Provider)?.Experimental ?? CoreFriendProviders.IsExperimental(account.Provider);

        return new FriendAccountEntry(
            account.Id,
            account.Provider,
            providerName,
            account.DisplayName,
            account.ExternalId,
            path,
            availability,
            ActivityText(availability, gameTitle, presence?.Detail, presence?.Platform, lastOnline, now),
            gameTitle,
            linked,
            CoreFriendProviders.ProfileUri(account.Provider, account.ExternalId, account.DisplayName, account.ProfileUrl),
            CoreFriendProviders.ChatUri(account.Provider, account.ExternalId),
            experimental);
    }

    private long? ResolveGame(string provider, string? gameId, string title, IReadOnlyDictionary<string, long> titles)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            var store = provider switch
            {
                CoreFriendProviders.Steam => "Steam",
                CoreFriendProviders.Epic => "Epic",
                CoreFriendProviders.Gog => "GOG",
                CoreFriendProviders.EA => "EA",
                CoreFriendProviders.Ubisoft => "Ubisoft",
                CoreFriendProviders.Rockstar => "Rockstar",
                CoreFriendProviders.Xbox => "Xbox",
                CoreFriendProviders.PlayStation => "PlayStation",
                _ => null
            };
            if (store is not null && _links.FirstOrDefault(link => string.Equals(link.Store, store, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(link.ExternalId, gameId, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(link.ProviderNamespace, gameId, StringComparison.OrdinalIgnoreCase))) is { } exact)
            {
                return exact.GameId;
            }
        }
        return titles.TryGetValue(NormalizeTitle(title), out var byTitle) ? byTitle : null;
    }

    private static int ProviderOrder(string provider)
    {
        for (var i = 0; i < CoreFriendProviders.All.Count; i++)
        {
            if (string.Equals(CoreFriendProviders.All[i], provider, StringComparison.Ordinal))
                return i;
        }
        return int.MaxValue;
    }

    private async Task DownloadAvatarsCoreAsync(bool tidy, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_avatarsRunning) return;
            _avatarsRunning = true;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_disposed.Token, ct);
        var token = linked.Token;
        try
        {
            var changed = false;
            var candidates = _people.SelectMany(person => person.Accounts)
                .Where(account => account.AvatarUrl is not null && (account.AvatarPath is null || !File.Exists(account.AvatarPath)))
                .OrderByDescending(account =>
                {
                    lock (_gate)
                    {
                        return _presence.TryGetValue((account.Provider, account.ExternalId), out var presence)
                            && presence.Availability >= FriendAvailability.Away;
                    }
                })
                .ToArray();

            foreach (var account in candidates)
            {
                token.ThrowIfCancellationRequested();
                var path = await _avatars.EnsureAsync(account.AvatarUrl, token).ConfigureAwait(false);
                if (path is null || string.Equals(path, account.AvatarPath, StringComparison.Ordinal))
                    continue;
                await _store.SetFriendAvatarPathAsync(account.Id, account.AvatarUrl, path, token).ConfigureAwait(false);
                changed = true;
            }

            if (changed)
            {
                var updatedPeople = await _store.GetFriendPeopleAsync(token).ConfigureAwait(false);
                await RunOnUiAsync(() =>
                {
                    _people = updatedPeople;
                    RebuildInternal();
                }, token).ConfigureAwait(false);
            }

            if (tidy)
            {
                var inUse = _people.SelectMany(person => person.Accounts).Select(account => account.AvatarPath).ToArray();
                await Task.Run(() => _avatars.RemoveUnused(inUse), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        finally
        {
            lock (_gate) _avatarsRunning = false;
        }
    }

    private async Task ReloadAsync(CancellationToken ct)
    {
        var freshPeople = await _store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
        await RunOnUiAsync(() =>
        {
            _people = freshPeople;
            RebuildInternal();
        }, ct).ConfigureAwait(false);
    }

    private void RaiseProviderError(string provider, FriendListState state, string? message)
    {
        var handlers = ProviderError;
        if (handlers is null) return;
        foreach (Action<string, FriendListState, string?> handler in handlers.GetInvocationList())
        {
            try { handler(provider, state, message); }
            catch (Exception error) { AppDiagnosticsLog.Warning("CoreFriendsService", "ProviderError handler failed.", error); }
        }
    }

    private void RunOnUiSync(Action action)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
            action();
        else
            _dispatcher.Post(action);
    }

    private Task RunOnUiAsync(Action action, CancellationToken ct)
    {
        if (_dispatcher is null || _dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return _dispatcher.InvokeAsync(action, ct);
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        DetachPluginCoordinator();
        _uiTimer?.Stop();
        _uiTimer?.Dispose();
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

    private sealed class PluginFriendSourceBridge(ICorePluginFriendSource inner) : ICoreFriendSource
    {
        public string Provider => inner.Provider;
        public string DisplayName => inner.DisplayName;
        public bool Experimental => inner.Experimental;

        public Task<FriendSourceResult> ReadAsync(
            FriendReadMode mode,
            IReadOnlyCollection<StoredFriendAccount> known,
            CancellationToken ct = default) =>
            inner.ReadAsync(mode, known, ct);
    }
}
