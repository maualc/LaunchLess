using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.Services.Plugins.Host;
using LaunchLess.PluginSdk;

namespace LaunchLess.Desktop.Services.Plugins.Adapters;

internal sealed class PluginMetadataProviderAdapter(
    string pluginId,
    string providerName,
    PluginHostClient host) : IGameMetadataProvider
{
    public string PluginId => pluginId;
    public string Name => providerName;
    public string Id => $"plugin:{pluginId}";

    public async Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
    {
        var items = await host.InvokePluginAsync<PluginMetadataCandidate[]>(
            pluginId,
            "metadata.search",
            new PluginMetadataQuery(query.Title, query.Platform, query.Year),
            isProviderCall: true,
            cancellationToken).ConfigureAwait(false);
        return (items ?? []).Select(MapCandidate).ToArray();
    }

    public async Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
    {
        var item = await host.InvokePluginAsync<PluginMetadataCandidate>(
            pluginId,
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
                images[role] = value;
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

internal sealed class PluginOffersProviderAdapter(
    string pluginId,
    string providerName,
    PluginHostClient host) : IGameOffersProvider
{
    public string PluginId => pluginId;
    public string Provider => $"plugin:{pluginId}";
    public string DisplayName => providerName;

    public async Task<OfferProviderBatch> FetchAsync(GameOffersRequest request, CancellationToken cancellationToken = default)
    {
        var batch = await host.InvokePluginAsync<PluginOfferBatch>(
            pluginId,
            "offers.fetch",
            new PluginOffersRequest(request.CountryCode, request.ResumeCursor),
            isProviderCall: true,
            cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        if (batch is null || !batch.Succeeded)
            return new OfferProviderBatch(Provider, OfferProviderState.Failed, false, [], now,
                batch?.ErrorMessage ?? "Error al consultar el plugin de ofertas.", "Plugin");

        var offers = new List<GameOffer>();
        foreach (var item in batch.Offers)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(item.OfferUrl)) continue;
            if (!Uri.TryCreate(item.OfferUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) continue;

            var currency = string.IsNullOrWhiteSpace(item.CurrencyCode) ? "EUR" : item.CurrencyCode.Trim().ToUpperInvariant();
            OfferMoney? currentMoney = item.Price is { } p && p >= 0 && OfferMoney.TryFromMinorUnits((long)Math.Round(p * 100m), currency, 2, out var cm) ? cm : null;
            OfferMoney? regularMoney = item.RegularPrice is { } rp && rp >= 0 && OfferMoney.TryFromMinorUnits((long)Math.Round(rp * 100m), currency, 2, out var rm) ? rm : null;
            var imageUrl = Uri.TryCreate(item.ImageUrl, UriKind.Absolute, out var img) && img.Scheme == Uri.UriSchemeHttps ? img.AbsoluteUri : null;
            var store = string.IsNullOrWhiteSpace(item.StoreName) ? providerName : item.StoreName.Trim();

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
                SourceName: providerName,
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

internal sealed class PluginAchievementProviderAdapter(
    string pluginId,
    string providerName,
    PluginHostClient host) : IAchievementTargetProvider
{
    public string PluginId => pluginId;
    public string Provider => $"plugin:{pluginId}";
    public string DisplayName => providerName;

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct)
    {
        var externalTitleId = context.Target.ExternalTitleId;
        var title = context.Target.Title ?? "";
        var catalog = await host.InvokePluginAsync<PluginAchievementCatalog>(
            pluginId,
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

    public async Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context, AchievementCatalogSnapshot catalog, CancellationToken ct)
    {
        var externalTitleId = context.Target.ExternalTitleId;
        var title = context.Target.Title ?? "";
        var progress = await host.InvokePluginAsync<PluginAchievementProgress>(
            pluginId,
            "achievements.progress",
            new PluginAchievementContext(externalTitleId, title, context.Target.PlatformVariant, context.Mode),
            isProviderCall: true,
            ct).ConfigureAwait(false);

        var states = (progress?.Unlocks ?? [])
            .Select(u => new AchievementPlayerState(
                u.ExternalId,
                SetId: null,
                State: u.IsUnlocked ? "Unlocked" : "Locked",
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
            "Supported",
            DateTimeOffset.UtcNow,
            Mode: context.Mode);
    }
}

internal sealed class PluginFriendSourceAdapter(
    string pluginId,
    string providerName,
    PluginHostClient host) : IFriendSource
{
    public string PluginId => pluginId;
    public string Provider => $"plugin:{pluginId}";
    public string DisplayName => providerName;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var result = await host.InvokePluginAsync<PluginFriendResult>(
            pluginId,
            "friends.read",
            null,
            isProviderCall: true,
            ct).ConfigureAwait(false);

        if (result is null || !result.Succeeded)
            return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, result?.ErrorMessage ?? "El plugin de amigos no respondió.");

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

        return new FriendSourceResult(Provider, $"plugin:{pluginId}", FriendListState.Complete, friends, presences, ListIncluded: true);
    }
}
