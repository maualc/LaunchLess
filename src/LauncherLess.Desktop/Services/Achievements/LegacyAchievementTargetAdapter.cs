using LauncherLess.Desktop.Infrastructure;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Achievements;
using System.Collections.Concurrent;

namespace LauncherLess.Desktop.Services.Achievements;

/// <summary>
/// Compatibility bridge while Steam and Epic clients are migrated from GameCopy reads
/// to the immutable target contract. The coordinator and repository use only targets.
/// </summary>
public sealed class LegacyAchievementTargetAdapter(IAchievementProvider legacy) : IAchievementTargetProvider
{
    private readonly ConcurrentDictionary<string, AchievementSyncSnapshot> _snapshots = new(StringComparer.Ordinal);
    public string Provider => legacy.Provider;

    public async Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct)
    {
        var copy = RequireCopy(context);
        if (context.Mode != AchievementMode.Default)
            throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                $"{Provider} solo expone la modalidad predeterminada.");
        var snapshot = await legacy.ReadAsync(copy, ct);
        if (snapshot.Catalog.Provider != Provider || snapshot.Catalog.ScopeId != context.Target.ScopeId
            || snapshot.Progress.Provider != Provider
            || snapshot.Progress.Account.ExternalAccountId != context.Account.ExternalAccountId)
            throw new AchievementProviderException(AchievementSyncFailureKind.Authentication,
                $"La respuesta de {Provider} no coincide con la cuenta o el ámbito seleccionados.");
        _snapshots[Key(context)] = snapshot;
        return snapshot.Catalog;
    }

    public Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context,
        AchievementCatalogSnapshot catalog, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_snapshots.TryRemove(Key(context), out var snapshot))
            throw new AchievementProviderException(AchievementSyncFailureKind.Protocol,
                $"Falta la respuesta completa de {Provider} para leer el progreso.");
        if (snapshot.Catalog.ScopeId != catalog.ScopeId || snapshot.Progress.Account.ExternalAccountId != context.Account.ExternalAccountId)
            throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                $"La respuesta de {Provider} cambió de título o cuenta durante la lectura.");
        return Task.FromResult(snapshot.Progress with { Mode = AchievementMode.Default });
    }

    private GameCopy RequireCopy(AchievementSyncContext context)
    {
        var copy = context.LegacyCopy;
        if (copy is null || copy.Store != Provider || !legacy.CanHandle(copy)
            || copy.ExternalId != context.Target.ExternalTitleId
            || (copy.ProviderNamespace ?? copy.ExternalId) != context.Target.ScopeId)
            throw new AchievementProviderException(AchievementSyncFailureKind.Association,
                $"No se pudo resolver la copia local que corresponde a {Provider}.");
        return copy;
    }

    private static string Key(AchievementSyncContext context) =>
        $"{context.Account.ExternalAccountId}\0{context.Target.ExternalTitleId}\0{context.Target.ScopeId}\0{context.Mode}";
}
