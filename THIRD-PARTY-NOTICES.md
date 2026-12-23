# Third-party notices

LaunchLess includes or references the third-party software, engines, libraries, palettes, artwork, and audio listed below. Each item keeps its own license and copyright; none of these third-party materials are covered by LaunchLess's [MIT license](LICENSE).

## Bundled download engines

LaunchLess distributes these Windows x64 command-line engines as separate executables under `engines/` to support integrated Epic Games, GOG, and Amazon Games downloads. Full GPL license texts sit alongside the binaries, and corresponding source archives are included under `engines/sources/` (see also [`engines/THIRD_PARTY.md`](engines/THIRD_PARTY.md)).

| Engine | Version | License | Binary SHA-256 | Source |
|---|---:|---|---|---|
| [Legendary](https://github.com/legendary-gl/legendary) | 0.21.1 | GPL-3.0-or-later | `6be77857dc0a6dd33ea7442ce8b5291944ec6da53757f81ca95b57ce794baf5b` | [legendary 0.21.1](https://github.com/legendary-gl/legendary/tree/0.21.1) |
| [gogdl](https://github.com/Heroic-Games-Launcher/heroic-gogdl) | 1.3.0 | GPL-3.0-or-later | `69ea54467371803f681d6c39805992e3a4b8ddccb44ac8a1de7b1e3c80deaeec` | [heroic-gogdl v1.3.0](https://github.com/Heroic-Games-Launcher/heroic-gogdl/tree/v1.3.0) |
| [Nile](https://github.com/imLinguin/nile) | 1.2.0 (patched) | GPL-3.0 | `079b3c5f18491fca750b3abf2600da14ff58961471b7cc874aaf26dea74d1206` | [nile v1.2.0](https://github.com/imLinguin/nile/tree/v1.2.0) + LaunchLess safety patch (`packaging/nile/harden_nile.py`, patched archive in `engines/sources/nile-1.2.0-launchless-source.zip`) |

The Linux packages workflow builds the same engine versions for Linux x64 and includes the resulting `SHA256SUMS`, GPL texts, and corresponding sources under `engines/linux-x64`. The sources include [xdelta3](https://github.com/jmacd/xdelta/tree/0525275fe4b553a10f38e455d30c60dc6ed9b45d), the Apache-2.0 submodule used by gogdl to apply delta patches.

The Flatpak also includes [umu-launcher 1.4.4](https://github.com/Open-Wine-Components/umu-launcher/tree/cf3d1b107147480c447ffbfb3f789dc74335074c) (GPL-3.0) to start Windows games through Proton. The manifest verifies the upstream zipapp and license by SHA-256. AppImage and portable installations use a system installation of umu-launcher.

## Native, .NET, and web libraries

- **Avalonia UI and Avalonia.Wayland** (`12.2.1`) — MIT License, Copyright 2013–2026 The AvaloniaUI Project. https://github.com/AvaloniaUI/Avalonia
- **SkiaSharp** (`3.119.4`) — MIT License, Copyright (c) Microsoft Corporation / SkiaSharp Contributors (wraps Skia, BSD-3-Clause). https://github.com/mono/SkiaSharp
- **HarfBuzzSharp** (`8.3.1.1`, bundled via Avalonia) — MIT License (wraps HarfBuzz, Old MIT). https://github.com/mono/SkiaSharp
- **SDL3** (3.2.30) — zlib License, Copyright (C) 1997-2025 Sam Lantinga. Windows bundles `SDL3.dll`. The AppImage and portable build compile SDL3 for controller input from the [verified upstream release](https://github.com/libsdl-org/SDL/releases/tag/release-3.2.30) and ship its license. Flatpak uses SDL3 from the Freedesktop runtime.
- **System.Security.Cryptography.ProtectedData** (`10.0.14`) — MIT License, Copyright .NET Foundation and Contributors. https://github.com/dotnet/runtime
- **Tmds.DBus.Protocol** (`0.94.1`) — MIT License. https://github.com/tmds/Tmds.DBus
- **Flatpak video libraries** — [libmpv 0.41.0](https://github.com/mpv-player/mpv/tree/v0.41.0) (LGPL-2.1-or-later build), [libplacebo 7.349.0](https://github.com/haasn/libplacebo/tree/v7.349.0) (LGPL-2.1-or-later), and [libass 0.17.5](https://github.com/libass/libass/tree/0.17.5) (ISC). Their source revisions are pinned in the Flatpak manifest and the licenses ship in the bundle.
- **HtmlAgilityPack** (`1.13.1`) — MIT License, Copyright ZZZ Projects Inc. Full license in [`native/win-x64/HtmlAgilityPack-LICENSE.txt`](native/win-x64/HtmlAgilityPack-LICENSE.txt). https://html-agility-pack.net/
- **Microsoft.Data.Sqlite** (`10.0.14`) — MIT License, Copyright (c) .NET Foundation and Contributors. https://github.com/dotnet/efcore
- **SharpCompress** (`0.50.12`) — MIT License, Copyright (c) Adam Hathcock. Pure-managed archive reading/decompression (`.7z`, Zstandard) with zero external native binaries. https://github.com/adamhathcock/sharpcompress
- **Microsoft.Web.WebView2** (`1.0.4314.35`) — Microsoft WebView2 SDK License, Copyright (c) Microsoft Corporation. https://developer.microsoft.com/microsoft-edge/webview2/
- **dash.js** (`5.3.0`, `src/LaunchLess.Core/Assets/VideoPlayer/dash.all.min.js`) — BSD-3-Clause License, Copyright (c) 2015 Dash Industry Forum. Full license in [`src/LaunchLess.Core/Assets/VideoPlayer/DASHJS-LICENSE.md`](src/LaunchLess.Core/Assets/VideoPlayer/DASHJS-LICENSE.md). Bundled sub-dependency notices (`buffer` MIT, `codem-isoboxer`, `fromcodepoint`, `ieee754` BSD-3-Clause) are in [`src/LaunchLess.Core/Assets/VideoPlayer/dash.all.min.js.LICENSE.txt`](src/LaunchLess.Core/Assets/VideoPlayer/dash.all.min.js.LICENSE.txt).

## Optional external tools (not bundled)

- **System libmpv** — GPL-2.0-or-later or LGPL-2.1-or-later depending on the library build. Used by non-Flatpak Linux installations for embedded video. https://mpv.io/
- **Gamescope**, **GameMode**, and **MangoHud** — optional Linux session, launch, and monitoring tools. https://github.com/ValveSoftware/gamescope · https://github.com/FeralInteractive/gamemode · https://github.com/flightlessmango/MangoHud
- **Ludusavi** — MIT License, Copyright (c) 2020 Matthew T. Kennerly. https://github.com/mtkennerly/ludusavi — downloaded on demand from a verified release for save-game discovery and local backups.
- **Inno Setup 6** — used only at build time (`packaging/windows/build-installer.ps1`) to package the Windows installer. https://jrsoftware.org/isinfo.php

- **Optional external tools (invoked only if present on the user's system):** `yt-dlp` (Unlicense), `ffmpeg` (LGPL/GPL), `ddcutil` (GPL-2.0), `grim`/`scrot`, `gamemode`, `mangohud`, `gamescope`, `ludusavi` (MIT), `appimagetool` (MIT).

## Color themes and Console wallpapers

The 18 named color themes in `AppearanceThemeCatalog` follow open-source color schemes (adjusted where needed to satisfy WCAG contrast checks) and the theme collection of [Omarchy](https://github.com/omacom/omarchy) (see [`src/LaunchLess.Core/Assets/Themes/THIRD_PARTY.md`](src/LaunchLess.Core/Assets/Themes/THIRD_PARTY.md)):

- **Catppuccin** — https://github.com/catppuccin/catppuccin (MIT)
- **Nord** — https://github.com/nordtheme/nord (MIT)
- **Gruvbox** — https://github.com/morhetz/gruvbox (MIT)
- **Tokyo Night** — https://github.com/folke/tokyonight.nvim (Apache-2.0)
- **Rosé Pine** — https://github.com/rose-pine/rose-pine-theme (MIT)
- **Kanagawa** — https://github.com/rebelot/kanagawa.nvim (MIT)
- **Everforest** — https://github.com/sainnhe/everforest (MIT)
- **Omarchy** (Ethereal, Hackerman, Matte Black, Osaka Jade, Retro 82, Ristretto, Vantablack, Miasma, Solitude, Last Horizon, and Glaciar / "Lumon" palettes and wallpapers) — https://github.com/omacom/omarchy (MIT, Copyright (c) David Heinemeier Hansson)

The 76 wallpapers under `src/LaunchLess.Core/Assets/Wallpapers/` are resized and re-encoded copies from Omarchy's theme collection. Each artwork remains the property of its original creator. Known public-domain and artist attributions include:

- *"The Great Wave off Kanagawa"* by Katsushika Hokusai (public domain) — `kanagawa.jpg`
- *"The Backwater"* by Charles William Wyllie (public domain) — `gruvbox-the-backwater.jpg`
- *"A Basket of Flowers"* by Jan Brueghel the Younger, The Metropolitan Museum of Art (public domain) — `gruvbox-flower-basket.jpg`
- 17th-century Dutch and Flemish landscapes (public domain) — `gruvbox-village-square.jpg`, `gruvbox-idyllic-procession.jpg`
- *"Inner Levels"* by DVAULTZ — `last-horizon-new-horizons.jpg`
- *"Yoru Swirl Buck"* by Maxteabag — `tokyo-night-swirl-buck.jpg`

If you created one of these wallpapers and would like it credited differently or removed, please open an issue and it will be updated promptly.

## Ambient background music and UI sounds

When the user has not selected personal music, LaunchLess plays one of two unmodified CC0 1.0 ambient tracks under `src/LaunchLess.Core/Assets/Audio/Ambient/` (see [`src/LaunchLess.Core/Assets/Audio/THIRD_PARTY.md`](src/LaunchLess.Core/Assets/Audio/THIRD_PARTY.md)):

| File | Title | Author | Source | License |
|---|---|---|---|---|
| `Ambient/calm-ambient.mp3` | Calm Ambient 2 (Synthwave 15k) | The Cynic Project (cynicmusic.com, pixelsphere.org) | https://opengameart.org/content/calm-ambient-2-synthwave-15k | CC0 1.0 |
| `Ambient/contemplation.mp3` | Contemplation | Joth | https://opengameart.org/content/contemplation-0 | CC0 1.0 |

Interface sound effects (`UiSoundSynth.cs`) are synthesized procedurally by LaunchLess with no third-party audio samples.

## Avatars

- **Bundled presets & test fixtures** (`src/LaunchLess.Core/Assets/Avatars/`): Six bundled `Pixel Art` avatars (plus `Lorelei` by Lisa Wischofsky and `Notionists` test fixtures) generated with [DiceBear](https://www.dicebear.com/) under CC0 1.0 (see [`src/LaunchLess.Core/Assets/Avatars/THIRD_PARTY.md`](src/LaunchLess.Core/Assets/Avatars/THIRD_PARTY.md)).
- **Xbox gamer pictures** (`XboxGamerpicCatalog.cs`) are downloaded on demand from Microsoft's public gamerpic server (`dlassets-ssl.xboxlive.com`). They remain the property of Microsoft and the respective game publishers.
- The [README profile picture preview](docs/readme/profile-pictures.png) shows 16 Xbox gamer pictures and four custom crops of Steam Community artwork from [DOOM](https://store.steampowered.com/points/shop/app/379720) and [DOOM Eternal](https://store.steampowered.com/points/shop/app/782330) by id Software and Bethesda Softworks. These examples appear only in the documentation. The installer does not include them.
- **Steam Community avatars and frames** (`SteamCommunityItemCatalog.cs`): Not bundled. Loaded on demand from Steam's public community asset CDN; they remain the property of Valve and the respective game publishers.

## Storefront, platform, and brand marks

Storefront and platform icons under `src/LaunchLess.Core/Assets/Connections/` are bundled locally so they are never fetched at runtime (see [`src/LaunchLess.Core/Assets/Connections/README.md`](src/LaunchLess.Core/Assets/Connections/README.md)):

- **Simple Icons** (CC0 1.0, https://simpleicons.org/) — Steam, Epic Games, GOG, Battle.net, EA, Ubisoft Connect, Rockstar Games, Humble Bundle, PlayStation, and Xbox vector marks.
- **Green Man Gaming** — icon via [Wikimedia Commons](https://commons.wikimedia.org/wiki/File:Green_Man_Gaming_Icon.svg) (public-domain mark).
- **Amazon Games** — transparent white wordmark (`amazon-games.png`).
- **YouTube** (`src/LaunchLess.Core/Assets/Brand/youtube-logo-white.png`) — used strictly to attribute embedded YouTube game trailers.

All storefront, publisher, and platform names and trademarks belong to their respective owners. LaunchLess is not affiliated with Valve, Epic Games, GOG, Amazon, Blizzard, Electronic Arts, Ubisoft, Rockstar Games, Sony Interactive Entertainment, Microsoft, Nintendo, or Google.

## LaunchLess brand assets

The **LaunchLess** name and vertical rocket logo (`src/LaunchLess.Core/Assets/Brand/launchless-logo.svg`, `.png`, `.ico`) are original project brand assets and are not covered by the MIT code license. Forks and derivative builds are welcome, but please use your own name and logo.

### LaunchLess neutral minimalist bezels

The bundled 4:3, handheld, and arcade geometric bezel frames under `src/LaunchLess.Core/Assets/Bezels/` (`neutral-4x3.*`, `neutral-handheld.*`, `neutral-arcade.*`) are original LaunchLess assets released under **CC0 1.0 Universal** (see [`src/LaunchLess.Core/Assets/Bezels/THIRD_PARTY.md`](src/LaunchLess.Core/Assets/Bezels/THIRD_PARTY.md)). They contain zero third-party console trademarks or copyrighted artwork.
