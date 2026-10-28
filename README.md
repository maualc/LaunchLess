# LauncherLess

LauncherLess is a Windows game library that brings games from storefronts, local folders, and emulators together in one place.

## Development status

The `0.6.0-beta.1` preview adds an Epic account library, including owned games that are not installed, account-specific playtime when available, and cached covers/backgrounds. Its Steam-inspired interface includes top navigation, a searchable game list, shelves and game details with a launch-source chooser. Local games, Steam library/playtime/achievements, GOG installed-game discovery and per-game emulator settings remain available. Credentials use Windows DPAPI for the current user. Epic/GOG achievements, full GOG account libraries, RetroAchievements, EA, Rockstar and store offers remain planned.

## Requirements

- Windows 10 22H2 or Windows 11
- .NET 10 SDK for development

## Run

```powershell
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The library is stored under `%LocalAppData%\LauncherLess`.

Open **Biblioteca** or **Página principal** to browse covers. Search, favorites/hidden filters and collection filters stay in the left rail. The collection can be ordered by title, recent activity or playtime. Select a game to open its artwork header, launch-source chooser, achievements and organization tabs. Dark, light and system appearance remain available in **Ajustes**.

Keyboard shortcuts: **Ctrl+F** focuses library search; **F5** refreshes; **Alt+Left** returns to the library home.

## Build the Windows installer

Install Inno Setup 6 once, then run `.\build-installer.ps1` from PowerShell. The script publishes the self-contained x64 app for Windows 10/11 and creates `artifacts\installer\LauncherLess-Setup-0.6.0-beta.1.exe`. The installer is per-user and does not require administrator access. Install over the existing version; migration creates a consistent database backup under `%LocalAppData%\LauncherLess\Backups`. Uninstalling leaves the local library in place.

The preview installer is not code-signed, so Windows may show an unknown-publisher notice when it is downloaded or opened.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the local data model, connector flow, and planned provider boundaries.
The current interface tokens and component rules are in [DESIGN.md](DESIGN.md); the observed Steam reference and implementation mapping are recorded in [the interface study](docs/STEAM_INTERFACE_STUDY.md).

## Steam

Open **Conexiones** and enter the numeric SteamID64 plus a Steam Web API key. LauncherLess stores the key encrypted with Windows DPAPI for the current user. Steam must expose the profile's game details for library and playtime import. Importing the library refreshes owned games, playtime, last-played dates, and Steam's game icons. Achievement definitions and unlocks are synchronized per game from its **Logros** tab. The API does not provide historical play sessions, so the activity chart continues to count sessions launched from LauncherLess. When an exact game title already exists once, Steam is grouped as another launch source and its hours are added to that game's total.

The connection uses Steam's [GetOwnedGames API](https://partner.steamgames.com/doc/webapi/iplayerservice) and [achievement APIs](https://partner.steamgames.com/doc/webapi/ISteamUserStats?l=spanish). A private profile, a game without published achievements, or a Steam API failure may prevent some data from appearing.

## Epic Games

In **Conexiones → Epic Games**, choose **Conectar / cambiar cuenta**. Complete **1. Iniciar sesión** in the official browser flow, then **2. Obtener código**. Paste the authorization code or returned JSON into LauncherLess's local dialog. If the page returns `authorizationCode: null`, finish signing in first and obtain a fresh code. Do not send authorization codes through chat.

The app imports the account's Windows games by default. **Importar nuevos juegos solo si están instalados** limits new entries; it does not remove previously imported games. Local `.item` manifests identify installations. An installed copy offers **Jugar**; an uninstalled copy offers **Abrir Epic**, where installation remains the official client's responsibility. Third-party-managed games retain their provider label. Disconnecting keeps games and history; changing account preserves each acquisition's source.

**Sincronizar Epic** refreshes inventory, artwork and available playtime. Totals replace previous provider counters rather than being added repeatedly. Missing counters show **Sin datos**, while previously known counters survive temporary failures. Epic launches do not create a second local time counter. Store totals do not reconstruct historical sessions. Exact, unambiguous Windows title matches group copies with existing games and sum their known times.

Images are cached under `%LocalAppData%\LauncherLess\Media\Epic`; manual covers take precedence. Renewable sessions are DPAPI-encrypted; access tokens stay in memory. Bounded diagnostic logs under `%LocalAppData%\LauncherLess\Logs` contain operation stages and error categories, without account identifiers or token payloads. This compatibility connector uses Epic launcher services; EOS does not guarantee a universal account-library API. See [research](docs/EPIC_LIBRARY_RESEARCH.md) and [delivery evidence](docs/EPIC_DELIVERY.md).

## GOG installed games

Choose **Buscar juegos instalados** in **Conexiones**. GOG games are discovered from Windows uninstall entries and `goggame-<id>.info`, then launched directly with local session tracking. Full GOG account libraries and achievements remain pending. The same action refreshes Epic's local installation state independently of account synchronization.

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
| Emulation improvements | Version pending | Reusable emulator presets and RetroAchievements feasibility |
| EA App, Rockstar, stable release | 1.0.0 | Verified integrations and stable distribution |
| Free games and discounts | 1.1.0 | Store discovery and offers |

Every phase will ship only capabilities that are verified for its providers. Store limitations remain visible in the app.

The current achievement build is `0.7.0-dev.6`. Live validation checked 406 Epic scopes, with complete progress for 19 and 196 unlocked achievements; no official platinum award was exposed. After game details were made public, the Steam sample read nine complete achievement snapshots and 179 unlocks successfully. The app distinguishes private-statistics responses from rejected keys and retains cached progress. A completed schema without achievements avoids unnecessary player-stat requests. See [the latest validation](docs/ACHIEVEMENTS_VALIDATION_2026-10-28.md), [initial delivery evidence](docs/ACHIEVEMENTS_DELIVERY.md) and [the implementation plan](docs/ACHIEVEMENTS_IMPLEMENTATION_PLAN.md).

## Checks

Run `dotnet run --project tests/LauncherLess.Checks --configuration Release` for 115 deterministic checks using synthetic HTTP and disposable databases. The latest account diagnostic and explicit maintenance-import commands are documented in [the achievement validation report](docs/ACHIEVEMENTS_VALIDATION_2026-10-28.md). Native WPF interaction checks are documented in [SEARCH_PERFORMANCE.md](docs/SEARCH_PERFORMANCE.md).
