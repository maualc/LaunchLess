# LaunchLess architecture

This document describes the application's architecture and primary service boundaries. The product version comes from `LaunchLessVersion` in `Directory.Build.props`. The library database schema is managed by `DatabaseMigrations.CurrentVersion` in `src/LaunchLess.Core`.

## Application layers

| Layer | Main files | Responsibility |
|---|---|---|
| Startup and shared resources | `src/LaunchLess.Desktop.Wpf/App.xaml`, `App.xaml.cs` | WPF resources, language, shared shutdown and service lifetime. |
| Desktop shell | `MainWindow.xaml`, `MainWindow.xaml.cs`, `MainWindow.*.cs` | Desktop navigation, dialogs, and wiring to view models and services. |
| Presentation state | `ViewModels/MainViewModel*.cs` | Selection, filters, commands, progress, and observable state. Partials group related presentation areas. |
| Console presentation | `ControllerWindow.cs`, `ControllerWindow.*.cs` | Full-screen controller navigation and focus. It shares the same library and services. |
| Domain and persisted models | `src/LaunchLess.Core/Models/` | Games, copies, accounts, jobs, sessions, offers, and explicit provider states. |
| SQLite persistence | `src/LaunchLess.Core/Infrastructure/` | Library and profile reads/writes, transaction boundaries, and forward schema migrations. |
| Steam installation discovery | `src/LaunchLess.Platform.Windows`, `src/LaunchLess.Platform.Linux`, `src/LaunchLess.Core/Services/SteamInstallationScanner.cs` | Platform adapters locate clients. The core reads Steam library folders and installation manifests. |
| Platform contracts | `src/LaunchLess.Core/Platform/` | `ILaunchLessPlatform` root aggregate and 20+ platform contracts (`IPlatformPaths`, `ISecretProtector`, `IImageCodecService`, `IProcessTreeTracker`, `IGameSuspensionService`, `ISystemAudioMixer`, `ISystemDeviceControls`, `IGameOverlayHost`, `IShellIntegration`, etc.). |
| Linux Avalonia shell | `src/LaunchLess.App.Avalonia/` | Linux Desktop, dedicated Console Shell, and in-game Overlay UI: sidebar, cover grid/table views, filters, Surprise wheel, ROM/Heroic/Lutris/Playnite import, store connections, downloads, cloud saves, offers, captures, news, plugins, `libmpv` video, `SDL3` audio/gamepad, Quick Menu, and `GameOverlayWindow`. |
| Linux platform integration | `src/LaunchLess.Platform.Linux/` | XDG storage, Secret Service (`org.freedesktop.secrets`) + `0600` AES-256-GCM fallback, instance activation, store engines, native & Proton (`umu-run`/GE-Proton) launches, `systemd-run --user --scope` + `cgroup.freeze`/SIGSTOP Quick Resume, PipeWire mixer, Discord Unix IPC, XDG Portals (`Inhibit`, `OpenURI`, `Background`, `GlobalShortcuts`), `StatusNotifierItem` tray, and D-Bus device controls (`login1`, `UPower`, `PPD`/`tuned-ppd`, `NetworkManager`, `BlueZ`). |
| Shared plugin host | `src/LaunchLess.PluginHost/` | Out-of-process plugin worker, named-pipe RPC, permission enforcement, secret storage, quarantine, and safe mode shared across Windows and Linux. |
| Application services | `Services/` | Store clients, authentication, synchronization, launch/install policy, image storage, activity, and backups. |
| Installer | `packaging/windows/build-installer.ps1`, `packaging/LaunchLess.iss` | Windows x64 publish, isolated staging, installer, and payload hash manifest. |

`LibraryStore` is the persistence authority for the local library. `LibraryOperationGate` coordinates library replacement and other multi-step operations with active work. UI event handlers should call view-model or service methods instead of embedding SQL or provider protocol rules.

## Core records and identities

- `Games` is the canonical library entry. A game can group multiple provider or local copies.
- `GameCopies` stores a launch source, provider identity, installation state, and observed playtime. `StableId` identifies the local copy across queued work and reorganizations.
- Provider ownership and observations remain account scoped. A missing or private provider value is not converted into a newly confirmed zero.
- `PlaySessions` represents activity observed by LaunchLess. A game launched through a client protocol is not credited as locally tracked unless a matching process is observed.
- `DownloadJobs` capture copy, account, provider catalog, and library identities when created. A worker rechecks them before running and before recording a managed installation receipt.
- `RetiredCopies` records the provider identity of a logically retired copy. The retained `GameCopies` row remains the import match, while its retired state stays set; retirement keeps history and files and is blocked while a session or unresolved download job exists.
- `Collections` group games; membership deletion leaves the games intact. Saved controller filters referencing a deleted collection are repaired to the unfiltered state.

## Critical service boundaries

## Provider capability and evidence

The following table summarizes implemented provider capabilities and their main boundaries.

| Provider | Implemented capabilities | Boundaries |
|---|---|---|
| Steam | Library, playtime, local installation scan, achievements, and official-client launch. | Some profile or achievement data may be unavailable depending on account privacy and provider access. |
| Epic | Account library, playtime, achievements where exposed, installed-game detection, LaunchLess-managed installation, and official-client launch. | Provider compatibility endpoints may change; some playtime or achievement data is unavailable. |
| GOG | Account library and observed playtime, local discovery, Galaxy launch, and LaunchLess-managed installation for supported content languages. | Import and download availability depends on the connected account and gogdl support. |
| Rockstar | Recognized local installations, official-launcher handoff, and local process observation. | Remote inventory, playtime, and achievements are unavailable. |
| Offers | Read-only provider feeds and local offer snapshots, bounded by the HTTP client policy below. | Available data depends on each provider feed. |

