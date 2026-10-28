# LauncherLess technical architecture

## Current release: 0.8.0-dev.1

LauncherLess is a native Windows desktop app built with .NET 10, WPF/XAML, and MVVM. The UI lives in `MainWindow.xaml`; `MainViewModel` coordinates view state and commands; `LibraryStore` owns local SQLite persistence; and launchers/connectors live under `Services/`.

The library shell separates its persistent searchable game rail from home shelves and selected-game detail. `LibraryRecentlyPlayed` derives from the filtered visible library; profile rankings retain their total-library meaning. `GameArtworkResolver` prefers the Steam client's public artwork cache, falling back to Steam's artwork CDN, while user covers take precedence. `App.xaml` supplies shared native control templates and dynamic light/dark brushes. See `DESIGN.md` for the extracted visual tokens and `docs/STEAM_INTERFACE_STUDY.md` for reference evidence.

The database is stored at `%LocalAppData%\LauncherLess\library.db`. LauncherLess has no hosted account service; provider account sessions and ownership are local. The current schema is v3:

| Table | Purpose |
|---|---|
| `Games` | Canonical game record, artwork, tags, favorite and hidden state |
| `GameCopies` | Launch target and provider identity for each local or store copy |
| `PlaySessions` | LauncherLess-tracked sessions, attributed to a game copy |
| `GameAchievements` | Achievement definitions and unlock state per provider copy |
| `Collections`, `GameCollections` | User-created library groups |
| `Preferences` | Appearance and encrypted Steam credential material |
| `ProviderAccounts`, `ProviderSessions` | Active Epic account, last successful sync and DPAPI-protected renewable session |
| `GameCopyOwnership` | Account/copy ownership observations and authoritative account-specific time |
| `ProviderSyncRuns` | Completed/interrupted synchronization state |

Existing 0.2 databases gain `GameCopies` and the `PlaySessions.GameCopyId` link during startup. Session history is attached to the local copy when the schema is upgraded.

`DatabaseMigrations` reads `PRAGMA user_version`, backs up existing databases with SQLite's backup API, and migrates transactionally. Reopening does not repeat migration; newer unsupported schemas are rejected. A failed transition rolls back. v3 retains legacy copy IDs and adds provider identities, install state, media paths and time freshness. SQLite backup, migration rollback and concurrent initialization are covered by checks.

## Store copies, playtime, and grouping

One `Games` row is the local view of a title. Each `GameCopies` row records where it can be launched, its external store ID, imported playtime, and most recent play date. The details pane exposes the available copies so the user can choose a local executable or a Steam launch URI.

The displayed total is the sum of LauncherLess-recorded sessions and provider playtime for all copies. Launching a local executable creates a session; launching through Steam delegates to Steam and relies on the next provider sync for its authoritative time. The activity chart and session counts only include sessions LauncherLess observed; store APIs do not reconstruct historical sessions.

When importing a provider library, an exact title match is linked to an existing canonical game only if there is one unambiguous match. Otherwise the import creates a separate game row. This avoids merging editions based on approximate names. A later library version can add a review screen for ambiguous matches and explicit merge/split actions.

The profile counts achievements across imported copies. A game is counted as platinum when one copy has a non-empty complete achievement set and every achievement in that set is unlocked. Each store's achievement set remains separate.

## Steam connector

The Steam connector uses the public HTTPS Web API host and requests `IPlayerService/GetOwnedGames` for owned games, playtime, last-played date, and icon hashes. The request uses the service interface's `input_json` parameter. The profile must expose game details for the API to return its library. Steam's API key is protected with Windows DPAPI under the current user and sent to Steam only when the user starts a sync. The SteamID64 is stored locally alongside the protected key.

Achievement synchronization is on demand from a game's **Logros** tab. It combines `ISteamUserStats/GetSchemaForGame` with `GetPlayerAchievements`, then stores the full achievement set and unlock timestamps per Steam copy. This avoids issuing one or more API requests for every title during library import. Games without a public or published achievement set can have no importable achievements.

Steam provides small app icons in `GetOwnedGames`, not full poster artwork. Imported games use those icons in compact library/profile rows until the user supplies a local cover. A private game-details setting, unavailable network, or Steam API errors remain visible as connector status rather than being treated as an empty successful result.

