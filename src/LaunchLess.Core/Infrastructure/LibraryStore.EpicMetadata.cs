using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Epic;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<int> ApplyEpicCatalogMetadataAsync(string externalAccount, IReadOnlyList<EpicOwnedGame> games, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        await using var account = EpicCommand(connection, transaction,
            "SELECT Id FROM ProviderAccounts WHERE Provider='Epic' AND ExternalAccountId=$external AND IsActive=1;",
            ("$external", externalAccount));
        var accountValue = await account.ExecuteScalarAsync(ct);
        if (accountValue is null)
            throw new EpicApiException(EpicFailure.Authentication, "La cuenta de Epic cambió. Vuelve a sincronizar antes de importar sus metadatos.");
        var accountId = Convert.ToInt64(accountValue, CultureInfo.InvariantCulture);
        var changedGames = new HashSet<long>();
        var now = UtcNow();

        foreach (var owned in games)
        {
            ct.ThrowIfCancellationRequested();
            if (owned.Catalog is not { } catalog) continue;
            var fields = CatalogFields(catalog);
            if (fields.Count == 0 && catalog.ControllerSupport == Services.ControllerSupport.Unknown) continue;

            long? gameId;
            await using (var copy = EpicCommand(connection, transaction, """
                SELECT copy.GameId
                FROM GameCopies copy
                JOIN GameCopyOwnership ownership ON ownership.GameCopyId=copy.Id
                WHERE copy.Store='Epic' AND copy.ProviderNamespace=$namespace AND copy.CatalogItemId=$catalog
                    AND copy.ArtifactId=$app AND ownership.AccountId=$account AND ownership.IsPresent=1
                LIMIT 1;
                """, ("$namespace", owned.Item.Namespace), ("$catalog", owned.Item.CatalogItemId),
                ("$app", owned.Item.AppName), ("$account", accountId)))
            {
                var value = await copy.ExecuteScalarAsync(ct);
                gameId = value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            if (gameId is null) continue;
            if (catalog.ControllerSupport != Services.ControllerSupport.Unknown)
            {
                await using var support = EpicCommand(connection, transaction,
                    "INSERT INTO Preferences(Key,Value) VALUES($key,$value) ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;",
                    ("$key", "controller.support.Epic." + owned.Item.AppName), ("$value", catalog.ControllerSupport.ToString()));
                await support.ExecuteNonQueryAsync(ct);
            }
            if (fields.Count == 0) continue;

            await using (var ensure = EpicCommand(connection, transaction,
                "INSERT OR IGNORE INTO GameMetadata(GameId,Revision,UpdatedAtUtc) VALUES($game,0,$now);",
                ("$game", gameId.Value), ("$now", now))) await ensure.ExecuteNonQueryAsync(ct);

            await GetAutomaticMetadataRulesAsync(connection, transaction, gameId.Value, "Epic", ct);
            foreach (var (field, rawValue) in fields)
            {
                string? normalized;
                try { normalized = MetadataValueCodec.Normalize(field, rawValue); }
                catch (ArgumentException) { continue; }
                if (normalized is null) continue;
                await using var save = EpicCommand(connection, transaction, """
                    INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                    VALUES($game,$field,$value,'Epic',$provider,$observed,0)
                    ON CONFLICT(GameId,Field) DO UPDATE SET Value=excluded.Value,Source=excluded.Source,
                        ProviderId=excluded.ProviderId,ObservedAtUtc=excluded.ObservedAtUtc,IsManualOverride=0,ProviderKey=NULL
                    WHERE GameMetadataFields.IsManualOverride=0
                        AND metadata_allows($field,COALESCE(GameMetadataFields.ProviderKey,GameMetadataFields.Source),
                            GameMetadataFields.PinnedProvider,COALESCE(GameMetadataFields.Value,'')<>'',
                            GameMetadataFields.Source='Epic' OR GameMetadataFields.Value IS NULL)=1
                        AND (GameMetadataFields.Value IS NOT excluded.Value OR GameMetadataFields.Source<>'Epic'
                             OR GameMetadataFields.ProviderId IS NOT excluded.ProviderId);
                    """, ("$game", gameId.Value), ("$field", field.ToString()), ("$value", normalized),
                    ("$provider", owned.Item.Identity), ("$observed", now));
                if (await save.ExecuteNonQueryAsync(ct) > 0) changedGames.Add(gameId.Value);
            }
        }

        foreach (var gameId in changedGames)
        {
            await using var revision = EpicCommand(connection, transaction,
                "UPDATE GameMetadata SET Revision=Revision+1,UpdatedAtUtc=$now WHERE GameId=$game;",
                ("$game", gameId), ("$now", now));
            await revision.ExecuteNonQueryAsync(ct);
        }
        ct.ThrowIfCancellationRequested();
        transaction.Commit();
        return changedGames.Count;
    }

    private static Dictionary<GameMetadataField, string> CatalogFields(EpicCatalogItem catalog)
    {
        var fields = new Dictionary<GameMetadataField, string>();
        Add(GameMetadataField.Description, catalog.Description);
        Add(GameMetadataField.ReleaseDate, catalog.ReleaseDate);
        if (catalog.Genres is { Count: > 0 }) Add(GameMetadataField.Genres, string.Join(Environment.NewLine, catalog.Genres));
        Add(GameMetadataField.Developers, catalog.Developer);
        Add(GameMetadataField.Publishers, catalog.Publisher);
        return fields;

        void Add(GameMetadataField field, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) fields[field] = value;
        }
    }
}
