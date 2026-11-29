using LaunchLess.Desktop.Infrastructure;
using System.Runtime.CompilerServices;

namespace LaunchLess.Desktop.Services.Media;

public enum MediaContentCategory { Images, Trailers, Music }
public enum MediaNetworkMode { Off, Manual, OnSelection }
public enum MediaNetworkOperation { CatalogQuery, Streaming, PersistentDownload, LocalProcessing }
public enum MediaRequestTrigger { Manual, Selection }

public sealed record MediaContentPolicy(MediaNetworkMode NetworkMode, bool AllowStreaming, bool AllowPersistentDownloads)
{
    public static MediaContentPolicy Disabled { get; } = new(MediaNetworkMode.Off, false, false);
}

public sealed record MediaSettingsSnapshot(
    MediaContentPolicy Images, MediaContentPolicy Trailers, MediaContentPolicy Music, bool PauseHeavyWorkWhileGameRuns)
{
    public static MediaSettingsSnapshot Defaults { get; } = new(
        new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: true),
        new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: true),
        new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: false),
        true);

    public MediaContentPolicy Get(MediaContentCategory category) => category switch
    {
        MediaContentCategory.Images => Images,
        MediaContentCategory.Trailers => Trailers,
        MediaContentCategory.Music => Music,
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public MediaSettingsSnapshot With(MediaContentCategory category, MediaContentPolicy policy) => category switch
    {
        MediaContentCategory.Images => this with { Images = policy },
        MediaContentCategory.Trailers => this with { Trailers = policy },
        MediaContentCategory.Music => this with { Music = policy },
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public static MediaSettingsSnapshot FromPreferences(IReadOnlyDictionary<string, string> values)
    {
        static bool ReadBool(IReadOnlyDictionary<string, string> values, string key, bool fallback) =>
            values.TryGetValue(key, out var value) ? string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) : fallback;
        static MediaContentPolicy ReadPolicy(IReadOnlyDictionary<string, string> values, string prefix, MediaContentPolicy fallback)
        {
            var mode = values.GetValueOrDefault(prefix + ".networkMode") switch
            {
                "off" => MediaNetworkMode.Off,
                "manual" => MediaNetworkMode.Manual,
                "selection" => MediaNetworkMode.OnSelection,
                _ => fallback.NetworkMode
            };
            return new MediaContentPolicy(mode,
                ReadBool(values, prefix + ".streaming", fallback.AllowStreaming),
                ReadBool(values, prefix + ".persistent", fallback.AllowPersistentDownloads));
        }
        return new MediaSettingsSnapshot(ReadPolicy(values, "media.policy.images", Defaults.Images),
            ReadPolicy(values, "media.policy.trailers", Defaults.Trailers),
            ReadPolicy(values, "media.policy.music", Defaults.Music),
            ReadBool(values, "media.policy.pauseHeavyDuringGame", Defaults.PauseHeavyWorkWhileGameRuns));
    }

    public IReadOnlyDictionary<string, string> ToPreferences() => new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["media.policy.images.networkMode"] = NetworkModeValue(Images.NetworkMode),
        ["media.policy.images.streaming"] = Bool(Images.AllowStreaming),
        ["media.policy.images.persistent"] = Bool(Images.AllowPersistentDownloads),
        ["media.policy.trailers.networkMode"] = NetworkModeValue(Trailers.NetworkMode),
        ["media.policy.trailers.streaming"] = Bool(Trailers.AllowStreaming),
        ["media.policy.trailers.persistent"] = Bool(Trailers.AllowPersistentDownloads),
        ["media.policy.music.networkMode"] = NetworkModeValue(Music.NetworkMode),
        ["media.policy.music.streaming"] = Bool(Music.AllowStreaming),
        ["media.policy.music.persistent"] = Bool(Music.AllowPersistentDownloads),
        ["media.policy.pauseHeavyDuringGame"] = Bool(PauseHeavyWorkWhileGameRuns)
    };

    private static string Bool(bool value) => value ? "true" : "false";
    private static string NetworkModeValue(MediaNetworkMode mode) => mode switch
    {
        MediaNetworkMode.Manual => "manual",
        MediaNetworkMode.OnSelection => "selection",
        _ => "off"
    };
}

public sealed record MediaAccessDecision(bool Allowed, string Reason);

public sealed class MediaPolicyDeniedException(string reason) : InvalidOperationException(reason);

public sealed class MediaPolicyService(LibraryStore store)
{
    private static readonly ConditionalWeakTable<LibraryStore, PolicyState> States = new();
    private static readonly string[] PreferenceKeys = MediaSettingsSnapshot.Defaults.ToPreferences().Keys.ToArray();
    private readonly PolicyState _state = States.GetValue(store, static _ => new PolicyState());

    public static IReadOnlyDictionary<string, string> DefaultPreferences => MediaSettingsSnapshot.Defaults.ToPreferences();

