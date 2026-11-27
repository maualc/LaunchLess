<!-- Hero banner GIF placeholder (uncomment once docs/readme/intro.gif is added)
<p align="center">
  <img src="docs/readme/intro.gif" alt="LauncherLess" width="100%">
</p>
-->

<p align="center">
  <img src="src/LauncherLess.Desktop/Assets/Brand/launcherless-logo.png" alt="LauncherLess logo" width="96">
</p>

<h1 align="center">LauncherLess</h1>

<p align="center">
  <a href="https://github.com/maualc/LauncherLess/releases/latest"><img src="https://img.shields.io/github/v/release/maualc/LauncherLess?style=for-the-badge&amp;label=Latest%20release&amp;labelColor=1D1D1D&amp;color=6190BF" height="28" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/maualc/LauncherLess?style=for-the-badge&amp;label=Code%20license&amp;labelColor=1D1D1D&amp;color=6190BF" height="28" alt="Code license: MIT"></a>
  <a href="https://github.com/maualc/LauncherLess/releases"><img src="https://img.shields.io/github/downloads/maualc/LauncherLess/total?style=for-the-badge&amp;label=Total%20downloads&amp;labelColor=1D1D1D&amp;color=6190BF" height="28" alt="Total file downloads across currently available releases"></a>
  <a href="https://github.com/maualc/LauncherLess/releases/latest"><img src="https://img.shields.io/github/downloads/maualc/LauncherLess/latest/total?style=for-the-badge&amp;label=Latest%20release%20downloads&amp;labelColor=1D1D1D&amp;color=6190BF" height="28" alt="File downloads from the latest version only"></a>
</p>

<p align="center">
  <b>A native, local-first Windows game library with both Desktop and fullscreen Console modes.</b><br>
  Bring together Steam, Epic Games, GOG, Amazon Games, Battle.net, EA, Ubisoft, Rockstar, local installs, and emulators — with integrated downloads, deals, friends, saves, captures, and an in-game overlay.
</p>

<p align="center">
  <a href="#install">Install</a> ·
  <a href="#desktop--console-modes">Modes</a> ·
  <a href="#support">Support</a> ·
  <a href="#themes-wallpapers--avatars">Themes &amp; Wallpapers</a> ·
  <a href="#building-from-source">Building</a> ·
  <a href="docs/ARCHITECTURE.md">Architecture</a> ·
  <a href="docs/releases/">Release notes</a>
</p>

## Install

