# Game metadata, artwork and offline synchronization

## Game metadata and artwork

LauncherLess stores metadata per game: description, release date, genres, developers, publishers, personal rating and provider rating. For Steam copies it automatically imports the available description, release date, genres, developers, publishers and Metacritic score from the store during library synchronization, then refreshes them on demand when a game is opened. Imports are cached and retried after a temporary failure; manual overrides take precedence over store refreshes. Clearing a field is an explicit edit. Store data does not replace the local game title or the user's personal rating.

IGDB lookup is optional and reviewed one game at a time before applying. It remains useful for games without Steam store data and for previewing additional provider fields. Manual metadata and artwork edits support multiple selected games. Each field or image can be kept, assigned or cleared, and the preview checks for changes made after it was prepared.

Artwork uses separate cover, background and icon roles. Local images are validated and copied into LauncherLess's media directory. Remote images are limited to IGDB's HTTPS image host and validated redirects. Manual images are included in library backups; remote artwork can be fetched again. IGDB credentials are supplied by each user, protected with Windows DPAPI for that user, and excluded from backups.

Metadata follows games when copies are grouped or split. Backup restore migrates older database schemas, retains manual metadata, and reports conflicts when merging different manual values.

## Offline synchronization

The Windows connectivity monitor observes network availability and address changes, and refreshes its state after the device resumes from sleep. It does not treat a provider's authentication, rate-limit or service error as proof that the whole device is offline.

When the network becomes unavailable, active provider jobs are cancelled and saved as pending while retaining the last successful run. After connectivity remains available for three seconds, pending jobs resume once if automatic synchronization is enabled and has not been manually paused. A **Sync now** request made offline remains pending until it runs or is cancelled. Manual pause is preserved across network changes and restarts.

## Storage and backup behavior

Metadata uses SQLite schema version 8. Short metadata writes share a library-operation gate with backup and restore so a prepared change cannot race a library replacement. Provider credentials are not part of a backup.
