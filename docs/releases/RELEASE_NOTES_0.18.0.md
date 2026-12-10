# LaunchLess 0.18.0

**LaunchLess 0.18.0** is a landmark cross-platform release bringing **first-class native Linux support** alongside the complete **Windows 10/11 Desktop & Console** experience — powered by a single shared `.NET 10` / SQLite core, with no mandatory cloud account and zero telemetry.

---

## Downloads & Installation

### Windows 10 (22H2+) / Windows 11 (`x64`)
- **`LaunchLess-Setup-0.18.0.exe`** — Self-contained per-user installer (no administrator privileges required; preserves and backs up your local library in `%LocalAppData%\LaunchLess`).
- **`LaunchLess-Setup-0.18.0.manifest.json`** — Build metadata and SHA-256 verification manifest (`AB82194102487DBC97BF1E312E5BC1B5A6DFDAFCA93E9C76498120C17F169DDC`).
- *Note:* The installer is not code-signed yet, so Windows SmartScreen may show an unknown-publisher prompt.

### Linux (`x64` — Ubuntu 24.04+ LTS, Fedora 41/42+ & Atomic/Bazzite, CachyOS / Arch)
- **`LaunchLess-0.18.0-linux-x64.tar.gz`** — Self-contained portable Linux build bundling the Avalonia Desktop & Console app, isolated `LaunchLess.PluginHost`, `libSDL3.so.0`, verified `legendary` / `gogdl` / `nile` download engines, `launchless-gamescope-session`, and desktop metadata.
- **`LaunchLess-0.18.0-linux-x64.tar.gz.sha256`** — SHA-256 checksum (`5ed4b5120ef42e3c57ca8e268521596febd82a61c0409122e1af4c2a27ac4af7`).
- **Quick start on Linux:**
  ```bash
  sha256sum -c LaunchLess-0.18.0-linux-x64.tar.gz.sha256
  tar -xzf LaunchLess-0.18.0-linux-x64.tar.gz
  ./LaunchLess/LaunchLess.App.Avalonia
  ```
  Pass `--console` to start directly in fullscreen Console mode, `--wayland` for native Wayland, or `--portable` to keep data in an adjacent `Data/` folder.

---

## What's Included in 0.18.0

### 1. First Full Native Linux Support (`LaunchLess.App.Avalonia`)
- **Windows-Parity Desktop & Console Shell:** Complete dark artwork-led Desktop UI and fullscreen 10-foot Console UI built with Avalonia UI + SkiaSharp, startup preload screen, local artwork/details caches, collapsible left sidebar, embedded sections (Offers, News, Stores, Connections, Downloads, Emulation, Profile, Activity, Media/Captures, Settings), and consistent custom-styled dialogs.
- **"Playable on Linux" Compatibility Engine & Filter:**
  - Multi-layer compatibility evaluation combining **user manual overrides**, **deterministic local rules** (emulated ROMs & native Linux executables → Native; Xbox PC / Microsoft Store exclusives → Unsupported), **AreWeAntiCheatYet** (cached dataset covering Steam, Epic, EA, Ubisoft, Battle.net, and Rockstar), **ProtonDB** tiers (`Native`, `Platinum`, `Gold`, `Silver`, `Bronze`, `Borked`), and **Steam Deck** compatibility reports (`Verified`, `Playable`, `Unsupported`) cached in SQLite.
  - One-click **Playable on Linux** filter in the Library header dropdown and Quick Filters bar, plus 5 granularity modes in Saved Filters (*Any*, *Playable on Linux*, *Confirmed playable only*, *Linux Native / Emulated only*, *Unsupported on Linux only*).
  - Interactive compatibility pill badge in Game Details with color-coded indicator, detailed tooltip, and flyout menu to mark a game as playable/unsupported manually, revert to automatic detection, or refresh compatibility data on demand.
- **Proton, `umu-launcher` & Gaming Wrappers:**
  - Verified SHA-256 `umu-launcher` integration with `GAMEID` / `STORE` protonfixes propagation.
  - Built-in **GE-Proton** multi-version browser, SHA-512-verified installer, and uninstaller.
  - Per-game **Compatibility** settings: Wine prefix management (`drive_c`, `winecfg`, `winetricks`, automatic Windows save-path translation into `pfx/drive_c/users/steamuser`), **Gamescope**, **GameMode**, **MangoHud** (profile and per-game presets), hybrid GPU offload, and `launchless-gamescope-session`.
