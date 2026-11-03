# LauncherLess 0.11.8

This release improves download recovery and library reliability, and brings more screens and controls into the modern Console interface.

## Changes

- Keep Epic and GOG download jobs in a persistent queue with priorities, reordering, pause and resume controls, and a global speed limit.
- Show clearer installation size and free-space information, progress by download phase, categorized errors and optional diagnostic details.
- Improve download and installation recovery across app restarts, account changes, library restore and game organization.
- Harden library synchronization, backups, game-copy identity, launch and install checks, metadata updates and local image cleanup.
- Refine library menus and search controls, and keep the Console home focus frame attached to a cover while it animates.
- Correct the bundled Legendary profile path so Epic credentials are read from the file expected by the included engine; retain a limited, sanitized error summary for diagnosis.
- Preserve selected category and option values when changing languages, and show the selected values in the newly chosen language.
- Fit Library game cards to the available screen height, display friendly monitor names in Console display settings, and keep the Profile game cards side by side.
- Add pink and red wave backgrounds and reduce Console background rendering work; allow mouse selection of URL text in the Console browser.
- Make Starry black the default Console background when no saved background choice exists.
- Let the right stick scroll the Profile from anywhere on the page, and route controller focus between its image and name actions and the library-scope selector.
- Show game and offer detail screens over the selected artwork with translucent surfaces, while keeping high-contrast presentation accessible.

## Validation

- The Release build completed without warnings or errors, and the Windows x64 installer was generated with the repository packaging script.
- The full custom check suite and physical controller acceptance were not run as part of this release preparation. Real Epic and GOG installation flows remain to be validated.

## Windows installer

File: LauncherLess-Setup-0.11.8.exe. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
