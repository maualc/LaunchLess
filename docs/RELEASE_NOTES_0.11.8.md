# LauncherLess 0.11.8

This release improves download recovery, library reliability and Console navigation.

## Changes

- Keep Epic and GOG download jobs in a persistent queue with priorities, reordering, pause and resume controls, and a global speed limit.
- Show clearer installation size and free-space information, progress by download phase, categorized errors and optional diagnostic details.
- Improve download and installation recovery across app restarts, account changes, library restore and game organization.
- Harden library synchronization, backups, game-copy identity, launch and install checks, metadata updates and local image cleanup.
- Refine library menus and search controls, and keep the Console home focus frame attached to a cover while it animates.
- Correct the bundled Legendary profile path so Epic credentials are read from the file expected by the included engine; retain a limited, sanitized error summary for diagnosis.

## Validation

- Release publishing and installer generation completed successfully with the repository's Windows x64 packaging script.
- The full custom check suite and physical controller acceptance were not run as part of this release preparation. Real Epic and GOG installation flows remain to be validated.

## Windows installer

File: LauncherLess-Setup-0.11.8.exe. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
