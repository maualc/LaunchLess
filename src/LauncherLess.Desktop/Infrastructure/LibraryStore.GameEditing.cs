using LauncherLess.Desktop.Models;
using Microsoft.Data.Sqlite;

namespace LauncherLess.Desktop.Infrastructure;

public sealed record LocalCopyUpdate(long CopyId, string Executable, string Arguments, string Directory, string Rom);

public sealed record GameDetailsUpdate(long GameId, string Title, string Platform, string Tags, bool Favorite, bool Hidden,
    IReadOnlyList<long> CollectionIds, IReadOnlyList<string> NewCollections, IReadOnlyList<LocalCopyUpdate>? LocalCopies = null);

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<SidebarCollection>> GetSidebarCollectionsAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT c.Id,c.Name,g.GameId FROM Collections c LEFT JOIN GameCollections g ON g.CollectionId=c.Id ORDER BY c.Name COLLATE NOCASE;";
        var names = new Dictionary<long, string>(); var memberships = new Dictionary<long, HashSet<long>>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetInt64(0); names[id] = reader.GetString(1);
            if (!memberships.TryGetValue(id, out var games)) memberships[id] = games = [];
            if (!reader.IsDBNull(2)) games.Add(reader.GetInt64(2));
        }
        return names.Select(pair => new SidebarCollection(pair.Key, pair.Value, memberships[pair.Key])).ToArray();
    }

    public async Task<bool> HasRunningSessionAsync(long gameId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM PlaySessions WHERE GameId=$game AND State='Running');";
        command.Parameters.AddWithValue("$game", gameId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0;
    }

    public async Task SaveGameDetailsAsync(GameDetailsUpdate edit, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(edit.Title)) throw new ArgumentException("Escribe el nombre del juego.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        foreach (var route in edit.LocalCopies ?? [])
        {
            await EnsureNoActiveSessionsAsync(connection, transaction, [edit.GameId], ct);
            if (!File.Exists(route.Executable) || !string.Equals(Path.GetExtension(route.Executable), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Selecciona un ejecutable .exe que exista.");
            await using var copy = connection.CreateCommand(); copy.Transaction = transaction;
            copy.CommandText = "SELECT Store FROM GameCopies WHERE Id=$copy AND GameId=$game AND Store IN ('Equipo','Emulador');";
            copy.Parameters.AddWithValue("$copy", route.CopyId); copy.Parameters.AddWithValue("$game", edit.GameId);
            var kind = await copy.ExecuteScalarAsync(ct) as string ?? throw new InvalidOperationException("La copia local ya no existe.");
            if (kind == "Emulador" && !File.Exists(route.Rom)) throw new ArgumentException("Selecciona una ROM que exista.");
            copy.CommandText = "UPDATE GameCopies SET LaunchTarget=$path,Arguments=$args,WorkingDirectory=$directory,ExternalId=CASE WHEN Store='Emulador' THEN $rom ELSE ExternalId END WHERE Id=$copy AND GameId=$game;";
            copy.Parameters.AddWithValue("$path", Path.GetFullPath(route.Executable!));
            copy.Parameters.AddWithValue("$args", route.Arguments ?? ""); copy.Parameters.AddWithValue("$directory", route.Directory ?? ""); copy.Parameters.AddWithValue("$rom", route.Rom ?? "");
            await copy.ExecuteNonQueryAsync(ct);
        }
        await using var update = connection.CreateCommand(); update.Transaction = transaction;
        update.CommandText = "UPDATE Games SET Title=$title,Platform=$platform,Tags=$tags,IsFavorite=$favorite,IsHidden=$hidden WHERE Id=$game;";
        update.Parameters.AddWithValue("$title", edit.Title.Trim()); update.Parameters.AddWithValue("$platform", edit.Platform.Trim());
        update.Parameters.AddWithValue("$tags", edit.Tags.Trim()); update.Parameters.AddWithValue("$favorite", edit.Favorite ? 1 : 0);
        update.Parameters.AddWithValue("$hidden", edit.Hidden ? 1 : 0); update.Parameters.AddWithValue("$game", edit.GameId);
        if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("El juego ya no existe.");
        update.CommandText = "DELETE FROM GameCollections WHERE GameId=$game;"; await update.ExecuteNonQueryAsync(ct);
        foreach (var id in edit.CollectionIds.Distinct())
        {
            await using var link = connection.CreateCommand(); link.Transaction = transaction;
            link.CommandText = "INSERT INTO GameCollections(GameId,CollectionId) SELECT $game,Id FROM Collections WHERE Id=$id;";
            link.Parameters.AddWithValue("$game", edit.GameId); link.Parameters.AddWithValue("$id", id); await link.ExecuteNonQueryAsync(ct);
        }
        foreach (var name in edit.NewCollections.Select(name => name.Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            await using var link = connection.CreateCommand(); link.Transaction = transaction;
            link.CommandText = "INSERT OR IGNORE INTO Collections(Name) VALUES($name); INSERT OR IGNORE INTO GameCollections(GameId,CollectionId) SELECT $game,Id FROM Collections WHERE Name=$name;";
            link.Parameters.AddWithValue("$name", name); link.Parameters.AddWithValue("$game", edit.GameId); await link.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
}
