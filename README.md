# LauncherLess

LauncherLess is a Windows game library that brings games from storefronts, local folders, and emulators together in one place.

## Development status

Version `0.12.1` redesigns the install setup and Downloads screens, adds scheduled downloads and live activity metrics, and integrates an in-app uninstall confirmation. See [release notes](docs/RELEASE_NOTES_0.12.1.md).

Version `0.12.0` adds local library integrations for Amazon Games, EA app, Ubisoft Connect and Rockstar Games, improves storefront browsing and library identity handling, and refines game metadata and Console controls. See [release notes](docs/RELEASE_NOTES_0.12.0.md).

Version `0.11.8` improves Epic and GOG downloads, Library sizing, Console backgrounds and navigation, language-aware selectors, monitor names, and the Profile and game and offer detail screens. See [release notes](docs/RELEASE_NOTES_0.11.8.md).

Version `0.11.7` adds three continuously looping Console backgrounds, defaults to black waves, and saves the chosen background in Console settings. It also fixes missing English interface translations. See [release notes](docs/RELEASE_NOTES_0.11.7.md).

Version `0.11.6` removes the horizontal scroll bar from Console home, restores game actions on the three-dot menu, fixes the Cross/Circle confirm and back controls, and aligns the top navigation across screens. See [release notes](docs/RELEASE_NOTES_0.11.6.md).

Version `0.11.5` fixes Console navigation and game actions, moves achievement paging out of the scroll area, improves browser controls and pointer interaction, and shows synchronization progress percentages. See [release notes](docs/RELEASE_NOTES_0.11.5.md).

Version `0.11.4` adds a subtle starfield with occasional shooting stars to secondary Console screens and improves shared storefront sessions and sign-in recovery. See [release notes](docs/RELEASE_NOTES_0.11.4.md).

Version `0.11.3` renames controller mode to Console mode, adds an adaptive library and inline search, improves cover selection and storefront loading, and simplifies desktop navigation. See [release notes](docs/RELEASE_NOTES_0.11.3.md).

Version `0.11.2` fixes controller navigation and a crash when a download appears. It also adds storefront browser icons and limits app languages to English and Spanish. See [release notes](docs/RELEASE_NOTES_0.11.2.md).

Version `0.11.1` fixes startup failures and GOG profile deadlocks, improves offer matching and library responsiveness, and excludes download-engine credentials from backups. See [release notes](docs/RELEASE_NOTES_0.11.1.md).

Version `0.11.0` adds integrated Epic Games and GOG downloads with a persistent queue for installing, updating, repairing, pausing, resuming and retrying games. It bundles Legendary and gogdl, reuses the connected Epic session, and adds a separate GOG sign-in flow. English is the default app language, with Spanish available in Settings. This release also includes faster library loading, shared storefront sessions and controller browser navigation improvements from `0.10.10`.

## Requirements

- Windows 10 22H2 or Windows 11
- .NET 10 SDK for development
- Microsoft Edge WebView2 Runtime for Steam, Epic and GOG sign-in windows and the controller-mode browser

## Run