- **Deep Linux Desktop & Hardware Integration:**
  - Native D-Bus integration (`Tmds.DBus.Protocol`) for `login1`, `UPower` (battery), `power-profiles-daemon` / `tuned-ppd`, `NetworkManager` (connectivity & Wi-Fi), `BlueZ` (Bluetooth devices), `Notifications`, `org.freedesktop.secrets` (with `0600` AES-256-GCM fallback in minimal/Gamescope sessions), XDG Portals (`Background`, `OpenURI`, `GlobalShortcuts`, Trash), and `StatusNotifierItem` system tray with `malloc_trim(0)` memory trimming.
  - Per-process **PipeWire** audio mixer (`sink-inputs`), `ddcutil` display brightness, `hwmon` temperatures, `/proc/net/dev` telemetry, and active-session sleep/screensaver inhibition.
  - **Quick Resume on Linux:** `systemd-run --user --scope` + `cgroup.freeze` v2 / `SIGSTOP` pause & resume from the overlay or Console Quick Menu, with `paused.json` crash recovery.
  - **Embedded CEF Browser:** Integrated Chromium browser for persistent storefront sessions (Steam, Epic Games, GOG, EA, Ubisoft, Battle.net, Rockstar, Xbox, PlayStation), built-in Stores tabs, News article reader, and Steam Chat — including embedded GOG sign-in and clean shutdown handling.
  - **Linux Packaging & Portability Hardening:** Portable `.tar.gz`, Flatpak, AppImage (with verified `.bak` updater), `.deb`, `.rpm`, and AUR `PKGBUILD` builders; Fedora Atomic/Bazzite `/home -> /var/home` canonicalization; `inotify` watcher fallback; POSIX `PR_SET_PDEATHSIG` plugin host guard; and cross-OS portable database preservation (Windows and Linux install paths never overwrite each other).

---

### 2. Unified Multi-Store Library, Views & Organization
- **Multi-Store Discovery & Account Sync:**
  - **Steam** (native, Flatpak, Snap, Steam Web API + Community fallback, Steam Families shared copies).
  - **Epic Games**, **GOG**, **Amazon Games**, **itch.io** (`butler.db` + API), **EA app**, **Ubisoft Connect**, **Battle.net**, **Rockstar Games**, **Xbox**, **PlayStation**, **Heroic**, **Lutris** (with YAML Wine prefix extraction), local `.exe`/`.desktop` games, and **Playnite** read-only importer + JSON library exchange.
- **Flexible Library Views:**
  - **Cover Grid** (`JustifiedCoverPanel` with adaptive artwork aspect ratios and refined row spacing across Windows & Linux), **List view**, and virtualized **Table view** with customizable **Columns** picker.
  - **Bulk Edit with Undo:** Multi-select bar to update favorites, tags, collections, completion statuses, or hidden state in batch with `Ctrl+Z` undo.
- **Smart & Saved Filters:**
  - Quick filters (`All`, `Installed`, `Playable on Linux` on Linux, `Favorites`, `Unplayed`, `Recently played`, `Emulation`, `Hidden`) plus custom saved filter presets with live match counts, pinning, reordering, store/tag/status/HLTB duration/controller/Linux compatibility rules.
- **Library Management:**
  - Backlog completion statuses (*To Play, Playing, On Hold, Completed, 100%, Dropped*), custom collections & sidebar categories, **Game Groups & Duplicates** (merge/split across stores, pick preferred launch copy, retire copies), copy provenance badges, optional auto-closing of third-party launchers on exit, per-game launch arguments/environment variables/companion tools, and **Command Palette** (`Ctrl+K`).

---

### 3. Rich Game Pages, Media & Metadata
- **Artwork & Metadata Enrichment:** Automatic artwork headers, covers, logos, and screenshots from Steam, Epic Games, Xbox Store, **IGDB**, and **PCGamingWiki** (audio/subtitle languages, display capabilities, technical metadata, and save paths — even for non-Steam and local games).
- **Trailers & Description Clips:** Inline trailer and Steam description clip playback using `dash.js` / WebView2 on Windows and `libmpv` software frames + AVIF transcoding / GIF fallback / `yt-dlp` YouTube trailers on Linux.
- **HowLongToBeat & Surprise Me:** Automatic HLTB main/extra/completionist times, HLTB library index, Desktop duration picker, and animated **Surprise Wheel** in Console.
- **Personal Notes & Captures:** Per-game notes with interactive checkboxes and auto-save, plus a personal **Captures** gallery for screenshots and video clips.

---

### 4. Integrated Downloads, Cloud Saves & Backups
- **Download Queue (`legendary`, `gogdl`, `nile`):** Install, update, repair, pause/resume, cancel, retry, schedule exact start times, limit bandwidth, select Epic/GOG DLCs, reserve cumulative disk space, monitor live speed/disk charts, and run verified uninstalls.
- **Save Sync & Backups:**
  - Per-game local save snapshots (manual or automatic after exit) with pre-restore recovery copies.
  - **Epic Games, GOG, local folder, and portable ZIP save sync** with conflict resolution (including Proton prefix save mapping on Linux) and optional **Ludusavi** CLI integration.
  - Full `.llbackup` library backup & restore (merge or replace).

---