1. Download `LauncherLess-Setup-<version>.exe` from the [latest release](https://github.com/maualc/LauncherLess/releases/latest).
2. Run the per-user installer (no administrator privileges required). Upgrades back up your local database automatically; uninstalling keeps your library in `%LocalAppData%\LauncherLess`.
3. Open **Connections** to link your storefronts, scan installed games, or add local and emulated titles.

**Requirements:** Windows 10 (22H2+) or Windows 11 (x64), Microsoft Edge WebView2 Runtime (preinstalled on Windows 11 and most Windows 10 systems), and an optional controller for Console mode and the in-game overlay.

**Privacy & local control:** LauncherLess requires no account and collects no telemetry. Your library lives locally in SQLite, and store sessions or optional API keys are encrypted for your Windows user with DPAPI.

> **Heads up:** The installer is not code-signed yet, so Windows SmartScreen may show an unknown-publisher notice when downloading or running it.

<!-- In motion (uncomment once GIFs are added under docs/readme/)
## In motion

<table>
  <tr>
    <td width="50%"><img src="docs/readme/desktop-library.gif" alt="Desktop library"><p align="center"><sub><b>Desktop library</b> Browse covers, filter collections, inspect media, and launch any copy</sub></p></td>
    <td width="50%"><img src="docs/readme/console-home.gif" alt="Console mode"><p align="center"><sub><b>Console mode</b> Fullscreen 10-foot navigation built for controllers</sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/readme/offers.gif" alt="Offers and deals"><p align="center"><sub><b>Offers</b> Featured Steam carousel, multi-store deals, wishlist, and price alerts</sub></p></td>
    <td width="50%"><img src="docs/readme/downloads.gif" alt="Integrated downloads"><p align="center"><sub><b>Downloads</b> Managed Epic, GOG, and Amazon installs with live telemetry and scheduling</sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/readme/overlay.gif" alt="In-game overlay"><p align="center"><sub><b>In-game overlay</b> Friends, Steam Chat, audio mixer, timer, and browser without leaving your game</sub></p></td>
    <td width="50%"><img src="docs/readme/surprise-wheel.gif" alt="Surprise wheel"><p align="center"><sub><b>Surprise wheel</b> Let the wheel pick your next game from your filtered library</sub></p></td>
  </tr>
</table>
-->

## Desktop & Console modes

LauncherLess ships two complete interfaces backed by the same local library, services, and profiles:

### Desktop mode

- **Library & organization:** Familiar dark PC layout with a persistent left game rail, cover shelves, favorites, hidden items, custom collections, duplicate grouping/splitting, and multi-copy launch source switching.
- **Rich game pages:** Artwork headers, Steam/Epic/Battle.net screenshots, embedded trailers (`dash.js` & YouTube), descriptions, Metacritic ratings, optional IGDB metadata lookup, playtime tracking, and per-store achievements.
- **Offers hub:** Featured & Recommended carousel, store carousels, category/store/country filters, wishlist, and opt-in price target alerts across PC and console storefronts.
- **Integrated downloads:** Persistent install, update, repair, pause/resume, cancel, retry, schedule, and verified-uninstall queue for Epic Games, GOG, and Amazon Games, with live speed and disk activity charts.
- **Saves & backups:** Per-game local save snapshots (manual or automatic after a game session) with pre-restore recovery copies, optional Ludusavi CLI integration, and full `.llbackup` library backups with merge/replace restore.
- **Extras:** Friends panel, personal Captures gallery, Profile & Activity timeline (7-day, 14-day, and 52-week views + profile platinums), Surprise Wheel, Internet speed test, and system tray memory trimming.

### Console mode

- **10-foot controller UI:** Fullscreen home rail with recent games and live backdrops, adaptive compatible-game library, inline search, and an on-screen virtual keyboard.
- **Built-in browser & storefronts:** Up to 8 browser tabs plus persistent Steam, Epic Games, GOG, PlayStation Store, Xbox, and Amazon Games web sessions, navigated with a virtual stick pointer and scroll.
- **Quick Menu & ambience:** Ambient or personal music player, Windows audio output switcher, power actions, gaming/esports/official RSS news feeds, achievements, trophies, and a captures/clip viewer.
- **In-game overlay:** Opens over running games with a configurable controller or desktop shortcut; includes a per-app audio mixer, session timer, friends list, Steam Chat, browser, virtual keyboard, and window minimize controls.

<!-- Screens (uncomment once screenshots are added under docs/screenshots/)
## Screens

![Desktop Library](docs/screenshots/desktop-library.png)

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/desktop-details.png" alt="Desktop game details"><p align="center"><sub><b>Desktop · Game details</b></sub></p></td>
    <td width="50%"><img src="docs/screenshots/desktop-offers.png" alt="Desktop offers"><p align="center"><sub><b>Desktop · Offers</b></sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/desktop-downloads.png" alt="Desktop downloads"><p align="center"><sub><b>Desktop · Downloads</b></sub></p></td>
    <td width="50%"><img src="docs/screenshots/desktop-profile.png" alt="Desktop profile and activity"><p align="center"><sub><b>Desktop · Profile &amp; activity</b></sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/console-home.png" alt="Console home"><p align="center"><sub><b>Console · Home</b></sub></p></td>
    <td width="50%"><img src="docs/screenshots/console-library.png" alt="Console library"><p align="center"><sub><b>Console · Library</b></sub></p></td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/console-details.png" alt="Console game details"><p align="center"><sub><b>Console · Game details</b></sub></p></td>
    <td width="50%"><img src="docs/screenshots/console-overlay.png" alt="In-game overlay"><p align="center"><sub><b>In-game overlay</b></sub></p></td>
  </tr>
</table>
-->

## Support

### Storefronts & libraries

| Platform / Source | Account library | Local scan | Playtime | Achievements | Managed downloads | Storefront browser | Friends |
|---|:---:|:---:|:---:|:---:|:---:|:---:|:---:|
| **Steam** | Yes | Yes | Remote & local | Yes | Via Steam | Yes | Yes |
| **Epic Games** | Yes | Yes | Remote & local | Yes | Yes (`legendary`) | Yes | Yes |
| **GOG** | Yes | Yes | Remote & local | — | Yes (`gogdl`) | Yes | Yes |
| **Amazon Games** | Yes | — | Local | — | Yes (`nile`) | Yes | — |
| **Battle.net** | Yes | Yes | Local | — | Via client | — | — |
| **EA app** | Yes | Yes | Local | — | Via client | — | — |
| **Ubisoft Connect** | Yes | Yes | Local | — | Via client | — | — |
| **Rockstar Games** | — | Yes | Local | — | Via client | — | — |
| **Local `.exe` & Emulators** | Manual | Manual | Local | — | — | — | — |
| **PlayStation** | — | — | — | — | — | Yes | Yes |
| **Xbox** | — | — | — | — | — | Yes | Yes |

### Deals, feeds, controllers & languages

- **Offers & giveaways:** Steam (Featured & Recommended, sales, coming soon), Epic Games (sales & free games), GOG, PlayStation Store, Xbox Store, GamerPower, Green Man Gaming, Humble Bundle, and optional IsThereAnyDeal integration (user-supplied API key, DPAPI-encrypted) with multi-shop comparison and price-target alerts.
- **Controllers & input:** Powered by **SDL3** (`SDL3.dll`) with Xbox, PlayStation (DualSense / DualShock with automatic PlayStation button glyphs), and standard SDL3 gamepads, alongside full keyboard and mouse navigation.
- **News feeds:** Curated English and Spanish gaming media, esports, and official platform RSS feeds (PC Gamer, IGN, Rock Paper Shotgun, HobbyConsolas, Vandal, Sheep Esports, Dexerto, Movistar eSports, PlayStation Blog, Xbox Wire, Nintendo, Steam).
- **Languages:** English (default) and Spanish (`en-US`, `es-ES`). Store country and currency formatting remain independent of the UI language.

## Themes, wallpapers & avatars

- **18 named color themes** (available in both Desktop and Console, each with WCAG-checked contrast, accent color, and paired wallpaper): *Catppuccin*, *Nord*, *Gruvbox*, *Tokyo Night*, *Rosé Pine*, *Kanagawa*, *Everforest*, *Ethereal*, *Hackerman*, *Matte Black*, *Osaka Jade*, *Retro 82*, *Ristretto*, *Vantablack*, *Glaciar*, *Miasma*, *Solitude*, and *Last Horizon*.
- **Desktop palettes:** 9 built-in palettes (*Charcoal*, *Black*, *Dark Gray*, *Midnight Blue*, *Warm Charcoal*, *Violet*, *Green*, *Red*, and *Windows Accent*), dark / light / system modes, plus custom user-created palettes.
- **Console backgrounds:** 5 native, resolution-independent 48-second looping backgrounds (*Black Stars*, *Black Waves*, *Blue Waves*, *Pink Waves*, *Red Waves*), **76 built-in curated wallpapers**, and automatic theme-linked backdrops.
- **Avatars:** Local profiles supporting 6 bundled Pixel Art presets, 435 on-demand Xbox gamer pictures across 20 packs, Steam Community animated avatars & avatar frames, or any local image.

<!-- Themes and avatars showcases (uncomment once generated under docs/readme/)
![All themes and wallpapers](docs/readme/themes-strip.jpg)

![Avatars](docs/readme/avatars.jpg)
-->

## Building from source

**Prerequisites:** Windows 10/11 (x64), [.NET 10 SDK](https://dotnet.microsoft.com/), and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) for packaging the installer.

```powershell
# Build the solution
dotnet build LauncherLess.slnx --configuration Debug

# Run LauncherLess from source
dotnet run --project src/LauncherLess.Desktop/LauncherLess.Desktop.csproj

# Run the deterministic checks suite
dotnet run --project tests/LauncherLess.Checks --configuration Release

# Build the self-contained Windows x64 installer (requires Inno Setup 6)
.\build-installer.ps1
```

Additional check suites are available via flags on `tests/LauncherLess.Checks` (such as `--offers`, `--controller`, `--notifications`, and `--storefronts`). All checks run offline using synthetic data and disposable databases.

### Documentation

- [Architecture](docs/ARCHITECTURE.md) — application layers, SQLite schema, service boundaries, and build pipeline
- [Design system](docs/DESIGN.md) — visual tokens, typography, spacing, and component rules
- [Product overview](docs/PRODUCT.md) — product purpose, capabilities, and constraints
- [Release notes](docs/releases/) — historical release notes by version

## Development

LauncherLess is developed primarily on the `development` branch as a personal native-Windows gaming library project shared publicly for anyone who wants a fast, local-first launcher without mandatory cloud accounts. Bug reports and ideas are welcome via GitHub Issues; features ship once their behavior and provider boundaries are verified.

## Credits

Built on .NET 10, WPF, SQLite (`Microsoft.Data.Sqlite`), [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/), [SDL3](https://libsdl.org/) (zlib), [HtmlAgilityPack](https://html-agility-pack.net/) (MIT), and [dash.js](https://github.com/Dash-Industry-Forum/dash.js) (BSD-3-Clause). Integrated game downloads are powered by [Legendary](https://github.com/legendary-gl/legendary) (GPL-3.0-or-later), [gogdl](https://github.com/Heroic-Games-Launcher/heroic-gogdl) (GPL-3.0-or-later), and [Nile](https://github.com/imLinguin/nile) (GPL-3.0) with corresponding source archives included. Color themes and Console wallpapers draw from [Omarchy](https://github.com/omacom/omarchy) (MIT) and open-source palettes (Catppuccin, Nord, Gruvbox, Tokyo Night, Rosé Pine, Kanagawa, Everforest). Bundled Pixel Art avatars come from [DiceBear](https://www.dicebear.com/) (CC0 1.0); ambient music tracks are by The Cynic Project and Joth via OpenGameArt (CC0 1.0); storefront marks come from [Simple Icons](https://simpleicons.org/) (CC0 1.0) and Wikimedia Commons. On-demand Xbox gamer pictures and Steam Community items belong to Microsoft, Valve, and their respective publishers. Full attributions, hashes, and licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). LauncherLess is not affiliated with any storefront or console maker.

## License

The code is [MIT](LICENSE). The **LauncherLess** name and the vertical rocket logo are not covered by the MIT license: forks and derived builds are welcome, but please give them your own name and logo. Bundled third-party download engines and assets retain their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
