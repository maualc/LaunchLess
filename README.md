# LauncherLess

LauncherLess is a Windows game library that brings games from storefronts, local folders, and emulators together in one place.

## Development status

The `0.2.0-alpha.1` preview implements the local-library slice: add and edit executable paths, group games into collections, search and filter, mark favorites, hide games, launch them, track play sessions, and view a local play profile. Store connections, achievement imports, emulator profiles, and store offers remain planned for later versions and are not represented as available features yet.

## Requirements

- Windows 10 22H2 or Windows 11
- .NET 10 SDK for development

## Run

```powershell
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj
```

The library is stored under `%LocalAppData%\LauncherLess`.

## Planned releases

| Phase | Version | Delivery |
|---|---|---|
| Base and integration feasibility | 0.1.0-dev.1 | App foundation, local persistence, build pipeline, and provider spikes |
| Local library | 0.2.0-alpha.1 | Local games, collections, launching, sessions, and profile |
| Steam | 0.3.0-alpha.1 | Steam library, playtime, and achievements |
| Epic and GOG | 0.4.0-alpha.1 | Store aggregation and verified achievement support |
| Emulation and public beta | 0.5.0-beta.1 | Emulator profiles, complete profile, portable and installer packages |
| EA App, Rockstar, stable release | 1.0.0 | Verified integrations and stable distribution |
| Free games and discounts | 1.1.0 | Store discovery and offers |

Every phase will ship only capabilities that are verified for its providers. Store limitations remain visible in the app.
