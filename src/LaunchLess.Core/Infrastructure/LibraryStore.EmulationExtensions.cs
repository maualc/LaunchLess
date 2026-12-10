using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace LaunchLess.Desktop.Infrastructure;

public sealed partial class LibraryStore
{
    public async Task<IReadOnlyList<RomDiscEntry>> GetRomDiscEntriesAsync(long gameCopyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameCopyId, DiscNumber, DiscPath, DiscPathNormalized, Label, M3uPath
            FROM RomDiscEntries
            WHERE GameCopyId=$copy
            ORDER BY DiscNumber, Id;
            """;
        command.Parameters.AddWithValue("$copy", gameCopyId);
        var list = new List<RomDiscEntry>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RomDiscEntry(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt32(2),
                ResolvePortableStoredPath(reader.GetString(3)),
                reader.GetString(4),
                reader.GetString(5),
                ResolvePortableStoredPath(reader.GetString(6))));
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<RomDiscEntry>>> GetAllRomDiscEntriesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, GameCopyId, DiscNumber, DiscPath, DiscPathNormalized, Label, M3uPath
            FROM RomDiscEntries
            ORDER BY GameCopyId, DiscNumber, Id;
            """;
        var grouped = new Dictionary<long, List<RomDiscEntry>>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var entry = new RomDiscEntry(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt32(2),
                ResolvePortableStoredPath(reader.GetString(3)),
                reader.GetString(4),
                reader.GetString(5),
                ResolvePortableStoredPath(reader.GetString(6)));
            if (!grouped.TryGetValue(entry.GameCopyId, out var list))
            {
                list = [];
                grouped[entry.GameCopyId] = list;
            }
            list.Add(entry);
        }
        return grouped.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<RomDiscEntry>)kv.Value);
    }

    public async Task SaveRomDiscEntriesAsync(long gameCopyId, IReadOnlyList<RomDiscEntry> entries, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await SaveRomDiscEntriesWithinTransactionAsync(connection, transaction, gameCopyId, entries, ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task SaveRomDiscEntriesWithinTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long gameCopyId,
        IReadOnlyList<RomDiscEntry> entries,
        CancellationToken ct)
    {
        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM RomDiscEntries WHERE GameCopyId=$copy;";
            clear.Parameters.AddWithValue("$copy", gameCopyId);
            await clear.ExecuteNonQueryAsync(ct);
        }

        if (entries.Count == 0) return;

        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT OR REPLACE INTO RomDiscEntries (GameCopyId, DiscNumber, DiscPath, DiscPathNormalized, Label, M3uPath)
            VALUES ($copy, $num, $path, $norm, $label, $m3u);
            """;
        var pCopy = insert.Parameters.Add("$copy", SqliteType.Integer);
        var pNum = insert.Parameters.Add("$num", SqliteType.Integer);
        var pPath = insert.Parameters.Add("$path", SqliteType.Text);
        var pNorm = insert.Parameters.Add("$norm", SqliteType.Text);
        var pLabel = insert.Parameters.Add("$label", SqliteType.Text);
        var pM3u = insert.Parameters.Add("$m3u", SqliteType.Text);

        foreach (var entry in entries.OrderBy(e => e.DiscNumber))
        {
            pCopy.Value = gameCopyId;
            pNum.Value = Math.Max(1, entry.DiscNumber);
            pPath.Value = ToPortableStoredPath(entry.DiscPath);
            pNorm.Value = NormalizeRomPath(entry.DiscPath);
            pLabel.Value = string.IsNullOrWhiteSpace(entry.Label) ? $"Disc {Math.Max(1, entry.DiscNumber)}" : entry.Label.Trim();
            pM3u.Value = ToPortableStoredPath(entry.M3uPath ?? "");
            await insert.ExecuteNonQueryAsync(ct);
        }
    }

    public async Task<IReadOnlyList<RomFolderExclusion>> GetRomFolderExclusionsAsync(long scanFolderId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, ScanFolderId, Pattern, IsRegex, IsEnabled
            FROM RomFolderExclusions
            WHERE ScanFolderId=$folder
            ORDER BY Pattern COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$folder", scanFolderId);
        var list = new List<RomFolderExclusion>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new RomFolderExclusion(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt64(4) != 0));
        }
        return list;
    }

    public async Task<RomFolderExclusion> SaveRomFolderExclusionAsync(RomFolderExclusion exclusion, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(exclusion.Pattern))
            throw new ArgumentException("El patrón de exclusión no puede estar vacío.", nameof(exclusion));
        var pattern = exclusion.Pattern.Trim();

        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO RomFolderExclusions (ScanFolderId, Pattern, IsRegex, IsEnabled)
            VALUES ($folder, $pattern, $regex, $enabled)
            ON CONFLICT(ScanFolderId, Pattern) DO UPDATE SET
                IsRegex=excluded.IsRegex,
                IsEnabled=excluded.IsEnabled;
            SELECT Id FROM RomFolderExclusions WHERE ScanFolderId=$folder AND Pattern=$pattern COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$folder", exclusion.ScanFolderId);
        command.Parameters.AddWithValue("$pattern", pattern);
        command.Parameters.AddWithValue("$regex", exclusion.IsRegex ? 1 : 0);
        command.Parameters.AddWithValue("$enabled", exclusion.IsEnabled ? 1 : 0);
        var id = Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return exclusion with { Id = id, Pattern = pattern };
    }

    public async Task DeleteRomFolderExclusionAsync(long exclusionId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM RomFolderExclusions WHERE Id=$id;";
        command.Parameters.AddWithValue("$id", exclusionId);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<(GameCopy Copy, EmulatorProfile? Profile, string? SystemKey)> ResolveEmulatedCopyAsync(
        GameCopy copy, CancellationToken ct = default)
    {
        if (copy.Store != "Emulador") return (copy, null, null);
        var extras = await GetRomGameExtrasAsync(copy.Id, ct);
        var discs = await GetRomDiscEntriesAsync(copy.Id, ct);
        var metadata = await GetRomCopyMetadataAsync(copy.Id, ct);
        var profileId = extras?.OverrideEmulatorProfileId ?? metadata?.EmulatorProfileId;
        var profile = profileId is null ? null : (await GetEmulatorProfilesAsync(ct)).FirstOrDefault(item => item.Id == profileId);
        if (extras?.OverrideEmulatorProfileId is not null && profile is not null)
            copy = copy with { LaunchTarget = profile.ExecutablePath, Arguments = profile.ArgumentsTemplate, WorkingDirectory = profile.WorkingDirectory };
        copy = copy with
        {
            Arguments = string.IsNullOrWhiteSpace(extras?.OverrideArguments) ? copy.Arguments : extras.OverrideArguments,
            ExternalId = RomMultiDiscService.ResolveDiscLaunchPath(copy.ExternalId, discs, extras?.PreferredDiscNumber)
        };
        return (copy, profile, metadata?.SystemKey ?? profile?.SystemKey);
    }

    public async Task<RomGameExtras?> GetRomGameExtrasAsync(long gameCopyId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GameCopyId, OverrideEmulatorProfileId, OverrideArguments, ManualPdfPath,
                   VideoSnapPath, BezelPath, ShaderPresetPath, PreferredDiscNumber, UpdatedAtUtc
            FROM RomGameExtras
            WHERE GameCopyId=$copy;
            """;
        command.Parameters.AddWithValue("$copy", gameCopyId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new RomGameExtras(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : reader.GetInt64(1),
            reader.GetString(2),
            ResolvePortableStoredPath(reader.GetString(3)),
            ResolvePortableStoredPath(reader.GetString(4)),
            ResolvePortableStoredPath(reader.GetString(5)),
            ResolvePortableStoredPath(reader.GetString(6)),
            reader.IsDBNull(7) ? null : reader.GetInt32(7),
            ParseDate(reader.GetString(8)) ?? DateTimeOffset.UtcNow);
    }

    public async Task<RomGameExtras> SaveRomGameExtrasAsync(RomGameExtras extras, CancellationToken ct = default)
    {
        var now = UtcNow();
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO RomGameExtras (
                GameCopyId, OverrideEmulatorProfileId, OverrideArguments, ManualPdfPath,
                VideoSnapPath, BezelPath, ShaderPresetPath, PreferredDiscNumber, UpdatedAtUtc)
            VALUES ($copy, $emu, $args, $manual, $video, $bezel, $shader, $disc, $now)
            ON CONFLICT(GameCopyId) DO UPDATE SET
                OverrideEmulatorProfileId=excluded.OverrideEmulatorProfileId,
                OverrideArguments=excluded.OverrideArguments,
                ManualPdfPath=excluded.ManualPdfPath,
                VideoSnapPath=excluded.VideoSnapPath,
                BezelPath=excluded.BezelPath,
                ShaderPresetPath=excluded.ShaderPresetPath,
                PreferredDiscNumber=excluded.PreferredDiscNumber,
                UpdatedAtUtc=excluded.UpdatedAtUtc;
            """;
        command.Parameters.AddWithValue("$copy", extras.GameCopyId);
        command.Parameters.AddWithValue("$emu", (object?)extras.OverrideEmulatorProfileId ?? DBNull.Value);
        command.Parameters.AddWithValue("$args", extras.OverrideArguments?.Trim() ?? "");
        command.Parameters.AddWithValue("$manual", ToPortableStoredPath(extras.ManualPdfPath));
        command.Parameters.AddWithValue("$video", ToPortableStoredPath(extras.VideoSnapPath));
        command.Parameters.AddWithValue("$bezel", ToPortableStoredPath(extras.BezelPath));
        command.Parameters.AddWithValue("$shader", ToPortableStoredPath(extras.ShaderPresetPath));
        command.Parameters.AddWithValue("$disc", (object?)extras.PreferredDiscNumber ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(ct);
        return extras with { UpdatedAtUtc = ParseDate(now) ?? DateTimeOffset.UtcNow };
    }

    public async Task SaveBiosVerificationResultsAsync(IReadOnlyList<BiosVerificationResult> results, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO BiosVerificationCache (SystemKey, FileName, ExpectedMd5, FoundPath, ActualMd5, Status, CheckedAtUtc)
            VALUES ($sys, $file, $expected, $found, $actual, $status, $checked)
            ON CONFLICT(SystemKey, FileName) DO UPDATE SET
                ExpectedMd5=excluded.ExpectedMd5,
                FoundPath=excluded.FoundPath,
                ActualMd5=excluded.ActualMd5,
                Status=excluded.Status,
                CheckedAtUtc=excluded.CheckedAtUtc;
            """;
        var pSys = command.Parameters.Add("$sys", SqliteType.Text);
        var pFile = command.Parameters.Add("$file", SqliteType.Text);
        var pExp = command.Parameters.Add("$expected", SqliteType.Text);
        var pFound = command.Parameters.Add("$found", SqliteType.Text);
        var pAct = command.Parameters.Add("$actual", SqliteType.Text);
        var pStatus = command.Parameters.Add("$status", SqliteType.Text);
        var pChecked = command.Parameters.Add("$checked", SqliteType.Text);

        foreach (var item in results)
        {
            pSys.Value = item.Requirement.SystemKey;
            pFile.Value = item.Requirement.FileName;
            pExp.Value = item.Requirement.ExpectedMd5;
            pFound.Value = item.FoundPath ?? "";
            pAct.Value = item.ActualMd5 ?? "";
            pStatus.Value = item.Status.ToString();
            pChecked.Value = Format(item.CheckedAtUtc) ?? UtcNow();
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public async Task<UserDatSource> SaveUserDatCatalogAsync(
        string systemKey,
        string filePath,
        string format,
        IReadOnlyList<UserDatEntry> entries,
        CancellationToken ct = default)
    {
        var now = UtcNow();
        var normalizedPath = Path.GetFullPath(filePath.Trim());
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        long sourceId;
        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO UserDatSources (SystemKey, FilePath, Format, EntryCount, ImportedAtUtc)
                VALUES ($sys, $path, $fmt, $count, $now)
                ON CONFLICT(FilePath) DO UPDATE SET
                    SystemKey=excluded.SystemKey,
                    Format=excluded.Format,
                    EntryCount=excluded.EntryCount,
                    ImportedAtUtc=excluded.ImportedAtUtc;
                SELECT Id FROM UserDatSources WHERE FilePath=$path COLLATE NOCASE;
                """;
            upsert.Parameters.AddWithValue("$sys", systemKey.Trim().ToLowerInvariant());
            upsert.Parameters.AddWithValue("$path", normalizedPath);
            upsert.Parameters.AddWithValue("$fmt", format);
            upsert.Parameters.AddWithValue("$count", entries.Count);
            upsert.Parameters.AddWithValue("$now", now);
            sourceId = Convert.ToInt64(await upsert.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        }

        await using (var clear = connection.CreateCommand())
        {
            clear.Transaction = transaction;
            clear.CommandText = "DELETE FROM UserDatEntries WHERE DatSourceId=$id;";
            clear.Parameters.AddWithValue("$id", sourceId);
            await clear.ExecuteNonQueryAsync(ct);
        }

        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO UserDatEntries (DatSourceId, SystemKey, RomName, Title, Crc32, Md5, Sha1, IsBios, IsClone, IsWorking, ParentName)
                VALUES ($src, $sys, $rom, $title, $crc, $md5, $sha1, $bios, $clone, $working, $parent);
                """;
            var pSrc = insert.Parameters.Add("$src", SqliteType.Integer);
            var pSys = insert.Parameters.Add("$sys", SqliteType.Text);
            var pRom = insert.Parameters.Add("$rom", SqliteType.Text);
            var pTitle = insert.Parameters.Add("$title", SqliteType.Text);
            var pCrc = insert.Parameters.Add("$crc", SqliteType.Text);
            var pMd5 = insert.Parameters.Add("$md5", SqliteType.Text);
            var pSha1 = insert.Parameters.Add("$sha1", SqliteType.Text);
            var pBios = insert.Parameters.Add("$bios", SqliteType.Integer);
            var pClone = insert.Parameters.Add("$clone", SqliteType.Integer);
            var pWorking = insert.Parameters.Add("$working", SqliteType.Integer);
            var pParent = insert.Parameters.Add("$parent", SqliteType.Text);

            foreach (var e in entries)
            {
                pSrc.Value = sourceId;
                pSys.Value = systemKey.Trim().ToLowerInvariant();
                pRom.Value = e.RomName;
                pTitle.Value = e.Title;
                pCrc.Value = e.Crc32.ToLowerInvariant();
                pMd5.Value = e.Md5.ToLowerInvariant();
                pSha1.Value = e.Sha1.ToLowerInvariant();
                pBios.Value = e.IsBios ? 1 : 0;
                pClone.Value = e.IsClone ? 1 : 0;
                pWorking.Value = e.IsWorking ? 1 : 0;
                pParent.Value = e.ParentName;
                await insert.ExecuteNonQueryAsync(ct);
            }
        }

        await transaction.CommitAsync(ct);
        return new UserDatSource(sourceId, systemKey.Trim().ToLowerInvariant(), normalizedPath, format, entries.Count, ParseDate(now) ?? DateTimeOffset.UtcNow);
    }

    public async Task<bool> HasUserDatSourcesForSystemAsync(string systemKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(systemKey)) return false;
        await using var connection = await OpenAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM UserDatSources WHERE SystemKey=$sys AND EntryCount > 0);";
        cmd.Parameters.AddWithValue("$sys", systemKey.Trim().ToLowerInvariant());
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    public async Task<UserDatEntry?> FindUserDatMatchAsync(string systemKey, string? romFileName, string? crc32 = null, string? md5 = null, string? sha1 = null, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        var sys = systemKey.Trim().ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(sha1))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT DatSourceId, SystemKey, RomName, Title, Crc32, Md5, Sha1, IsBios, IsClone, IsWorking, ParentName
                FROM UserDatEntries WHERE SystemKey=$sys AND Sha1=$sha1;
                """;
            cmd.Parameters.AddWithValue("$sys", sys);
            cmd.Parameters.AddWithValue("$sha1", sha1.Trim().ToLowerInvariant());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) return await ReadUniqueDatIdentityAsync(r, ct);
        }

        if (!string.IsNullOrWhiteSpace(md5))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT DatSourceId, SystemKey, RomName, Title, Crc32, Md5, Sha1, IsBios, IsClone, IsWorking, ParentName
                FROM UserDatEntries WHERE SystemKey=$sys AND Md5=$md5;
                """;
            cmd.Parameters.AddWithValue("$sys", sys);
            cmd.Parameters.AddWithValue("$md5", md5.Trim().ToLowerInvariant());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) return await ReadUniqueDatIdentityAsync(r, ct);
        }

        if (!string.IsNullOrWhiteSpace(crc32))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT DatSourceId, SystemKey, RomName, Title, Crc32, Md5, Sha1, IsBios, IsClone, IsWorking, ParentName
                FROM UserDatEntries WHERE SystemKey=$sys AND Crc32=$crc;
                """;
            cmd.Parameters.AddWithValue("$sys", sys);
            cmd.Parameters.AddWithValue("$crc", crc32.Trim().ToLowerInvariant());
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) return await ReadUniqueDatIdentityAsync(r, ct);
        }

        if (!string.IsNullOrWhiteSpace(romFileName))
        {
            var stem = Path.GetFileNameWithoutExtension(romFileName.Trim());
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT DatSourceId, SystemKey, RomName, Title, Crc32, Md5, Sha1, IsBios, IsClone, IsWorking, ParentName
                FROM UserDatEntries WHERE SystemKey=$sys AND (RomName=$full COLLATE NOCASE OR RomName=$stem COLLATE NOCASE);
                """;
            cmd.Parameters.AddWithValue("$sys", sys);
            cmd.Parameters.AddWithValue("$full", romFileName.Trim());
            cmd.Parameters.AddWithValue("$stem", stem);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct)) return await ReadUniqueDatIdentityAsync(r, ct);
        }

        return null;
    }

    private static async Task<UserDatEntry?> ReadUniqueDatIdentityAsync(SqliteDataReader reader, CancellationToken ct)
    {
        var first = ReadDatEntry(reader);
        while (await reader.ReadAsync(ct))
        {
            var item = ReadDatEntry(reader);
            if (first.Title != item.Title || first.RomName != item.RomName || first.IsBios != item.IsBios
                || first.IsClone != item.IsClone || first.ParentName != item.ParentName)
                return null;
        }
        return first;
    }

    public async Task<IReadOnlyList<UserDatSource>> GetUserDatSourcesAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, SystemKey, FilePath, Format, EntryCount, ImportedAtUtc FROM UserDatSources ORDER BY SystemKey, FilePath;";
        var list = new List<UserDatSource>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new UserDatSource(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt32(4),
                ParseDate(reader.GetString(5)) ?? DateTimeOffset.UtcNow));
        }
        return list;
    }

    public async Task UpdateGameCompletionStatusAsync(long gameId, string completionStatus, CancellationToken ct = default)
    {
        var normalized = LaunchLess.Desktop.Models.GameCompletionStatus.Normalize(completionStatus);
        await using var connection = await OpenAsync(ct);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        var profileId = await GetActiveLocalProfileIdAsync(connection, transaction, ct);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO ProfileGameState(ProfileId, GameId, Tags, IsFavorite, IsHidden, CompletionStatus)
            VALUES ($profile, $game, '', 0, 0, $status)
            ON CONFLICT(ProfileId, GameId) DO UPDATE SET CompletionStatus=excluded.CompletionStatus;
            """;
        cmd.Parameters.AddWithValue("$profile", profileId);
        cmd.Parameters.AddWithValue("$game", gameId);
        cmd.Parameters.AddWithValue("$status", normalized);
        await cmd.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        MarkLibraryChanged();
    }

    private static UserDatEntry ReadDatEntry(SqliteDataReader r) => new(
        r.GetInt64(0),
        r.GetString(1),
        r.GetString(2),
        r.GetString(3),
        r.GetString(4),
        r.GetString(5),
        r.GetString(6),
        r.GetInt64(7) != 0,
        r.GetInt64(8) != 0,
        r.GetInt64(9) != 0,
        r.GetString(10));
}
