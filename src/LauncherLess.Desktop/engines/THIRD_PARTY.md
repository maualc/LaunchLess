# Bundled download engines

LauncherLess distributes these Windows x64 command line engines with the application. Each engine runs as the current Windows user. Their configuration and store sessions are held in a DPAPI protected profile; a temporary user restricted directory is used while an engine is running.

| Engine | Version | License | Binary SHA-256 | Source |
|---|---:|---|---|---|
| Legendary | 0.21.1 | GPL-3.0-or-later | `6be77857dc0a6dd33ea7442ce8b5291944ec6da53757f81ca95b57ce794baf5b` | [legendary-gl/legendary 0.21.1](https://github.com/legendary-gl/legendary/tree/0.21.1) |
| gogdl | 1.3.0 | GPL-3.0-or-later | `69ea54467371803f681d6c39805992e3a4b8ddccb44ac8a1de7b1e3c80deaeec` | [Heroic-Games-Launcher/heroic-gogdl v1.3.0](https://github.com/Heroic-Games-Launcher/heroic-gogdl/tree/v1.3.0) |

Corresponding source archives are included in `sources/`. Full license texts are included next to the binaries. The GOG OAuth client identifier and client secret used by gogdl are public client application values from its source; user access and refresh tokens are stored only in the DPAPI protected engine profile.
