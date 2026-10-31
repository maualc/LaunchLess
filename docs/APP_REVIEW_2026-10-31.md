# Application review — 2026-10-31

Reviewed startup and single-instance activation, WPF resource loading, library filtering and presentation, SQLite migration coverage, downloads and engine profiles, shutdown, backup redaction, settings, localization and offer matching. Existing general, controller, browser, storefront and offer checks cover additional persistence, synchronization, metadata and account boundaries. This is a regression review, not a claim that every live account or game has been exercised.

## Corrections

- Reproduced the 0.11.0 startup crash: DownloadsView could not resolve the window-local SectionLabel style. The style now belongs to the application resource dictionary, and an actual WPF startup check constructs the downloads view in all nine languages and shows the main window.
- Found a stale installed 0.10.5 process without a visible window. Restarted it during diagnosis. Manual launches no longer inherit the automatic-start tray hiding preference; explicit --tray launches retain tray behavior.
- Database initialization runs on a worker before the main window is created. Initialization failures are reported and recorded in the bounded local Logs/startup-error.log instead of being silently discarded.
- Removed nested acquisition of the GOG engine-profile semaphore when checking credentials during launch/download. A timeout-bounded regression verifies that missing credentials return an error instead of hanging.
- Shutdown awaits the download worker before exiting and before disposing the account services.
- Download progress retains an existing size estimate when the engine emits progress without a total. MSI installer paths retain their Windows directory separators.
- Exported and imported backups exclude DownloadEngineProfiles and DownloadJobs. Tests inspect the exported database directly and verify the original credentials remain intact.
- Resetting appearance uses stable setting IDs. Transient null filter selections no longer reset the selection or schedule another library update.
- Sidebar replacement emits a single collection reset instead of thousands of individual insertion notifications. Translation results use a bounded cache keyed by culture and source text.
- A managed stack sample identified repeated normalization of every library title for every incoming offer on the UI thread. Offer matching now builds title, Steam AppID and game-ID indexes once per library snapshot, preserving ambiguous-match rejection and manual links. A deterministic 5,000-offer / 1,201-game check replaces reliance on live store traffic in the visual regression.

## Validation and limits

Release compilation succeeds without warnings. The general suite passes 468 checks; localization passes 52; offers 108; storefront/WebView2 46; controller 78; browser runtime 81; startup 13. The startup fixture uses a separate Application and temporary library, awaits initialization, and checks closure during startup without invoking production single-instance behavior. Pending initialization is canceled before window resources are disposed. Performance sampling measured a 34 ms median for the 1,000-game / 20,000-session controller library and effectively immediate return to the calling thread. Matching 5,000 offers against 1,201 games took 92 ms in the local regression. Timings are local measurements.

The WPF regression passes repeated typing/deleting, collection/source filters, paging, concurrent refresh, session updates, window controls and the theme/DPI render matrix. Its longest input heartbeat gap was 145 ms after the offer-index correction, compared with 15–32 seconds during diagnosis.

No real purchase, account sign-in, full game download, elevated redistributable installation or controller hardware validation was performed. Those remain live integration scenarios. These corrections are delivered in 0.11.1; the original 0.11.0 release is retained.

## Local repair

Built the corrected Windows installer and updated the existing per-user installation successfully (installer exit code 0). The installed executable creates the LauncherLess window and remains running; launching it again exits successfully while retaining a single instance. The local repaired installer is artifacts/installer/LauncherLess-Setup-0.11.0-repaired.exe. The corrections are included in the 0.11.1 release.
