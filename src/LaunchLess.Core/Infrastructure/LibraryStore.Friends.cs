using LaunchLess.Desktop.Models.Friends;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

// The friends of the connected platforms. Each platform account belongs to one person of the unified list; a person keeps the
// nickname and the favourite mark given here. A platform's list replaces only that platform's accounts, and only when it was
// read completely: a failed read keeps what was stored.
public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<StoredFriendPerson>> GetFriendPeopleAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var people = new Dictionary<long, (string? Nickname, bool Favorite, bool Hidden, string? CustomAvatarPath, List<StoredFriendAccount> Accounts)>();
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT Id,Nickname,IsFavorite,IsHidden,CustomAvatarPath FROM FriendPeople ORDER BY Id;";
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                people[reader.GetInt64(0)] = (
                    reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetBoolean(2),
                    reader.GetBoolean(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    []);
        }
        await using (var read = connection.CreateCommand())
        {
            read.CommandText = """
                SELECT Id,PersonId,Provider,OwnerAccountId,ExternalId,DisplayName,AvatarUrl,AvatarPath,ProfileUrl,FriendSinceUtc,LastOnlineUtc
                FROM FriendAccounts ORDER BY PersonId,Provider,Id;
                """;
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var account = ReadFriendAccount(reader);
                if (people.TryGetValue(account.PersonId, out var person)) person.Accounts.Add(account);
            }
        }
        return people.Where(pair => pair.Value.Accounts.Count > 0)
            .Select(pair => new StoredFriendPerson(pair.Key, pair.Value.Nickname, pair.Value.Favorite, pair.Value.Accounts, pair.Value.Hidden, pair.Value.CustomAvatarPath))
            .ToArray();
    }

    public async Task HideFriendAsync(long personId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE FriendPeople SET IsHidden=1 WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", personId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task RestoreHiddenFriendsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE FriendPeople SET IsHidden=0 WHERE IsHidden=1;";
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Replaces the friends of one platform with a complete list read from it. Accounts that left the list are removed, a
    /// different connected account replaces the previous one's friends, and people left without accounts are removed.
    /// </summary>
    public async Task ApplyFriendListAsync(string provider, string ownerAccountId, IReadOnlyList<FriendIdentity> friends, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerAccountId);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var now = UtcNow();
        await using (var other = FriendCommand(connection, transaction, "DELETE FROM FriendAccounts WHERE Provider=$provider AND OwnerAccountId<>$owner;"))
        {
            other.Parameters.AddWithValue("$provider", provider);
            other.Parameters.AddWithValue("$owner", ownerAccountId);
            await other.ExecuteNonQueryAsync(ct);
        }
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var friend in friends)
        {
            if (string.IsNullOrWhiteSpace(friend.ExternalId) || !listed.Add(friend.ExternalId)) continue;
            long? accountId = null;
            await using (var find = FriendCommand(connection, transaction, "SELECT Id FROM FriendAccounts WHERE Provider=$provider AND ExternalId=$external;"))
            {
                find.Parameters.AddWithValue("$provider", provider);
                find.Parameters.AddWithValue("$external", friend.ExternalId);
                if (await find.ExecuteScalarAsync(ct) is long found) accountId = found;
            }
            if (accountId is { } existing)
            {
                await using var update = FriendCommand(connection, transaction, """
                    UPDATE FriendAccounts SET OwnerAccountId=$owner,DisplayName=$name,AvatarUrl=COALESCE($avatar,AvatarUrl),
                        AvatarPath=CASE WHEN $avatar IS NOT NULL AND COALESCE(AvatarUrl,'')<>$avatar THEN NULL ELSE AvatarPath END,
                        ProfileUrl=COALESCE($profile,ProfileUrl),FriendSinceUtc=COALESCE($since,FriendSinceUtc),LastListedAtUtc=$now
                    WHERE Id=$id;
                    """);
                AddFriendValues(update, ownerAccountId, friend, now);
                update.Parameters.AddWithValue("$id", existing);
                await update.ExecuteNonQueryAsync(ct);
                continue;
            }
            long personId;
            await using (var person = FriendCommand(connection, transaction, "INSERT INTO FriendPeople(CreatedAtUtc) VALUES($now); SELECT last_insert_rowid();"))
            {
                person.Parameters.AddWithValue("$now", now);
                personId = (long)(await person.ExecuteScalarAsync(ct))!;
            }
            await using var insert = FriendCommand(connection, transaction, """
                INSERT INTO FriendAccounts(PersonId,Provider,OwnerAccountId,ExternalId,DisplayName,AvatarUrl,ProfileUrl,FriendSinceUtc,LastListedAtUtc)
                VALUES($person,$provider,$owner,$external,$name,$avatar,$profile,$since,$now);
                """);
            AddFriendValues(insert, ownerAccountId, friend, now);
            insert.Parameters.AddWithValue("$person", personId);
            insert.Parameters.AddWithValue("$provider", provider);
            insert.Parameters.AddWithValue("$external", friend.ExternalId);
            await insert.ExecuteNonQueryAsync(ct);
        }
        var stale = new List<long>();
        await using (var read = FriendCommand(connection, transaction, "SELECT Id,ExternalId FROM FriendAccounts WHERE Provider=$provider;"))
        {
            read.Parameters.AddWithValue("$provider", provider);
            await using var reader = await read.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) if (!listed.Contains(reader.GetString(1))) stale.Add(reader.GetInt64(0));
        }
        foreach (var id in stale)
        {
            await using var remove = FriendCommand(connection, transaction, "DELETE FROM FriendAccounts WHERE Id=$id;");
            remove.Parameters.AddWithValue("$id", id);
            await remove.ExecuteNonQueryAsync(ct);
        }
        await RemoveEmptyFriendPeopleAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Brings the names and pictures of friends already listed up to date, without adding or removing anyone.</summary>
    public async Task UpdateFriendIdentitiesAsync(string provider, IReadOnlyList<FriendIdentity> friends, CancellationToken ct = default)
    {
        if (friends.Count == 0) return;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var friend in friends)
        {
            await using var update = FriendCommand(connection, transaction, """
                UPDATE FriendAccounts SET DisplayName=$name,AvatarUrl=COALESCE($avatar,AvatarUrl),
                    AvatarPath=CASE WHEN $avatar IS NOT NULL AND COALESCE(AvatarUrl,'')<>$avatar THEN NULL ELSE AvatarPath END,
                    ProfileUrl=COALESCE($profile,ProfileUrl)
                WHERE Provider=$provider AND ExternalId=$external;
                """);
            update.Parameters.AddWithValue("$name", Trimmed(friend.DisplayName, 128) ?? friend.ExternalId);
            update.Parameters.AddWithValue("$avatar", (object?)Trimmed(friend.AvatarUrl, 2048) ?? DBNull.Value);
            update.Parameters.AddWithValue("$profile", (object?)Trimmed(friend.ProfileUrl, 2048) ?? DBNull.Value);
            update.Parameters.AddWithValue("$provider", provider);
            update.Parameters.AddWithValue("$external", friend.ExternalId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task SetFriendAvatarPathAsync(long accountId, string? avatarUrl, string? path, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        // only while the picture is still the one that was downloaded
        command.CommandText = "UPDATE FriendAccounts SET AvatarPath=$path WHERE Id=$id AND COALESCE(AvatarUrl,'')=COALESCE($url,'');";
        command.Parameters.AddWithValue("$path", (object?)path ?? DBNull.Value);
        command.Parameters.AddWithValue("$url", (object?)avatarUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", accountId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetFriendLastOnlineAsync(string provider, IReadOnlyDictionary<string, DateTimeOffset> lastOnline, CancellationToken ct = default)
    {
        if (lastOnline.Count == 0) return;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var (externalId, when) in lastOnline)
        {
            await using var update = FriendCommand(connection, transaction, """
                UPDATE FriendAccounts SET LastOnlineUtc=$when
                WHERE Provider=$provider AND ExternalId=$external AND (LastOnlineUtc IS NULL OR LastOnlineUtc<$when);
                """);
            update.Parameters.AddWithValue("$when", when.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            update.Parameters.AddWithValue("$provider", provider);
            update.Parameters.AddWithValue("$external", externalId);
            await update.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task SetFriendNicknameAsync(long personId, string? nickname, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE FriendPeople SET Nickname=$nickname WHERE Id=$id;";
        command.Parameters.AddWithValue("$nickname", (object?)Trimmed(nickname, 40) ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", personId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetFriendFavoriteAsync(long personId, bool favorite, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE FriendPeople SET IsFavorite=$favorite WHERE Id=$id;";
        command.Parameters.AddWithValue("$favorite", favorite ? 1 : 0);
        command.Parameters.AddWithValue("$id", personId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task SetFriendCustomAvatarPathAsync(long personId, string? customAvatarPath, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE FriendPeople SET CustomAvatarPath=$path WHERE Id=$id;";
        command.Parameters.AddWithValue("$path", string.IsNullOrWhiteSpace(customAvatarPath) ? DBNull.Value : customAvatarPath.Trim());
        command.Parameters.AddWithValue("$id", personId);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Joins the accounts of <paramref name="sourcePersonId"/> to <paramref name="targetPersonId"/>: one friend with several platforms.</summary>
    public async Task MergeFriendPeopleAsync(long targetPersonId, long sourcePersonId, CancellationToken ct = default)
    {
        if (targetPersonId == sourcePersonId) return;
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var merge = FriendCommand(connection, transaction, """
            UPDATE FriendPeople SET
                Nickname=COALESCE(Nickname,(SELECT Nickname FROM FriendPeople WHERE Id=$source)),
                IsFavorite=MAX(IsFavorite,COALESCE((SELECT IsFavorite FROM FriendPeople WHERE Id=$source),0)),
                CustomAvatarPath=COALESCE(CustomAvatarPath,(SELECT CustomAvatarPath FROM FriendPeople WHERE Id=$source))
            WHERE Id=$target AND EXISTS(SELECT 1 FROM FriendPeople WHERE Id=$source);
            UPDATE FriendAccounts SET PersonId=$target WHERE PersonId=$source AND EXISTS(SELECT 1 FROM FriendPeople WHERE Id=$target);
            """))
        {
            merge.Parameters.AddWithValue("$target", targetPersonId);
            merge.Parameters.AddWithValue("$source", sourcePersonId);
            await merge.ExecuteNonQueryAsync(ct);
        }
        await RemoveEmptyFriendPeopleAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Takes one platform account out of its person into a person of its own; the nickname stays with the rest.</summary>
    public async Task SeparateFriendAccountAsync(long accountId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        long? personId = null;
        await using (var read = FriendCommand(connection, transaction, "SELECT PersonId FROM FriendAccounts WHERE Id=$id;"))
        {
            read.Parameters.AddWithValue("$id", accountId);
            if (await read.ExecuteScalarAsync(ct) is long found) personId = found;
        }
        if (personId is null) return;
        await using (var count = FriendCommand(connection, transaction, "SELECT COUNT(*) FROM FriendAccounts WHERE PersonId=$person;"))
        {
            count.Parameters.AddWithValue("$person", personId.Value);
            if ((long)(await count.ExecuteScalarAsync(ct))! < 2) return;
        }
        await using (var split = FriendCommand(connection, transaction, """
            INSERT INTO FriendPeople(CreatedAtUtc) VALUES($now);
            UPDATE FriendAccounts SET PersonId=last_insert_rowid() WHERE Id=$id;
            """))
        {
            split.Parameters.AddWithValue("$now", UtcNow());
            split.Parameters.AddWithValue("$id", accountId);
            await split.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    /// <summary>Forgets the friends of one platform, or of every platform when <paramref name="provider"/> is null.</summary>
    public async Task RemoveFriendsAsync(string? provider, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using (var remove = FriendCommand(connection, transaction, provider is null
            ? "DELETE FROM FriendAccounts; DELETE FROM FriendPeople;"
            : "DELETE FROM FriendAccounts WHERE Provider=$provider;"))
        {
            if (provider is not null) remove.Parameters.AddWithValue("$provider", provider);
            await remove.ExecuteNonQueryAsync(ct);
        }
        await RemoveEmptyFriendPeopleAsync(connection, transaction, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>The copies a friend's game can be matched with: by platform identifier first, by title otherwise.</summary>
    public async Task<IReadOnlyList<FriendGameLink>> GetFriendGameLinksAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.Id,COALESCE(c.Store,''),COALESCE(c.ExternalId,''),c.ProviderNamespace,g.Title
            FROM Games g LEFT JOIN GameCopies c ON c.GameId=g.Id AND c.IsRetired=0;
            """;
        var links = new List<FriendGameLink>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            links.Add(new FriendGameLink(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4)));
        return links;
    }

    private static async Task RemoveEmptyFriendPeopleAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        await using var empty = FriendCommand(connection, transaction,
            "DELETE FROM FriendPeople WHERE NOT EXISTS(SELECT 1 FROM FriendAccounts a WHERE a.PersonId=FriendPeople.Id);");
        await empty.ExecuteNonQueryAsync(ct);
    }

    private static void AddFriendValues(SqliteCommand command, string owner, FriendIdentity friend, string now)
    {
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$name", Trimmed(friend.DisplayName, 128) ?? friend.ExternalId);
        command.Parameters.AddWithValue("$avatar", (object?)Trimmed(friend.AvatarUrl, 2048) ?? DBNull.Value);
        command.Parameters.AddWithValue("$profile", (object?)Trimmed(friend.ProfileUrl, 2048) ?? DBNull.Value);
        command.Parameters.AddWithValue("$since", friend.FriendSinceUtc is { } since
            ? since.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
        command.Parameters.AddWithValue("$now", now);
    }

    private static StoredFriendAccount ReadFriendAccount(SqliteDataReader reader) => new(
        reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8), ReadFriendDate(reader, 9), ReadFriendDate(reader, 10));

    private static DateTimeOffset? ReadFriendDate(SqliteDataReader reader, int column) =>
        !reader.IsDBNull(column) && DateTimeOffset.TryParse(reader.GetString(column), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var value) ? value : null;

    private static string? Trimmed(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = string.Concat(value.Trim().Where(character => !char.IsControl(character)));
        return text.Length == 0 ? null : text.Length <= maximum ? text : text[..maximum];
    }

    private static SqliteCommand FriendCommand(SqliteConnection connection, SqliteTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
