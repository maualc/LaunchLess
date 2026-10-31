# LauncherLess 0.11.1

This maintenance release fixes the startup failure introduced in 0.11.0 and improves library and offer responsiveness.

## Corrections

- Fix the missing shared XAML style that prevented the main window from opening.
- Keep manual launches visible even when automatic startup is configured to use the system tray.
- Report initialization errors with a local diagnostic log and move initial database work off the UI thread.
- Cancel pending startup safely when the window closes before initialization finishes.
- Fix GOG credential checks acquiring the same engine-profile lock twice.
- Wait for the download worker during shutdown, retain download size estimates, and correct MSI prerequisite paths.
- Exclude download-engine credentials and pending download jobs from exported and restored backups.
- Preserve filters during transient empty selections and restore appearance using stable setting IDs.
- Update sidebar collections in bulk and cache repeated translations with a bounded cache.
- Index library titles and Steam AppIDs for offer matching instead of scanning the entire library for each offer.

## Validation

Release compilation succeeds without warnings. The general suite passes 468 checks, with additional startup, controller, browser-runtime, storefront, offer and WPF interaction checks. In the local stress test, matching 5,000 offers against 1,201 games took 92 ms and the longest input heartbeat gap was 145 ms. These timings depend on the machine.

Real account downloads, purchases, elevated prerequisite installers and physical controller hardware were not exercised by this regression run. Existing GOG legacy-setup limitations still apply.

## Windows installer

File: `LauncherLess-Setup-0.11.1.exe`. Windows 10/11 x64. Install over the existing version to keep the local library. The installer is not code-signed.