### 5. Emulation & RetroAchievements
- **Local-First & Legal-by-Design:** LaunchLess never bundles, hosts, or links ROMs, BIOS/firmware, keys, or third-party emulator binaries.
- **32+ Emulator Presets & Guided Setup:** Guided setup wizard, profile validator, auto-detection (native, `winget`, Flatpak, AppImage, EmuDeck, RetroDECK), incremental ROM folder scanner with live folder watcher, multi-disc `.m3u` support, and per-folder exclusions.
- **RetroAchievements & Catalog Tools:** Pure-C# `rcheevos` hashing across 50+ systems (`.zip`/`.7z`, compressed CHD v5, `.pbp`, `.rvz`/`.wia`, `.wbfs`, `.3ds`), BIOS MD5/SHA-1 verification, local DAT / MAME `-listxml` import, reversible `.launchless.bak` config sync, layered `Profile → System → Game` overrides, visual Save States gallery (Hardcore-safe direct resume + pre-overwrite backups), and CC0 minimalist bezels + RetroArch CRT shader overrides.

---

### 6. Fullscreen Console Mode & In-Game Overlay
- **10-Foot Controller UI:** Animated Console entry, Home screen with live trailers & screenshot backdrops, paginated Console Library with Filters modal, Console Offers & Wishlist, dedicated Console Stores browser, Achievements & Platinum trophy showcase, News, Downloads, and Captures lightbox.
- **SDL3 Input & Navigation:** Automatic Xbox, PlayStation (DualSense/DualShock), Nintendo, and Steam Deck glyphs; seamless in-place focus navigation into top bars and sections; joystick virtual cursor (`VirtualPointerOverlay`); and auto-triggered compact on-screen virtual keyboard (OSK).
- **Quick Menu & Ambient Audio:** Press `F6` (or controller shortcut) for Quick Menu with system volume/output switcher, display Auto-HDR (Windows 11) & brightness, power profiles, Wi-Fi/Bluetooth, Discord Rich Presence, power actions, and ambient or personal local music player (with animated Desktop vinyl popover).
- **In-Game Overlay:** Opens over running games (Guide button / desktop shortcut) with per-app audio mixer, per-game checklist notes, session timer, achievements, performance telemetry, **Quick Resume** pause/resume, and safe force-quit.

---

### 7. Social, Offers, News, Profiles & Plugins
- **Friends & Achievements:** Live Friends rail across Steam, Epic, GOG, Xbox, EA, Ubisoft, Rockstar, and PlayStation (with offline fallback in collapsed rail), integrated Steam Chat, global/per-game Achievements with rarity and platinums, and **Steam Library Comparison** with friends.
- **Profile Analytics:** Play streaks, 7-day / 14-day / 52-week activity calendar, playtime totals, profile platinums, and Year in Review.
- **Offers Hub:** Featured & Recommended hero with 12-second auto-advance countdown and hover crossfade, animated 5-card category carousels, full-width adaptive catalog grid, country/store/category filters, wishlist, Steam/Epic/GOG/PS/Xbox/GMG/Humble/GamerPower sources, and optional IsThereAnyDeal historical lows & price-target alerts.
- **Embedded News Hub:** Curated gaming, esports, and official platform RSS/Atom feeds with embedded Windows-style Feed Manager, site logos, language filter, custom feed validator, and in-app article reader.
- **Themes, Wallpapers & Avatars:** 18 named themes, 9 Desktop palettes + custom palettes, 5 procedural Console waves/stars backgrounds, 76 curated wallpapers, and multi-profile avatars (6 Pixel Art presets, 435 Xbox gamer pictures, Steam animated avatars/frames, or local cropped images/GIFs).
- **Out-of-Process Plugin Runtime:** Isolated `LaunchLess.PluginHost` worker with declarative & `.NET` plugin support, explicit permission prompts, encrypted per-plugin settings, trust snapshots, safe mode, and automatic crash recovery.

---

## Full Changelog Highlights (since `v0.12.2`)
- Rebranded from LauncherLess to **LaunchLess** with official vertical rocket branding.
- Built the complete **Linux x64** port (`LaunchLess.Core` + `LaunchLess.Platform.Linux` + `LaunchLess.App.Avalonia`) reaching Desktop, Console, and Overlay parity with Windows.
- Added **Playable on Linux** compatibility engine (`AreWeAntiCheatYet` + `ProtonDB` + `Steam Deck` + manual overrides).
- Added full **Emulation & RetroAchievements** suite, **Quick Resume**, **Portable mode**, **Command Palette**, **Table view & Bulk Edit with Undo**, **Out-of-process Plugin Host**, **Cloud Save Sync**, **DLC & Disk Space Queue**, **IGDB & PCGamingWiki enrichment**, **HowLongToBeat & Surprise Wheel**, **Steam Library Comparison**, **Profile 52-week analytics**, **Discord Rich Presence**, and **Auto-HDR / Device Quick Controls**.