    public event Action<MediaSettingsSnapshot>? Changed
    {
        add { lock (_state.EventGate) _state.Changed += value; }
        remove { lock (_state.EventGate) _state.Changed -= value; }
    }

    public async Task<MediaSettingsSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _state.Gate.WaitAsync(cancellationToken);
        try { return await LoadCoreAsync(cancellationToken); }
        finally { _state.Gate.Release(); }
    }

    public async Task<MediaSettingsSnapshot> SetCategoryAsync(MediaContentCategory category, MediaContentPolicy policy,
        MediaWorkQueue? jobs = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(policy);
        await _state.Gate.WaitAsync(cancellationToken);
        MediaSettingsSnapshot previous;
        MediaSettingsSnapshot updated;
        try
        {
            previous = await LoadCoreAsync(cancellationToken);
            updated = previous.With(category, policy);
            Validate(updated);
            _state.Snapshot = updated; // Close admission before cancelling any queued or active work.
            try { await store.SetPreferencesAsync(updated.ToPreferences(), cancellationToken); }
            catch { _state.Snapshot = previous; throw; }
        }
        finally { _state.Gate.Release(); }

        if (jobs is not null)
        {
            var oldPolicy = previous.Get(category);
            if (policy.NetworkMode == MediaNetworkMode.Off)
                jobs.CancelCategoryNetworkWork(category);
            else if (policy.NetworkMode != MediaNetworkMode.OnSelection && oldPolicy.NetworkMode == MediaNetworkMode.OnSelection)
                jobs.CancelCategoryNetworkWork(category, MediaRequestTrigger.Selection);
            if (!policy.AllowStreaming) jobs.CancelCategory(category, operation: MediaNetworkOperation.Streaming);
            if (!policy.AllowPersistentDownloads) jobs.CancelCategory(category, operation: MediaNetworkOperation.PersistentDownload);
        }
        PublishChanged(updated);
        return updated;
    }

    public async Task<MediaSettingsSnapshot> SetPauseHeavyWorkAsync(bool paused, MediaWorkQueue? jobs = null,
        CancellationToken cancellationToken = default)
    {
        await _state.Gate.WaitAsync(cancellationToken);
        try
        {
            var previous = await LoadCoreAsync(cancellationToken);
            var updated = previous with { PauseHeavyWorkWhileGameRuns = paused };
            _state.Snapshot = updated;
            try { await store.SetPreferencesAsync(updated.ToPreferences(), cancellationToken); }
            catch { _state.Snapshot = previous; throw; }
            jobs?.SetPauseHeavyWorkWhileGameRuns(paused);
            PublishChanged(updated);
            return updated;
        }
        finally { _state.Gate.Release(); }
    }

    public async Task ResetAsync(MediaWorkQueue? jobs = null, CancellationToken cancellationToken = default)
    {
        await _state.Gate.WaitAsync(cancellationToken);
        var previous = _state.Snapshot;
        try
        {
            _state.Snapshot = MediaSettingsSnapshot.Defaults;
            try { await store.SetPreferencesAsync(MediaSettingsSnapshot.Defaults.ToPreferences(), cancellationToken); }
            catch { _state.Snapshot = previous; throw; }
            jobs?.SetPauseHeavyWorkWhileGameRuns(true);
        }
        finally { _state.Gate.Release(); }
        jobs?.CancelAllNetworkWork();
        PublishChanged(MediaSettingsSnapshot.Defaults);
    }

    public async Task<MediaSettingsSnapshot> ReloadAsync(MediaWorkQueue? jobs = null, CancellationToken cancellationToken = default)
    {
        MediaSettingsSnapshot previous;
        MediaSettingsSnapshot updated;
        await _state.Gate.WaitAsync(cancellationToken);
        try
        {
            previous = _state.Snapshot;
            _state.Loaded = false;
            updated = await LoadCoreAsync(cancellationToken);
        }
        finally { _state.Gate.Release(); }

        if (jobs is not null)
        {
            jobs.SetPauseHeavyWorkWhileGameRuns(updated.PauseHeavyWorkWhileGameRuns);
            foreach (var category in Enum.GetValues<MediaContentCategory>())
            {
                var before = previous.Get(category);
                var after = updated.Get(category);
                if (after.NetworkMode == MediaNetworkMode.Off) jobs.CancelCategoryNetworkWork(category);
                else if (before.NetworkMode == MediaNetworkMode.OnSelection && after.NetworkMode == MediaNetworkMode.Manual)
                    jobs.CancelCategoryNetworkWork(category, MediaRequestTrigger.Selection);
                if (!after.AllowStreaming) jobs.CancelCategory(category, operation: MediaNetworkOperation.Streaming);
                if (!after.AllowPersistentDownloads) jobs.CancelCategory(category, operation: MediaNetworkOperation.PersistentDownload);
            }
        }
        PublishChanged(updated);
        return updated;
    }

    public async Task EnsureAllowedAsync(GameMediaKind kind, MediaNetworkOperation operation,
        MediaRequestTrigger trigger, CancellationToken cancellationToken = default)
    {
        var decision = await EvaluateAsync(kind, operation, trigger, cancellationToken);
        if (!decision.Allowed) throw new MediaPolicyDeniedException(decision.Reason);
    }

    internal async Task<MediaAccessDecision> EvaluateAsync(GameMediaKind kind, MediaNetworkOperation operation,
        MediaRequestTrigger trigger, CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken);
        return Evaluate(snapshot, kind, operation, trigger);
    }

    internal async Task<MediaAccessDecision> AdmitAsync(GameMediaKind kind, MediaNetworkOperation operation,
        MediaRequestTrigger trigger, Action admit, CancellationToken cancellationToken)
    {
        await _state.Gate.WaitAsync(cancellationToken);
        try
        {
            var snapshot = await LoadCoreAsync(cancellationToken);
            var decision = Evaluate(snapshot, kind, operation, trigger);
            if (decision.Allowed) admit();
            return decision;
        }
        finally { _state.Gate.Release(); }
    }

    public static MediaAccessDecision Evaluate(MediaSettingsSnapshot settings, GameMediaKind kind,
        MediaNetworkOperation operation, MediaRequestTrigger trigger)
    {
        if (operation == MediaNetworkOperation.LocalProcessing) return new(true, "");
        var category = CategoryFor(kind);
        if (category is null) return new(false, "Los medios personales no requieren acceso a red.");
        var policy = settings.Get(category.Value);
        if (policy.NetworkMode == MediaNetworkMode.Off)
            return new(false, "El acceso a red para este tipo de medios está desactivado en Ajustes > Medios.");
        if (trigger == MediaRequestTrigger.Selection && policy.NetworkMode != MediaNetworkMode.OnSelection)
            return new(false, "La política permite consultas manuales, pero no consultas al seleccionar un juego.");
        if (operation == MediaNetworkOperation.Streaming && !policy.AllowStreaming)
            return new(false, "La reproducción en streaming está desactivada para este tipo de medios.");
        if (operation == MediaNetworkOperation.PersistentDownload && !policy.AllowPersistentDownloads)
            return new(false, "La descarga permanente está desactivada para este tipo de medios.");
        return new(true, "");
    }

    public static MediaContentCategory? CategoryFor(GameMediaKind kind) => kind switch
    {
        GameMediaKind.PromotionalScreenshot => MediaContentCategory.Images,
        GameMediaKind.Trailer => MediaContentCategory.Trailers,
        GameMediaKind.Music => MediaContentCategory.Music,
        _ => null
    };

    private async Task<MediaSettingsSnapshot> LoadCoreAsync(CancellationToken cancellationToken)
    {
        if (_state.Loaded) return _state.Snapshot;
        const string defaultsMigrationKey = "media.policy.defaultsEnabledMigrated";
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in PreferenceKeys)
        {
            var value = await store.GetPreferenceAsync(key, cancellationToken);
            if (value is not null) values[key] = value;
        }
        if (await store.GetPreferenceAsync(defaultsMigrationKey, cancellationToken) is null)
        {
            var defaults = MediaSettingsSnapshot.Defaults.ToPreferences()
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
            defaults[defaultsMigrationKey] = "true";
            await store.SetPreferencesAsync(defaults, cancellationToken);
            foreach (var entry in defaults) values[entry.Key] = entry.Value;
        }
        _state.Snapshot = MediaSettingsSnapshot.FromPreferences(values);
        _state.Loaded = true;
        return _state.Snapshot;
    }

    private static void Validate(MediaSettingsSnapshot settings)
    {
        foreach (var category in Enum.GetValues<MediaContentCategory>())
        {
            var policy = settings.Get(category);
            if (!Enum.IsDefined(policy.NetworkMode)) throw new ArgumentOutOfRangeException(nameof(settings));
        }
    }

    private void PublishChanged(MediaSettingsSnapshot snapshot)
    {
        Action<MediaSettingsSnapshot>? handlers;
        lock (_state.EventGate) handlers = _state.Changed;
        if (handlers is null) return;
        foreach (Action<MediaSettingsSnapshot> handler in handlers.GetInvocationList())
            try { handler(snapshot); } catch (Exception diagnosticError) { AppDiagnosticsLog.Warning("MediaPolicyService", "MediaPolicyService suppressed exception", diagnosticError); }
    }

    private sealed class PolicyState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly object EventGate = new();
        public Action<MediaSettingsSnapshot>? Changed;
        public MediaSettingsSnapshot Snapshot = MediaSettingsSnapshot.Defaults;
        public bool Loaded;
    }
}
