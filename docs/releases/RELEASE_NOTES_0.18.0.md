# LaunchLess 0.18.0 Release Notes

## First Full Linux Support (Ubuntu 24.04+ LTS, Fedora 41/42+, CachyOS)

### Core Architecture & Portability
- Expanded `LaunchLess.Core` (`net10.0`) with unified `ILaunchLessPlatform` contracts, cross-platform `SkiaImageCodecService`, shared import/export/backup/bulk-edit/audio-synth services, and Linux portability hardening (Fedora Atomic/Bazzite `/home -> /var/home` symlink canonicalization, `0600`/`0700` secret file permissions, `inotify` watcher degradation fallback, and POSIX `PR_SET_PDEATHSIG` plugin host guard).

### Linux OS, Gaming & Compatibility Layer
- **Proton & `umu-launcher`:** Verified SHA-256 `umu-launcher` installer, `GAMEID`/`STORE` protonfixes propagation, GE-Proton multi-version browser/installer/uninstaller (SHA-512 verified), `WinePrefixManager` (`drive_c`, `winecfg`, `winetricks`, automatic Windows save-path mapping into `pfx/drive_c/users/steamuser`), and native/Proton GOG cloud save support.
- **Scanners & Stores:** Steam (native, Flatpak, Snap), Epic (`legendary`), GOG (`gogdl` native Linux + Proton), Amazon (`nile` hardened), itch.io (`butler.db` + API), Heroic, Lutris (with YAML prefix extraction), Wine prefix scanner for EA/Ubisoft/Battle.net/Rockstar, native Linux `.desktop` game scanner, and 32 emulator presets including RetroDECK + Flatpak ROM sandbox permission checks.
- **D-Bus, PipeWire & Processes:** Managed `Tmds.DBus.Protocol` integration for `login1`, `UPower`, `PowerProfiles`/`tuned-ppd`, `NetworkManager` (connectivity + Wi-Fi networks), `BlueZ` (devices + connect/pair), `Notifications`, `org.freedesktop.secrets`, XDG Portals (`Background`, `OpenURI`, `GlobalShortcuts`), `StatusNotifierItem` tray + `malloc_trim(0)`, per-process PipeWire `sink-inputs` mixer, `systemd-run --user --scope` + `cgroup.freeze` v2 Quick Resume with `paused.json` crash recovery, `ddcutil` brightness, `hwmon` temperatures, and `/proc/net/dev` telemetry.

### Avalonia Desktop, Console & In-Game Overlay
- **Desktop Mode:** Collapsible sidebar, `JustifiedCoverPanel` cover grid, Table view, dedicated Settings hub (language, accessibility, GE-Proton manager, speed limiter, `.llbackup`/JSON import & export, diagnostics), Bulk Edit, Add Game (`.desktop` scanner), Friends & Global Achievements (with Steam OpenID loopback login), Uninstall confirmation (with XDG Trash), YouTube `yt-dlp` trailer player, and styled modal dialogs.
- **Console Mode & Overlay:** Dedicated fullscreen `ConsoleShellWindow` with dynamic Xbox/PlayStation/Nintendo/Steam Deck glyphs, LB/RB tab navigation, `SurpriseWheelView`, `ConsoleIdleScreen`, `GameLaunchScene`, `VirtualPointerOverlay`, and `GameOverlayWindow` (Quick Resume, per-game PipeWire audio mixer, checklist notes, session timer, safe `SIGTERM`→`SIGKILL` force-quit, and hardened Gamescope session script).

### Packaging & Distribution
- Single Linux `x64` pipeline (with `linux-arm64` readiness) for **Flatpak** (with MangoHud, gamescope, and ffmpeg-full extensions), **AppImage** (with `.bak` backup & relaunch updater), **portable `.tar.gz`**, plus `.deb`, `.rpm`, and AUR `PKGBUILD.template` generators.