### Launch and install actions

`GameInstallService` is the shared source for launch/install capability, destination, label, and disabled reason in desktop and Console UI. `GameLaunchService` reserves a launch before dispatch, deduplicates overlapping requests, observes local process identity, and releases the reservation when observation ends or times out. `LocalProcessTree` uses process ID plus creation identity to avoid following a reused PID.

Managed Epic/GOG installation and removal are handled by `DownloadQueueManager`. The queue uses account-bound profiles, explicit `NeedsAccount`/`NeedsReview` states, a per-job staging directory, and a receipt tied to copy/account/library identity. Uninstall only targets a path whose managed receipt still matches. The content language is independent of UI language; unsupported or unverifiable GOG selections require review. Transfer size is not treated as required free disk space.

### Localization and regional behavior

`LocalizationService` changes UI culture while retaining the system/provider culture and region for formatting, country, and currency choices. Store country selection must not be derived from the UI language. Activity periods use enum values with translated labels so changing language does not change the selected period.

### Metadata and image files

`MetadataImageStore` stages bounded downloads, validates image metadata before pixel decoding, and names published media by content hash. Its collector only considers managed hash-named files, retains images referenced by the active library or database backups, and uses a grace period. Per-operation rollback removes staging files; published files are reclaimed later so a shared image is never deleted by one failed edit.

Achievement icons have a 3 MiB transfer limit, concurrency limit, and a 2048 × 2048 / 4 Mi-pixel decode ceiling. The image header is inspected before full decode. UI image conversion requests a bounded decode width.

### External HTTP and installation snapshots

Offer requests use `Services/Offers/OfferHttp.cs`: 8 MiB response ceiling, no more than three attempts, a 20-second per-attempt deadline including body reads, and a 60-second total budget. A server-directed wait over 30 seconds is deferred to the next refresh. Steam installation discovery is a short-lived snapshot, explicitly invalidated after a Steam uninstall.

## Data locations and schema

On Windows, the application root is `%LocalAppData%\LaunchLess` and store sessions/secrets are protected with DPAPI (`ProtectedData`). On Linux, LaunchLess follows the XDG Base Directory specification (`XDG_CONFIG_HOME`, `XDG_DATA_HOME`, `XDG_CACHE_HOME`, `XDG_STATE_HOME`, `XDG_RUNTIME_DIR`) and supports portable mode via `portable.marker` (including next to `$APPIMAGE`) or `--portable` (`LAUNCHLESS_PORTABLE_DIR`). Linux credentials are protected with Secret Service (`org.freedesktop.secrets`, GNOME Keyring / KWallet) backed by HKDF-SHA256 + AES-256-GCM, falling back to a `0600` local key in headless/Gamescope sessions. Per-copy Linux compatibility overrides and managed installations are stored in forward-migrated tables `GameCopyLinuxRuntime` and `GameCopyLinuxInstallations` without altering Windows copy paths.

`DatabaseMigrations` uses SQLite `user_version` (currently schema v51, including `GameCopyLinuxRuntime`, `GameCopyLinuxInstallations`, emulation profiles, ROM folders/exclusions, multi-disc entries, DAT catalogs with CRC32/MD5/SHA-1 indexes, BIOS verification cache, and per-game retro extras), a backup before migration, and a transaction for schema changes. Add a new forward migration for schema changes; do not rewrite earlier migration steps. The offers cache has its own schema version in `OffersCacheStore`.

### Emulation services (`Services/Emulation/`)

All core emulation services live in `LaunchLess.Core` so Windows (WPF) and Linux (Avalonia) share identical behavior: pure-C# `rcheevos` hashing (cartridge, handheld, and optical containers including `.7z` via SharpCompress, compressed CHD v5, `.pbp`, `.rvz`/`.wia`, `.wbfs`, and `.3ds`), sandboxed archive extraction with zip-slip and size-bomb guards, offline BIOS MD5/SHA-1/size verification, reversible `.launchless.bak` emulator config and RetroArch per-game/per-system shader & CC0 bezel overrides, Hardcore-guarded RetroArch localhost UDP session commands, layered `Profile → System → Game` launch overrides, and `EmulationCompliancePolicy` enforcement.

## Build and release

Build the solution with:

```powershell
dotnet build LaunchLess.slnx --configuration Debug
```

The installer script reads the shared `LaunchLessVersion`, derives Inno Setup's four-part numeric version, publishes into a unique directory under `artifacts\staging`, and passes that exact directory to Inno Setup. The release installer and a JSON manifest of published file sizes and SHA-256 hashes are written under `artifacts\installer`. Staging cleanup validates the resolved path before deletion.

GitHub Actions runs the Windows regression suite and shared core checks on Windows. The Ubuntu job runs Nile hardening tests, core checks, Linux platform checks, Avalonia headless UI & appearance checks, and the Linux plugin host check; a distro container matrix also runs `Core.Checks` and `Linux.Checks` on Fedora 42 and CachyOS.

The Linux packages workflow builds the portable `.tar.gz`, AppImage, Flatpak, `.deb`, `.rpm`, and AUR `PKGBUILD` from the same commit and validates Console startup on X11 (Xvfb), native Wayland (Weston), Flatpak `libmpv` video playback, and Fedora/CachyOS boot containers. Package builders place their outputs and SHA-256 manifests in `artifacts/installer`.
