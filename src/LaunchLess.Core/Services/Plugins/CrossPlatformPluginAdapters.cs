using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.PluginSdk;

namespace LaunchLess.Core.Services.Plugins;

/// <summary>
/// Cross-platform contract for plugin-supplied achievement catalog and progress providers.
/// </summary>
public interface ICorePluginAchievementProvider
{
    string PluginId { get; }
    string Provider { get; }
    string DisplayName { get; }
    Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default);
    Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context, AchievementCatalogSnapshot catalog, CancellationToken ct = default);
}

/// <summary>
/// Cross-platform contract for plugin-supplied friend list and presence sources.
/// </summary>
public interface ICorePluginFriendSource
{
    string PluginId { get; }
    string Provider { get; }
    string DisplayName { get; }
    bool Experimental { get; }
    Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct = default);
}

public sealed class CorePluginMetadataProviderAdapter : IGameMetadataProvider
{
    private readonly string _pluginId;
    private readonly string _providerName;
    private readonly PluginHostClient _host;

    internal CorePluginMetadataProviderAdapter(string pluginId, string providerName, PluginHostClient host)
    {
        _pluginId = pluginId;
        _providerName = providerName;
        _host = host;
    }

    public string PluginId => _pluginId;
    public string Name => _providerName;
    public string Id => $"plugin:{_pluginId}";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var items = await _host.InvokePluginAsync<PluginMetadataCandidate[]>(
            _pluginId,
            "metadata.search",
            new PluginMetadataQuery(query.Title, query.Platform, query.Year),
            isProviderCall: true,
            cancellationToken).ConfigureAwait(false);
        return (items ?? []).Select(MapCandidate).ToArray();
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        var item = await _host.InvokePluginAsync<PluginMetadataCandidate>(
            _pluginId,
            "metadata.details",
            externalId,
            isProviderCall: true,
            cancellationToken).ConfigureAwait(false);
        return item is null
            ? throw new MetadataProviderException(MetadataProviderFailure.NotFound, "El plugin no devolvió detalles para ese juego.")
            : MapCandidate(item);
    }

    private MetadataCandidate MapCandidate(PluginMetadataCandidate source)
    {
        var fields = new Dictionary<GameMetadataField, string?>();
        foreach (var (key, value) in source.Fields)
        {
            if (Enum.TryParse<GameMetadataField>(key, ignoreCase: true, out var field))
                fields[field] = value;
        }

        var images = new Dictionary<MetadataImageRole, string?>();
        foreach (var (key, value) in source.Images)
        {
            if (Enum.TryParse<MetadataImageRole>(key, ignoreCase: true, out var role)
                && !string.IsNullOrWhiteSpace(value)
                && Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps)
            {
                images[role] = value;
            }
        }

        return new MetadataCandidate(
            Id,
            source.ExternalId,
            source.Title,
            source.Platforms,
            source.ReleaseDate,
            fields,
            images,
            source.Edition);
    }
}

public sealed class CorePluginOffersProviderAdapter : IGameOffersProvider
{
    private readonly string _pluginId;
    private readonly string _providerName;
    private readonly PluginHostClient _host;

    internal CorePluginOffersProviderAdapter(string pluginId, string providerName, PluginHostClient host)
    {
        _pluginId = pluginId;
        _providerName = providerName;
        _host = host;
    }

    public string PluginId => _pluginId;
    public string Provider => $"plugin:{_pluginId}";
    public string DisplayName => _providerName;

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var batch = await _host.InvokePluginAsync<PluginOfferBatch>(
            _pluginId,
            "offers.fetch",
            new PluginOffersRequest(request.CountryCode, request.ResumeCursor),
            isProviderCall: true,
            cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        if (batch is null || !batch.Succeeded)
        {
            return new OfferProviderBatch(
                Provider,
                OfferProviderState.Failed,
                IsComplete: false,
                [],
                now,
                batch?.ErrorMessage ?? "Error al consultar el plugin de ofertas.",
                ErrorCategory: "Plugin");
        }

        var offers = new List<GameOffer>();
        foreach (var item in batch.Offers)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.OfferUrl)) continue;
            if (!Uri.TryCreate(item.OfferUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;

            var currency = string.IsNullOrWhiteSpace(item.CurrencyCode) ? "EUR" : item.CurrencyCode.Trim().ToUpperInvariant();
            OfferMoney? currentMoney = item.Price is { } p && p >= 0 && OfferMoney.TryFromMinorUnits((long)Math.Round(p * 100m), currency, 2, out var cm) ? cm : null;
            OfferMoney? regularMoney = item.RegularPrice is { } rp && rp >= 0 && OfferMoney.TryFromMinorUnits((long)Math.Round(rp * 100m), currency, 2, out var rm) ? rm : null;
            var imageUrl = Uri.TryCreate(item.ImageUrl, UriKind.Absolute, out var img) && img.Scheme == Uri.UriSchemeHttps ? img.AbsoluteUri : null;
            var store = string.IsNullOrWhiteSpace(item.StoreName) ? _providerName : item.StoreName.Trim();

            offers.Add(new GameOffer(
                Provider,
                item.ExternalId,
                item.Title.Trim(),
                item.IsFree ? GameOfferKind.Giveaway : GameOfferKind.Discount,
                OfferProductKind.Game,
                store,
                request.CountryCode,
                currentMoney,
                regularMoney,
                item.DiscountPercent,
                uri.AbsoluteUri,
                imageUrl,
                StartsAtUtc: null,
                EndsAtUtc: item.EndsAtUtc,
                Conditions: null,
                CanonicalGameId: null,
                SourceName: _providerName,
                SourceUrl: uri.AbsoluteUri,
                ObservedAtUtc: now,
                Description: item.Description));
        }

        return new OfferProviderBatch(
            Provider,
            offers.Count == 0 ? OfferProviderState.Empty : OfferProviderState.Ready,
            string.IsNullOrWhiteSpace(batch.NextCursor),
            offers,
            now,
            offers.Count == 0 ? "Sin ofertas disponibles." : $"{offers.Count} ofertas",
            NextCursor: batch.NextCursor);
    }
}

