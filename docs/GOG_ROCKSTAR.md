# GOG and Rockstar — 0.8.0-dev.1

> Historical capability and validation snapshot. The account import result below is dated 28 October 2026; later source changes, including the 0.11.7 audit work, are not covered. See [`../ARCHITECTURE.md`](../ARCHITECTURE.md) for current code boundaries.

| Provider | Account library | Playtime | Artwork | Launch | Achievements |
| --- | --- | --- | --- | --- | --- |
| GOG | Paginated acquired PC games | Account stats when exposed | Product cover | Local executable or Galaxy game view | Pending |
| Rockstar | Installed games only | Locally observed game process | Existing/manual cover | Official launcher with installation directory | Pending |

EA is deferred at the user's request. Its experimental connector, sign-in flow, scan and source filter are excluded from this delivery. No EA inventory was saved during validation.

## Implementation

`StoreAccountWindow` hosts the official HTTPS GOG form in WebView2. The dedicated browser profile is under `%LocalAppData%\LauncherLess\WebProfiles\GOG`. Only GOG-domain cookies are copied to a temporary non-redirecting HTTP client. Passwords, cookies and raw responses are never written to application logs. **Cambiar cuenta** clears only this browser profile's browsing data; imported games are retained.

After login, **Importar biblioteca** reads a complete paginated inventory. `AccountLibraryClient` validates account identity, page totals and unique game identifiers, bounds responses and supports cancellation. Optional statistics failures leave the inventory usable. Missing hours remain unknown or cached; they are not represented as freshly verified zeroes. These compatibility endpoints are not a guaranteed public API.

`LibraryStore.ApplyAccountLibraryAsync` applies the snapshot transactionally through existing schema-v4 account/ownership tables. One exact case-insensitive title match links the new copy to an existing game; ambiguous matches remain separate. GOG IDs identify copies. Organization, achievements, local executable paths and missing-game history are retained.

Counters are scoped to account/copy. Missing counters reuse only that account's previous observation and become stale. Local GOG sessions remain in activity history but their duration is excluded from totals when a remote counter is available/stale, avoiding duplicate time. New remote time appears after synchronization.

Rockstar discovery requires a known launcher uninstall identifier plus an existing game executable. Recognized layouts cover GTA V/Enhanced, Red Dead Redemption/2, L.A. Noire/VR, Max Payne 3, Bully and selected GTA classics/Definitive editions. Unknown IDs or missing executables are skipped. The launcher is resolved from its uninstall entry or standard locations; the installation directory is passed as a separate process argument. Session tracking waits for the actual game executable and never counts launcher uptime. Remote Rockstar ownership, hours and achievements are unavailable.

## Validation

- 129 deterministic checks, including GOG pagination, account-specific minute conversion, rejected incomplete/private responses, idempotency, account switching, aggregation, history preservation and avoiding duplicate local/remote time.
- Native WPF checks with 1,201 games: typing/deleting, favorites, scrolling, Steam/Epic/GOG/Rockstar filters and integrated window controls. Synthetic connection cards are rendered in light/dark appearance at 1080 and 1440 pixels.
- Live GOG import succeeded on 2026-10-28: 26 games, 22 new titles and four grouped copies; playtime was exposed for one game. SQLite backup preceded the real import.
- No live Rockstar launch or new achievement coverage is claimed.

Optional diagnostic: `dotnet run --project tests/LauncherLess.Checks -- --connect-store GOG`. It opens sign-in, backs up the real database before confirmed import and writes sanitized count/stage summaries under `artifacts/account-connections`. Ordinary checks use disposable databases.

## Sources

- [Playnite GOG account client](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/GogLibrary/Services/GogAccountClient.cs).
- [Playnite Rockstar integration](https://github.com/JosefNemec/PlayniteExtensions/blob/master/source/Libraries/RockstarLibrary/RockstarGamesLibrary.cs).
- [Microsoft WebView2 documentation](https://learn.microsoft.com/microsoft-edge/webview2/) and [official runtime](https://developer.microsoft.com/microsoft-edge/webview2/).

The implementation uses independent provider-neutral records and LauncherLess's existing model. It does not copy a third-party plugin or embed third-party client credentials.
