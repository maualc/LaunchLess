using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Globalization;
using LaunchLess.Core.Platform;

namespace LaunchLess.Desktop.Infrastructure;

public static class DatabaseMigrations
{
    public const int CurrentVersion = 51;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(FileSystemPaths.Comparer);
    public static async Task ApplyAsync(string path, string connectionString, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(path);
        var gate = Locks.GetOrAdd(fullPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var versionCommand = connection.CreateCommand();
            versionCommand.CommandText = "PRAGMA user_version;";
            var version = Convert.ToInt32(await versionCommand.ExecuteScalarAsync(ct));
            if (version > CurrentVersion) throw new InvalidOperationException("Esta biblioteca requiere una versión más reciente de LaunchLess.");
            if (version == CurrentVersion) return;
            await using var tables = connection.CreateCommand();
            tables.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%';";
            if (Convert.ToInt32(await tables.ExecuteScalarAsync(ct)) > 0)
            {
                var backups = Path.Combine(Path.GetDirectoryName(fullPath)!, "Backups");
                Directory.CreateDirectory(backups);
                var backupPath = Path.Combine(backups, $"library-v{version}-before-v{CurrentVersion}-{DateTime.UtcNow:yyyyMMddHHmmssfffffff}.db");
                await using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString());
                await backup.OpenAsync(ct);
                connection.BackupDatabase(backup);
            }
            using var transaction = connection.BeginTransaction();
            await using(var current=Command(connection,transaction))
            {
                current.CommandText="PRAGMA user_version;";
                version=Convert.ToInt32(await current.ExecuteScalarAsync(ct));
                if(version==CurrentVersion) { transaction.Rollback(); return; }
                if(version>CurrentVersion) throw new InvalidOperationException("Esta biblioteca requiere una versión más reciente de LaunchLess.");
            }
            if (version < 2)
            {
                await using (var command = Command(connection, transaction))
                {
                    command.CommandText = """
                CREATE TABLE IF NOT EXISTS Games (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Title TEXT NOT NULL COLLATE NOCASE,
                    Platform TEXT NOT NULL DEFAULT 'Windows',
                    ExecutablePath TEXT NOT NULL,
                    Arguments TEXT NOT NULL DEFAULT '',
                    WorkingDirectory TEXT NOT NULL DEFAULT '',
                    CoverPath TEXT,
                    Tags TEXT NOT NULL DEFAULT '',
                    IsFavorite INTEGER NOT NULL DEFAULT 0,
                    IsHidden INTEGER NOT NULL DEFAULT 0,
                    AddedAtUtc TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Collections (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Name TEXT NOT NULL UNIQUE COLLATE NOCASE
                );

                CREATE TABLE IF NOT EXISTS GameCopies (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    Store TEXT NOT NULL,
                    ExternalId TEXT NOT NULL,
                    LaunchTarget TEXT NOT NULL,
                    Arguments TEXT NOT NULL DEFAULT '',
                    WorkingDirectory TEXT NOT NULL DEFAULT '',
                    PlaytimeSeconds INTEGER NOT NULL DEFAULT 0,
                    LastPlayedAtUtc TEXT,
                    LastSyncedAtUtc TEXT,
                    IconUrl TEXT
                );

                CREATE TABLE IF NOT EXISTS GameAchievements (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                    ExternalId TEXT NOT NULL,
                    Name TEXT NOT NULL,
                    Description TEXT NOT NULL DEFAULT '',
                    IconUrl TEXT,
                    IsUnlocked INTEGER NOT NULL DEFAULT 0,
                    UnlockedAtUtc TEXT,
                    IsSecret INTEGER NOT NULL DEFAULT 0,
                    UNIQUE (GameCopyId, ExternalId)
                );

                CREATE TABLE IF NOT EXISTS GameCollections (
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    CollectionId INTEGER NOT NULL REFERENCES Collections(Id) ON DELETE CASCADE,
                    PRIMARY KEY (GameId, CollectionId)
                );

                CREATE TABLE IF NOT EXISTS PlaySessions (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                    StartedAtUtc TEXT NOT NULL,
                    EndedAtUtc TEXT,
                    DurationSeconds INTEGER NOT NULL DEFAULT 0,
                    State TEXT NOT NULL DEFAULT 'Running'
                );

                CREATE TABLE IF NOT EXISTS Preferences (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_Games_Title ON Games(Title COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Game_Started ON PlaySessions(GameId, StartedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_PlaySessions_Started ON PlaySessions(StartedAtUtc DESC);
                CREATE INDEX IF NOT EXISTS IX_GameCopies_Game ON GameCopies(GameId, Store);
                CREATE INDEX IF NOT EXISTS IX_GameCopies_Store_External ON GameCopies(Store, ExternalId);
                """;
                    await command.ExecuteNonQueryAsync(ct);
                }
        var hasGameCopyColumn = false;
        await using (var columns = Command(connection, transaction))
        {
            columns.CommandText = "PRAGMA table_info(PlaySessions);";
            await using var reader = await columns.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (string.Equals(reader.GetString(1), "GameCopyId", StringComparison.OrdinalIgnoreCase))
                {
                    hasGameCopyColumn = true;
                    break;
                }
            }
        }

        if (!hasGameCopyColumn)
        {
            await using var migrate = Command(connection, transaction);
            migrate.CommandText = "ALTER TABLE PlaySessions ADD COLUMN GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL;";
            await migrate.ExecuteNonQueryAsync(ct);
        }

        var hasIconColumn = false;
        await using (var columns = Command(connection, transaction))
        {
            columns.CommandText = "PRAGMA table_info(GameCopies);";
            await using var reader = await columns.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (string.Equals(reader.GetString(1), "IconUrl", StringComparison.OrdinalIgnoreCase))
                {
                    hasIconColumn = true;
                    break;
                }
            }
        }

        if (!hasIconColumn)
        {
            await using var migrate = Command(connection, transaction);
            migrate.CommandText = "ALTER TABLE GameCopies ADD COLUMN IconUrl TEXT;";
            await migrate.ExecuteNonQueryAsync(ct);
        }