public sealed class CorePluginAchievementProviderAdapter : ICorePluginAchievementProvider
{
    private readonly string _pluginId;
    private readonly string _providerName;
    private readonly PluginHostClient _host;

    internal CorePluginAchievementProviderAdapter(string pluginId, string providerName, PluginHostClient host)
    {
        _pluginId = pluginId;
        _providerName = providerName;
        _host = host;
    }

    public string PluginId => _pluginId;
    public string Provider => $"plugin:{_pluginId}";
    public string DisplayName => _providerName;

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var externalTitleId = context.Target.ExternalTitleId;
        var title = context.Target.Title ?? "";
        var catalog = await _host.InvokePluginAsync<PluginAchievementCatalog>(
            _pluginId,
            "achievements.catalog",
            new PluginAchievementContext(externalTitleId, title, context.Target.PlatformVariant, context.Mode),
            isProviderCall: true,
            ct).ConfigureAwait(false);

        var items = (catalog?.Items ?? [])
            .Select(item => new AchievementDefinition(
                item.ExternalId,
                SetId: null,
                LockedName: item.Name,
                UnlockedName: item.Name,
                LockedDescription: item.Description,
                UnlockedDescription: item.Description,
                LockedIconUrl: item.LockedIconUrl ?? item.IconUrl,
                UnlockedIconUrl: item.IconUrl,
                IsSecret: item.IsSecret,
                IsBase: true,
                RarityPercent: item.RarityPercent))
            .ToArray();

        return new AchievementCatalogSnapshot(
            Provider,
            context.Target.ScopeId,
            context.Locale,
            items,
            catalog?.IsComplete == true,
            DateTimeOffset.UtcNow);
    }

    public async Task<AchievementProgressSnapshot> ReadProgressAsync(
        AchievementSyncContext context,
        AchievementCatalogSnapshot catalog,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(catalog);

        var externalTitleId = context.Target.ExternalTitleId;
        var title = context.Target.Title ?? "";
        var progress = await _host.InvokePluginAsync<PluginAchievementProgress>(
            _pluginId,
            "achievements.progress",
            new PluginAchievementContext(externalTitleId, title, context.Target.PlatformVariant, context.Mode),
            isProviderCall: true,
            ct).ConfigureAwait(false);

        var states = (progress?.Unlocks ?? [])
            .Select(u => new AchievementPlayerState(
                u.ExternalId,
                SetId: null,
                State: u.IsUnlocked ? AchievementState.Unlocked : AchievementState.Locked,
                Progress: null,
                ProgressTarget: null,
                UnlockedAtUtc: u.UnlockedAtUtc))
            .ToArray();

        return new AchievementProgressSnapshot(
            Provider,
            context.Target.ScopeId,
            context.Account,
            states,
            [],
            progress?.IsComplete == true,
            Status: "Supported",
            DateTimeOffset.UtcNow,
            Mode: context.Mode);
    }
}

public sealed class CorePluginFriendSourceAdapter : ICorePluginFriendSource
{
    private readonly string _pluginId;
    private readonly string _providerName;
    private readonly PluginHostClient _host;

    internal CorePluginFriendSourceAdapter(string pluginId, string providerName, PluginHostClient host)
    {
        _pluginId = pluginId;
        _providerName = providerName;
        _host = host;
    }

    public string PluginId => _pluginId;
    public string Provider => $"plugin:{_pluginId}";
    public string DisplayName => _providerName;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        var result = await _host.InvokePluginAsync<PluginFriendResult>(
            _pluginId,
            "friends.read",
            null,
            isProviderCall: true,
            ct).ConfigureAwait(false);

        if (result is null || !result.Succeeded)
        {
            return FriendSourceResult.Failed(
                Provider,
                FriendListState.Unavailable,
                result?.ErrorMessage ?? "El plugin de amigos no respondió.");
        }

        var friends = new List<FriendIdentity>(result.Friends.Count);
        var presences = new List<FriendPresence>(result.Friends.Count);
        foreach (var entry in result.Friends)
        {
            var availability = entry.Status?.ToLowerInvariant() switch
            {
                "playing" or "ingame" => FriendAvailability.Playing,
                "online" => FriendAvailability.Online,
                "away" => FriendAvailability.Away,
                "busy" => FriendAvailability.Busy,
                _ => FriendAvailability.Offline
            };
            friends.Add(new FriendIdentity(Provider, entry.ExternalId, entry.DisplayName, entry.AvatarUrl, entry.ProfileUrl));
            presences.Add(new FriendPresence(Provider, entry.ExternalId, availability, GameTitle: entry.CurrentGame));
        }

        return new FriendSourceResult(
            Provider,
            OwnerAccountId: $"plugin:{_pluginId}",
            FriendListState.Complete,
            friends,
            presences,
            ListIncluded: true);
    }
}
