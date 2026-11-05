# Rockstar Games integration research

## Verified provider behavior

- Rockstar documents scanning a PC for supported installations. It distinguishes Steam copies, whose installation and updates remain managed by Steam, from non-Steam copies: [Adding Steam and non-Steam installations to the Rockstar Games Launcher](https://support.rockstargames.com/articles/3Q7s5Wsyo4ZAkzv7z5p9s9/adding-steam-and-non-steam-installations-to-the-rockstar-games-launcher).
- Rockstar also documents scanning for legacy disc installations and notes that some disc copies cannot be installed or updated through its launcher: [Disc installation support for titles in the Rockstar Games Launcher](https://support.rockstargames.com/articles/75OPsX8sGFSZOF0bfFtU9t/disc-installation-support-for-titles-in-the-rockstar-games-launcher).
- Rockstar says entitlements remain connected to the account that purchased the title: [Game transfers in the Rockstar Games Launcher](https://support.rockstargames.com/articles/59FYKyb9YdOKycdfxTyKPB/game-transfers-in-the-rockstar-games-launcher).

The official material reviewed documents the Rockstar Launcher workflow, but not a supported third-party account-library API or stable entitlement export. LauncherLess therefore keeps Rockstar account access pending and never treats a local install, Steam license, or Epic license as a Rockstar account entitlement.

## Implemented capabilities

- Open the installed Rockstar Games Launcher from Connections, or open Rockstar's official launcher page when it is not installed.
- Expand local detection only for known Rockstar product ids, a Rockstar or Take-Two publisher, a matching existing Rockstar uninstaller command, an existing supported game executable inside the registered install root, and an unambiguous local identity.
- Compare detected install roots with Epic manifests and Steam installation manifests before importing. If either client owns the same physical installation, LauncherLess keeps that copy under Epic or Steam and does not create a second Rockstar copy.
- Keep Rockstar copies distinct from Steam and Epic copies. Launch a local Rockstar copy through the official Rockstar Launcher using its registered game folder, and track local play time only after the game process is observed.
- Installation, updates, and uninstallation remain delegated to the owning official client. Account ownership, remote hours, and achievements are not inferred from installed files.

No Rockstar game is installed on the current development machine. The parser, registered uninstaller validation, publisher gate, unsupported-id rejection, and Steam/Epic path exclusion were verified with synthetic fixtures. A Rockstar account sign-in and live installation could not be validated here.
