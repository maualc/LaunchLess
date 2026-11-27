# LauncherLess 0.12.1

This release redesigns game installation and download management, and integrates the uninstall confirmation into LauncherLess.

## Changes

- Redesign the install, update and repair setup with drive selection, free-space information and advanced options.
- Rebuild Downloads around current activity, a live download and disk activity chart, and clearer queue sections.
- Add one-time download scheduling with local date and time, persisted across restarts.
- Replace the desktop system uninstall prompt with an app-styled confirmation showing the game, storefront and install folder.
- Keep download controls and scheduling available in Console mode, with English and Spanish localization.
- Add Favorites, All and recent quick-launch sections to the desktop sidebar, and organize settings into focused categories.
- Show a hover download action on eligible uninstalled Epic and GOG covers, and record successful managed-game launches as recent.
- Add optional Windows notifications for downloads, price alerts and account reconnection, plus a close-to-tray preference.

## Validation

- The Windows x64 Release publish and installer build completed successfully. Automated checks were not run.

## Windows installer

File: `LauncherLess-Setup-0.12.1.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.

SHA-256: `07391DB812973262D2D1AFBE30A767C17CA0EC16C578AAEA22957550F47170D7`
