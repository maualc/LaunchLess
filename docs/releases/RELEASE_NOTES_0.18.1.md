# LaunchLess 0.18.1

**LaunchLess 0.18.1** is a maintenance and polish release for **Windows 10/11** and **Linux (`x64`)**, refining Desktop library cards, Friends panels, Offers browsing, and Linux Console performance and parity.

---

## Downloads & Installation

### Windows 10 (22H2+) / Windows 11 (`x64`)
- **`LaunchLess-Setup-0.18.1.exe`** — Self-contained per-user installer (no administrator privileges required; preserves and backs up your local library in `%LocalAppData%\LaunchLess`).
- **`LaunchLess-Setup-0.18.1.manifest.json`** — Build metadata and SHA-256 verification manifest.
- *Note:* The installer is not code-signed yet, so Windows SmartScreen may show an unknown-publisher prompt.

### Linux (`x64` — Ubuntu 24.04+ LTS, Fedora 41/42+ & Atomic/Bazzite, CachyOS / Arch)
- **`LaunchLess-0.18.1-linux-x64.tar.gz`** — Self-contained portable Linux build bundling the Avalonia Desktop & Console app, isolated `LaunchLess.PluginHost`, `libSDL3.so.0`, verified `legendary` / `gogdl` / `nile` download engines, `launchless-gamescope-session`, and desktop metadata.
- **`LaunchLess-0.18.1-linux-x64.tar.gz.sha256`** — SHA-256 checksum.

---

## What's New in 0.18.1

### Desktop Library, Navigation & Friends (Windows & Linux)
- **Library Card Metadata:** Added platform icons and playtime labels directly on Desktop library cards.
- **Hover Previews:** Added library cover hover previews and collapsed Friends panel hover previews across Windows and Linux.
- **Custom Friend Avatars & Detail Actions:** Added custom friend profile pictures in both Windows and Linux Friends panels, plus an anchored Linux friend detail popup with nickname and avatar actions.
- **Organization & Command Palette:** Added sidebar category reordering and game covers in the Command Palette (`Ctrl+K`).
- **Offers Improvements:** Added Featured carousel side peeks, uniform catalog cards, improved list selection, and internal browser opening for Offers links.

### Linux Desktop & Console Parity (`LaunchLess.App.Avalonia`)
- **Console Performance:** Virtualized the Linux Console Home rail, cached backdrops, and lazy-loaded media for smoother navigation.
- **Console Lifecycle & Chrome:** Hid Linux Console mode window title bar decorations and fixed reopening Linux Console mode after returning to Desktop.
- **Console Feature Parity:** Aligned Linux Console Connections, Achievements pagination, Play button, idle screen, profile editing (including GIF avatars), and appearance previews with Windows.
- **Linux Connections & Desktop Polish:** Added live sync progress and completed storefront sign-ins in Linux Connections, centered Linux startup with proper window chrome and icons, and restored dialog ownership, shortcuts, and profile actions in Linux Desktop views.

### Quality & CI Reliability
- Stabilized Windows `media` and `idle screen launch` automated checks under CI load and updated Linux Avalonia checks for the current Offers Grid view and Console top navigation tabs.
