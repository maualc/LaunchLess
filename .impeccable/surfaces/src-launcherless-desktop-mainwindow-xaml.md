---
version: 1
slug: "src-launcherless-desktop-mainwindow-xaml"
primary_target: "src/LauncherLess.Desktop/MainWindow.xaml"
related_targets: ["src/LauncherLess.Desktop/App.xaml"]
---

# Library interface direction

## Direction contract

THESIS: A player scans their collection, chooses a game, and launches the right copy. Steam's library organization is the user-approved reference.

OWN-WORLD: Slate and blue-gray surfaces, a compact persistent game list, blue navigation, restrained square corners, artwork-led shelves, and a green play action. Segoe UI follows Windows text and keyboard conventions.

STORY: Start on library shelves; search or filter the same collection from the left rail; open a game without losing that rail; choose a storefront, play, inspect achievements, or organize the title.

FIRST VIEWPORT: A horizontal application navigation above a 258-pixel game rail. The remaining space holds recent portrait covers and the full collection, or a wide artwork header and launch strip for the selected game. Profile, connections, and settings inherit the same controls and surfaces.

FORM: User-pinned Steam library structure, confirmed in chat. Code-led implementation in native WPF; no concept roll replaces this explicit reference. Steam accessibility structure was inspected live; Windows screenshot capture timed out.

FINISH: unreviewed and undocumented is unfinished; this build ends with the finish review, the verdict, DESIGN.md, and every shipping raster carrying its provenance