## Epic account connector

`EpicAuthenticationService` opens official browser sign-in and code pages. `EpicApiClient` exchanges the code, validates account identity and follows library cursors. Its launcher compatibility client is separately documented in the research; it is not an EOS-owned-games API. The user completes credentials and extra factors in Epic. `EpicSessionManager` serializes refresh, persists rotated renewable material with DPAPI CurrentUser, and keeps access tokens in memory. The optional local validation bootstrap is adopted once by fingerprint and starts an initial sync; it is not a production credential exchange through chat.

`EpicLibrarySyncService` reads the complete inventory before publishing ownership, classifies catalog entries, reconciles local installations, and commits an account-specific snapshot. Complete identity is namespace/catalog/artifact; legacy artifact matches are upgraded only when unambiguous. Incomplete inventory or suspicious empty results preserve ownership. Missing catalog metadata leaves a task pending rather than removing existing copies. Account switches retain historical ownership and restore that account's own known counter. Disconnecting clears renewable credentials without deleting games or organization.

Metadata/media enrichment follows inventory. Catalog entries have a 24-hour cache; metadata and image concurrency are limited to three. Downloads have size, scheme, signature and decode checks, use no authorization headers, and write atomically. `GameArtworkResolver` respects manual covers before Epic cache and Steam alternatives. Time counters are validated nonnegative seconds keyed by artifact, replaced per account/copy, and never duplicated by local Epic sessions. Missing time differs from zero; stale known time is retained. Epic achievements and historical session reconstruction are outside this release.

GET requests retry transient failures up to three times with bounded backoff and `Retry-After`; POST code/refresh exchanges are never replayed automatically. Expired bearer responses trigger one serialized refresh. Cancellation before snapshot commit publishes no partial ownership; cancellation after commit reports that inventory is already stored. Authentication, permission, rate-limit, service, protocol and storage failures stay distinct. Rotating diagnostics contain whitelisted stages, operation GUID and error category only. See [delivery evidence](docs/EPIC_DELIVERY.md).

## Epic and GOG installation discovery

`EpicInstalledGameScanner` reads `.item` manifests and distinguishes a complete empty scan from an incomplete one. Only reliable scans clear missing installations. Installed Epic copies launch through the registered official launcher protocol; uninstalled copies open its library. GOG scans Windows uninstall registry views and reads `goggame-<id>.info` primary launch tasks. Repeated scans preserve identity and organization. Epic URI launches rely on provider time; direct GOG executable launches create local sessions. GOG account access is implemented separately through isolated WebView2 sign-in and provider JSON services; see [coverage and synchronization](docs/GOG_ROCKSTAR.md).

## Emulator copies

An emulator game is one canonical game with `Platform` set by the user and a `GameCopies` row whose store is `Emulador`. That row stores the ROM path as its external ID, the emulator `.exe` as its launch target, the argument template, and the emulator working directory. LauncherLess replaces `{rom}` with the quoted ROM path, starts the emulator, and associates a tracked local play session with the emulator copy. The form validates that both the executable and ROM exist. A shared emulator-preset catalog and RetroAchievements integration are still pending.

## Planned connector boundaries

- **Version pending, emulation:** add reusable emulator presets, ROM metadata/artwork lookup, and assess RetroAchievements as a separate optional provider because it has different account and achievement semantics.
- **1.0.0, connector hardening:** expand live-account verification of the GOG compatibility endpoints and Rockstar installation recognition. Rockstar remote ownership and achievements remain unavailable. Do not claim coverage that cannot be verified.
- **1.1.0, offers:** add read-only store catalog adapters separately from owned-library connectors. Persist source, region, currency, price, and observation time so stale offers can be identified.

Future store adapters should return provider-neutral game-copy and achievement records. `LibraryStore` remains responsible for grouping and aggregation, while each adapter owns its own credentials, remote API requests, rate limits, and capability reporting.

## Build and run

```powershell
dotnet build LauncherLess.slnx --configuration Debug
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The desktop project targets Windows 10/11 x64 and uses a self-contained single-file publish configuration for release packaging.
