# LauncherLess architecture

This document describes the source tree as inspected on 2 November 2026. The product version comes from `Version` in `src/LauncherLess.Desktop/LauncherLess.Desktop.csproj`; the library database schema is managed by `DatabaseMigrations.CurrentVersion` (currently 16). Older implementation plans and handoff notes are dated snapshots, not live contracts. For audit work and remaining evidence, see [`docs/PLAN_CORRECCION_AUDITORIA_0.11.7.md`](docs/PLAN_CORRECCION_AUDITORIA_0.11.7.md).

## Application layers

| Layer | Main files | Responsibility |
|---|---|---|
| Startup and shared resources | `src/LauncherLess.Desktop/App.xaml`, `App.xaml.cs` | WPF resources, language, shared shutdown and service lifetime. |
| Desktop shell | `MainWindow.xaml`, `MainWindow.xaml.cs`, `MainWindow.*.cs` | Desktop navigation, dialogs, and wiring to view models and services. |
| Presentation state | `ViewModels/MainViewModel*.cs` | Selection, filters, commands, progress, and observable state. Partials group related presentation areas. |
| Console presentation | `ControllerWindow.cs`, `ControllerWindow.*.cs` | Full-screen controller navigation and focus. It shares the same library and services. |
| Domain and persisted models | `Models/` | Games, copies, accounts, jobs, sessions, offers, and explicit provider states. |
| SQLite persistence | `Infrastructure/LibraryStore*.cs`, `DatabaseMigrations.cs` | Library reads/writes, transaction boundaries, and forward schema migrations. |
| Application services | `Services/` | Store clients, authentication, synchronization, launch/install policy, image storage, activity, and backups. |
| Installer | `build-installer.ps1`, `packaging/LauncherLess.iss` | Windows x64 publish, isolated staging, installer, and payload hash manifest. |

`LibraryStore` is the persistence authority for the local library. `LibraryOperationGate` coordinates library replacement and other multi-step operations with active work. UI event handlers should call view-model or service methods instead of embedding SQL or provider protocol rules.

## Core records and identities

- `Games` is the canonical library entry. A game can group multiple provider or local copies.
- `GameCopies` stores a launch source, provider identity, installation state, and observed playtime. `StableId` identifies the local copy across queued work and reorganizations.
- Provider ownership and observations remain account scoped. A missing or private provider value is not converted into a newly confirmed zero.
- `PlaySessions` represents activity observed by LauncherLess. A game launched through a client protocol is not credited as locally tracked unless a matching process is observed.
- `DownloadJobs` capture copy, account, provider catalog, and library identities when created. A worker rechecks them before running and before recording a managed installation receipt.
- `RetiredCopies` records the provider identity of a logically retired copy. The retained `GameCopies` row remains the import match, while its retired state stays set; retirement keeps history and files and is blocked while a session or unresolved download job exists.
- `Collections` group games; membership deletion leaves the games intact. Saved controller filters referencing a deleted collection are repaired to the unfiltered state.

## Critical service boundaries

## Provider capability and evidence

The capabilities below describe code present in the current tree. Test and live results are historical evidence from dated delivery notes; they were not rerun during this audit implementation.

| Provider | Implemented | Historical offline evidence | Historical live evidence and limits |
|---|---|---|---|
| Steam | Library, playtime, local installation scan, achievements, and official-client launch. | Prior Windows/WPF and simulated-provider checks are recorded in the October handoff and achievement notes. | On 28 October 2026, a read-only sample returned 42 owned games and complete progress for 9 of 10 sampled games after privacy was changed by the user. This does not validate the current audit changes. |
| Epic | Account library, playtime, achievements where exposed, installed-game detection, Legendary-managed installation, and official-client launch. | Prior simulated API and WPF evidence is in [`docs/EPIC_DELIVERY.md`](docs/EPIC_DELIVERY.md). | On 27 October 2026, an account inventory was imported twice against a temporary database copy. The note does not cover current managed-download behavior. |
| GOG | Account library and observed playtime, local discovery, Galaxy launch, and gogdl-managed installation with a supported content-language set. | Prior pagination, account-scope, and UI checks are recorded in [`docs/GOG_ROCKSTAR.md`](docs/GOG_ROCKSTAR.md). | On 28 October 2026, an account import returned 26 games; playtime was exposed for one. The compatibility endpoints are not guaranteed public APIs. |
| Rockstar | Recognized local installations and official-launcher handoff; local process observation. | Coverage is described in [`docs/GOG_ROCKSTAR.md`](docs/GOG_ROCKSTAR.md). | No live launch validation is claimed. Remote inventory, playtime, and achievements are unavailable. |
| Offers | Read-only provider feeds and local offer snapshots. HTTP is bounded by the client policy below. | Historical simulated checks are listed in the older area-specific notes. | No live offer-provider result is claimed for this audit work. |

Do not turn a historical result into a claim that the latest source tree was checked. The current audit plan records what still needs independent verification.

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

The primary library and local media live under `%LocalAppData%\LauncherLess`. The database is `library.db`; metadata images are content-addressed under `Media\Metadata`; achievement icons use `Media\Achievements`. Database backups preserve database references needed by media collection. Store credentials and engine profiles are protected by their provider-specific local credential storage and must not be added to backups or logs.

`DatabaseMigrations` uses SQLite `user_version`, a backup before migration, and a transaction for schema changes. Add a new forward migration for schema changes; do not rewrite earlier migration steps. The offers cache has its own schema version in `OffersCacheStore`.

## Build and release

Build the solution with:

```powershell
dotnet build LauncherLess.slnx --configuration Debug
```

The installer script reads the project `Version`, derives Inno Setup's four-part numeric version, publishes into a unique directory under `artifacts\staging`, and passes that exact directory to Inno Setup. The release installer and a JSON manifest of published file sizes and SHA-256 hashes are written under `artifacts\installer`. Staging cleanup validates the resolved path before deletion.

The repository includes a custom executable check project under `tests/LauncherLess.Checks`; its aggregate runner and Windows CI contract remain audit follow-up work. A successful build is not evidence that those checks or real provider flows passed. Follow the specific evidence table in the audit plan and do not claim live-account validation unless it was performed.
