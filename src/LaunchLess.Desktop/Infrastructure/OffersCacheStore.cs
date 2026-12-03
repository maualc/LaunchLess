using LaunchLess.Desktop.Models.Offers;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed class OffersCacheStore(string databasePath)
{
    public const int CurrentSchemaVersion = 4;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string _databasePath = Path.GetFullPath(databasePath);
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = Path.GetFullPath(databasePath),
        Mode = SqliteOpenMode.ReadWriteCreate,
        Pooling = true
    }.ToString();

    public string DatabasePath => _databasePath;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var gate = Locks.GetOrAdd(_databasePath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var wal = connection.CreateCommand())
            {
                wal.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;";
                await wal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var version = await GetVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (version > CurrentSchemaVersion) throw new InvalidOperationException("La caché de ofertas necesita una versión más reciente de LaunchLess.");
            if (version == 0)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS OfferSnapshots (
                        Provider TEXT NOT NULL,
                        ScopeId TEXT NOT NULL,
                        FetchedAtUtc TEXT NOT NULL,
                        OfferCount INTEGER NOT NULL CHECK(OfferCount >= 0),
                        PayloadJson TEXT NOT NULL,
                        PRIMARY KEY(Provider, ScopeId));
                    CREATE TABLE IF NOT EXISTS OfferSyncState (
                        Provider TEXT NOT NULL,
                        ScopeId TEXT NOT NULL,
                        LastAttemptAtUtc TEXT NOT NULL,
                        LastSuccessAtUtc TEXT,
                        State TEXT NOT NULL,
                        Cursor TEXT,
                        ErrorCategory TEXT,
                        PRIMARY KEY(Provider, ScopeId));
                    CREATE TABLE IF NOT EXISTS OfferNotificationLedger (
                        RuleId INTEGER NOT NULL,
                        DedupeKey TEXT NOT NULL,
                        SeenAtUtc TEXT NOT NULL,
                        DeliveredAtUtc TEXT,
                        PRIMARY KEY(RuleId, DedupeKey));
                    CREATE INDEX IF NOT EXISTS IX_OfferSnapshots_Fetched ON OfferSnapshots(FetchedAtUtc DESC);
                    PRAGMA user_version=1;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 1;
            }

            if (version == 1)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    ALTER TABLE OfferNotificationLedger ADD COLUMN Title TEXT NOT NULL DEFAULT '';
                    ALTER TABLE OfferNotificationLedger ADD COLUMN Message TEXT NOT NULL DEFAULT '';
                    CREATE TABLE OfferPriceObservations (
                        RuleId INTEGER PRIMARY KEY,
                        AmountMinor INTEGER NOT NULL CHECK(AmountMinor >= 0),
                        Currency TEXT NOT NULL CHECK(length(Currency) = 3),
                        FractionDigits INTEGER NOT NULL CHECK(FractionDigits BETWEEN 0 AND 3),
                        ObservedAtUtc TEXT NOT NULL);
                    PRAGMA user_version=2;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 2;
            }

            if (version == 2)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.Transaction = (SqliteTransaction)transaction;
                command.CommandText = """
                    CREATE TABLE OfferPartialSnapshots (
                        Provider TEXT NOT NULL,
                        ScopeId TEXT NOT NULL,
                        FetchedAtUtc TEXT NOT NULL,
                        Cursor TEXT NOT NULL,
                        OfferCount INTEGER NOT NULL CHECK(OfferCount >= 0),
                        PayloadJson TEXT NOT NULL,
                        PRIMARY KEY(Provider,ScopeId));
                    PRAGMA user_version=3;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                version = 3;
            }

            if (version == 3)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                await using var checkCol = connection.CreateCommand();
                checkCol.Transaction = (SqliteTransaction)transaction;
                checkCol.CommandText = "SELECT COUNT(*) FROM pragma_table_info('OfferPriceObservations') WHERE name='HistoricalLowMinor';";
                var hasHistoricalLow = Convert.ToInt64(await checkCol.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
                if (!hasHistoricalLow)
                {
                    await using var alter = connection.CreateCommand();
                    alter.Transaction = (SqliteTransaction)transaction;
                    alter.CommandText = """
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowMinor INTEGER NULL;
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowCurrency TEXT NULL;
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowFractionDigits INTEGER NULL;
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowStore TEXT NULL;
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowCountry TEXT NULL;
                        ALTER TABLE OfferPriceObservations ADD COLUMN HistoricalLowObservedAtUtc TEXT NULL;
                        """;
                    await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await using var bump = connection.CreateCommand();
                bump.Transaction = (SqliteTransaction)transaction;
                bump.CommandText = "PRAGMA user_version=4;";
                await bump.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<OfferSnapshot>> GetSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Provider,ScopeId,FetchedAtUtc,PayloadJson FROM OfferSnapshots ORDER BY Provider,ScopeId;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var snapshots = new List<OfferSnapshot>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var provider = reader.GetString(0);
            var scope = reader.GetString(1);
            var fetched = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var payload = reader.GetString(3);
            try
            {
                var offers = JsonSerializer.Deserialize<GameOffer[]>(payload, JsonOptions) ?? [];
                snapshots.Add(new OfferSnapshot(provider, scope, fetched, offers));
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"La caché de ofertas de {provider} está dañada.", error);
            }
        }
        return snapshots;
    }

    public async Task<IReadOnlyList<OfferPartialSnapshot>> GetPartialSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Provider,ScopeId,FetchedAtUtc,Cursor,PayloadJson FROM OfferPartialSnapshots ORDER BY Provider,ScopeId;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var snapshots = new List<OfferPartialSnapshot>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var provider = reader.GetString(0);
            var scope = reader.GetString(1);
            var fetched = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var cursor = reader.GetString(3);
            try
            {
                var offers = JsonSerializer.Deserialize<GameOffer[]>(reader.GetString(4), JsonOptions) ?? [];
                snapshots.Add(new OfferPartialSnapshot(provider, scope, fetched, cursor, offers));
            }
            catch (JsonException error)
            {
                throw new InvalidDataException($"La caché parcial de ofertas de {provider} está dañada.", error);
            }
        }
        return snapshots;
    }

    public async Task<IReadOnlyList<OfferSnapshotMetadata>> GetSnapshotMetadataAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Provider,ScopeId,FetchedAtUtc FROM OfferSnapshots ORDER BY Provider,ScopeId;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<OfferSnapshotMetadata>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new OfferSnapshotMetadata(
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return rows;
    }

    public async Task<IReadOnlyList<OfferSnapshotMetadata>> GetPartialSnapshotMetadataAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Provider,ScopeId,FetchedAtUtc FROM OfferPartialSnapshots ORDER BY Provider,ScopeId;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<OfferSnapshotMetadata>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new OfferSnapshotMetadata(
                reader.GetString(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        return rows;
    }

    public async Task SavePartialSnapshotAsync(
        string provider,
        string scopeId,
        DateTimeOffset fetchedAtUtc,
        string cursor,
        IReadOnlyList<GameOffer> offers,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cursor)) throw new ArgumentException("La consulta parcial necesita un cursor.", nameof(cursor));
        var payload = JsonSerializer.Serialize(offers, JsonOptions);
        if (payload.Length > 32 * 1024 * 1024) throw new InvalidDataException("La caché parcial de ofertas supera el tamaño permitido.");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO OfferPartialSnapshots(Provider,ScopeId,FetchedAtUtc,Cursor,OfferCount,PayloadJson)
            VALUES($provider,$scope,$fetched,$cursor,$count,$payload)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET FetchedAtUtc=excluded.FetchedAtUtc,Cursor=excluded.Cursor,
                OfferCount=excluded.OfferCount,PayloadJson=excluded.PayloadJson;
            INSERT INTO OfferSyncState(Provider,ScopeId,LastAttemptAtUtc,LastSuccessAtUtc,State,Cursor,ErrorCategory)
            VALUES($provider,$scope,$fetched,NULL,'Partial',$cursor,NULL)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET LastAttemptAtUtc=excluded.LastAttemptAtUtc,
                State='Partial',Cursor=excluded.Cursor,ErrorCategory=NULL;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$scope", scopeId);
        command.Parameters.AddWithValue("$fetched", fetchedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$cursor", cursor);
        command.Parameters.AddWithValue("$count", offers.Count);
        command.Parameters.AddWithValue("$payload", payload);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveCompleteSnapshotAsync(
        string provider,
        string scopeId,
        DateTimeOffset fetchedAtUtc,
        IReadOnlyList<GameOffer> offers,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.Serialize(offers, JsonOptions);
        if (payload.Length > 32 * 1024 * 1024) throw new InvalidDataException("La caché de ofertas supera el tamaño permitido.");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO OfferSnapshots(Provider,ScopeId,FetchedAtUtc,OfferCount,PayloadJson)
            VALUES($provider,$scope,$fetched,$count,$payload)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET FetchedAtUtc=excluded.FetchedAtUtc,
                OfferCount=excluded.OfferCount,PayloadJson=excluded.PayloadJson;
            INSERT INTO OfferSyncState(Provider,ScopeId,LastAttemptAtUtc,LastSuccessAtUtc,State,Cursor,ErrorCategory)
            VALUES($provider,$scope,$fetched,$fetched,'Succeeded',NULL,NULL)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET LastAttemptAtUtc=excluded.LastAttemptAtUtc,
                LastSuccessAtUtc=excluded.LastSuccessAtUtc,State='Succeeded',Cursor=NULL,ErrorCategory=NULL;
            DELETE FROM OfferPartialSnapshots WHERE Provider=$provider AND ScopeId=$scope;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$scope", scopeId);
        command.Parameters.AddWithValue("$fetched", fetchedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$count", offers.Count);
        command.Parameters.AddWithValue("$payload", payload);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordAttemptAsync(
        string provider,
        string scopeId,
        DateTimeOffset attemptedAtUtc,
        string state,
        string? errorCategory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO OfferSyncState(Provider,ScopeId,LastAttemptAtUtc,LastSuccessAtUtc,State,Cursor,ErrorCategory)
            VALUES($provider,$scope,$attempt,NULL,$state,$cursor,$error)
            ON CONFLICT(Provider,ScopeId) DO UPDATE SET LastAttemptAtUtc=excluded.LastAttemptAtUtc,
                State=excluded.State,Cursor=COALESCE(excluded.Cursor,OfferSyncState.Cursor),ErrorCategory=excluded.ErrorCategory;
            """;
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$scope", scopeId);
        command.Parameters.AddWithValue("$attempt", attemptedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$cursor", (object?)cursor ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)errorCategory ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> ObservePriceAndQueueNotificationAsync(
        long ruleId,
        OfferMoney currentPrice,
        OfferMoney targetPrice,
        DateTimeOffset observedAtUtc,
        string title,
        string message,
        CancellationToken cancellationToken = default)
    {
        if (ruleId <= 0) throw new ArgumentOutOfRangeException(nameof(ruleId));
        if (!string.Equals(currentPrice.Currency, targetPrice.Currency, StringComparison.Ordinal)
            || currentPrice.FractionDigits != targetPrice.FractionDigits) return false;
        if (title.Length > 120 || message.Length > 500 || title.Any(char.IsControl) || message.Any(char.IsControl))
            throw new ArgumentException("El texto de la notificación supera el formato permitido.");

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        long? previousAmount = null;
        string? previousCurrency = null;
        byte? previousDigits = null;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = (SqliteTransaction)transaction;
            read.CommandText = "SELECT AmountMinor,Currency,FractionDigits FROM OfferPriceObservations WHERE RuleId=$rule;";
            read.Parameters.AddWithValue("$rule", ruleId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                previousAmount = reader.GetInt64(0);
                previousCurrency = reader.GetString(1);
                previousDigits = checked((byte)reader.GetInt32(2));
            }
        }

        var crossed = previousAmount is { } previous
            && string.Equals(previousCurrency, currentPrice.Currency, StringComparison.Ordinal)
            && previousDigits == currentPrice.FractionDigits
            && string.Equals(currentPrice.Currency, targetPrice.Currency, StringComparison.Ordinal)
            && previous > targetPrice.MinorUnits
            && currentPrice.MinorUnits <= targetPrice.MinorUnits;

        await using (var write = connection.CreateCommand())
        {
            write.Transaction = (SqliteTransaction)transaction;
            write.CommandText = """
                INSERT INTO OfferPriceObservations(RuleId,AmountMinor,Currency,FractionDigits,ObservedAtUtc)
                VALUES($rule,$amount,$currency,$digits,$observed)
                ON CONFLICT(RuleId) DO UPDATE SET AmountMinor=excluded.AmountMinor,Currency=excluded.Currency,
                    FractionDigits=excluded.FractionDigits,ObservedAtUtc=excluded.ObservedAtUtc;
                """;
            write.Parameters.AddWithValue("$rule", ruleId);
            write.Parameters.AddWithValue("$amount", currentPrice.MinorUnits);
            write.Parameters.AddWithValue("$currency", currentPrice.Currency);
            write.Parameters.AddWithValue("$digits", currentPrice.FractionDigits);
            write.Parameters.AddWithValue("$observed", observedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            await write.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var queued = false;
        if (crossed)
        {
            var dedupeKey = $"cross:{targetPrice.Currency}:{targetPrice.MinorUnits}:{observedAtUtc.UtcTicks}";
            await using var enqueue = connection.CreateCommand();
            enqueue.Transaction = (SqliteTransaction)transaction;
            enqueue.CommandText = """
                INSERT OR IGNORE INTO OfferNotificationLedger(RuleId,DedupeKey,SeenAtUtc,Title,Message)
                VALUES($rule,$key,$seen,$title,$message);
                SELECT changes();
                """;
            enqueue.Parameters.AddWithValue("$rule", ruleId);
            enqueue.Parameters.AddWithValue("$key", dedupeKey);
            enqueue.Parameters.AddWithValue("$seen", observedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            enqueue.Parameters.AddWithValue("$title", title);
            enqueue.Parameters.AddWithValue("$message", message);
            queued = Convert.ToInt32(await enqueue.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return queued;
    }

    public async Task ClearPriceObservationAsync(long ruleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM OfferPriceObservations WHERE RuleId=$rule;";
        command.Parameters.AddWithValue("$rule", ruleId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task MarkNotificationDeliveredAsync(long ruleId, string dedupeKey, DateTimeOffset deliveredAtUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE OfferNotificationLedger SET DeliveredAtUtc=$delivered WHERE RuleId=$rule AND DedupeKey=$key;";
        command.Parameters.AddWithValue("$delivered", deliveredAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$rule", ruleId);
        command.Parameters.AddWithValue("$key", dedupeKey);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<QueuedOfferNotification>> GetUndeliveredNotificationsAsync(int limit = 20, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT RuleId,DedupeKey,Title,Message FROM OfferNotificationLedger WHERE DeliveredAtUtc IS NULL ORDER BY SeenAtUtc LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<QueuedOfferNotification>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(new QueuedOfferNotification(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        return rows;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA synchronous=NORMAL; PRAGMA temp_store=MEMORY;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            var version = await GetVersionAsync(connection, cancellationToken).ConfigureAwait(false);
            if (version != CurrentSchemaVersion) throw new InvalidOperationException("La caché de ofertas no está inicializada.");
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<int> GetVersionAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

public sealed record OfferSnapshot(string Provider, string ScopeId, DateTimeOffset FetchedAtUtc, IReadOnlyList<GameOffer> Offers)
{
    public bool IsStale(DateTimeOffset nowUtc) => nowUtc - FetchedAtUtc > TimeSpan.FromHours(8);
}

public sealed record OfferPartialSnapshot(string Provider, string ScopeId, DateTimeOffset FetchedAtUtc, string Cursor, IReadOnlyList<GameOffer> Offers);

public sealed record OfferSnapshotMetadata(string Provider, string ScopeId, DateTimeOffset FetchedAtUtc);
