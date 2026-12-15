<p align="center">
  <img src="src/LaunchLess.Core/Assets/Brand/launchless-logo.png" alt="LaunchLess logo" width="96">
</p>

<h1 align="center">LaunchLess</h1>

<p align="center">
  <a href="https://github.com/maualc/LaunchLess/releases/latest"><img src="https://img.shields.io/github/v/release/maualc/LaunchLess?style=for-the-badge&amp;label=Latest%20release&amp;color=6190BF&amp;labelColor=1D1D1D" height="28" alt="Latest GitHub release"></a>
  <a href="https://github.com/maualc/LaunchLess/releases"><img src="https://img.shields.io/github/downloads/maualc/LaunchLess/total?style=for-the-badge&amp;label=Total%20downloads&amp;color=6190BF&amp;labelColor=1D1D1D" height="28" alt="Total GitHub release downloads"></a>
  <a href="https://github.com/maualc/LaunchLess/releases/latest"><img src="https://img.shields.io/github/downloads/maualc/LaunchLess/latest/total?style=for-the-badge&amp;label=Latest%20release%20downloads&amp;color=6190BF&amp;labelColor=1D1D1D" height="28" alt="Latest release downloads"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/Code%20license-MIT-6190BF?style=for-the-badge&amp;labelColor=1D1D1D" height="28" alt="Code license: MIT"></a>
</p>

<p align="center">
  <b>A native, local-first Windows and Linux game library with both Desktop and fullscreen Console modes.</b><br>
  Bring together Steam, Epic Games, GOG, Amazon Games, Battle.net, EA, Ubisoft, Rockstar, local installs, and emulators — with integrated downloads, deals, friends, saves, captures, plugins, and an in-game overlay.
</p>

<p align="center">
  <a href="#desktop-vs-console">Desktop vs Console</a> ·
  <a href="#in-motion">In motion</a> ·
  <a href="#more-screenshots">Screenshots</a> ·
  <a href="#install">Install</a> ·
  <a href="#desktop--console-modes">Modes</a> ·
  <a href="#support">Support</a> ·
  <a href="#themes-wallpapers--avatars">Themes &amp; Wallpapers</a> ·
  <a href="#building-from-source">Building</a> ·
  <a href="docs/ARCHITECTURE.md">Architecture</a> ·
  <a href="docs/releases/">Release notes</a> ·
  <a href="CONTRIBUTING.md">Contributing</a>
</p>

## Install