        await using (var seedCopies = Command(connection, transaction))
        {
            seedCopies.CommandText = """
                INSERT INTO GameCopies (GameId, Store, ExternalId, LaunchTarget, Arguments, WorkingDirectory)
                SELECT g.Id, 'Equipo', g.ExecutablePath, g.ExecutablePath, g.Arguments, g.WorkingDirectory
                FROM Games g
                WHERE INSTR(g.ExecutablePath, '://') = 0
                  AND NOT EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId = g.Id AND c.Store = 'Equipo')
                  AND NOT EXISTS (SELECT 1 FROM GameCopies c WHERE c.GameId = g.Id AND c.Store <> 'Equipo');

                UPDATE PlaySessions
                SET GameCopyId = (
                    SELECT c.Id FROM GameCopies c
                    WHERE c.GameId = PlaySessions.GameId AND c.Store = 'Equipo'
                    ORDER BY c.Id LIMIT 1)
                WHERE GameCopyId IS NULL;

                PRAGMA user_version = 2;
                """;
            await seedCopies.ExecuteNonQueryAsync(ct);
        }


            }
            if (version < 3)
            {
                foreach (var column in new[] {
                    ("ProviderNamespace", "TEXT"), ("CatalogItemId", "TEXT"), ("ArtifactId", "TEXT"), ("ProviderTitle", "TEXT"), ("ManagedBy", "TEXT"),
                    ("InstallState", "TEXT NOT NULL DEFAULT 'Unknown'"), ("InstallationObservedAtUtc", "TEXT"),
                    ("PlaytimeState", "TEXT NOT NULL DEFAULT 'Unknown'"), ("PlaytimeObservedAtUtc", "TEXT"),
                    ("CoverUrl", "TEXT"), ("BackgroundUrl", "TEXT"), ("CoverCachePath", "TEXT"), ("BackgroundCachePath", "TEXT") })
                {
                    await using var command = Command(connection, transaction);
                    command.CommandText = $"ALTER TABLE GameCopies ADD COLUMN {column.Item1} {column.Item2};";
                    await command.ExecuteNonQueryAsync(ct);
                }
                await using var schema = Command(connection, transaction);
                schema.CommandText = """
                    CREATE TABLE ProviderAccounts (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT, Provider TEXT NOT NULL, ExternalAccountId TEXT NOT NULL,
                        DisplayName TEXT NOT NULL, IsActive INTEGER NOT NULL DEFAULT 0, LastSuccessfulSyncUtc TEXT,
                        UNIQUE(Provider, ExternalAccountId));
                    CREATE UNIQUE INDEX IX_ProviderAccounts_Active ON ProviderAccounts(Provider) WHERE IsActive=1;
                    CREATE TABLE ProviderSessions (
                        AccountId INTEGER PRIMARY KEY REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        ProtectedSession BLOB NOT NULL, UpdatedAtUtc TEXT NOT NULL);
                    CREATE TABLE GameCopyOwnership (
                        AccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        IsPresent INTEGER NOT NULL, LastSeenAtUtc TEXT NOT NULL, LastCompleteSyncId TEXT NOT NULL,
                        PlaytimeSeconds INTEGER, PlaytimeObservedAtUtc TEXT,
                        PRIMARY KEY(AccountId, GameCopyId));
                    CREATE TABLE ProviderSyncRuns (
                        Id TEXT PRIMARY KEY, AccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id),
                        CompletedAtUtc TEXT NOT NULL, ItemsCount INTEGER NOT NULL);
                    CREATE INDEX IX_GameCopyOwnership_Copy ON GameCopyOwnership(GameCopyId, AccountId);
                    CREATE UNIQUE INDEX IX_Epic_Identity ON GameCopies(ProviderNamespace, CatalogItemId, ArtifactId)
                        WHERE Store='Epic' AND ProviderNamespace IS NOT NULL AND CatalogItemId IS NOT NULL AND ArtifactId IS NOT NULL;
                    PRAGMA user_version=3;
                    """;
                await schema.ExecuteNonQueryAsync(ct);
            }
            if (version < 4)
            {
                await using var achievements = Command(connection, transaction);
                achievements.CommandText = """
                    CREATE TABLE AchievementCatalogs (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Provider TEXT NOT NULL,
                        ScopeId TEXT NOT NULL,
                        Locale TEXT NOT NULL DEFAULT '',
                        CatalogState TEXT NOT NULL DEFAULT 'NeverSynced',
                        CatalogObservedAtUtc TEXT,
                        UniqueDefinitionCount INTEGER NOT NULL DEFAULT 0,
                        UNIQUE(Provider, ScopeId));
                    CREATE TABLE AchievementCatalogCopies (
                        GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        PRIMARY KEY(GameCopyId, CatalogId));
                    CREATE TABLE AchievementDefinitions (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        ExternalId TEXT NOT NULL,
                        SetId TEXT NOT NULL DEFAULT '',
                        LockedName TEXT NOT NULL,
                        UnlockedName TEXT NOT NULL,
                        LockedDescription TEXT NOT NULL DEFAULT '',
                        UnlockedDescription TEXT NOT NULL DEFAULT '',
                        LockedIconUrl TEXT,
                        UnlockedIconUrl TEXT,
                        IsSecret INTEGER NOT NULL DEFAULT 0,
                        IsBase INTEGER NOT NULL DEFAULT 1,
                        ExperiencePoints INTEGER,
                        Tier TEXT,
                        RarityPercent REAL,
                        IsActive INTEGER NOT NULL DEFAULT 1,
                        UNIQUE(CatalogId, SetId, ExternalId));
                    CREATE TABLE AchievementPlayerStates (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        DefinitionId INTEGER NOT NULL REFERENCES AchievementDefinitions(Id) ON DELETE CASCADE,
                        State TEXT NOT NULL DEFAULT 'Unknown' CHECK(State IN ('Unknown','Locked','Unlocked')),
                        Progress INTEGER,
                        ProgressTarget INTEGER,
                        UnlockedAtUtc TEXT,
                        ObservedAtUtc TEXT NOT NULL,
                        UNIQUE(ProviderAccountId, DefinitionId));
                    CREATE TABLE AchievementPlayerAwards (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        SetId TEXT NOT NULL DEFAULT '',
                        AwardType TEXT NOT NULL,
                        UnlockedAtUtc TEXT,
                        ObservedAtUtc TEXT NOT NULL,
                        UNIQUE(ProviderAccountId, CatalogId, SetId, AwardType));
                    CREATE TABLE AchievementSyncStates (
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        CatalogReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                        ProgressReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                        LastCatalogSuccessUtc TEXT,
                        LastProgressSuccessUtc TEXT,
                        LastAttemptUtc TEXT,
                        LastErrorCategory TEXT,
                        PRIMARY KEY(ProviderAccountId, CatalogId));
                    CREATE TABLE AchievementSyncRuns (
                        Id TEXT PRIMARY KEY,
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id),
                        StartedAtUtc TEXT NOT NULL,
                        EndedAtUtc TEXT,
                        Status TEXT NOT NULL,
                        CompletedCount INTEGER NOT NULL DEFAULT 0,
                        FailedCount INTEGER NOT NULL DEFAULT 0,
                        UnsupportedCount INTEGER NOT NULL DEFAULT 0);
                    CREATE TABLE AchievementSyncRunItems (
                        RunId TEXT NOT NULL REFERENCES AchievementSyncRuns(Id) ON DELETE CASCADE,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id),
                        Status TEXT NOT NULL,
                        ErrorCategory TEXT,
                        PRIMARY KEY(RunId, CatalogId));
                    CREATE INDEX IX_AchievementCatalogCopies_Catalog ON AchievementCatalogCopies(CatalogId, GameCopyId);
                    CREATE INDEX IX_AchievementPlayerStates_Account ON AchievementPlayerStates(ProviderAccountId, State, UnlockedAtUtc);
                    CREATE INDEX IX_AchievementDefinitions_Active ON AchievementDefinitions(CatalogId, IsActive, LockedName);
                    CREATE INDEX IX_AchievementAwards_Account ON AchievementPlayerAwards(ProviderAccountId, CatalogId);
                    CREATE INDEX IX_AchievementRuns_Status ON AchievementSyncRuns(Status, StartedAtUtc);
                    PRAGMA user_version=4;
                    """;
                // Preserve the original GameAchievements rows as legacy data. They have no
                // proven account identity and are read only with an explicit legacy label.
                await achievements.ExecuteNonQueryAsync(ct);
            }
            if (version < 5)
            {
                await using var identity = Command(connection, transaction);
                identity.CommandText = """
                    ALTER TABLE Games ADD COLUMN StableId TEXT;
                    ALTER TABLE GameCopies ADD COLUMN StableId TEXT;
                    ALTER TABLE GameCopies ADD COLUMN SourceTitle TEXT NOT NULL DEFAULT '';
                    ALTER TABLE PlaySessions ADD COLUMN StableId TEXT;
                    ALTER TABLE Collections ADD COLUMN StableId TEXT;
                    UPDATE Games SET StableId=lower(hex(randomblob(16))) WHERE COALESCE(StableId,'')='';
                    UPDATE GameCopies SET StableId=lower(hex(randomblob(16))),
                        SourceTitle=COALESCE((SELECT Title FROM Games WHERE Id=GameCopies.GameId),'') WHERE COALESCE(StableId,'')='';
                    UPDATE PlaySessions SET StableId=lower(hex(randomblob(16))) WHERE COALESCE(StableId,'')='';
                    UPDATE Collections SET StableId=lower(hex(randomblob(16))) WHERE COALESCE(StableId,'')='';
                    CREATE UNIQUE INDEX IX_Games_StableId ON Games(StableId);
                    CREATE UNIQUE INDEX IX_GameCopies_StableId ON GameCopies(StableId);
                    CREATE UNIQUE INDEX IX_PlaySessions_StableId ON PlaySessions(StableId);
                    CREATE UNIQUE INDEX IX_Collections_StableId ON Collections(StableId);
                    CREATE TRIGGER TR_Games_StableId AFTER INSERT ON Games WHEN NEW.StableId IS NULL OR NEW.StableId='' BEGIN UPDATE Games SET StableId=lower(hex(randomblob(16))) WHERE Id=NEW.Id; END;
                    CREATE TRIGGER TR_GameCopies_StableId AFTER INSERT ON GameCopies WHEN NEW.StableId IS NULL OR NEW.StableId='' BEGIN UPDATE GameCopies SET StableId=lower(hex(randomblob(16))) WHERE Id=NEW.Id; END;
                    CREATE TRIGGER TR_PlaySessions_StableId AFTER INSERT ON PlaySessions WHEN NEW.StableId IS NULL OR NEW.StableId='' BEGIN UPDATE PlaySessions SET StableId=lower(hex(randomblob(16))) WHERE Id=NEW.Id; END;
                    CREATE TRIGGER TR_Collections_StableId AFTER INSERT ON Collections WHEN NEW.StableId IS NULL OR NEW.StableId='' BEGIN UPDATE Collections SET StableId=lower(hex(randomblob(16))) WHERE Id=NEW.Id; END;
                    PRAGMA user_version=5;
                    """;
                await identity.ExecuteNonQueryAsync(ct);
            }
            if (version < 6)
            {
                await using var scheduler = Command(connection, transaction);
                scheduler.CommandText = """
                    CREATE TABLE SyncJobs (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Kind TEXT NOT NULL,
                        Provider TEXT NOT NULL,
                        ScopeId TEXT NOT NULL DEFAULT '',
                        DueAtUtc TEXT,
                        LastRunAtUtc TEXT,
                        State TEXT NOT NULL DEFAULT 'Pending' CHECK(State IN ('Pending','Running','Succeeded','NeedsReconnect','Deferred','Failed')),
                        Attempts INTEGER NOT NULL DEFAULT 0,
                        LastErrorCategory TEXT,
                        UpdatedAtUtc TEXT NOT NULL,
                        UNIQUE(Kind,Provider,ScopeId));
                    CREATE INDEX IX_SyncJobs_Due ON SyncJobs(State,DueAtUtc);
                    CREATE TABLE SyncRunHistory (
                        Id TEXT PRIMARY KEY,
                        Kind TEXT NOT NULL,
                        Provider TEXT NOT NULL,
                        StartedAtUtc TEXT NOT NULL,
                        EndedAtUtc TEXT,
                        State TEXT NOT NULL,
                        ItemsProcessed INTEGER NOT NULL DEFAULT 0,
                        ErrorCategory TEXT);
                    CREATE INDEX IX_SyncRunHistory_Recent ON SyncRunHistory(StartedAtUtc DESC);
                    PRAGMA user_version=6;
                    """;
                await scheduler.ExecuteNonQueryAsync(ct);
            }
            if (version < 7)
            {
                await using var metadata = Command(connection, transaction);
                metadata.CommandText = """
                    CREATE TABLE GameMetadata (
                        GameId INTEGER PRIMARY KEY REFERENCES Games(Id) ON DELETE CASCADE,
                        Revision INTEGER NOT NULL DEFAULT 0 CHECK(Revision >= 0),
                        AssociatedProvider TEXT,
                        AssociatedExternalId TEXT,
                        AssociationApprovedAtUtc TEXT,
                        UpdatedAtUtc TEXT NOT NULL);
                    CREATE TABLE GameMetadataFields (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Field TEXT NOT NULL CHECK(Field IN ('Description','ReleaseDate','Genres','Developers','Publishers','UserRating','ProviderRating')),
                        Value TEXT,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb')),
                        ProviderId TEXT,
                        ObservedAtUtc TEXT,
                        IsManualOverride INTEGER NOT NULL DEFAULT 0 CHECK(IsManualOverride IN (0,1)),
                        PRIMARY KEY(GameId,Field));
                    CREATE TABLE GameMetadataMedia (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Role TEXT NOT NULL CHECK(Role IN ('Cover','Background','Icon')),
                        LocalPath TEXT NOT NULL,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb')),
                        ProviderUrl TEXT,
                        IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN (0,1)),
                        UpdatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Role));
                    CREATE INDEX IX_GameMetadataFields_Source ON GameMetadataFields(Source,ProviderId);
                    CREATE INDEX IX_GameMetadataMedia_Source ON GameMetadataMedia(Source,Role);
                    PRAGMA user_version=7;
                    """;
                await metadata.ExecuteNonQueryAsync(ct);
            }
            if (version < 8)
            {
                await using var storeMetadata = Command(connection, transaction);
                storeMetadata.CommandText = """
                    DROP INDEX IF EXISTS IX_GameMetadataFields_Source;
                    ALTER TABLE GameMetadataFields RENAME TO GameMetadataFields_v7;
                    CREATE TABLE GameMetadataFields (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Field TEXT NOT NULL CHECK(Field IN ('Description','ReleaseDate','Genres','Developers','Publishers','UserRating','ProviderRating')),
                        Value TEXT,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb','Steam')),
                        ProviderId TEXT,
                        ObservedAtUtc TEXT,
                        IsManualOverride INTEGER NOT NULL DEFAULT 0 CHECK(IsManualOverride IN (0,1)),
                        PRIMARY KEY(GameId,Field));
                    INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                        SELECT GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride FROM GameMetadataFields_v7;
                    DROP TABLE GameMetadataFields_v7;
                    CREATE INDEX IX_GameMetadataFields_Source ON GameMetadataFields(Source,ProviderId);

                    DROP INDEX IF EXISTS IX_GameMetadataMedia_Source;
                    ALTER TABLE GameMetadataMedia RENAME TO GameMetadataMedia_v7;
                    CREATE TABLE GameMetadataMedia (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Role TEXT NOT NULL CHECK(Role IN ('Cover','Background','Icon')),
                        LocalPath TEXT NOT NULL,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb','Steam')),
                        ProviderUrl TEXT,
                        IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN (0,1)),
                        UpdatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Role));
                    INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc)
                        SELECT GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc FROM GameMetadataMedia_v7;
                    DROP TABLE GameMetadataMedia_v7;
                    CREATE INDEX IX_GameMetadataMedia_Source ON GameMetadataMedia(Source,Role);

                    CREATE TABLE GameStoreMetadataSync (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Store TEXT NOT NULL,
                        ExternalId TEXT NOT NULL,
                        LastAttemptAtUtc TEXT NOT NULL,
                        NextAttemptAtUtc TEXT NOT NULL,
                        LastSuccessAtUtc TEXT,
                        LastErrorCategory TEXT,
                        PRIMARY KEY(GameId,Store,ExternalId));
                    CREATE INDEX IX_GameStoreMetadataSync_NextAttempt ON GameStoreMetadataSync(Store,NextAttemptAtUtc);
                    PRAGMA user_version=8;
                    """;
                await storeMetadata.ExecuteNonQueryAsync(ct);
            }
            if (version < 9)
            {
                await using var epicMetadata = Command(connection, transaction);
                epicMetadata.CommandText = """
                    DROP INDEX IF EXISTS IX_GameMetadataFields_Source;
                    ALTER TABLE GameMetadataFields RENAME TO GameMetadataFields_v8;
                    CREATE TABLE GameMetadataFields (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Field TEXT NOT NULL CHECK(Field IN ('Description','ReleaseDate','Genres','Developers','Publishers','UserRating','ProviderRating')),
                        Value TEXT,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb','Steam','Epic')),
                        ProviderId TEXT,
                        ObservedAtUtc TEXT,
                        IsManualOverride INTEGER NOT NULL DEFAULT 0 CHECK(IsManualOverride IN (0,1)),
                        PRIMARY KEY(GameId,Field));
                    INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                        SELECT GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride FROM GameMetadataFields_v8;
                    DROP TABLE GameMetadataFields_v8;
                    CREATE INDEX IX_GameMetadataFields_Source ON GameMetadataFields(Source,ProviderId);

                    DROP INDEX IF EXISTS IX_GameMetadataMedia_Source;
                    ALTER TABLE GameMetadataMedia RENAME TO GameMetadataMedia_v8;
                    CREATE TABLE GameMetadataMedia (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Role TEXT NOT NULL CHECK(Role IN ('Cover','Background','Icon')),
                        LocalPath TEXT NOT NULL,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb','Steam','Epic')),
                        ProviderUrl TEXT,
                        IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN (0,1)),
                        UpdatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Role));
                    INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc)
                        SELECT GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc FROM GameMetadataMedia_v8;
                    DROP TABLE GameMetadataMedia_v8;
                    CREATE INDEX IX_GameMetadataMedia_Source ON GameMetadataMedia(Source,Role);
                    PRAGMA user_version=9;
                    """;
                await epicMetadata.ExecuteNonQueryAsync(ct);
            }
            if (version < 10)
            {
                await using var offers = Command(connection, transaction);
                offers.CommandText = """
                    CREATE TABLE OfferTrackedProducts (
                        Provider TEXT NOT NULL,
                        ProductId TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        Store TEXT NOT NULL DEFAULT '',
                        CountryCode TEXT NOT NULL CHECK(length(CountryCode)=2),
                        CanonicalGameId TEXT,
                        AddedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(Provider,ProductId,CountryCode));
                    CREATE TABLE OfferWatchRules (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Provider TEXT NOT NULL,
                        ProductId TEXT NOT NULL,
                        CountryCode TEXT NOT NULL CHECK(length(CountryCode)=2),
                        TargetAmountMinor INTEGER,
                        Currency TEXT,
                        FractionDigits INTEGER,
                        NotificationsEnabled INTEGER NOT NULL DEFAULT 0 CHECK(NotificationsEnabled IN (0,1)),
                        IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK(IsEnabled IN (0,1)),
                        CreatedAtUtc TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL,
                        UNIQUE(Provider,ProductId,CountryCode),
                        FOREIGN KEY(Provider,ProductId,CountryCode)
                            REFERENCES OfferTrackedProducts(Provider,ProductId,CountryCode) ON DELETE CASCADE,
                        CHECK((TargetAmountMinor IS NULL AND Currency IS NULL AND FractionDigits IS NULL)
                           OR (TargetAmountMinor IS NOT NULL AND Currency IS NOT NULL AND FractionDigits IS NOT NULL AND FractionDigits BETWEEN 0 AND 3)));
                    CREATE TABLE OfferProductLinks (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Provider TEXT NOT NULL,
                        ProductId TEXT NOT NULL,
                        MatchMethod TEXT NOT NULL CHECK(MatchMethod IN ('UserApproved','ExactStoreId')),
                        ApprovedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Provider,ProductId));
                    CREATE INDEX IX_OfferWatchRules_Enabled ON OfferWatchRules(IsEnabled,CountryCode);
                    CREATE INDEX IX_OfferProductLinks_Product ON OfferProductLinks(Provider,ProductId);
                    PRAGMA user_version=10;
                    """;
                await offers.ExecuteNonQueryAsync(ct);
            }
            if (version < 11)
            {
                await using var performance = Command(connection, transaction);
                performance.CommandText = """
                    CREATE INDEX IF NOT EXISTS IX_PlaySessions_Copy_State_Duration
                        ON PlaySessions(GameCopyId, State, DurationSeconds);
                    PRAGMA user_version=11;
                    """;
                await performance.ExecuteNonQueryAsync(ct);
            }
            if (version < 12)
            {
                await using var downloads = Command(connection, transaction);
                downloads.CommandText = """
                    ALTER TABLE GameCopies ADD COLUMN InstallBackend TEXT;
                    CREATE TABLE DownloadJobs (
                        Id TEXT PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        Store TEXT NOT NULL CHECK(Store IN ('Epic','GOG')),
                        ExternalId TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        InstallRoot TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        Language TEXT NOT NULL DEFAULT 'en-US',
                        Operation TEXT NOT NULL DEFAULT 'Install' CHECK(Operation IN ('Install','Update','Repair')),
                        State TEXT NOT NULL CHECK(State IN ('Queued','Downloading','Paused','SetupPending','Completed','Failed','Canceled')),
                        ProgressPercent REAL NOT NULL DEFAULT 0,
                        BytesDownloaded INTEGER NOT NULL DEFAULT 0,
                        TotalBytes INTEGER NOT NULL DEFAULT 0,
                        SpeedBytesPerSecond INTEGER NOT NULL DEFAULT 0,
                        ErrorMessage TEXT,
                        CreatedAtUtc TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL);
                    CREATE INDEX IX_DownloadJobs_Queue ON DownloadJobs(State,CreatedAtUtc);
                    CREATE TABLE DownloadEngineProfiles (
                        Engine TEXT PRIMARY KEY CHECK(Engine IN ('Legendary','Gogdl')),
                        ProtectedPayload BLOB NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL);
                    PRAGMA user_version=12;
                    """;
                await downloads.ExecuteNonQueryAsync(ct);
            }
            if (version < 13)
            {
                await using var accountObservations = Command(connection, transaction);
                accountObservations.CommandText = "ALTER TABLE GameCopyOwnership ADD COLUMN LastPlayedAtUtc TEXT; PRAGMA user_version=13;";
                await accountObservations.ExecuteNonQueryAsync(ct);
            }
            if (version < 14)
            {
                await using var downloadIdentity = Command(connection, transaction);
                downloadIdentity.CommandText = """
                    ALTER TABLE PlaySessions ADD COLUMN ProviderAccountExternalId TEXT;
                    ALTER TABLE PlaySessions ADD COLUMN Provider TEXT;
                    ALTER TABLE PlaySessions ADD COLUMN LibraryIdentity TEXT;
                    ALTER TABLE DownloadJobs RENAME TO DownloadJobs_legacy;
                    CREATE TABLE DownloadJobs (
                        Id TEXT PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        Store TEXT NOT NULL CHECK(Store IN ('Epic','GOG')),
                        ExternalId TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        InstallRoot TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        Language TEXT NOT NULL DEFAULT 'en-US',
                        Operation TEXT NOT NULL DEFAULT 'Install' CHECK(Operation IN ('Install','Update','Repair')),
                        State TEXT NOT NULL CHECK(State IN ('Queued','Downloading','Paused','SetupPending','Completed','Failed','Canceled','NeedsAccount','NeedsReview')),
                        ProgressPercent REAL NOT NULL DEFAULT 0,
                        BytesDownloaded INTEGER NOT NULL DEFAULT 0,
                        TotalBytes INTEGER NOT NULL DEFAULT 0,
                        SpeedBytesPerSecond INTEGER NOT NULL DEFAULT 0,
                        ErrorMessage TEXT,
                        CreatedAtUtc TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL,
                        AccountExternalId TEXT,
                        CopyStableId TEXT,
                        LibraryIdentity TEXT,
                        ProviderNamespace TEXT,
                        CatalogItemId TEXT,
                        ArtifactId TEXT);
                    INSERT INTO DownloadJobs(Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,State,
                        ProgressPercent,BytesDownloaded,TotalBytes,SpeedBytesPerSecond,ErrorMessage,CreatedAtUtc,UpdatedAtUtc)
                    SELECT Id,GameId,GameCopyId,Store,ExternalId,Title,InstallRoot,InstallPath,Language,Operation,
                        CASE WHEN State='Completed' THEN 'Completed' ELSE 'NeedsReview' END,
                        ProgressPercent,BytesDownloaded,TotalBytes,0,
                        CASE WHEN State='Completed' THEN ErrorMessage ELSE 'Review this legacy job before starting it again.' END,
                        CreatedAtUtc,UpdatedAtUtc FROM DownloadJobs_legacy;
                    DROP TABLE DownloadJobs_legacy;
                    CREATE INDEX IX_DownloadJobs_Queue ON DownloadJobs(State,CreatedAtUtc);
                    CREATE TABLE ManagedInstallReceipts (
                        CopyStableId TEXT PRIMARY KEY,
                        ReceiptId TEXT NOT NULL UNIQUE,
                        Store TEXT NOT NULL CHECK(Store IN ('Epic','GOG')),
                        ExternalId TEXT NOT NULL,
                        ProviderNamespace TEXT,
                        CatalogItemId TEXT,
                        ArtifactId TEXT,
                        Backend TEXT NOT NULL CHECK(Backend IN ('Legendary','Gogdl')),
                        AccountExternalId TEXT NOT NULL,
                        LibraryIdentity TEXT NOT NULL,
                        InstallRoot TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        EvidenceVersion INTEGER NOT NULL,
                        CreatedAtUtc TEXT NOT NULL,
                        UpdatedAtUtc TEXT NOT NULL);
                    INSERT OR IGNORE INTO Preferences(Key,Value) VALUES('metadata.libraryIdentity',lower(hex(randomblob(16))));
                    PRAGMA user_version=14;
                    """;
                await downloadIdentity.ExecuteNonQueryAsync(ct);
            }
            if (version < 15)
            {
                await using var profileIdentity = Command(connection, transaction);
                profileIdentity.CommandText = "ALTER TABLE DownloadEngineProfiles ADD COLUMN AccountExternalId TEXT; PRAGMA user_version=15;";
                await profileIdentity.ExecuteNonQueryAsync(ct);
            }
            if (version < 16)
            {
                await using var copyRetirement = Command(connection, transaction);
                copyRetirement.CommandText = """
                    ALTER TABLE GameCopies ADD COLUMN IsRetired INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE GameCopies ADD COLUMN RetiredAtUtc TEXT;
                    CREATE TABLE RetiredCopies (
                        CopyStableId TEXT PRIMARY KEY,
                        Store TEXT NOT NULL,
                        ExternalId TEXT NOT NULL,
                        ProviderNamespace TEXT NOT NULL DEFAULT '',
                        CatalogItemId TEXT NOT NULL DEFAULT '',
                        ArtifactId TEXT NOT NULL DEFAULT '',
                        AccountExternalId TEXT,
                        RetiredAtUtc TEXT NOT NULL
                    );
                    CREATE INDEX IX_RetiredCopies_ProviderIdentity ON RetiredCopies(Store,ExternalId,ProviderNamespace,CatalogItemId,ArtifactId,AccountExternalId);
                    PRAGMA user_version=16;
                    """;
                await copyRetirement.ExecuteNonQueryAsync(ct);
            }
            if (version < 17)
            {
                await using var downloadsUsability = Command(connection, transaction);
                downloadsUsability.CommandText = """
                    ALTER TABLE DownloadJobs ADD COLUMN Priority INTEGER NOT NULL DEFAULT 1 CHECK(Priority BETWEEN 0 AND 2);
                    ALTER TABLE DownloadJobs ADD COLUMN QueueOrder INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE DownloadJobs ADD COLUMN FailureCode TEXT;
                    ALTER TABLE DownloadJobs ADD COLUMN FailureDiagnostic TEXT;
                    ALTER TABLE DownloadJobs ADD COLUMN PauseReason TEXT;
                    ALTER TABLE DownloadJobs ADD COLUMN EstimatedDownloadBytes INTEGER;
                    ALTER TABLE DownloadJobs ADD COLUMN EstimatedInstalledBytes INTEGER;
                    ALTER TABLE DownloadJobs ADD COLUMN RequiredFreeBytes INTEGER;
                    ALTER TABLE DownloadJobs ADD COLUMN EstimateSource TEXT;
                    ALTER TABLE DownloadJobs ADD COLUMN EstimateUpdatedAtUtc TEXT;
                    CREATE INDEX IX_DownloadJobs_QueuePriority ON DownloadJobs(State,Priority DESC,QueueOrder,CreatedAtUtc,Id);
                    INSERT OR IGNORE INTO Preferences(Key,Value) VALUES('downloads.speedLimitBytesPerSecond','0');
                    INSERT OR IGNORE INTO Preferences(Key,Value) VALUES('downloads.queuePaused','false');
                    PRAGMA user_version=17;
                    """;
                await downloadsUsability.ExecuteNonQueryAsync(ct);
            }
            if (version < 18)
            {
                await using var downloadPhases = Command(connection, transaction);
                downloadPhases.CommandText = """
                    ALTER TABLE DownloadJobs ADD COLUMN ProgressPhase TEXT NOT NULL DEFAULT 'Preparing';
                    ALTER TABLE DownloadJobs ADD COLUMN PhaseProgressPercent REAL NOT NULL DEFAULT 0;
                    PRAGMA user_version=18;
                    """;
                await downloadPhases.ExecuteNonQueryAsync(ct);
            }
            if (version < 19)
            {
                // Rebuild the three constrained tables without changing their columns.
                // ALTER TABLE cannot expand a SQLite CHECK constraint.
                await ExpandDownloadTableAsync(connection, transaction, "DownloadJobs", "Store IN ('Epic','GOG')", "Store IN ('Epic','GOG','Amazon')", ct);
                await ExpandDownloadTableAsync(connection, transaction, "ManagedInstallReceipts", "Store IN ('Epic','GOG')", "Store IN ('Epic','GOG','Amazon')", ct,
                    "Backend IN ('Legendary','Gogdl')", "Backend IN ('Legendary','Gogdl','Nile')");
                await ExpandDownloadTableAsync(connection, transaction, "DownloadEngineProfiles", "Engine IN ('Legendary','Gogdl')", "Engine IN ('Legendary','Gogdl','Nile')", ct);
                await using var finish = Command(connection, transaction);
                finish.CommandText = "CREATE INDEX IX_DownloadJobs_Queue ON DownloadJobs(State,CreatedAtUtc); CREATE INDEX IX_DownloadJobs_QueuePriority ON DownloadJobs(State,Priority DESC,QueueOrder,CreatedAtUtc,Id); PRAGMA user_version=19;";
                await finish.ExecuteNonQueryAsync(ct);
            }
            if (version < 20)
            {
                await using var scheduledDownloads = Command(connection, transaction);
                scheduledDownloads.CommandText = "ALTER TABLE DownloadJobs ADD COLUMN ScheduledForUtc TEXT; PRAGMA user_version=20;";
                await scheduledDownloads.ExecuteNonQueryAsync(ct);
            }
            if (version < 21)
            {
                await using var media = Command(connection, transaction);
                media.CommandText = """
                    DROP INDEX IF EXISTS IX_GameMetadataMedia_Source;
                    ALTER TABLE GameMetadataMedia RENAME TO GameMetadataMedia_v20;
                    CREATE TABLE GameMetadataMedia (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Role TEXT NOT NULL CHECK(Role IN ('Cover','Background','Icon','Logo')),
                        LocalPath TEXT NOT NULL,
                        Source TEXT NOT NULL CHECK(Source IN ('Manual','Igdb','Steam','Epic')),
                        ProviderUrl TEXT,
                        IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN (0,1)),
                        UpdatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Role));
                    INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc)
                        SELECT GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc FROM GameMetadataMedia_v20;
                    DROP TABLE GameMetadataMedia_v20;
                    CREATE INDEX IX_GameMetadataMedia_Source ON GameMetadataMedia(Source,Role);
                    CREATE TABLE MediaAssets (
                        Id TEXT PRIMARY KEY,
                        Kind TEXT NOT NULL CHECK(Kind IN ('PromotionalScreenshot','Trailer','PersonalScreenshot','PersonalClip')),
                        StorageKind TEXT NOT NULL CHECK(StorageKind IN ('Managed','ExternalReference')),
                        LocalPath TEXT, SourceUri TEXT, ContentHash TEXT, MimeType TEXT,
                        SizeBytes INTEGER CHECK(SizeBytes IS NULL OR SizeBytes >= 0),
                        Width INTEGER CHECK(Width IS NULL OR Width > 0),
                        Height INTEGER CHECK(Height IS NULL OR Height > 0),
                        DurationMilliseconds INTEGER CHECK(DurationMilliseconds IS NULL OR DurationMilliseconds >= 0),
                        CreatedAtUtc TEXT NOT NULL,
                        Availability TEXT NOT NULL CHECK(Availability IN ('RemoteOnly','LocalReady','Missing','Unavailable')));
                    CREATE INDEX IX_MediaAssets_Hash ON MediaAssets(ContentHash) WHERE ContentHash IS NOT NULL;
                    CREATE TABLE GameMediaLinks (
                        Id INTEGER PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        AssetId TEXT NOT NULL REFERENCES MediaAssets(Id) ON DELETE RESTRICT,
                        Provider TEXT NOT NULL, ExternalProductId TEXT NOT NULL, ProviderMediaId TEXT,
                        SortOrder INTEGER NOT NULL, IsPinned INTEGER NOT NULL DEFAULT 0 CHECK(IsPinned IN (0,1)),
                        AssociationRevision INTEGER NOT NULL DEFAULT 0 CHECK(AssociationRevision >= 0));
                    CREATE INDEX IX_GameMediaLinks_Game ON GameMediaLinks(GameId,SortOrder,Id);
                    CREATE UNIQUE INDEX IX_GameMediaLinks_ProviderMedia ON GameMediaLinks(GameId,Provider,ExternalProductId,ProviderMediaId) WHERE ProviderMediaId IS NOT NULL;
                    CREATE TABLE MediaSourceBindings (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Provider TEXT NOT NULL, ExternalProductId TEXT NOT NULL,
                        Revision INTEGER NOT NULL CHECK(Revision > 0), ConfirmedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(GameId,Provider));
                    PRAGMA user_version=21;
                    """;
                await media.ExecuteNonQueryAsync(ct);
            }
            if (version < 22)
            {
                await using var artworkPresentation = Command(connection, transaction);
                artworkPresentation.CommandText = """
                    ALTER TABLE GameMetadataMedia ADD COLUMN FocusX REAL NOT NULL DEFAULT 0.5 CHECK(FocusX >= 0 AND FocusX <= 1);
                    ALTER TABLE GameMetadataMedia ADD COLUMN FocusY REAL NOT NULL DEFAULT 0.5 CHECK(FocusY >= 0 AND FocusY <= 1);
                    ALTER TABLE GameMetadataMedia ADD COLUMN Zoom REAL NOT NULL DEFAULT 1.0 CHECK(Zoom >= 1 AND Zoom <= 3);
                    ALTER TABLE GameMetadataMedia ADD COLUMN Scrim REAL NOT NULL DEFAULT 0.35 CHECK(Scrim >= 0 AND Scrim <= 0.8);
                    PRAGMA user_version=22;
                    """;
                await artworkPresentation.ExecuteNonQueryAsync(ct);
            }
            if (version < 23)
            {
                await using var personalMedia = Command(connection, transaction);
                personalMedia.CommandText = """
                    ALTER TABLE MediaAssets ADD COLUMN FileCreatedAtUtc TEXT;
                    ALTER TABLE MediaAssets ADD COLUMN FileModifiedAtUtc TEXT;
                    ALTER TABLE MediaAssets ADD COLUMN LastSeenAtUtc TEXT;
                    ALTER TABLE MediaAssets ADD COLUMN SuggestedGameId INTEGER REFERENCES Games(Id) ON DELETE SET NULL;
                    CREATE INDEX IX_MediaAssets_PersonalRecent ON MediaAssets(Kind,FileCreatedAtUtc DESC,FileModifiedAtUtc DESC)
                        WHERE Kind IN ('PersonalScreenshot','PersonalClip');
                    CREATE TABLE MediaWatchedFolders (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK(IsEnabled IN (0,1)),
                        AddedAtUtc TEXT NOT NULL,
                        LastScannedAtUtc TEXT,
                        LastScanStatus TEXT NOT NULL DEFAULT 'Pending');
                    CREATE TABLE MediaCatalogExclusions (
                        Path TEXT PRIMARY KEY COLLATE NOCASE,
                        IsDirectory INTEGER NOT NULL CHECK(IsDirectory IN (0,1)),
                        AddedAtUtc TEXT NOT NULL);
                    PRAGMA user_version=23;
                    """;
                await personalMedia.ExecuteNonQueryAsync(ct);
            }
            if (version < 24)
            {
                await using var localProfiles = Command(connection, transaction);
                localProfiles.CommandText = """
                    CREATE TABLE LocalProfiles (
                        Id TEXT PRIMARY KEY,
                        Name TEXT NOT NULL CHECK(length(trim(Name)) BETWEEN 1 AND 32),
                        AvatarPath TEXT,
                        CreatedAtUtc TEXT NOT NULL);
                    CREATE TABLE ProfilePreferences (
                        ProfileId TEXT NOT NULL REFERENCES LocalProfiles(Id) ON DELETE CASCADE,
                        Key TEXT NOT NULL,
                        Value TEXT NOT NULL,
                        PRIMARY KEY(ProfileId,Key));
                    CREATE TABLE ProfileGameState (
                        ProfileId TEXT NOT NULL REFERENCES LocalProfiles(Id) ON DELETE CASCADE,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Tags TEXT NOT NULL DEFAULT '',
                        IsFavorite INTEGER NOT NULL DEFAULT 0 CHECK(IsFavorite IN (0,1)),
                        IsHidden INTEGER NOT NULL DEFAULT 0 CHECK(IsHidden IN (0,1)),
                        PRIMARY KEY(ProfileId,GameId));
                    CREATE TABLE ProfileCollections (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProfileId TEXT NOT NULL REFERENCES LocalProfiles(Id) ON DELETE CASCADE,
                        Name TEXT NOT NULL COLLATE NOCASE CHECK(length(trim(Name)) BETWEEN 1 AND 80),
                        UNIQUE(ProfileId,Name),
                        UNIQUE(ProfileId,Id));
                    CREATE TABLE ProfileGameCollections (
                        ProfileId TEXT NOT NULL,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        CollectionId INTEGER NOT NULL,
                        PRIMARY KEY(ProfileId,GameId,CollectionId),
                        FOREIGN KEY(ProfileId,CollectionId) REFERENCES ProfileCollections(ProfileId,Id) ON DELETE CASCADE);
                    CREATE INDEX IX_ProfileGameState_Game ON ProfileGameState(GameId,ProfileId);
                    CREATE INDEX IX_ProfileGameCollections_Game ON ProfileGameCollections(GameId,ProfileId);
                    ALTER TABLE PlaySessions ADD COLUMN ProfileId TEXT REFERENCES LocalProfiles(Id) ON DELETE CASCADE;

                    INSERT INTO LocalProfiles(Id,Name,AvatarPath,CreatedAtUtc)
                    SELECT lower(hex(randomblob(16))),
                        CASE WHEN length(trim(COALESCE((SELECT Value FROM Preferences WHERE Key='profile.displayName'),''))) BETWEEN 1 AND 32
                            THEN trim((SELECT Value FROM Preferences WHERE Key='profile.displayName')) ELSE 'Jugador' END,
                        (SELECT Value FROM Preferences WHERE Key='profile.avatarPath'), $created;
                    INSERT OR IGNORE INTO Preferences(Key,Value)
                    SELECT 'profiles.active',Id FROM LocalProfiles ORDER BY CreatedAtUtc,Id LIMIT 1;
                    INSERT OR IGNORE INTO Preferences(Key,Value) VALUES('profiles.chooseAtStartup','false');
                    INSERT INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden)
                    SELECT p.Id,g.Id,g.Tags,g.IsFavorite,g.IsHidden FROM LocalProfiles p CROSS JOIN Games g;
                    INSERT INTO ProfileCollections(ProfileId,Name)
                    SELECT p.Id,c.Name FROM LocalProfiles p CROSS JOIN Collections c;
                    INSERT INTO ProfileGameCollections(ProfileId,GameId,CollectionId)
                    SELECT p.Id,gc.GameId,pc.Id FROM LocalProfiles p
                    JOIN GameCollections gc ON 1=1 JOIN Collections c ON c.Id=gc.CollectionId
                    JOIN ProfileCollections pc ON pc.ProfileId=p.Id AND pc.Name=c.Name;
                    CREATE TRIGGER TR_Games_ProfileState AFTER INSERT ON Games BEGIN
                        INSERT OR IGNORE INTO ProfileGameState(ProfileId,GameId,Tags,IsFavorite,IsHidden)
                        SELECT Id,NEW.Id,NEW.Tags,NEW.IsFavorite,NEW.IsHidden FROM LocalProfiles;
                    END;
                    PRAGMA user_version=24;
                    """;
                localProfiles.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await localProfiles.ExecuteNonQueryAsync(ct);

                var legacyPreferences = new List<(string Key, string Value)>();
                await using (var readPreferences = Command(connection, transaction))
                {
                    readPreferences.CommandText = "SELECT Key,Value FROM Preferences;";
                    await using var reader = await readPreferences.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        var key = reader.GetString(0);
                        if (ProfilePreferencePolicy.IsProfilePreference(key)) legacyPreferences.Add((key, reader.GetString(1)));
                    }
                }
                var profileId = await ScalarStringAsync(connection, transaction, "SELECT Id FROM LocalProfiles ORDER BY CreatedAtUtc,Id LIMIT 1;", ct);
                await using var copyPreferences = Command(connection, transaction);
                copyPreferences.CommandText = "INSERT INTO ProfilePreferences(ProfileId,Key,Value) VALUES($profile,$key,$value);";
                copyPreferences.Parameters.AddWithValue("$profile", profileId);
                var keyParameter = copyPreferences.Parameters.Add("$key", Microsoft.Data.Sqlite.SqliteType.Text);
                var valueParameter = copyPreferences.Parameters.Add("$value", Microsoft.Data.Sqlite.SqliteType.Text);
                copyPreferences.Prepare();
                foreach (var (key, value) in legacyPreferences)
                {
                    ct.ThrowIfCancellationRequested();
                    keyParameter.Value = key; valueParameter.Value = value;
                    await copyPreferences.ExecuteNonQueryAsync(ct);
                }
                await using var removeLegacyPreferences = Command(connection, transaction);
                removeLegacyPreferences.CommandText = "DELETE FROM Preferences WHERE Key=$key;";
                var legacyKeyParameter = removeLegacyPreferences.Parameters.Add("$key", Microsoft.Data.Sqlite.SqliteType.Text);
                removeLegacyPreferences.Prepare();
                foreach (var (key, _) in legacyPreferences)
                {
                    ct.ThrowIfCancellationRequested();
                    legacyKeyParameter.Value = key;
                    await removeLegacyPreferences.ExecuteNonQueryAsync(ct);
                }
            }
            if (version < 25)
            {
                await using var profileActivity = Command(connection, transaction);
                profileActivity.CommandText = """
                    UPDATE PlaySessions
                    SET ProfileId=(SELECT Id FROM LocalProfiles ORDER BY CreatedAtUtc,Id LIMIT 1)
                    WHERE ProfileId IS NULL AND (SELECT COUNT(*) FROM LocalProfiles)=1;
                    CREATE INDEX IF NOT EXISTS IX_PlaySessions_Profile_Game_Started
                        ON PlaySessions(ProfileId,GameId,StartedAtUtc DESC);
                    PRAGMA user_version=25;
                    """;
                await profileActivity.ExecuteNonQueryAsync(ct);
            }
            if (version < 26)
            {
                await using var gameSaves = Command(connection, transaction);
                gameSaves.CommandText = """
                    CREATE TABLE GameSaveTargets (
                        Id TEXT PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        RootPath TEXT NOT NULL COLLATE NOCASE,
                        CreatedAtUtc TEXT NOT NULL,
                        UNIQUE(GameId, RootPath)
                    );
                    CREATE INDEX IX_GameSaveTargets_Game ON GameSaveTargets(GameId);
                    CREATE TABLE GameSaveSettings (
                        GameId INTEGER PRIMARY KEY REFERENCES Games(Id) ON DELETE CASCADE,
                        AutoBackup INTEGER NOT NULL DEFAULT 0 CHECK(AutoBackup IN (0,1)),
                        RetentionCount INTEGER NOT NULL DEFAULT 5 CHECK(RetentionCount BETWEEN 1 AND 100)
                    );
                    PRAGMA user_version=26;
                    """;
                await gameSaves.ExecuteNonQueryAsync(ct);
            }
            if (version < 27)
            {
                await using var achievements = Command(connection, transaction);
                achievements.CommandText = """
                    ALTER TABLE ProviderAccounts ADD COLUMN ConnectionRevision INTEGER NOT NULL DEFAULT 1;
                    ALTER TABLE AchievementPlayerStates RENAME TO AchievementPlayerStates_v26;
                    DROP INDEX IF EXISTS IX_AchievementPlayerStates_Account;
                    CREATE TABLE AchievementPlayerStates (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        DefinitionId INTEGER NOT NULL REFERENCES AchievementDefinitions(Id) ON DELETE CASCADE,
                        Mode TEXT NOT NULL DEFAULT 'Default' CHECK(Mode IN ('Default','Softcore','Hardcore')),
                        State TEXT NOT NULL DEFAULT 'Unknown' CHECK(State IN ('Unknown','Locked','Unlocked')),
                        Progress INTEGER,
                        ProgressTarget INTEGER,
                        UnlockedAtUtc TEXT,
                        ObservedAtUtc TEXT NOT NULL,
                        UNIQUE(ProviderAccountId, DefinitionId, Mode));
                    INSERT INTO AchievementPlayerStates(ProviderAccountId,DefinitionId,Mode,State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc)
                        SELECT ProviderAccountId,DefinitionId,'Default',State,Progress,ProgressTarget,UnlockedAtUtc,ObservedAtUtc
                        FROM AchievementPlayerStates_v26;
                    DROP TABLE AchievementPlayerStates_v26;
                    CREATE INDEX IX_AchievementPlayerStates_Account ON AchievementPlayerStates(ProviderAccountId, Mode, State, UnlockedAtUtc);

                    ALTER TABLE AchievementSyncStates RENAME TO AchievementSyncStates_v26;
                    CREATE TABLE AchievementSyncStates (
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        Mode TEXT NOT NULL DEFAULT 'Default' CHECK(Mode IN ('Default','Softcore','Hardcore')),
                        CatalogReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                        ProgressReadState TEXT NOT NULL DEFAULT 'NeverSynced',
                        LastCatalogSuccessUtc TEXT,
                        LastProgressSuccessUtc TEXT,
                        LastAttemptUtc TEXT,
                        LastErrorCategory TEXT,
                        PRIMARY KEY(ProviderAccountId,CatalogId,Mode));
                    INSERT INTO AchievementSyncStates(ProviderAccountId,CatalogId,Mode,CatalogReadState,ProgressReadState,
                        LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory)
                        SELECT ProviderAccountId,CatalogId,'Default',CatalogReadState,ProgressReadState,
                            LastCatalogSuccessUtc,LastProgressSuccessUtc,LastAttemptUtc,LastErrorCategory
                        FROM AchievementSyncStates_v26;
                    DROP TABLE AchievementSyncStates_v26;

                    CREATE TABLE AchievementTitles (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Provider TEXT NOT NULL,
                        ExternalTitleId TEXT NOT NULL,
                        PlatformVariant TEXT NOT NULL DEFAULT '',
                        Title TEXT NOT NULL DEFAULT '',
                        IconUrl TEXT,
                        SourceKind TEXT NOT NULL DEFAULT 'Remote',
                        FirstObservedAtUtc TEXT NOT NULL,
                        LastObservedAtUtc TEXT NOT NULL,
                        AssociationRevision INTEGER NOT NULL DEFAULT 1,
                        UNIQUE(Provider,ExternalTitleId,PlatformVariant));
                    CREATE TABLE AchievementCatalogTitles (
                        CatalogId INTEGER NOT NULL REFERENCES AchievementCatalogs(Id) ON DELETE CASCADE,
                        TitleId INTEGER NOT NULL REFERENCES AchievementTitles(Id) ON DELETE CASCADE,
                        SetRole TEXT NOT NULL DEFAULT 'Main',
                        IsOfficial INTEGER NOT NULL DEFAULT 1 CHECK(IsOfficial IN (0,1)),
                        EligibleForCompletion INTEGER NOT NULL DEFAULT 1 CHECK(EligibleForCompletion IN (0,1)),
                        PRIMARY KEY(CatalogId,TitleId));
                    CREATE TABLE AchievementAccountTitles (
                        ProviderAccountId INTEGER NOT NULL REFERENCES ProviderAccounts(Id) ON DELETE CASCADE,
                        TitleId INTEGER NOT NULL REFERENCES AchievementTitles(Id) ON DELETE CASCADE,
                        FirstSeenAtUtc TEXT NOT NULL,
                        LastObservedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(ProviderAccountId,TitleId));
                    CREATE TABLE AchievementTitleBindings (
                        TitleId INTEGER PRIMARY KEY REFERENCES AchievementTitles(Id) ON DELETE CASCADE,
                        GameId INTEGER REFERENCES Games(Id) ON DELETE SET NULL,
                        GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL,
                        MatchSource TEXT NOT NULL,
                        MatchConfidence TEXT NOT NULL DEFAULT 'Confirmed',
                        AssociationRevision INTEGER NOT NULL DEFAULT 1,
                        UpdatedAtUtc TEXT NOT NULL,
                        CHECK(GameId IS NOT NULL OR GameCopyId IS NOT NULL));
                    CREATE INDEX IX_AchievementTitles_ProviderTitle ON AchievementTitles(Provider,ExternalTitleId);
                    CREATE INDEX IX_AchievementAccountTitles_Recent ON AchievementAccountTitles(ProviderAccountId,LastObservedAtUtc DESC);
                    CREATE INDEX IX_AchievementCatalogTitles_Title ON AchievementCatalogTitles(TitleId,CatalogId);
                    PRAGMA user_version=27;
                    """;
                await achievements.ExecuteNonQueryAsync(ct);
            }
            if (version < 28)
            {
                await using var achievementScores = Command(connection, transaction);
                achievementScores.CommandText = "ALTER TABLE AchievementDefinitions ADD COLUMN ScoreValue INTEGER; ALTER TABLE AchievementDefinitions ADD COLUMN ScoreUnit TEXT; PRAGMA user_version=28;";
                await achievementScores.ExecuteNonQueryAsync(ct);
            }
            if (version < 29)
            {
                await using var familyAccess = Command(connection, transaction);
                foreach (var (name, declaration) in new[] {
                    ("IsFamilyShared", "INTEGER NOT NULL DEFAULT 0 CHECK(IsFamilyShared IN (0,1))"),
                    ("OwnerSteamIds", "TEXT NOT NULL DEFAULT '[]'") })
                {
                    familyAccess.CommandText = "SELECT COUNT(*) FROM pragma_table_info('GameCopyOwnership') WHERE name=$name;";
                    familyAccess.Parameters.Clear();
                    familyAccess.Parameters.AddWithValue("$name", name);
                    if (Convert.ToInt32(await familyAccess.ExecuteScalarAsync(ct)) != 0) continue;
                    familyAccess.CommandText = $"ALTER TABLE GameCopyOwnership ADD COLUMN {name} {declaration};";
                    familyAccess.Parameters.Clear();
                    await familyAccess.ExecuteNonQueryAsync(ct);
                }
                familyAccess.CommandText = "PRAGMA user_version=29;";
                familyAccess.Parameters.Clear();
                await familyAccess.ExecuteNonQueryAsync(ct);
            }
            if (version < 30)
            {
                await MoveNotificationPreferencesToProfilesAsync(connection, transaction, ct);
                await using var notificationVersion = Command(connection, transaction);
                notificationVersion.CommandText = "PRAGMA user_version=30;";
                await notificationVersion.ExecuteNonQueryAsync(ct);
            }
            if (version < 31)
            {
                // Friends of the connected platforms: a person of the unified list (nickname, favourite) and its platform accounts.
                // The states (online, playing) are never stored, only the last time a friend was seen online.
                await using var friends = Command(connection, transaction);
                friends.CommandText = """
                    CREATE TABLE IF NOT EXISTS FriendPeople(
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Nickname TEXT,
                        IsFavorite INTEGER NOT NULL DEFAULT 0,
                        CreatedAtUtc TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS FriendAccounts(
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        PersonId INTEGER NOT NULL REFERENCES FriendPeople(Id) ON DELETE CASCADE,
                        Provider TEXT NOT NULL,
                        OwnerAccountId TEXT NOT NULL,
                        ExternalId TEXT NOT NULL,
                        DisplayName TEXT NOT NULL,
                        AvatarUrl TEXT,
                        AvatarPath TEXT,
                        ProfileUrl TEXT,
                        FriendSinceUtc TEXT,
                        LastOnlineUtc TEXT,
                        LastListedAtUtc TEXT NOT NULL,
                        UNIQUE(Provider, ExternalId));
                    CREATE INDEX IF NOT EXISTS IX_FriendAccounts_Person ON FriendAccounts(PersonId);
                    PRAGMA user_version=31;
                    """;
                await friends.ExecuteNonQueryAsync(ct);
            }
            if (version < 32)
            {
                await using var friends = Command(connection, transaction);
                friends.CommandText = "SELECT COUNT(*) FROM pragma_table_info('FriendPeople') WHERE name='IsHidden';";
                if (Convert.ToInt32(await friends.ExecuteScalarAsync(ct)) == 0)
                {
                    friends.CommandText = "ALTER TABLE FriendPeople ADD COLUMN IsHidden INTEGER NOT NULL DEFAULT 0;";
                    await friends.ExecuteNonQueryAsync(ct);
                }
                friends.CommandText = "PRAGMA user_version=32;";
                await friends.ExecuteNonQueryAsync(ct);
            }
            if (version < 33)
            {
                await using var wishlist = Command(connection, transaction);
                wishlist.CommandText = "SELECT COUNT(*) FROM pragma_table_info('OfferTrackedProducts') WHERE name='PresentationJson';";
                if (Convert.ToInt32(await wishlist.ExecuteScalarAsync(ct)) == 0)
                {
                    wishlist.CommandText = "ALTER TABLE OfferTrackedProducts ADD COLUMN PresentationJson TEXT;";
                    await wishlist.ExecuteNonQueryAsync(ct);
                }
                wishlist.CommandText = "PRAGMA user_version=33;";
                await wishlist.ExecuteNonQueryAsync(ct);
            }
            if (version < 34)
            {
                await using var quickWins = Command(connection, transaction);
                foreach (var (columnName, declaration) in new[]
                {
                    ("CompletionStatus", "TEXT NOT NULL DEFAULT 'None' CHECK(CompletionStatus IN ('None','PlanToPlay','Playing','OnHold','Beaten','Completed','Abandoned'))"),
                    ("Notes", "TEXT NOT NULL DEFAULT ''"),
                    ("NotesUpdatedAtUtc", "TEXT")
                })
                {
                    quickWins.CommandText = "SELECT COUNT(*) FROM pragma_table_info('ProfileGameState') WHERE name=$name;";
                    quickWins.Parameters.Clear();
                    quickWins.Parameters.AddWithValue("$name", columnName);
                    if (Convert.ToInt32(await quickWins.ExecuteScalarAsync(ct)) != 0) continue;
                    quickWins.CommandText = $"ALTER TABLE ProfileGameState ADD COLUMN {columnName} {declaration};";
                    quickWins.Parameters.Clear();
                    await quickWins.ExecuteNonQueryAsync(ct);
                }

                quickWins.Parameters.Clear();
                quickWins.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameHowLongToBeat (
                        GameId INTEGER PRIMARY KEY REFERENCES Games(Id) ON DELETE CASCADE,
                        HltbGameId TEXT,
                        MatchedTitle TEXT NOT NULL DEFAULT '',
                        MainStoryMinutes INTEGER CHECK(MainStoryMinutes IS NULL OR MainStoryMinutes >= 0),
                        MainExtraMinutes INTEGER CHECK(MainExtraMinutes IS NULL OR MainExtraMinutes >= 0),
                        CompletionistMinutes INTEGER CHECK(CompletionistMinutes IS NULL OR CompletionistMinutes >= 0),
                        ObservedAtUtc TEXT NOT NULL
                    );
                    PRAGMA user_version=34;
                    """;
                await quickWins.ExecuteNonQueryAsync(ct);
            }

            // Version 35 installed these tables in the preview. Version 36 could have either schema.
            if (version < 37)
            {
                await using var emulation = Command(connection, transaction);
                emulation.CommandText = """
                    CREATE TABLE IF NOT EXISTS EmulatorProfiles (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Name TEXT NOT NULL COLLATE NOCASE,
                        PresetKey TEXT NOT NULL DEFAULT 'custom',
                        ExecutablePath TEXT NOT NULL,
                        ArgumentsTemplate TEXT NOT NULL DEFAULT '"{rom}"',
                        WorkingDirectory TEXT NOT NULL DEFAULT '',
                        RetroArchCorePath TEXT NOT NULL DEFAULT '',
                        SystemKey TEXT NOT NULL DEFAULT '',
                        IsAutoDetected INTEGER NOT NULL DEFAULT 0,
                        IsEnabled INTEGER NOT NULL DEFAULT 1,
                        UpdatedAtUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS RomScanFolders (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        FolderPath TEXT NOT NULL,
                        SystemKey TEXT NOT NULL,
                        RaConsoleId INTEGER NOT NULL,
                        EmulatorProfileId INTEGER REFERENCES EmulatorProfiles(Id) ON DELETE SET NULL,
                        IncludeSubfolders INTEGER NOT NULL DEFAULT 1,
                        ExtensionsOverride TEXT NOT NULL DEFAULT '',
                        IsEnabled INTEGER NOT NULL DEFAULT 1,
                        LastScannedAtUtc TEXT,
                        UNIQUE(FolderPath COLLATE NOCASE, SystemKey)
                    );

                    CREATE TABLE IF NOT EXISTS RomCopyMetadata (
                        GameCopyId INTEGER PRIMARY KEY REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        ScanFolderId INTEGER REFERENCES RomScanFolders(Id) ON DELETE SET NULL,
                        EmulatorProfileId INTEGER REFERENCES EmulatorProfiles(Id) ON DELETE SET NULL,
                        SystemKey TEXT NOT NULL DEFAULT '',
                        RaConsoleId INTEGER NOT NULL DEFAULT 0,
                        RomPathNormalized TEXT NOT NULL DEFAULT '',
                        ArchiveEntryName TEXT NOT NULL DEFAULT '',
                        FileSizeBytes INTEGER NOT NULL DEFAULT 0,
                        FileModifiedUtc TEXT,
                        DiscGroupKey TEXT NOT NULL DEFAULT '',
                        DiscNumber INTEGER,
                        RomHash TEXT,
                        RomHashAlgorithm TEXT,
                        RomHashState TEXT NOT NULL DEFAULT 'Pending',
                        RaMatchState TEXT NOT NULL DEFAULT 'Unmatched',
                        RaGameId TEXT,
                        RaMatchedTitle TEXT,
                        LastVerifiedAtUtc TEXT
                    );

                    CREATE TABLE IF NOT EXISTS RetroAchievementsConsoleCache (
                        RaConsoleId INTEGER PRIMARY KEY,
                        CachedAtUtc TEXT NOT NULL,
                        GameCount INTEGER NOT NULL DEFAULT 0,
                        HashCount INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS RetroAchievementsHashIndex (
                        RaConsoleId INTEGER NOT NULL,
                        Hash TEXT NOT NULL,
                        RaGameId TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        ImageIconUrl TEXT,
                        BoxArtUrl TEXT,
                        NumAchievements INTEGER NOT NULL DEFAULT 0,
                        Points INTEGER NOT NULL DEFAULT 0,
                        CachedAtUtc TEXT NOT NULL,
                        PRIMARY KEY (RaConsoleId, Hash)
                    );

                    CREATE INDEX IF NOT EXISTS IX_RomCopyMetadata_Path ON RomCopyMetadata(RomPathNormalized);
                    CREATE INDEX IF NOT EXISTS IX_RomCopyMetadata_Hash ON RomCopyMetadata(RaConsoleId, RomHash);
                    CREATE INDEX IF NOT EXISTS IX_RomCopyMetadata_RaGame ON RomCopyMetadata(RaGameId);
                    CREATE INDEX IF NOT EXISTS IX_RetroAchievementsHashIndex_Game ON RetroAchievementsHashIndex(RaConsoleId, RaGameId);
                    PRAGMA user_version=37;
                    """;
                await emulation.ExecuteNonQueryAsync(ct);
            }
            if (version < 38)
            {
                await using var plugins = Command(connection, transaction);
                plugins.CommandText = """
                    CREATE TABLE IF NOT EXISTS PluginStates (
                        PluginId TEXT PRIMARY KEY,
                        IsEnabled INTEGER NOT NULL DEFAULT 0,
                        InstalledVersion TEXT NOT NULL DEFAULT '',
                        GrantedPermissionsJson TEXT NOT NULL DEFAULT '{}',
                        HealthState TEXT NOT NULL DEFAULT 'Disabled',
                        ConsecutiveFailures INTEGER NOT NULL DEFAULT 0,
                        LastError TEXT,
                        UpdatedAtUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS PluginSettings (
                        PluginId TEXT NOT NULL,
                        Key TEXT NOT NULL,
                        Value TEXT NOT NULL,
                        PRIMARY KEY (PluginId, Key)
                    );

                    CREATE TABLE IF NOT EXISTS PluginAssociations (
                        PluginId TEXT NOT NULL,
                        EntityType TEXT NOT NULL,
                        EntityId INTEGER NOT NULL,
                        ExternalId TEXT NOT NULL,
                        MetadataJson TEXT,
                        UpdatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY (PluginId, EntityType, EntityId)
                    );

                    CREATE INDEX IF NOT EXISTS IX_PluginAssociations_External ON PluginAssociations(PluginId, EntityType, ExternalId);
                    PRAGMA user_version=38;
                    """;
                await plugins.ExecuteNonQueryAsync(ct);
            }
            if (version < 39)
            {
                await using (var checkEvidence = Command(connection, transaction))
                {
                    checkEvidence.CommandText = "SELECT COUNT(*) FROM pragma_table_info('GameCopies') WHERE name='EvidenceKind';";
                    if (Convert.ToInt64(await checkEvidence.ExecuteScalarAsync(ct)) == 0)
                    {
                        await using var addEvidence = Command(connection, transaction);
                        addEvidence.CommandText = "ALTER TABLE GameCopies ADD COLUMN EvidenceKind TEXT NOT NULL DEFAULT '';";
                        await addEvidence.ExecuteNonQueryAsync(ct);
                    }
                }
                await using var provenance = Command(connection, transaction);
                provenance.CommandText = """
                    UPDATE GameCopies
                    SET EvidenceKind = CASE
                        WHEN Store = 'Emulador' THEN 'EmulatedRom'
                        WHEN Store = 'Equipo' THEN 'LocalExecutable'
                        WHEN Store = 'Xbox' AND lower(COALESCE(ManagedBy, '')) = 'pc game pass' THEN 'SubscriptionCatalog'
                        WHEN InstallState = 'Installed' THEN 'InstalledManifest'
                        WHEN Store = 'Xbox' THEN 'AccountHistoryOnly'
                        ELSE 'OwnedInAccount'
                    END
                    WHERE COALESCE(EvidenceKind, '') = '';
                    CREATE INDEX IF NOT EXISTS IX_GameCopies_Store_State_Retired ON GameCopies(Store, IsRetired, InstallState, EvidenceKind);
                    PRAGMA user_version=39;
                    """;
                await provenance.ExecuteNonQueryAsync(ct);
            }
            if (version < 40)
            {
                await using var importLinks = Command(connection, transaction);
                importLinks.CommandText = """
                    CREATE TABLE IF NOT EXISTS ExternalImportLinks (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        SourceKind TEXT NOT NULL,
                        SourceRecordId TEXT NOT NULL,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL,
                        ImportedAtUtc TEXT NOT NULL,
                        LastUpdatedAtUtc TEXT NOT NULL,
                        UNIQUE(SourceKind, SourceRecordId)
                    );
                    CREATE INDEX IF NOT EXISTS IX_ExternalImportLinks_Game ON ExternalImportLinks(GameId);
                    PRAGMA user_version=40;
                    """;
                await importLinks.ExecuteNonQueryAsync(ct);
            }
            if (version < 41)
            {
                await using var checkCol = Command(connection, transaction);
                checkCol.CommandText = "SELECT COUNT(*) FROM pragma_table_info('GameHowLongToBeat') WHERE name='NotFoundObservedAtUtc';";
                var hasCol = Convert.ToInt64(await checkCol.ExecuteScalarAsync(ct)) > 0;
                if (!hasCol)
                {
                    await using var alter = Command(connection, transaction);
                    alter.CommandText = "ALTER TABLE GameHowLongToBeat ADD COLUMN NotFoundObservedAtUtc TEXT NULL;";
                    await alter.ExecuteNonQueryAsync(ct);
                }
                await using var bump = Command(connection, transaction);
                bump.CommandText = "PRAGMA user_version=41;";
                await bump.ExecuteNonQueryAsync(ct);
            }
            if (version < 42)
            {
                await AddColumnIfMissingAsync(connection, transaction, "DownloadJobs", "DlcSelectionMode", "TEXT NOT NULL DEFAULT 'SkipAll'", ct);
                await AddColumnIfMissingAsync(connection, transaction, "DownloadJobs", "SelectedDlcIdsJson", "TEXT NOT NULL DEFAULT '[]'", ct);
                await AddColumnIfMissingAsync(connection, transaction, "ManagedInstallReceipts", "InstalledDlcIdsJson", "TEXT NOT NULL DEFAULT '[]'", ct);
                await using var bump42 = Command(connection, transaction);
                bump42.CommandText = "PRAGMA user_version=42;";
                await bump42.ExecuteNonQueryAsync(ct);
            }
            if (version < 43)
            {
                await using var launchTools = Command(connection, transaction);
                launchTools.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameLaunchTools (
                        Id TEXT PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL,
                        Name TEXT NOT NULL,
                        ExecutablePath TEXT NOT NULL,
                        Arguments TEXT NOT NULL DEFAULT '',
                        WorkingDirectory TEXT NOT NULL DEFAULT '',
                        Phase TEXT NOT NULL CHECK(Phase IN ('PreLaunch','Companion','PostExit')),
                        WaitForExit INTEGER NOT NULL DEFAULT 1 CHECK(WaitForExit IN (0,1)),
                        TimeoutSeconds INTEGER NOT NULL DEFAULT 30 CHECK(TimeoutSeconds BETWEEN 1 AND 120),
                        FailurePolicy TEXT NOT NULL DEFAULT 'WarnAndContinue' CHECK(FailurePolicy IN ('WarnAndContinue','AbortLaunch')),
                        AutoCloseOnGameExit INTEGER NOT NULL DEFAULT 1 CHECK(AutoCloseOnGameExit IN (0,1)),
                        IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK(IsEnabled IN (0,1)),
                        SortOrder INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE INDEX IF NOT EXISTS IX_GameLaunchTools_Game ON GameLaunchTools(GameId, SortOrder);
                    CREATE TABLE IF NOT EXISTS GameLaunchOverrides (
                        GameId INTEGER PRIMARY KEY REFERENCES Games(Id) ON DELETE CASCADE,
                        ExtraArguments TEXT NOT NULL DEFAULT '',
                        EnvironmentJson TEXT NOT NULL DEFAULT '[]',
                        UpdatedAtUtc TEXT NOT NULL
                    );
                    PRAGMA user_version=43;
                    """;
                await launchTools.ExecuteNonQueryAsync(ct);
            }
            if (version < 44)
            {
                await using var cloudSaves = Command(connection, transaction);
                cloudSaves.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameCloudSaveConfigs (
                        GameId INTEGER PRIMARY KEY REFERENCES Games(Id) ON DELETE CASCADE,
                        Provider TEXT NOT NULL DEFAULT 'None' CHECK(Provider IN ('None','EpicLegendary','GogGogdl','LocalFolder')),
                        RemoteSlotName TEXT NOT NULL DEFAULT '',
                        LocalPathOverride TEXT NOT NULL DEFAULT '',
                        TargetFolderRoot TEXT NOT NULL DEFAULT '',
                        AutoSyncBeforeLaunch INTEGER NOT NULL DEFAULT 0 CHECK(AutoSyncBeforeLaunch IN (0,1)),
                        AutoSyncAfterExit INTEGER NOT NULL DEFAULT 0 CHECK(AutoSyncAfterExit IN (0,1)),
                        LastSyncedAtUtc TEXT,
                        LastRemoteTimestampUnix INTEGER,
                        LastBaseManifestHash TEXT,
                        LastSyncState TEXT NOT NULL DEFAULT 'Idle',
                        LastSyncSummary TEXT NOT NULL DEFAULT ''
                    );
                    CREATE TABLE IF NOT EXISTS GameCloudSaveHistory (
                        Id TEXT PRIMARY KEY,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        TimestampUtc TEXT NOT NULL,
                        Provider TEXT NOT NULL,
                        Action TEXT NOT NULL,
                        Direction TEXT NOT NULL,
                        ResultState TEXT NOT NULL,
                        LocalSnapshotId TEXT,
                        Summary TEXT NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS IX_GameCloudSaveHistory_Game ON GameCloudSaveHistory(GameId, TimestampUtc DESC);
                    PRAGMA user_version=44;
                    """;
                await cloudSaves.ExecuteNonQueryAsync(ct);
            }
            if (version < 45)
            {
                await using var runtimes = Command(connection, transaction);
                runtimes.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameCopyLinuxRuntime (
                        CopyStableId TEXT NOT NULL PRIMARY KEY REFERENCES GameCopies(StableId) ON UPDATE CASCADE ON DELETE CASCADE,
                        RuntimeKind TEXT NOT NULL DEFAULT 'Auto' CHECK(RuntimeKind IN ('Auto','Native','Proton','Steam','Emulator','Flatpak')),
                        ProtonRuntimeId TEXT,
                        WinePrefixPath TEXT,
                        UseGameMode INTEGER CHECK(UseGameMode IN (0,1)),
                        UseMangoHud INTEGER CHECK(UseMangoHud IN (0,1)),
                        UseGamescope INTEGER CHECK(UseGamescope IN (0,1)),
                        GamescopeArgs TEXT NOT NULL DEFAULT '',
                        PreferDedicatedGpu INTEGER CHECK(PreferDedicatedGpu IN (0,1)),
                        EnvironmentOverridesJson TEXT NOT NULL DEFAULT '[]'
                    );
                    PRAGMA user_version=45;
                    """;
                await runtimes.ExecuteNonQueryAsync(ct);
            }
            if (version < 46)
            {
                await AddColumnIfMissingAsync(connection, transaction, "DownloadJobs", "TargetPlatform",
                    "TEXT NOT NULL DEFAULT 'Windows' CHECK(TargetPlatform IN ('Windows','LinuxProton','LinuxNative'))", ct);
                await using var linuxDownloads = Command(connection, transaction);
                linuxDownloads.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameCopyLinuxInstallations (
                        CopyStableId TEXT NOT NULL PRIMARY KEY REFERENCES GameCopies(StableId) ON UPDATE CASCADE ON DELETE CASCADE,
                        AccountExternalId TEXT NOT NULL,
                        LibraryIdentity TEXT NOT NULL,
                        InstallRoot TEXT NOT NULL,
                        InstallPath TEXT NOT NULL,
                        Executable TEXT NOT NULL,
                        TargetPlatform TEXT NOT NULL CHECK(TargetPlatform IN ('LinuxProton','LinuxNative'))
                    );
                    PRAGMA user_version=46;
                    """;
                await linuxDownloads.ExecuteNonQueryAsync(ct);
            }
            if (version < 47)
            {
                await using var captures = Command(connection, transaction);
                captures.CommandText = """
                    CREATE TABLE MediaWatchedFolders_v47 (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        Path TEXT NOT NULL UNIQUE,
                        IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK(IsEnabled IN (0,1)),
                        AddedAtUtc TEXT NOT NULL,
                        LastScannedAtUtc TEXT,
                        LastScanStatus TEXT NOT NULL DEFAULT 'Pending');
                    INSERT INTO MediaWatchedFolders_v47 SELECT * FROM MediaWatchedFolders;
                    DROP TABLE MediaWatchedFolders;
                    ALTER TABLE MediaWatchedFolders_v47 RENAME TO MediaWatchedFolders;
                    CREATE TABLE MediaCatalogExclusions_v47 (
                        Path TEXT PRIMARY KEY,
                        IsDirectory INTEGER NOT NULL CHECK(IsDirectory IN (0,1)),
                        AddedAtUtc TEXT NOT NULL);
                    INSERT INTO MediaCatalogExclusions_v47 SELECT * FROM MediaCatalogExclusions;
                    DROP TABLE MediaCatalogExclusions;
                    ALTER TABLE MediaCatalogExclusions_v47 RENAME TO MediaCatalogExclusions;
                    PRAGMA user_version=47;
                    """;
                await captures.ExecuteNonQueryAsync(ct);
            }
            if (version < 48)
            {
                await using var emulationV48 = Command(connection, transaction);
                emulationV48.CommandText = """
                    CREATE TABLE IF NOT EXISTS RomDiscEntries (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        GameCopyId INTEGER NOT NULL REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        DiscNumber INTEGER NOT NULL DEFAULT 1,
                        DiscPath TEXT NOT NULL,
                        DiscPathNormalized TEXT NOT NULL,
                        Label TEXT NOT NULL DEFAULT '',
                        M3uPath TEXT NOT NULL DEFAULT '',
                        UNIQUE(GameCopyId, DiscPathNormalized)
                    );

                    CREATE TABLE IF NOT EXISTS RomFolderExclusions (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        ScanFolderId INTEGER NOT NULL REFERENCES RomScanFolders(Id) ON DELETE CASCADE,
                        Pattern TEXT NOT NULL,
                        IsRegex INTEGER NOT NULL DEFAULT 0 CHECK(IsRegex IN (0,1)),
                        IsEnabled INTEGER NOT NULL DEFAULT 1 CHECK(IsEnabled IN (0,1)),
                        UNIQUE(ScanFolderId, Pattern COLLATE NOCASE)
                    );

                    CREATE TABLE IF NOT EXISTS RomGameExtras (
                        GameCopyId INTEGER PRIMARY KEY REFERENCES GameCopies(Id) ON DELETE CASCADE,
                        OverrideEmulatorProfileId INTEGER REFERENCES EmulatorProfiles(Id) ON DELETE SET NULL,
                        OverrideArguments TEXT NOT NULL DEFAULT '',
                        ManualPdfPath TEXT NOT NULL DEFAULT '',
                        VideoSnapPath TEXT NOT NULL DEFAULT '',
                        BezelPath TEXT NOT NULL DEFAULT '',
                        ShaderPresetPath TEXT NOT NULL DEFAULT '',
                        PreferredDiscNumber INTEGER,
                        UpdatedAtUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS BiosVerificationCache (
                        SystemKey TEXT NOT NULL,
                        FileName TEXT NOT NULL,
                        ExpectedMd5 TEXT NOT NULL,
                        FoundPath TEXT NOT NULL DEFAULT '',
                        ActualMd5 TEXT NOT NULL DEFAULT '',
                        Status TEXT NOT NULL DEFAULT 'Missing',
                        CheckedAtUtc TEXT NOT NULL,
                        PRIMARY KEY (SystemKey, FileName COLLATE NOCASE)
                    );

                    CREATE TABLE IF NOT EXISTS UserDatSources (
                        Id INTEGER PRIMARY KEY AUTOINCREMENT,
                        SystemKey TEXT NOT NULL,
                        FilePath TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        Format TEXT NOT NULL DEFAULT 'LogiqxXml',
                        EntryCount INTEGER NOT NULL DEFAULT 0,
                        ImportedAtUtc TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS UserDatEntries (
                        DatSourceId INTEGER NOT NULL REFERENCES UserDatSources(Id) ON DELETE CASCADE,
                        SystemKey TEXT NOT NULL,
                        RomName TEXT NOT NULL,
                        Title TEXT NOT NULL,
                        Crc32 TEXT NOT NULL DEFAULT '',
                        Md5 TEXT NOT NULL DEFAULT '',
                        Sha1 TEXT NOT NULL DEFAULT '',
                        IsBios INTEGER NOT NULL DEFAULT 0 CHECK(IsBios IN (0,1)),
                        IsClone INTEGER NOT NULL DEFAULT 0 CHECK(IsClone IN (0,1)),
                        IsWorking INTEGER NOT NULL DEFAULT 1 CHECK(IsWorking IN (0,1)),
                        ParentName TEXT NOT NULL DEFAULT ''
                    );

                    CREATE INDEX IF NOT EXISTS IX_RomDiscEntries_Copy ON RomDiscEntries(GameCopyId, DiscNumber);
                    CREATE INDEX IF NOT EXISTS IX_RomFolderExclusions_Folder ON RomFolderExclusions(ScanFolderId);
                    CREATE INDEX IF NOT EXISTS IX_UserDatEntries_Crc ON UserDatEntries(SystemKey, Crc32);
                    CREATE INDEX IF NOT EXISTS IX_UserDatEntries_Md5 ON UserDatEntries(SystemKey, Md5);
                    CREATE INDEX IF NOT EXISTS IX_UserDatEntries_RomName ON UserDatEntries(SystemKey, RomName COLLATE NOCASE);
                    PRAGMA user_version=48;
                    """;
                await emulationV48.ExecuteNonQueryAsync(ct);
            }
            if (version < 49)
            {
                await using var metadataSources = Command(connection, transaction);
                metadataSources.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('GameMetadataFields') WHERE name='ProviderKey');";
                if (Convert.ToInt32(await metadataSources.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                {
                    metadataSources.CommandText = """
                    DROP INDEX IF EXISTS IX_GameMetadataFields_Source;
                    ALTER TABLE GameMetadataFields RENAME TO GameMetadataFields_v48;
                    CREATE TABLE GameMetadataFields (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Field TEXT NOT NULL CHECK(Field IN ('Description','ReleaseDate','Genres','Developers','Publishers','UserRating','ProviderRating')),
                        Value TEXT,
                        Source TEXT NOT NULL,
                        ProviderId TEXT,
                        ObservedAtUtc TEXT,
                        IsManualOverride INTEGER NOT NULL DEFAULT 0 CHECK(IsManualOverride IN (0,1)),
                        ProviderKey TEXT,
                        PinnedProvider TEXT,
                        PRIMARY KEY(GameId,Field));
                    INSERT INTO GameMetadataFields(GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride)
                        SELECT GameId,Field,Value,Source,ProviderId,ObservedAtUtc,IsManualOverride FROM GameMetadataFields_v48;
                    DROP TABLE GameMetadataFields_v48;
                    CREATE INDEX IX_GameMetadataFields_Source ON GameMetadataFields(Source,ProviderId);
                    """;
                    await metadataSources.ExecuteNonQueryAsync(ct);
                }
                metadataSources.CommandText = "SELECT EXISTS(SELECT 1 FROM pragma_table_info('GameMetadataMedia') WHERE name='ProviderKey');";
                if (Convert.ToInt32(await metadataSources.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) == 0)
                {
                    metadataSources.CommandText = """
                    DROP INDEX IF EXISTS IX_GameMetadataMedia_Source;
                    ALTER TABLE GameMetadataMedia RENAME TO GameMetadataMedia_v48;
                    CREATE TABLE GameMetadataMedia (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Role TEXT NOT NULL CHECK(Role IN ('Cover','Background','Icon','Logo')),
                        LocalPath TEXT NOT NULL,
                        Source TEXT NOT NULL,
                        ProviderUrl TEXT,
                        IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN (0,1)),
                        UpdatedAtUtc TEXT NOT NULL,
                        FocusX REAL NOT NULL DEFAULT 0.5 CHECK(FocusX BETWEEN 0 AND 1),
                        FocusY REAL NOT NULL DEFAULT 0.5 CHECK(FocusY BETWEEN 0 AND 1),
                        Zoom REAL NOT NULL DEFAULT 1.0 CHECK(Zoom BETWEEN 1 AND 3),
                        Scrim REAL NOT NULL DEFAULT 0.35 CHECK(Scrim BETWEEN 0 AND 0.8),
                        ProviderKey TEXT,
                        ProviderId TEXT,
                        PinnedProvider TEXT,
                        PRIMARY KEY(GameId,Role));
                    INSERT INTO GameMetadataMedia(GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim)
                        SELECT GameId,Role,LocalPath,Source,ProviderUrl,IsManual,UpdatedAtUtc,FocusX,FocusY,Zoom,Scrim FROM GameMetadataMedia_v48;
                    DROP TABLE GameMetadataMedia_v48;
                    CREATE INDEX IX_GameMetadataMedia_Source ON GameMetadataMedia(Source,Role);
                    """;
                    await metadataSources.ExecuteNonQueryAsync(ct);
                }
                metadataSources.CommandText = """
                    CREATE TABLE IF NOT EXISTS GameMetadataAssociations (
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        Provider TEXT NOT NULL COLLATE NOCASE,
                        ExternalId TEXT NOT NULL,
                        ApprovedAtUtc TEXT NOT NULL,
                        GameCopyId INTEGER REFERENCES GameCopies(Id) ON DELETE SET NULL,
                        PRIMARY KEY(GameId,Provider));
                    INSERT OR IGNORE INTO GameMetadataAssociations(GameId,Provider,ExternalId,ApprovedAtUtc)
                        SELECT GameId,AssociatedProvider,AssociatedExternalId,AssociationApprovedAtUtc FROM GameMetadata
                        WHERE AssociatedProvider IS NOT NULL AND AssociatedExternalId IS NOT NULL AND AssociationApprovedAtUtc IS NOT NULL;
                    CREATE TABLE IF NOT EXISTS GameMetadataBatchUndo (
                        BatchId TEXT NOT NULL,
                        GameId INTEGER NOT NULL REFERENCES Games(Id) ON DELETE CASCADE,
                        AppliedRevision INTEGER NOT NULL,
                        FieldsJson TEXT NOT NULL,
                        ImagesJson TEXT NOT NULL,
                        CoverBefore TEXT,
                        CoverAfter TEXT,
                        CreatedAtUtc TEXT NOT NULL,
                        PRIMARY KEY(BatchId,GameId));
                    PRAGMA user_version=49;
                    """;
                await metadataSources.ExecuteNonQueryAsync(ct);
            }
            if (version < 50)
            {
                await using var emulationV50 = Command(connection, transaction);
                emulationV50.CommandText = """
                    CREATE INDEX IF NOT EXISTS IX_UserDatEntries_Sha1 ON UserDatEntries(SystemKey, Sha1);
                    PRAGMA user_version=50;
                    """;
                await emulationV50.ExecuteNonQueryAsync(ct);
            }
            if (version < 51)
            {
                await AddColumnIfMissingAsync(connection, transaction, "FriendPeople", "CustomAvatarPath", "TEXT", ct);
                await using var friendsV51 = Command(connection, transaction);
                friendsV51.CommandText = "PRAGMA user_version=51;";
                await friendsV51.ExecuteNonQueryAsync(ct);
            }
            transaction.Commit();
        }
        finally { gate.Release(); }
    }

    // Notification choices belong to each local profile (ProfilePreferencePolicy). The shared values written before
    // version 30 are copied into every profile that has no value of its own, then removed so reads never fall back to them.
    internal static async Task MoveNotificationPreferencesToProfilesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        await using var move = Command(connection, transaction);
        move.CommandText = """
            INSERT OR IGNORE INTO ProfilePreferences(ProfileId,Key,Value)
            SELECT p.Id, pref.Key, pref.Value FROM LocalProfiles p CROSS JOIN Preferences pref
            WHERE pref.Key LIKE 'notifications.%';
            DELETE FROM Preferences WHERE Key LIKE 'notifications.%';
            """;
        await move.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExpandDownloadTableAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, string oldConstraint, string newConstraint, CancellationToken ct, string? secondOld = null, string? secondNew = null)
    {
        await using var read = Command(connection, transaction);
        read.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name=$name;";
        read.Parameters.AddWithValue("$name", table);
        var sql = (string?)await read.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No se encontró la tabla de descargas.");
        if (!sql.Contains(oldConstraint, StringComparison.Ordinal) || secondOld is not null && !sql.Contains(secondOld, StringComparison.Ordinal))
            throw new InvalidOperationException("El esquema de descargas no coincide con la versión esperada.");
        var temporary = table + "_v19";
        var quotedPrefix = "CREATE TABLE \"" + table + "\"";
        var plainPrefix = "CREATE TABLE " + table;
        var prefix = sql.StartsWith(quotedPrefix, StringComparison.Ordinal) ? quotedPrefix : plainPrefix;
        if (!sql.StartsWith(prefix + " ", StringComparison.Ordinal) && !sql.StartsWith(prefix + "(", StringComparison.Ordinal))
            throw new InvalidOperationException("El nombre de la tabla de descargas no coincide con el esquema esperado.");
        sql = "CREATE TABLE " + temporary + sql[prefix.Length..];
        sql = sql.Replace(oldConstraint, newConstraint, StringComparison.Ordinal);
        if (secondOld is not null) sql = sql.Replace(secondOld, secondNew!, StringComparison.Ordinal);
        await using var rebuild = Command(connection, transaction);
        rebuild.CommandText = $"{sql}; INSERT INTO {temporary} SELECT * FROM {table}; DROP TABLE {table}; ALTER TABLE {temporary} RENAME TO {table};";
        await rebuild.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection connection, SqliteTransaction transaction,
        string sql, CancellationToken ct)
    {
        await using var command = Command(connection, transaction);
        command.CommandText = sql;
        return (string?)await command.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("No se pudo crear el perfil local inicial.");
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction transaction)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; return command;
    }

    private static async Task AddColumnIfMissingAsync(SqliteConnection connection, SqliteTransaction transaction,
        string table, string column, string definition, CancellationToken ct)
    {
        await using var check = Command(connection, transaction);
        check.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name=$col;";
        check.Parameters.AddWithValue("$col", column);
        if (Convert.ToInt64(await check.ExecuteScalarAsync(ct)) > 0) return;
        await using var alter = Command(connection, transaction);
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(ct);
    }
}
