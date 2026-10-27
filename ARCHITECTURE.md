# LauncherLess technical architecture

## Current release: 0.5.0-alpha.5

LauncherLess is a native Windows desktop app built with .NET 10, WPF/XAML, and MVVM. The UI lives in `MainWindow.xaml`; `MainViewModel` coordinates view state and commands; `LibraryStore` owns local SQLite persistence; and launchers/connectors live under `Services/`.

The library shell separates its persistent searchable game rail from home shelves and selected-game detail. `LibraryRecentlyPlayed` derives from the filtered visible library; profile rankings retain their total-library meaning. `GameArtworkResolver` prefers the Steam client's public artwork cache, falling back to Steam's artwork CDN, while user covers take precedence. `App.xaml` supplies shared native control templates and dynamic light/dark brushes. See `DESIGN.md` for the extracted visual tokens and `docs/STEAM_INTERFACE_STUDY.md` for reference evidence.

The database is stored at `%LocalAppData%\LauncherLess\library.db`. It has no account or cloud service. The current schema is:

| Table | Purpose |
|---|---|
| `Games` | Canonical game record, artwork, tags, favorite and hidden state |
| `GameCopies` | Launch target and provider identity for each local or store copy |
| `PlaySessions` | LauncherLess-tracked sessions, attributed to a game copy |
| `GameAchievements` | Achievement definitions and unlock state per provider copy |
| `Collections`, `GameCollections` | User-created library groups |
| `Preferences` | Appearance and encrypted Steam credential material |

Existing 0.2 databases gain `GameCopies` and the `PlaySessions.GameCopyId` link during startup. Session history is attached to the local copy when the schema is upgraded.

## Store copies, playtime, and grouping

One `Games` row is the local view of a title. Each `GameCopies` row records where it can be launched, its external store ID, imported playtime, and most recent play date. The details pane exposes the available copies so the user can choose a local executable or a Steam launch URI.

The displayed total is the sum of LauncherLess-recorded sessions and provider playtime for all copies. Launching a local executable creates a session; launching through Steam delegates to Steam and relies on the next provider sync for its authoritative time. The activity chart and session counts only include sessions LauncherLess observed; store APIs do not reconstruct historical sessions.

When importing a provider library, an exact title match is linked to an existing canonical game only if there is one unambiguous match. Otherwise the import creates a separate game row. This avoids merging editions based on approximate names. A later library version can add a review screen for ambiguous matches and explicit merge/split actions.

The profile counts achievements across imported copies. A game is counted as platinum when one copy has a non-empty complete achievement set and every achievement in that set is unlocked. Each store's achievement set remains separate.

## Steam connector

The Steam connector uses the public HTTPS Web API host and requests `IPlayerService/GetOwnedGames` for owned games, playtime, last-played date, and icon hashes. The request uses the service interface's `input_json` parameter. The profile must expose game details for the API to return its library. Steam's API key is protected with Windows DPAPI under the current user and sent to Steam only when the user starts a sync. The SteamID64 is stored locally alongside the protected key.

Achievement synchronization is on demand from a game's **Logros** tab. It combines `ISteamUserStats/GetSchemaForGame` with `GetPlayerAchievements`, then stores the full achievement set and unlock timestamps per Steam copy. This avoids issuing one or more API requests for every title during library import. Games without a public or published achievement set can have no importable achievements.

Steam provides small app icons in `GetOwnedGames`, not full poster artwork. Imported games use those icons in compact library/profile rows until the user supplies a local cover. A private game-details setting, unavailable network, or Steam API errors remain visible as connector status rather than being treated as an empty successful result.

## Epic Games and GOG installed-game discovery

These two adapters currently discover installed games locally and do not ask for account credentials. Epic scans its `.item` manifests under the launcher data directory, ignores incomplete installs, and launches through the Epic Games Launcher URI so the client can apply its authentication and launch rules. GOG scans the current user's and machine's Windows uninstall registry views, validates the game ID and install directory, then reads the matching `goggame-<id>.info` file and starts its primary play task. The scanner skips incomplete or malformed entries instead of failing the full import.

Repeated scans update the provider copy's launch path. New installed titles are grouped only when their title has one exact, unambiguous match. This local discovery does not reveal an account's uninstalled library, achievements, or store playtime. Epic URI launches are not counted as local sessions; GOG executable launches are. Provider-specific online library access and achievement support need separate authorization and API work.

The account-based Epic proposal is documented in [the Epic library research](docs/EPIC_LIBRARY_RESEARCH.md). It compares the inspected Playnite connector, LaunchBox's documented account import and Legendary, and proposes authenticated inventory pagination, account ownership, installed-game reconciliation and optional metadata/playtime capabilities for the 0.6.0 connector sequence. These are planned capabilities; the current release still imports installed Epic games only.

## Emulator copies

An emulator game is one canonical game with `Platform` set by the user and a `GameCopies` row whose store is `Emulador`. That row stores the ROM path as its external ID, the emulator `.exe` as its launch target, the argument template, and the emulator working directory. LauncherLess replaces `{rom}` with the quoted ROM path, starts the emulator, and associates a tracked local play session with the emulator copy. The form validates that both the executable and ROM exist. A shared emulator-preset catalog and RetroAchievements integration are still pending.

## Planned connector boundaries

- **0.5.0-beta.1, emulation:** add reusable emulator presets, ROM metadata/artwork lookup, and assess RetroAchievements as a separate optional provider because it has different account and achievement semantics.
- **1.0.0, EA App and Rockstar:** prefer official launcher protocols and installed-game manifests when no supported public user-library API exists. Do not scrape authenticated web sessions or claim ownership/achievement coverage that cannot be verified.
- **1.1.0, offers:** add read-only store catalog adapters separately from owned-library connectors. Persist source, region, currency, price, and observation time so stale offers can be identified.

Future store adapters should return provider-neutral game-copy and achievement records. `LibraryStore` remains responsible for grouping and aggregation, while each adapter owns its own credentials, remote API requests, rate limits, and capability reporting.

## Build and run

```powershell
dotnet build LauncherLess.slnx --configuration Debug
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The desktop project targets Windows 10/11 x64 and uses a self-contained single-file publish configuration for release packaging.
