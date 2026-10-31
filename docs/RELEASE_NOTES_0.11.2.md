# LauncherLess 0.11.2

This maintenance release fixes controller navigation and prevents the application from closing when a download first appears.

## Changes

- Fix a WPF binding failure that closed the app when displaying download progress.
- Include Downloads in controller navigation and show an empty-queue message when no jobs exist.
- Keep the controller focus frame visible as focus moves from the navigation bar to library games.
- Show L1 and R1 beside the controller navigation bar and in the control hints.
- Replace storefront browser text controls with clear navigation, reload, home and open-external icons.
- Keep English and Spanish as app languages and remove the other localization catalogs.

## Validation

- 83 controller checks passed, including downloads navigation and library focus.
- 46 storefront and WebView2 checks passed.
- 15 localization checks passed.
- 9 startup checks passed, including download progress rendering.
- The installer is self-contained for Windows 10/11 x64 and is not code-signed.

## Windows installer

File: `LauncherLess-Setup-0.11.2.exe`. Install over the existing version to keep the local library.
