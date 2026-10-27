# Steam library reference — 27 October 2026

## Evidence and scope

The user authorized inspection of their open Steam client and confirmed a redesign of the whole LauncherLess interface following Steam's library structure. The live accessibility tree of Steam's Library home was inspected. Direct Windows screenshot capture consistently timed out, including after the user brought Library to the foreground; no Steam raster capture is claimed or committed.

Observed structure: horizontal application navigation; a persistent left library rail with home, search, filters, favorites and uncategorized games; recent-game shelves; a complete collection grid; alphabetical ordering; and copy counts on games. LauncherLess follows the organization while exposing only implemented capabilities. Store news, social activity, downloads and offers are not simulated.

## Translation to LauncherLess

| Steam pattern | LauncherLess behavior |
| --- | --- |
| Main library navigation | Biblioteca, Perfil, Conexiones and Ajustes in a horizontal bar |
| Persistent game rail | Search, favorites/hidden filter, collection selector and compact game list; resizable width |
| Home shelves | Real recently played games from imported dates or local sessions |
| Collection grid | Portrait covers, title and source/copy label; ordering by name, recency or hours |
| Game page | Wide artwork, prominent green play button, total hours, copy chooser and last-played date |
| Game management | Favorites, editing, hiding, collection information, per-copy achievements |

Both light and dark themes use the same WPF templates for controls, popup menus, tabs and scrollbars. Existing appearance preferences remain user-controlled. Keyboard navigation includes Ctrl+F, F5 and Alt+Left.

## Artwork and provenance

No Steam artwork is bundled into the repository or installer. A user-provided CoverPath takes precedence for covers. For Steam copies, GameArtworkResolver reads only the Steam installation path from the current-user registry and checks `appcache/librarycache/<appid>/library_600x900.jpg` and `library_hero.jpg`. Missing local artwork falls back to the corresponding public Steam CDN URL. The portrait and hero routes were checked with a successful HTTP response for app 730. Sidebar icons continue to use imported icon URLs; missing artwork leaves the game title readable. Images decode at their display class's size and have a weak-reference memory cache.

## Validation scope

The WPF project is compiled and its real window is rendered against a disposable copy of the local database. Review images cover wide and compact library/detail layouts, light mode, connections and profile; the original library is not modified. The library and profile still load 70 games. Captures are ignored development artifacts because they contain the user's library information. Native Windows screenshot capture remains a tool limitation; these previews are WPF RenderTargetBitmap output, not a claim of captured Steam pixels.
