# LauncherLess

LauncherLess is a Windows game library that brings games from storefronts, local folders, and emulators together in one place.

## Development status

The `0.3.0-alpha.1` preview includes the local-library slice and the first Steam connection: import owned games and playtime, launch a Steam copy, and sync a game's achievements on demand. The Steam API key is protected for the current Windows user. Epic, GOG, EA, Rockstar, emulator profiles, and store offers remain planned for later versions.

## Requirements

- Windows 10 22H2 or Windows 11
- .NET 10 SDK for development

## Run

```powershell
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The library is stored under `%LocalAppData%\LauncherLess`.

See [ARCHITECTURE.md](ARCHITECTURE.md) for the local data model, connector flow, and planned provider boundaries.

## Steam

Open **Tiendas** and enter the numeric SteamID64 plus a Steam Web API key. LauncherLess stores the key encrypted with Windows DPAPI for the current user. Steam must expose the profile's game details for library and playtime import. Importing the library refreshes owned games, playtime, last-played dates, and Steam's game icons. Achievement definitions and unlocks are synchronized per game from its **Logros** tab. The API does not provide historical play sessions, so the activity chart continues to count sessions launched from LauncherLess. When an exact game title already exists once, Steam is grouped as another launch source and its hours are added to that game's total.

The connection uses Steam's [GetOwnedGames API](https://partner.steamgames.com/doc/webapi/iplayerservice) and [achievement APIs](https://partner.steamgames.com/doc/webapi/ISteamUserStats?l=spanish). A private profile, a game without published achievements, or a Steam API failure may prevent some data from appearing.

## Planned releases

| Phase | Version | Delivery |
|---|---|---|
| Base and integration feasibility | 0.1.0-dev.1 | App foundation, local persistence, build pipeline, and provider spikes |
| Local library | 0.2.0-alpha.1 | Local games, collections, launching, sessions, and profile |
| Steam | 0.3.0-alpha.1 | Steam library, playtime, and per-game achievements |
| Epic and GOG | 0.4.0-alpha.1 | Store aggregation and verified achievement support |
| Emulation and public beta | 0.5.0-beta.1 | Emulator profiles, complete profile, portable and installer packages |
| EA App, Rockstar, stable release | 1.0.0 | Verified integrations and stable distribution |
| Free games and discounts | 1.1.0 | Store discovery and offers |

Every phase will ship only capabilities that are verified for its providers. Store limitations remain visible in the app.
