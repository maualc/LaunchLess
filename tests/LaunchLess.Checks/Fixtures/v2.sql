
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
                
ALTER TABLE PlaySessions ADD COLUMN GameCopyId INTEGER REFERENCES GameCopies(Id);
PRAGMA user_version=2;
