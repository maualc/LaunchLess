using LaunchLess.Desktop.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<MetadataSourceRules> GetMetadataSourceRulesAsync(CancellationToken ct = default) =>
        ParseMetadataSourceRules(await GetPreferenceAsync(MetadataSourceRules.PreferenceKey, ct));

    public Task SaveMetadataSourceRulesAsync(MetadataSourceRules rules, CancellationToken ct = default) =>
        SetPreferenceAsync(MetadataSourceRules.PreferenceKey, JsonSerializer.Serialize(rules), ct);

    public static MetadataSourceRules ParseMetadataSourceRules(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return MetadataSourceRules.Empty();
        try
        {
            var rules = JsonSerializer.Deserialize<MetadataSourceRules>(raw);
            return rules is { Pc: not null, Emulation: not null } ? rules : MetadataSourceRules.Empty();
        }
        catch (JsonException) { return MetadataSourceRules.Empty(); }
    }

    public async Task<IReadOnlySet<long>> GetGameIdsWithApprovedAssociationAsync(CancellationToken ct = default)
    {
        var ids = new HashSet<long>();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT GameId FROM GameMetadataAssociations
            UNION
            SELECT DISTINCT GameId FROM GameMetadata
            WHERE AssociatedProvider IS NOT NULL AND AssociatedExternalId IS NOT NULL AND AssociatedExternalId<>'';
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        return ids;
    }

    public async Task<MetadataSourcePolicyStamp> ReadMetadataPolicyStampAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction(deferred: true);
        return await ReadMetadataPolicyStampAsync(connection, transaction, ct);
    }

    private static async Task<MetadataSourcePolicyStamp> ReadMetadataPolicyStampAsync(
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        var profile = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        return new MetadataSourcePolicyStamp(profile,
            await GetProfilePreferenceAsync(connection, transaction, profile, MetadataSourceRules.PreferenceKey, ct));
    }

    private async Task<(MetadataSourceRules Rules, bool IsEmulated)> GetAutomaticMetadataRulesAsync(
        SqliteConnection connection, SqliteTransaction transaction, long gameId, string incoming, CancellationToken ct)
    {
        var stamp = await ReadMetadataPolicyStampAsync(connection, transaction, ct);
        var rules = ParseMetadataSourceRules(stamp.Rules);
        var emulated = Convert.ToInt64(await ScalarAsync(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM GameCopies WHERE GameId=$game AND Store='Emulador' AND IsRetired=0)
               AND NOT EXISTS(SELECT 1 FROM GameCopies WHERE GameId=$game AND Store<>'Emulador' AND IsRetired=0);
            """, ct, ("$game", gameId)), CultureInfo.InvariantCulture) != 0;
        connection.CreateFunction<string, string, string?, long, long, long>("metadata_allows",
            (slot, source, pin, hasValue, defaultAllows) => MetadataSourceRules.AllowsReplacement(
                rules.GetOrder(emulated, slot), incoming, source, pin, hasValue != 0, defaultAllows != 0) ? 1 : 0);
        return (rules, emulated);
    }
}