```powershell
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The library is stored under `%LocalAppData%\LauncherLess`.

Open **Biblioteca** or **Página principal** to browse covers. Search, favorites/hidden filters and collection filters stay in the left rail. The collection can be ordered by title, recent activity or playtime. Select a game to open its artwork header, launch-source chooser, achievements and organization tabs. Dark, light and system appearance remain available in **Ajustes**.

In controller mode, **Navegador** opens a browser with up to eight tabs. The left stick moves a virtual pointer inside the page without moving the Windows cursor, the right stick scrolls, **A** clicks, **LT/RT** changes tabs, **B** goes back, **X** switches between page and toolbar controls, and **Y** opens Google search or toggles keyboard shift. The on-screen keyboard appears when a page text field receives focus. Open tab URLs and the browser profile are kept under `%LocalAppData%\LauncherLess\WebProfiles\ControllerBrowser`; use the browser menu to clear cookies and browsing data. WebView2 permissions and browser-initiated downloads are blocked.

Games started through **Jugar** update local playtime every five seconds and on exit, including recognized child processes in the game directory. Closing LauncherLess saves the last observed interval without closing the game. See [local session tracking](docs/LOCAL_SESSION_TRACKING.md).

Keyboard shortcuts: **Ctrl+F** focuses library search; **F5** refreshes; **Alt+Left** returns to the library home.

## Build the Windows installer

Install Inno Setup 6 once, then run `.\build-installer.ps1` from PowerShell. The script reads Version from the desktop project, publishes the self-contained x64 app into per-run staging, creates a JSON manifest with payload sizes and SHA-256 hashes, and writes `artifacts\installer\LauncherLess-Setup-0.11.8.exe`. The installer is per-user and does not require administrator access. Install over the existing version; migration creates a consistent database backup under `%LocalAppData%\LauncherLess\Backups`. Uninstalling leaves the local library in place.

The installer is not code-signed, so Windows may show an unknown-publisher notice when it is downloaded or opened.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the local data model, connector flow, and planned provider boundaries.
The current interface tokens and component rules are in [DESIGN.md](DESIGN.md); the observed Steam reference and implementation mapping are recorded in [the interface study](docs/STEAM_INTERFACE_STUDY.md).
The delivered organization, background sync, settings and backup behavior is described in [the 0.9.0 implementation notes](docs/LIBRARY_MANAGEMENT_DELIVERY.md).

Global **Metadatos e imágenes** tools live in **Ajustes**. Use **Editar** on a game for its information, local launch paths, metadata, artwork, collections and copies. The sidebar has collapsible Favorites, All and collection groups; right-click a game for its actions. Uninstall is enabled only for an installation with a verified native uninstall mechanism.

Profile activity can show 52 weeks, 14 days or 7 days, with time totals and the top three games for each interval. It uses sessions recorded by LauncherLess. A game earns one profile platinum when any supported copy has a verified, nonempty achievement set at 100%; official Epic awards and XP remain provider information.

## Integrated stores

**Tiendas** opens Steam, Epic Games and GOG inside LauncherLess on desktop and in controller mode. Official product links from **Ofertas** open here; links to intermediaries or other shops use the system browser. Back, forward, reload/stop, home and **Abrir fuera** are available. Pages, carts and popup windows stay alive when switching between desktop and controller mode; after restarting, each store opens its home page with its saved web session.

**Tiendas** is a browser for shopping with persistent web sessions. Library connections are managed only in **Conexiones**, using separate authentication windows and profiles. Browsing, signing out or changing accounts on a store website does not change or suspend library synchronization. Disconnecting a library account keeps games, history and the shopping session.

In controller mode, the left stick moves a virtual pointer, the right stick scrolls, **A** clicks, **X** changes between page and controls, **Y** opens the keyboard, and **LT/RT** changes stores. **B** closes the keyboard or popup first, then goes back; at the beginning of history it focuses the store selector. Purchase and free-game flows use the original store website, including embedded popup windows. **Inicio** recovers failed pages at the store home without automatically resubmitting a purchase. External-browser sessions are managed by that browser. Browser downloads and device permissions remain blocked.

### Integrated game downloads

Select an owned Epic or GOG copy and choose **Instalar** to use LauncherLess's download queue. The setup dialog lets you choose the install folder, language and operation, and checks estimated download size and free space. The **Descargas** section shows progress and supports pause, resume, cancel, retry, update, repair and uninstall. Queue state is kept across restarts. Epic uses the active Epic account; GOG uses its own sign-in flow. Steam downloads still use Steam. GOG's common redistributables are installed automatically, though some older games that require Galaxy-specific setup scripts may need the official client.

See [storefront implementation and validation](docs/INTEGRATED_STOREFRONTS.md) for architecture, checks and the account/MFA/payment scenarios still requiring live validation.

## Steam

Open **Conexiones** and sign in through Steam's official page, or use the advanced SteamID64 plus Web API key fields. The official-page flow checks that Steam Community is signed in to the same account and stores its session cookies encrypted with Windows DPAPI; this lets LauncherLess synchronize per-game achievements without requiring a separate API key. The key remains available as a documented fallback and is also encrypted for the current Windows user. Steam must expose the profile's game details for library and playtime import. Importing the library refreshes owned games, playtime, last-played dates, and Steam's game icons. Achievement definitions and unlocks are synchronized per game from its **Logros** tab. The API does not provide historical play sessions, so the activity chart continues to count sessions launched from LauncherLess. When an exact game title already exists once, Steam is grouped as another launch source and its hours are added to that game's total.

The connection uses Steam's [GetOwnedGames API](https://partner.steamgames.com/doc/webapi/iplayerservice) and, when configured, its [achievement APIs](https://partner.steamgames.com/doc/webapi/ISteamUserStats?l=spanish). The official-page achievement path reads the signed-in account's Steam Community game page because Steam's documented achievement endpoints require a Web API key. That page format is not a stable public API; if Steam changes it or withholds progress, LauncherLess reports the failure and keeps previously saved achievements. Game descriptions, release dates, genres, developers, publishers and available Metacritic ratings are also filled from Steam Store data during synchronization and when opening a game; manual edits are kept, and temporary store failures retry later. Covers and header artwork use Steam's game artwork when available. A private profile, a game without published achievements, or a Steam API failure may prevent some data from appearing.

## Epic Games

In **Conexiones → Epic Games**, choose **Conectar / cambiar cuenta** to open the authentication dialog. Supported federated providers open their own popup. Google requires the system browser: complete Epic authorization there, then paste its `authorizationCode` into the local dialog. **Acceso con código** opens that compatibility method directly. The validated account and inventory are imported without visiting **Tiendas**. Do not send authorization codes through chat.

The app imports the account's Windows games by default. **Importar nuevos juegos solo si están instalados** limits new entries; it does not remove previously imported games. Local `.item` manifests identify installations. An installed copy offers **Jugar**; an uninstalled copy offers **Abrir Epic**, where installation remains the official client's responsibility. Third-party-managed games retain their provider label. In controller mode, a non-installed Epic copy with complete product identifiers offers **Instalar en Epic** through the client's installer protocol; when those identifiers are unavailable, it opens the Epic library. Disconnecting keeps games and history; changing account preserves each acquisition's source.

**Sincronizar Epic** refreshes inventory, artwork and available playtime. Totals replace previous provider counters rather than being added repeatedly. Missing counters show **Sin datos**, while previously known counters survive temporary failures. Epic launches do not create a second local time counter. Store totals do not reconstruct historical sessions. Exact, unambiguous Windows title matches group copies with existing games and sum their known times.

Images are cached under `%LocalAppData%\LauncherLess\Media\Epic`; manual covers take precedence. Renewable sessions are DPAPI-encrypted; access tokens stay in memory. Bounded diagnostic logs under `%LocalAppData%\LauncherLess\Logs` contain operation stages and error categories, without account identifiers or token payloads. This compatibility connector uses Epic launcher services; EOS does not guarantee a universal account-library API. See [research](docs/EPIC_LIBRARY_RESEARCH.md) and [delivery evidence](docs/EPIC_DELIVERY.md).

## GOG and Rockstar

In **Conexiones**, choose **Conectar / sincronizar GOG**, sign in using the official GOG form in the authentication dialog, then press **Importar biblioteca**. Repeat this action to refresh the account library. GOG library authentication has a persistent profile separate from shopping. Google sign-in cannot complete inside this dialog; use the official GOG email/password method. Passwords and authentication payloads are never written to application diagnostics.

Choose **Buscar juegos instalados** to discover Epic, GOG and Rockstar installations. GOG reads `goggame-<id>.info`. Rockstar recognizes supported launcher uninstall identifiers and verifies the game executable before offering launch through the official launcher. Library filters display store names without a source prefix.

Remote counters replace older counters for the same account/copy. GOG local sessions remain in activity history but are not added a second time to an available remote counter. Missing remote hours appear as unavailable or cached, rather than a freshly verified zero. EA integration, GOG/Rockstar achievement import and Rockstar account-library import remain pending.

## Emulators

Choose **Juego emulado** in **Añadir juego** or **Editar juego**, enter its platform, emulator `.exe`, and ROM file, then set the emulator arguments. Use `{rom}` where the ROM path should appear; if omitted, LauncherLess appends it. The selected emulator process is tracked as a local play session. Emulator presets shared across games and RetroAchievements are planned for a later phase.

## Planned releases

| Phase | Version | Delivery |
|---|---|---|
| Base and integration feasibility | 0.1.0-dev.1 | App foundation, local persistence, build pipeline, and provider spikes |
| Local library | 0.2.0-alpha.1 | Local games, collections, launching, sessions, and profile |
| Steam | 0.3.0-alpha.1 | Steam library, playtime, and per-game achievements |
| Epic and GOG | 0.4.0-alpha.1 | Installed-game discovery, launch actions, and grouping with existing titles |
| Emulation alpha | 0.5.0-alpha.5 | Per-game emulator executable, ROM path, arguments, platform, visible Steam sync results, and working library/profile reads |
| Epic account access | 0.6.0-dev.1 | Verified account authorization, renewal and inventory pagination |
| Epic account library | 0.6.0-alpha.1 | Ownership, installation reconciliation and versioned database migration |
| Epic media and playtime | 0.6.0-alpha.2 | Cached artwork and authoritative counters per account/copy |
| Epic connector beta | 0.6.0-beta.1 | Recovery, cancellation, retries, verification and Windows installer |
| Emulation improvements | Version pending | Reusable emulator presets, ROM metadata and artwork lookup, and RetroAchievements feasibility |
| GOG account library and Rockstar local discovery | 0.8.0-dev.2 | Initial compatibility connectors; live account validation required |
| Duplicate suggestions and manual grouping/splitting | 0.9.0-alpha.1 | Conservative suggestions, merge and split copies with sessions preserved |
| Background sync queue | 0.9.0-alpha.2 | Persisted Steam/Epic library sync; daily recent and weekly full achievement scans; tray controls |
| Local settings | 0.9.0-alpha.3 | Accent, theme, cover size, density, library sections, startup and sync preferences |
| Full backup and replace restore | 0.9.0-beta.1 | Versioned `.llbackup`, integrity verification, local credential redaction, rollback and recovery backup |
| Merge restore | 0.9.0-beta.2 | Conflict preview and idempotent merge by stable IDs or provider copy identity |
| Connector hardening and stable release | 1.0.0 | Broader provider verification and stable distribution |
| Free games and discounts | 0.10.2 preview | Steam and Epic store offers, GamerPower giveaways, IsThereAnyDeal shops, GOG catalog discounts, public GMG and Humble feeds, resumable cached catalogs, saved filters and paginated browsing, opt-in alerts, and manual game links |

### Planned improvements

These proposals have no release version assigned yet. Provider capabilities and unsupported data must remain explicit; remote save synchronization follows local save management.

See [metadata, artwork and offline synchronization](docs/METADATA_AND_OFFLINE_SYNC.md).

- [x] **Enriched game metadata and batch media management:** Automatically import available descriptions, release dates, genres, developers and publishers from Steam; search and review optional IGDB data per game, with source attribution and manual metadata and artwork editing for multiple games.
- [ ] **Game progress and saved filters:** Add user-defined backlog/completion states and reusable filter presets or smart collections, separate from provider achievement progress.
- [ ] **Local save management:** Configure save paths per game, create versioned local snapshots, restore a chosen version and apply a retention limit.
- [ ] **Cloud save synchronization:** After local save management, assess provider-specific support for manual or automatic sync, with clear conflict states and confirmation before overwriting local or remote saves.
- [x] **Fullscreen controller mode:** A PS5-inspired recent row, compatible-game library, foreground-gated SDL3 input, visible focus, on-screen search keyboard and shared saved filters. Steam/Epic feature imports and publisher-verified identities identify compatible copies. Unknown/unsupported copies are excluded; partial support is included with its limitations and can be filtered out. Physical-controller acceptance remains pending. See the [implementation plan](docs/CONTROLLER_MODE_PLAN.md).
- [ ] **Provider connector contracts and expansion:** Define provider-neutral capabilities for library, install state, playtime, artwork and achievements; add storefront adapters one at a time after validating their data and access. Amazon Games is a candidate; EA remains deferred.
- [x] **Offline-aware background sync:** Detect connectivity loss, pause provider sync safely, resume when online and publish clear queue progress and status.
- [x] **Free games, discounts, and price alerts:** Cache complete provider snapshots; use a user-supplied IsThereAnyDeal key encrypted with Windows DPAPI; request prices in batches of up to 200; establish the first price silently; notify only when a sampled price crosses the exact-currency target. Manual offer links never merge or rewrite library identity. The controller view includes only linked discounts for confirmed compatible games. See [IsThereAnyDeal API documentation](https://github.com/IsThereAnyDeal/API/blob/master/dist/openapi.yaml).

Every phase will ship only capabilities that are verified for its providers. Store limitations remain visible in the app.

The previous achievement build was `0.7.0-dev.6`. Live validation checked 406 Epic scopes, with complete progress for 19 and 196 unlocked achievements; no official platinum award was exposed. After game details were made public, the Steam sample read nine complete achievement snapshots and 179 unlocks successfully. The app distinguishes private-statistics responses from rejected keys and retains cached progress. A completed schema without achievements avoids unnecessary player-stat requests. See [the latest validation](docs/ACHIEVEMENTS_VALIDATION_2026-10-28.md), [initial delivery evidence](docs/ACHIEVEMENTS_DELIVERY.md) and [the implementation plan](docs/ACHIEVEMENTS_IMPLEMENTATION_PLAN.md).

## Checks

Run `dotnet run --project tests/LauncherLess.Checks --configuration Release` for the deterministic suite, `dotnet run --project tests/LauncherLess.Checks --configuration Release -- --offers` for offer and price-alert checks, `dotnet run --project tests/LauncherLess.Checks --configuration Release -- --controller` for WPF controller-mode checks, and `dotnet run --project tests/LauncherLess.Checks --configuration Release -- --storefronts` for the integrated-store WebView2 checks. The checks use synthetic HTTP and disposable databases. The latest account diagnostic and explicit maintenance-import commands are documented in [the achievement validation report](docs/ACHIEVEMENTS_VALIDATION_2026-10-28.md). Native WPF interaction checks are documented in [SEARCH_PERFORMANCE.md](docs/SEARCH_PERFORMANCE.md).
