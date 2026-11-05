# EA app integration research

## Verified provider behavior

- EA documents the EA app as the place to view a user's library, download games, and launch installed games. It says purchases made in the app are added to that library and describes selecting a game and choosing Download: [Download and play games in the EA app](https://help.ea.com/en/articles/platforms/download-and-play-ea-app-games/).
- EA documents the default PC client location as `C:\Program Files\Electronic Arts\EA Desktop\EA Desktop` and the default game install location as `C:\Program Files\EA Games`: [EA app installation and game download troubleshooting](https://help.ea.com/en/articles/orders-and-rewards/ea-app-game-download-installation-loading-not-working/).
- EA distinguishes owned games from titles available through EA Play; it directs users to check membership state and explains that access to games not owned separately depends on an active membership: [Find games that are missing from your EA app Library](https://help.ea.com/en/articles/orders-and-rewards/ea-app-find-missing-games/).

The official material reviewed documents the client workflow, but not a supported third-party account-library API or a stable entitlement export. LauncherLess therefore does not report an EA account as connected and does not infer that a local install is owned or acquired outside EA Play.

## Implemented capabilities

- Detect local EA installations only when a Windows uninstall registration identifies an Electronic Arts publisher, an existing install directory, and a `DisplayIcon` executable inside that directory. The registry key is used as the stable local identity. The scanner rejects the EA app itself, executables outside the install root, and installer-folder executables.
- Skip an EA registration when its physical install root is already identified by a Steam manifest, Epic manifest, or GOG registration, so a publisher name cannot re-label another store's copy.
- Open the installed EA app from the Connections card, or open EA's official download page when the app is not installed.
- Import detected local copies into the library, group repeat scans by stable EA identity, expose an EA source filter, launch the registered executable, track local play sessions, and use the game's registered uninstaller when one is available and unambiguous.
- Installations and updates remain managed in EA app. Account ownership, EA Play subscription state, remote hours, and achievements remain unavailable until EA documents a reliable third-party source.

The current machine has EA app installed but no EA game installation registered, so local detection was verified with synthetic registry records and path-safety cases. No live EA sign-in or game entitlement was available for validation.
