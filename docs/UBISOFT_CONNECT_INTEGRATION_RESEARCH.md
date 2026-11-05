# Ubisoft Connect integration research

## Verified provider behavior

- Ubisoft documents Ubisoft Connect PC as the place to select a game in the Library, download it, play it, and uninstall it: [Installing a game in Ubisoft Connect PC](https://www.ubisoft.com/en-gb/help/connectivity-and-performance/article/installing-a-game-through-ubisoft-connect-pc/000060552).
- Ubisoft says games are linked to the account on which they were activated or redeemed, and asks users to verify that the correct Ubisoft account is signed in when a game is missing: [Game not appearing in Ubisoft Connect PC](https://www.ubisoft.com/en-us/help/ubisoft-store/connectivity-and-performance/article/game-not-appearing-in-ubisoft-connect-pc/000061578).
- Ubisoft documents the default client directory as `C:\Program Files (x86)\Ubisoft\Ubisoft Game Launcher`: [Installing or re-installing Ubisoft Connect PC](https://www.ubisoft.com/en-us/help/connectivity-and-performance/article/installing-or-re-installing-ubisoft-connect-pc/000063173).

The official material reviewed documents the client workflow, but not a supported third-party account-library API or a stable entitlement export. LauncherLess therefore does not report a Ubisoft account as connected and does not treat a locally installed game as proof of account ownership or Ubisoft+ access.

## Implemented capabilities

- Detect Ubisoft Connect from its registered install directory or the documented default location, then open the client from Connections. If it is missing, open Ubisoft's official download page.
- Import a local game only when the Windows uninstall registration has a `Uplay Install <id>` key, an Ubisoft publisher, a matching `uplay://uninstall/<id>` command, an existing client uninstaller, an install directory, and one unambiguous game executable within that directory. The executable may come from a game `DisplayIcon` or from a unique title-matching executable; helper, installer, anti-cheat, and redistributable paths are excluded.
- Use the Ubisoft product id for a repeatable local identity, preserve Ubisoft as a distinct copy, expose a Ubisoft Connect source filter, launch the local executable, track local play sessions, and use the registered Ubisoft uninstall command when it is unambiguous.
- Skip an Ubisoft registration when its physical install root is already identified by a Steam manifest, Epic manifest, or GOG registration, so a publisher entry cannot re-label another store's copy.
- Installations, updates, and entitlement checks remain in Ubisoft Connect. Account ownership, Ubisoft+ access, remote hours, and achievements are not inferred from local files.

The current machine has Ubisoft Connect and Tom Clancy's Rainbow Six Siege X installed. The registry entry, matching uninstall id, client executable, title-matched game executable, and repeatable local identity were checked against that installation. Account sign-in and the account library remain unvalidated because there is no supported public library source in the reviewed official documentation.