- **Windows 10 (22H2+) / Windows 11 (x64):** Download the per-user installer from the [latest GitHub release](https://github.com/maualc/LaunchLess/releases/latest) (no administrator privileges required). Upgrades back up your local database automatically and keep your library in `%LocalAppData%\LaunchLess`.
- **Linux x64 (Ubuntu 24.04+, Fedora 41/42 & Atomic/Bazzite, CachyOS/Arch):** Download the universal **Flatpak**, **AppImage**, or portable **`.tar.gz`** (plus optional `.deb`, `.rpm`, and AUR `PKGBUILD` builders under `packaging/linux/distro-packages/`). See [Linux (Ubuntu, Fedora, and CachyOS)](#linux-ubuntu-fedora-and-cachyos) below.
- Open **Connections** to link your storefronts, or open **Emulation** to configure local emulators and scan ROM folders.

**Requirements:** Windows 10/11 x64 (with Microsoft Edge WebView2 Runtime) or Linux x64 (Wayland or X11, PipeWire/PulseAudio, optional `libmpv`, `umu-launcher`, `gamemode`, `mangohud`, and `gamescope`), plus an optional controller for Console mode and the in-game overlay.

**Portable edition.** Create a portable copy from Settings (Windows) or place a `portable.marker` file next to `LaunchLess.exe` / the `.AppImage` (or pass `--portable` on Linux). LaunchLess stores library data in the adjacent `Data` folder and preserves Windows and Linux copy paths independently.

**Privacy & local control:** LaunchLess requires no account and collects no telemetry. Your library lives locally in SQLite, and store sessions or optional API keys are encrypted with Windows DPAPI or Linux Secret Service (`org.freedesktop.secrets`, with a `0600` AES-256-GCM fallback in minimal/Gamescope sessions).

> **Heads up:** The installer is not code-signed yet, so Windows SmartScreen may show an unknown-publisher notice when downloading or running it.

## Desktop vs Console

Both modes use the same local library. Select any screenshot to open it at full size.

| Feature | Desktop | Console |
| --- | --- | --- |
| **Library** | [![Recently played games, favorites, and cover shelves](docs/screenshots/desktop-library.jpg)](docs/screenshots/desktop-library.jpg) | [![Fullscreen grid of game covers with controller prompts](docs/screenshots/console-library.jpg)](docs/screenshots/console-library.jpg) |
| **Game details** | [![ARC Raiders game page with launch controls and media](docs/screenshots/desktop-details.jpg)](docs/screenshots/desktop-details.jpg) | [![ARC Raiders game page with a fullscreen backdrop and screenshot rail](docs/screenshots/console-details.jpg)](docs/screenshots/console-details.jpg) |
| **Game achievements** | [![ARC Raiders achievement list with status filters](docs/screenshots/desktop-achievements.jpg)](docs/screenshots/desktop-achievements.jpg) | [![ARC Raiders trophy list with medal tiers and rarity](docs/screenshots/console-game-achievements.jpg)](docs/screenshots/console-game-achievements.jpg) |
| **Screenshot viewer** | [![ARC Raiders screenshot in the Desktop viewer](docs/screenshots/desktop-gallery.jpg)](docs/screenshots/desktop-gallery.jpg) | [![The same ARC Raiders screenshot in the Console viewer](docs/screenshots/console-gallery.jpg)](docs/screenshots/console-gallery.jpg) |
| **Offers** | [![Featured deals and price cards in Desktop](docs/screenshots/desktop-offers.jpg)](docs/screenshots/desktop-offers.jpg) | [![Store filters, a featured giveaway, and upcoming offers in Console](docs/screenshots/console-offers.jpg)](docs/screenshots/console-offers.jpg) |
| **Built-in stores** | [![Steam loaded in Desktop with store shortcuts](docs/screenshots/desktop-stores.jpg)](docs/screenshots/desktop-stores.jpg) | [![Steam loaded in Console with controller navigation](docs/screenshots/console-stores.jpg)](docs/screenshots/console-stores.jpg) |
| **Download queue** | [![Desktop queue controls, scheduling, and history](docs/screenshots/desktop-downloads.jpg)](docs/screenshots/desktop-downloads.jpg) | [![Console queue controls, speed limit, and history](docs/screenshots/console-downloads.jpg)](docs/screenshots/console-downloads.jpg) |

## In motion

| Console entry | Surprise Me |
| --- | --- |
| [![The controller outline draws itself as Console opens](docs/readme/console-entry.gif)](docs/readme/console-entry.gif) | [![The cover wheel spins and lands on Figment](docs/readme/console-surprise.gif)](docs/readme/console-surprise.gif) |
| The controller animation plays when switching to Console. | Spin through your library and let LaunchLess pick a game. |

### Game trailers

| Desktop | Console |
| --- | --- |
| [![ARC Raiders trailer playing in Desktop's media panel](docs/readme/desktop-trailer.gif)](docs/readme/desktop-trailer.gif) | [![ARC Raiders trailer playing inside its Console game page](docs/readme/console-trailer.gif)](docs/readme/console-trailer.gif) |

| Console home preview | Desktop offers carousel |
| --- | --- |
| [![ARC Raiders trailer playing behind the Console home row](docs/readme/console-home-trailer.gif)](docs/readme/console-home-trailer.gif) | [![The Desktop offers carousel cycles through featured storefront deals](docs/readme/offers.gif)](docs/readme/offers.gif) |
| Leave a game selected on Home to see its trailer behind the interface. | Browse featured deals with artwork, screenshots, and current prices. |

## More screenshots

### Console home

[![Console home with a row of recent games and promotional screenshots](docs/screenshots/console-home.jpg)](docs/screenshots/console-home.jpg)

| Search and virtual keyboard | Trophy overview |
| --- | --- |
| [![Console search results show games and offers beside the on-screen keyboard](docs/screenshots/console-search.jpg)](docs/screenshots/console-search.jpg) | [![Console trophy overview shows game completion and rare achievements](docs/screenshots/console-achievements.jpg)](docs/screenshots/console-achievements.jpg) |

| Quick Menu | Surprise Me result |
| --- | --- |
| [![Console Quick Menu with settings, audio, music, and Desktop shortcuts](docs/screenshots/console-menu.jpg)](docs/screenshots/console-menu.jpg) | [![The Surprise Me wheel lands on Figment and offers game details or another spin](docs/screenshots/console-surprise.jpg)](docs/screenshots/console-surprise.jpg) |

## Desktop & Console modes

LaunchLess ships two complete interfaces backed by the same local library, services, and profiles:

### Desktop mode

- **Library & organization:** Familiar dark PC layout with a persistent left game rail, cover shelves, backlog progress statuses (*To Play, Playing, On Hold, Completed, 100%, Dropped*), favorites, hidden items, custom collections, duplicate grouping/splitting, multi-copy launch source switching, and optional automatic closing of third-party storefront clients after a game exits.
- Use **Settings → General → Show my game on Discord** to share the current game and session time through the running Discord desktop client.
- **Rich game pages:** Artwork headers, Steam/Epic/Battle.net screenshots, embedded trailers (`dash.js` & YouTube), descriptions, Metacritic ratings, automatic HowLongToBeat completion times, personal per-game notes with checklists, optional IGDB metadata lookup, playtime tracking, and per-store achievements.
- Expand **Game details** for any library game, including local titles, to see audio and subtitle languages, display support and missing metadata when PCGamingWiki documents them. LaunchLess shows save paths for the selected store when available and otherwise uses the Windows paths.
- **Offers hub:** Featured & Recommended carousel, store carousels, category/store/country filters, wishlist, and opt-in price target alerts across PC and console storefronts.
- **Integrated downloads:** Persistent install, update, repair, pause/resume, cancel, retry, schedule, and verified-uninstall queue for Epic Games, GOG, and Amazon Games, with live speed and disk activity charts.
- **Saves & backups:** Per-game local save snapshots (manual or automatic after a game session) with pre-restore recovery copies, optional Ludusavi CLI integration, and full `.llbackup` library backups with merge/replace restore.
- **Extras:** Friends panel, personal Captures gallery, Profile & Activity timeline (7-day, 14-day, and 52-week views + profile platinums), Surprise Wheel, Internet speed test, sanitized local diagnostics export, and system tray memory trimming.

### Console mode

- **10-foot controller UI:** Fullscreen home rail with recent games and live backdrops, adaptive compatible-game library, inline search, and an on-screen virtual keyboard.
- **Built-in browser & storefronts:** Up to 8 browser tabs plus persistent Steam, Epic Games, GOG, PlayStation Store, Xbox, and Amazon Games web sessions, navigated with a virtual stick pointer and scroll.
- **Quick Menu & ambience:** Ambient or personal music player, system audio output switcher (WASAPI on Windows / PipeWire on Linux), power actions, gaming/esports/official RSS news feeds, achievements, trophies, and a captures/clip viewer.
- **In-game overlay:** Opens over games while LaunchLess is running, using a controller Guide button or desktop shortcut; includes a per-app audio mixer, per-game notes with checklists, session timer, achievements, telemetry, and safe force-quit controls.
- **Quick Resume:** Pause a compatible offline single-player game in memory from the overlay or Console Quick Menu (`NtSuspendProcess` on Windows 11, `cgroup.freeze` / `SIGSTOP` with crash recovery on Linux) and resume it on demand.

## Support

### Storefronts & libraries

| Platform / Source | Account library | Local scan | Playtime | Achievements | Install and update | Storefront browser | Friends |
|---|:---:|:---:|:---:|:---:|:---:|:---:|:---:|
| **Steam** | Yes | Yes | Remote & local | Yes | Steam client | Yes | Yes |
| **Epic Games** | Yes | Yes | Remote & local | Yes | LaunchLess (`legendary`) | Yes | Experimental |
| **GOG** | Yes | Yes | Remote & local | Yes | LaunchLess (`gogdl`) | Yes | Experimental |
| **Amazon Games** | Yes | — | Local | — | LaunchLess (`nile`) | Yes | — |
| **Battle.net** | Yes | Yes | Local | — | Battle.net client | Yes | — |
| **EA app** | Yes | Yes | Remote & local | Yes | EA app | Yes | Experimental |
| **Ubisoft Connect** | Yes | Yes | Remote & local | Yes | Ubisoft Connect client | Yes | Experimental |
| **Rockstar Games** | Yes | Yes | Local | — | Rockstar Games Launcher | Yes | Experimental |
| **Local `.exe` & emulators** | — | Auto-scan & manual | Local | RetroAchievements (`rcheevos`) | Official manager (`winget` / Flathub) & manual | — | — |
| **PlayStation** | — | — | — | — | — | Yes | Experimental |
| **Xbox** | — | — | — | — | — | Yes | Experimental |

**Game details** can supplement any Desktop library entry with PCGamingWiki data when a matching article is available, including locally added games and emulator titles.

### Emulation & RetroAchievements

- **Local-only & legal-by-design:** LaunchLess **does not include, host, link, or distribute ROMs, BIOS/firmware, decryption keys, or third-party emulator binaries**. All scanning, hashing (`rcheevos` pure-C# across 50+ systems, including `.zip`/`.7z`, compressed CHD v5, `.pbp`, `.rvz`/`.wia`, `.wbfs`, `.3ds`), BIOS MD5/SHA-1 verification, local DAT / MAME `-listxml` catalog import, and local PDF manual / video snap playback operate strictly on files the user already owns.
- **Desktop, Console & In-game Pause Screen:** Guided setup wizard, multi-disc `.m3u` management, per-folder exclusions, reversible `.launchless.bak` emulator & RetroAchievements config sync, layered `Profile → System → Game` overrides, visual Save States gallery with pre-overwrite snapshots and Hardcore-safe direct resume, CC0 neutral minimalist bezels + RetroArch CRT shader overrides, first-class 10-foot Console emulation carousel, and Linux/Avalonia parity (including `LocalFolder` BYO save sync and Flatpak/AppImage/EmuDeck/RetroDECK detection).

### Deals, feeds, controllers & languages

- **Offers & giveaways:** Steam (Featured & Recommended, sales, coming soon), Epic Games (sales & free games), GOG, PlayStation Store, Xbox Store, GamerPower, Green Man Gaming, Humble Bundle, and optional IsThereAnyDeal integration (user-supplied API key, encrypted locally with DPAPI / Secret Service) with multi-shop comparison and price-target alerts.
- **Controllers & input:** Powered by **SDL3** (`SDL3.dll` on Windows / `libSDL3.so.0` on Linux) with Xbox, PlayStation (DualSense / DualShock), Nintendo, and Steam Deck automatic button glyphs, alongside full keyboard and mouse navigation.
- **News feeds:** Curated English and Spanish gaming media, esports, and official platform RSS feeds (PC Gamer, IGN, Rock Paper Shotgun, HobbyConsolas, Vandal, Sheep Esports, Dexerto, Movistar eSports, PlayStation Blog, Xbox Wire, Nintendo, Steam).
- **Languages:** English (default) and Spanish (`en-US`, `es-ES`). Store country and currency formatting remain independent of the UI language.

## Themes, wallpapers & avatars

- **18 named color themes** (available in both Desktop and Console, each with WCAG-checked contrast, accent color, and paired wallpaper): *Catppuccin*, *Nord*, *Gruvbox*, *Tokyo Night*, *Rosé Pine*, *Kanagawa*, *Everforest*, *Ethereal*, *Hackerman*, *Matte Black*, *Osaka Jade*, *Retro 82*, *Ristretto*, *Vantablack*, *Glaciar*, *Miasma*, *Solitude*, and *Last Horizon*.
- **Desktop palettes:** 9 built-in palettes (*Charcoal*, *Black*, *Dark Gray*, *Midnight Blue*, *Warm Charcoal*, *Violet*, *Green*, *Red*, and *Windows Accent*), dark / light / system modes, plus custom user-created palettes.
- **Console backgrounds:** 5 native, resolution-independent 48-second looping backgrounds (*Black Stars*, *Black Waves*, *Blue Waves*, *Pink Waves*, *Red Waves*), **76 built-in curated wallpapers**, and automatic theme-linked backdrops.
- **Avatars:** Local profiles supporting 6 bundled Pixel Art presets, 435 on-demand Xbox gamer pictures across 20 packs, Steam Community animated avatars & avatar frames, or any local image and animated GIF (with cropping and live playback across Desktop, profile picker, and Console).

| Console customization | Ambient background picker |
| --- | --- |
| [![Console customization with live preview and background controls](docs/screenshots/console-customization.jpg)](docs/screenshots/console-customization.jpg) | [![The ambient background picker lists wallpaper choices by theme](docs/screenshots/console-backgrounds.jpg)](docs/screenshots/console-backgrounds.jpg) |

## Building from source

**Prerequisites:** Windows 10/11 (x64) or Linux x64 (Ubuntu 24.04+ LTS, Fedora 41/42+, CachyOS/Arch), the [.NET SDK](https://dotnet.microsoft.com/) version specified in [global.json](global.json) or a newer patch in the same feature band, and optionally [Inno Setup 6](https://jrsoftware.org/isinfo.php) (Windows installer) or `flatpak-builder` / `dpkg-deb` / `rpmbuild` (Linux packages).

```powershell
# Build the solution
dotnet build LaunchLess.slnx --configuration Debug

# Run LaunchLess from source
dotnet run --project src/LaunchLess.Desktop.Wpf/LaunchLess.Desktop.Wpf.csproj

# Run the deterministic checks suite
dotnet run --project tests/LaunchLess.Desktop.Wpf.Checks --configuration Release

# Build the self-contained Windows x64 installer (requires Inno Setup 6)
.\build-installer.ps1

# Build the self-contained portable ZIP and its manifest
.\build-installer.ps1 -Portable
```

Additional check suites are available via flags on `tests/LaunchLess.Desktop.Wpf.Checks` (such as `--offers`, `--controller`, `--notifications`, and `--storefronts`). All checks run offline using synthetic data and disposable databases.

### Linux (Ubuntu, Fedora, and CachyOS)

LaunchLess ships a single Linux x64 build (`LaunchLess.App.Avalonia`) packaged as a **Flatpak**, **AppImage**, and **portable `.tar.gz`** tested across Ubuntu 24.04+, Fedora, and CachyOS.

- **Library & storefronts:** Browses the local library, discovers installed Steam games (native, Flatpak, and Snap), imports ROM folders and detected emulators (native, Flatpak, AppImage, EmuDeck/RetroDECK), and imports existing **Heroic** and **Lutris** installations (preserving Wine prefixes). Use **Epic**, **GOG**, or **Amazon** to connect your account in the system browser and sync your library. The download queue installs, repairs, schedules, and manages games with the bundled Legendary, gogdl, and Nile engines. For GOG, choose native Linux or Windows with Proton according to the builds the game offers.
- **Proton & gaming wrappers:** Flatpak includes `umu-run` for Proton launches; AppImage and portable installations use `umu-run` on `PATH`. Use **Compatibility** settings per game to choose its Wine prefix, install verified GE-Proton releases, or enable **Gamescope**, **GameMode**, **MangoHud**, and hybrid GPU offload.
- **Console, Quick Menu & overlay:** Console supports SDL3 gamepad navigation, a virtual keyboard, **Surprise me** HLTB duration picker, profile activity & saved achievements, RSS news & Steam patch notes, offers & wishlist, personal captures & clips, and an isolated out-of-process **Plugins** manager with permission approval and encrypted settings. Press `F6` for the Quick Menu (or Guide + Start during a tracked local game for the overlay, including Quick Resume pause/resume). The Quick Menu adjusts ambient music, PipeWire/PulseAudio output and volume, display brightness, power profiles (`power-profiles-daemon` / `tuned-ppd`), Wi-Fi, Bluetooth, MangoHud, **Discord Rich Presence** (Unix sockets for native, Flatpak Discord/Vesktop, and Snap), and XDG login autostart. Active game sessions inhibit sleep/screensaver via D-Bus.
- **Video & audio:** Steam trailers, local clips, and ambient playback use `libmpv.so.2` (bundled in Flatpak; host `libmpv` for AppImage/portable).
- **Saves & diagnostics:** Select **Back up saves** to scan and back up with Ludusavi (passing `--wine-prefix` automatically for Proton games) and **Cloud saves** for Epic/GOG Proton sync with local pre-download backups. Use **Import / Diagnostics** (or the Command Palette, `Ctrl+K`) to import Heroic/Lutris games or export a sanitized diagnostics report.

```bash
dotnet run --project src/LaunchLess.App.Avalonia
dotnet run --project src/LaunchLess.App.Avalonia -- --console
dotnet run --project tests/LaunchLess.Core.Checks --configuration Release
dotnet run --project tests/LaunchLess.Linux.Checks --configuration Release
dotnet run --project tests/LaunchLess.Avalonia.Checks --configuration Release
```

The default windowing backend uses X11 or XWayland when available. Pass `--wayland` to select native Wayland or `--prefer-x11` to require X11. Use `--software-rendering` to start the interface without GPU rendering when diagnosing display driver issues. A second launch activates the running instance. Pass `--game "Game title"` to filter its library.

Run `bash packaging/linux/publish-portable.sh` on Linux to build the x64 portable archive and SHA-256 manifest under `artifacts/installer`. Extract the archive and run `LaunchLess/LaunchLess.App.Avalonia`. The library is stored in the `Data` directory beside the executable.

Run `bash packaging/linux/publish-appimage.sh` on Ubuntu 24.04 with `appstream`, `curl`, `file`, `desktop-file-utils`, and `librsvg2-bin` installed to generate an AppImage and its SHA-256 manifest. Add `portable.marker` beside the AppImage to keep data beside it.

In **Updates**, AppImage installations can install a newer GitHub release after SHA-256 verification. Portable archives are downloaded separately. Flatpak and system packages use their package manager for updates.

Run `bash packaging/linux/publish-flatpak.sh` with `flatpak-builder`, `git`, `librsvg2-bin`, and the `org.freedesktop.Sdk//25.08` runtime installed to generate a Flatpak bundle and its SHA-256 manifest. The bundle includes libmpv, uses the `org.freedesktop.Platform//25.08` runtime from Flathub, and delegates Steam launches to the host client.

Run `bash packaging/linux/build-engines-linux.sh` with Docker before publishing to include the verified Linux builds of Legendary, gogdl, and Nile. The Linux packages workflow performs this step and verifies every package checksum.

The portable archive includes `launchless-gamescope-session`. Run it to start Console in a Gamescope session. The source tree includes a session entry for Linux installations that provide `launchless-gamescope-session` on `PATH`.

### Documentation

- [Architecture](docs/ARCHITECTURE.md) — application layers, SQLite schema, service boundaries, and build pipeline
- [Design system](docs/DESIGN.md) — visual tokens, typography, spacing, and component rules
- [Product overview](docs/PRODUCT.md) — product purpose, capabilities, and constraints
- [Release notes](docs/releases/) — release notes by version (0.18.0+)
- [Contributing](CONTRIBUTING.md) — how to report issues, suggest ideas, and contribute

## Development

LaunchLess is a personal project developed primarily on the `development` branch and shared publicly for anyone who wants a fast, local-first Windows and Linux game library without mandatory cloud accounts. It continues to receive updates and improvements little by little over time. Bug reports, ideas, and pull requests are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md) for details.

## Credits

Built on .NET 10, WPF (Windows), [Avalonia UI](https://avaloniaui.net/) (Linux), [SkiaSharp](https://github.com/mono/SkiaSharp) (MIT), SQLite (`Microsoft.Data.Sqlite`), [Tmds.DBus.Protocol](https://github.com/tmds/Tmds.DBus) (MIT), [SharpCompress](https://github.com/adamhathcock/sharpcompress) (MIT), [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/), [libmpv](https://mpv.io/) (LGPL-2.1+), [umu-launcher](https://github.com/Open-Wine-Components/umu-launcher) (GPL-3.0), [SDL3](https://libsdl.org/) (zlib), [HtmlAgilityPack](https://html-agility-pack.net/) (MIT), and [dash.js](https://github.com/Dash-Industry-Forum/dash.js) (BSD-3-Clause). Integrated game downloads are powered by [Legendary](https://github.com/legendary-gl/legendary) (GPL-3.0-or-later), [gogdl](https://github.com/Heroic-Games-Launcher/heroic-gogdl) (GPL-3.0-or-later), and [Nile](https://github.com/imLinguin/nile) (GPL-3.0) with corresponding source archives included. Color themes and Console wallpapers draw from [Omarchy](https://github.com/omacom/omarchy) (MIT) and open-source palettes (Catppuccin, Nord, Gruvbox, Tokyo Night, Rosé Pine, Kanagawa, Everforest). Bundled Pixel Art avatars come from [DiceBear](https://www.dicebear.com/) (CC0 1.0); ambient music tracks are by The Cynic Project and Joth via OpenGameArt (CC0 1.0); storefront marks come from [Simple Icons](https://simpleicons.org/) (CC0 1.0) and Wikimedia Commons. On-demand Xbox gamer pictures and Steam Community items belong to Microsoft, Valve, and their respective publishers. Full attributions, hashes, and licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Game artwork shown in the screenshots and GIFs belongs to its respective rights holders. LaunchLess is not affiliated with any storefront or console maker.

## License

The code is [MIT](LICENSE). The **LaunchLess** name and the vertical rocket logo are not covered by the MIT license: forks and derived builds are welcome, but please give them your own name and logo. Bundled third-party download engines and assets retain their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
