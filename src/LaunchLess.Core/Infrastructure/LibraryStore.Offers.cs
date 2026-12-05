using LaunchLess.Desktop.Models.Offers;
using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task SetOfferTrackedAsync(GameOffer offer, bool isTracked, CancellationToken cancellationToken = default)
    {
        if (!isTracked)
        {
            await RemoveTrackedOfferAsync(offer.Provider, offer.OfferId, offer.CountryCode, cancellationToken).ConfigureAwait(false);
            return;
        }
        ValidateOfferKey(offer.Provider, offer.OfferId, offer.CountryCode);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var now = UtcNow();
        await using var add = connection.CreateCommand();
        add.Transaction = (SqliteTransaction)transaction;
        add.CommandText = """
            INSERT INTO OfferTrackedProducts(Provider,ProductId,Title,Store,CountryCode,CanonicalGameId,AddedAtUtc,PresentationJson)
            VALUES($provider,$product,$title,$store,$country,$canonical,$now,$presentation)
            ON CONFLICT(Provider,ProductId,CountryCode) DO UPDATE SET Title=excluded.Title,Store=excluded.Store,
                CanonicalGameId=COALESCE(excluded.CanonicalGameId,OfferTrackedProducts.CanonicalGameId),
                PresentationJson=COALESCE(OfferTrackedProducts.PresentationJson,excluded.PresentationJson);
            INSERT INTO OfferWatchRules(Provider,ProductId,CountryCode,NotificationsEnabled,IsEnabled,CreatedAtUtc,UpdatedAtUtc)
            VALUES($provider,$product,$country,0,1,$now,$now)
            ON CONFLICT(Provider,ProductId,CountryCode) DO NOTHING;
            """;
        add.Parameters.AddWithValue("$provider", offer.Provider);
        add.Parameters.AddWithValue("$product", offer.OfferId);
        add.Parameters.AddWithValue("$title", offer.Title);
        add.Parameters.AddWithValue("$store", offer.Store);
        add.Parameters.AddWithValue("$country", offer.CountryCode.ToUpperInvariant());
        add.Parameters.AddWithValue("$canonical", (object?)offer.CanonicalGameId ?? DBNull.Value);
        add.Parameters.AddWithValue("$now", now);
        add.Parameters.AddWithValue("$presentation", JsonSerializer.Serialize(new OfferTrackedPresentation(
            offer.Url, offer.ImageUrl, offer.HeroImageUrl, offer.CoverImageUrl, offer.ReleaseDate, offer.ProductKind)));
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveTrackedOfferAsync(string provider, string productId, string countryCode, CancellationToken cancellationToken = default)
    {
        ValidateOfferKey(provider, productId, countryCode);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM OfferTrackedProducts WHERE Provider=$provider AND ProductId=$product AND CountryCode=$country;";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$product", productId);
        command.Parameters.AddWithValue("$country", countryCode.ToUpperInvariant());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OfferTrackedProduct>> GetTrackedOffersAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.Provider,p.ProductId,p.Title,p.Store,p.CountryCode,p.CanonicalGameId,p.AddedAtUtc,
                   COALESCE(r.IsEnabled,0),COALESCE(r.NotificationsEnabled,0),r.TargetAmountMinor,r.Currency,r.FractionDigits,p.PresentationJson
            FROM OfferTrackedProducts p LEFT JOIN OfferWatchRules r
              ON r.Provider=p.Provider AND r.ProductId=p.ProductId AND r.CountryCode=p.CountryCode
            ORDER BY p.Title COLLATE NOCASE;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<OfferTrackedProduct>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var target = reader.IsDBNull(9) || reader.IsDBNull(10) || reader.IsDBNull(11)
                ? null
                : new OfferMoney(reader.GetInt64(9), reader.GetString(10), checked((byte)reader.GetInt32(11)));
            results.Add(new OfferTrackedProduct(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5), ParseUtc(reader.GetString(6)),
                reader.GetInt32(7) == 1, reader.GetInt32(8) == 1, target,
                reader.IsDBNull(12) ? null : ReadTrackedPresentation(reader.GetString(12))));
        }
        return results;
    }

    private static OfferTrackedPresentation? ReadTrackedPresentation(string json)
    {
        try { return JsonSerializer.Deserialize<OfferTrackedPresentation>(json); }
        catch (JsonException) { return null; }
    }

    public async Task<IReadOnlyList<OfferWatchRule>> GetOfferWatchRulesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT r.Id,r.Provider,r.ProductId,r.CountryCode,r.TargetAmountMinor,r.Currency,r.FractionDigits,
                   r.NotificationsEnabled,r.IsEnabled,r.CreatedAtUtc,p.Title,p.Store
            FROM OfferWatchRules r JOIN OfferTrackedProducts p
              ON p.Provider=r.Provider AND p.ProductId=r.ProductId AND p.CountryCode=r.CountryCode
            WHERE r.IsEnabled=1 ORDER BY r.Id;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<OfferWatchRule>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var target = reader.IsDBNull(4) || reader.IsDBNull(5) || reader.IsDBNull(6)
                ? null
                : new OfferMoney(reader.GetInt64(4), reader.GetString(5), checked((byte)reader.GetInt32(6)));
            results.Add(new OfferWatchRule(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), target,
                reader.GetInt32(7) == 1, ParseUtc(reader.GetString(9)), reader.GetString(10), reader.GetString(11)));
        }
        return results;
    }

    public async Task SaveOfferWatchSettingsAsync(
        string provider,
        string productId,
        string countryCode,
        OfferMoney? targetPrice,
        bool notificationsEnabled,
        bool isEnabled = true,
        CancellationToken cancellationToken = default)
    {
        ValidateOfferKey(provider, productId, countryCode);
        if (targetPrice is { Currency.Length: not 3 } || targetPrice is { FractionDigits: > 3 })
            throw new ArgumentException("El precio objetivo no es válido.", nameof(targetPrice));
        var country = countryCode.ToUpperInvariant();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE OfferWatchRules SET TargetAmountMinor=$amount,Currency=$currency,FractionDigits=$digits,
                NotificationsEnabled=$notifications,IsEnabled=$enabled,UpdatedAtUtc=$now
            WHERE Provider=$provider AND ProductId=$product AND CountryCode=$country;
            """;
        command.Parameters.AddWithValue("$amount", targetPrice is null ? DBNull.Value : targetPrice.MinorUnits);
        command.Parameters.AddWithValue("$currency", (object?)targetPrice?.Currency ?? DBNull.Value);
        command.Parameters.AddWithValue("$digits", targetPrice is null ? DBNull.Value : targetPrice.FractionDigits);
        command.Parameters.AddWithValue("$notifications", notificationsEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$enabled", isEnabled ? 1 : 0);
        command.Parameters.AddWithValue("$now", UtcNow());
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$product", productId);
        command.Parameters.AddWithValue("$country", country);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 0)
            throw new InvalidOperationException("Primero añade el juego a tu seguimiento de ofertas.");
    }

    public async Task LinkOfferToGameAsync(long gameId, string provider, string productId, CancellationToken cancellationToken = default)
    {
        if (gameId <= 0) throw new ArgumentOutOfRangeException(nameof(gameId));
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(productId)) throw new ArgumentException("La identidad de la oferta no es válida.");
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var exists = connection.CreateCommand();
        exists.Transaction = (SqliteTransaction)transaction;
        exists.CommandText = "SELECT 1 FROM Games WHERE Id=$id;";
        exists.Parameters.AddWithValue("$id", gameId);
        if (await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            throw new InvalidOperationException("El juego seleccionado ya no está en la biblioteca.");
        await using var clearPrevious = connection.CreateCommand();
        clearPrevious.Transaction = (SqliteTransaction)transaction;
        clearPrevious.CommandText = "DELETE FROM OfferProductLinks WHERE Provider=$provider AND ProductId=$product;";
        clearPrevious.Parameters.AddWithValue("$provider", provider);
        clearPrevious.Parameters.AddWithValue("$product", productId);
        await clearPrevious.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await using var link = connection.CreateCommand();
        link.Transaction = (SqliteTransaction)transaction;
        link.CommandText = """
            INSERT INTO OfferProductLinks(GameId,Provider,ProductId,MatchMethod,ApprovedAtUtc)
            VALUES($game,$provider,$product,'UserApproved',$now)
            ON CONFLICT(GameId,Provider,ProductId) DO UPDATE SET MatchMethod='UserApproved',ApprovedAtUtc=excluded.ApprovedAtUtc;
            """;
        link.Parameters.AddWithValue("$game", gameId);
        link.Parameters.AddWithValue("$provider", provider);
        link.Parameters.AddWithValue("$product", productId);
        link.Parameters.AddWithValue("$now", UtcNow());
        await link.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, long>> GetOfferProductLinksAsync(string provider, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProductId,MIN(GameId) FROM OfferProductLinks WHERE Provider=$provider GROUP BY ProductId;";
        command.Parameters.AddWithValue("$provider", provider);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) result[reader.GetString(0)] = reader.GetInt64(1);
        return result;
    }

    public async Task RemoveOfferProductLinkAsync(long gameId, string provider, string productId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM OfferProductLinks WHERE GameId=$game AND Provider=$provider AND ProductId=$product;";
        command.Parameters.AddWithValue("$game", gameId);
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$product", productId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static DateTimeOffset ParseUtc(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static void ValidateOfferKey(string provider, string productId, string countryCode)
    {
        if (string.IsNullOrWhiteSpace(provider) || provider.Length > 64 || provider.Any(char.IsControl)) throw new ArgumentException("El proveedor de la oferta no es válido.", nameof(provider));
        if (string.IsNullOrWhiteSpace(productId) || productId.Length > 300 || productId.Any(char.IsControl)) throw new ArgumentException("El identificador de la oferta no es válido.", nameof(productId));
        if (countryCode.Trim().Length != 2 || countryCode.Any(character => !char.IsAsciiLetter(character))) throw new ArgumentException("El país debe ser un código ISO de dos letras.", nameof(countryCode));
    }
}

public sealed record OfferWatchRule(
    long Id,
    string Provider,
    string ProductId,
    string CountryCode,
    OfferMoney? TargetPrice,
    bool NotificationsEnabled,
    DateTimeOffset CreatedAtUtc,
    string Title,
    string Store);
