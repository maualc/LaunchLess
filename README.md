# LauncherLess

LauncherLess is a Windows game library that brings games from storefronts, local folders, and emulators together in one place.

## Development status

The `0.5.0-alpha.4` preview includes local-library management, Steam library/playtime/achievements, installed-game discovery for Epic Games and GOG, and per-game emulator launch settings. A successful Steam sync opens the library and clears its filters so imported games are immediately visible. The library and profile queries load game recency correctly, and startup keeps database errors visible instead of presenting an empty-library state. Epic games start through the Epic Games Launcher; installed GOG games start through their primary local launch task. Emulator games pair a ROM file with an emulator executable and argument template. The Steam API key is protected for the current Windows user. RetroAchievements, full Epic/GOG account libraries and achievements, EA, Rockstar, and store offers remain planned for later versions.

## Requirements

- Windows 10 22H2 or Windows 11
- .NET 10 SDK for development

## Run

```powershell
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The library is stored under `%LocalAppData%\LauncherLess`.

## Build the Windows installer

Install Inno Setup 6 once, then run `.\build-installer.ps1` from PowerShell. The script publishes the self-contained x64 app for Windows 10/11 and creates `artifacts\installer\LauncherLess-Setup-0.5.0-alpha.4.exe`. The installer is per-user and does not require administrator access. Uninstalling the app leaves the local library and its database under `%LocalAppData%\LauncherLess`.

The alpha installer is not code-signed, so Windows may show an unknown-publisher notice when it is downloaded or opened.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the local data model, connector flow, and planned provider boundaries.

## Steam

Open **Tiendas** and enter the numeric SteamID64 plus a Steam Web API key. LauncherLess stores the key encrypted with Windows DPAPI for the current user. Steam must expose the profile's game details for library and playtime import. Importing the library refreshes owned games, playtime, last-played dates, and Steam's game icons. Achievement definitions and unlocks are synchronized per game from its **Logros** tab. The API does not provide historical play sessions, so the activity chart continues to count sessions launched from LauncherLess. When an exact game title already exists once, Steam is grouped as another launch source and its hours are added to that game's total.

The connection uses Steam's [GetOwnedGames API](https://partner.steamgames.com/doc/webapi/iplayerservice) and [achievement APIs](https://partner.steamgames.com/doc/webapi/ISteamUserStats?l=spanish). A private profile, a game without published achievements, or a Steam API failure may prevent some data from appearing.

## Epic Games and GOG

Open **Tiendas** and choose **Buscar juegos instalados**. Epic Games titles are found from the launcher's local `.item` manifests and launched using its `com.epicgames.launcher` protocol. GOG titles are found from Windows uninstall entries plus each game's `goggame-<id>.info` primary launch task. Imports are local and repeatable; exact, unambiguous title matches join an existing game. This version does not import uninstalled entitlements, provider playtime, or achievements for Epic/GOG. Epic is launched by its client and its session time is not tracked locally; direct GOG game launches are tracked.

## Emulators

Choose **Juego emulado** in **Añadir juego** or **Editar juego**, enter its platform, emulator `.exe`, and ROM file, then set the emulator arguments. Use `{rom}` where the ROM path should appear; if omitted, LauncherLess appends it. The selected emulator process is tracked as a local play session. Emulator presets shared across games and RetroAchievements are planned for a later phase.

## Planned releases

| Phase | Version | Delivery |
|---|---|---|
| Base and integration feasibility | 0.1.0-dev.1 | App foundation, local persistence, build pipeline, and provider spikes |
| Local library | 0.2.0-alpha.1 | Local games, collections, launching, sessions, and profile |
| Steam | 0.3.0-alpha.1 | Steam library, playtime, and per-game achievements |
| Epic and GOG | 0.4.0-alpha.1 | Installed-game discovery, launch actions, and grouping with existing titles |
| Emulation alpha | 0.5.0-alpha.4 | Per-game emulator executable, ROM path, arguments, platform, visible Steam sync results, and working library/profile reads |
| Emulation and public beta | 0.5.0-beta.1 | Reusable emulator presets, RetroAchievements feasibility, metadata improvements, and distribution packages |
| EA App, Rockstar, stable release | 1.0.0 | Verified integrations and stable distribution |
| Free games and discounts | 1.1.0 | Store discovery and offers |

Every phase will ship only capabilities that are verified for its providers. Store limitations remain visible in the app.
