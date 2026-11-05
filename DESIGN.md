---
name: LauncherLess
description: A native Windows game library with familiar Steam organization.
colors:
  dark-canvas: "#1B2838"
  dark-sidebar: "#171D25"
  dark-surface: "#202B3B"
  dark-raised: "#2A3749"
  dark-line: "#3C4B5F"
  dark-text: "#E7ECF2"
  dark-muted: "#ADBACA"
  dark-accent: "#66C0F4"
  dark-accent-text: "#10283C"
  dark-play: "#4C8018"
  dark-play-text: "#FFFFFF"
  dark-error: "#F28B82"
  dark-hover: "#35465C"
  dark-selected: "#324D69"
  light-canvas: "#EDF1F6"
  light-sidebar: "#E1E7EF"
  light-surface: "#FFFFFF"
  light-raised: "#F6F8FB"
  light-line: "#BAC6D4"
  light-text: "#182B40"
  light-muted: "#50627A"
  light-accent: "#0B5F98"
  light-accent-text: "#FFFFFF"
  light-play: "#426F16"
  light-play-text: "#FFFFFF"
  light-error: "#9A2424"
  light-hover: "#D6E2EE"
  light-selected: "#C7DFF0"
typography:
  display:
    fontFamily: "Segoe UI"
    fontSize: "36px"
    fontWeight: 600
  headline:
    fontFamily: "Segoe UI"
    fontSize: "30px"
    fontWeight: 600
  library-heading:
    fontFamily: "Segoe UI"
    fontSize: "28px"
    fontWeight: 300
  title:
    fontFamily: "Segoe UI"
    fontSize: "19px"
    fontWeight: 400
  navigation:
    fontFamily: "Segoe UI"
    fontSize: "18px"
    fontWeight: 400
  metric:
    fontFamily: "Segoe UI"
    fontSize: "24px"
    fontWeight: 600
  body:
    fontFamily: "Segoe UI"
    fontSize: "14px"
    fontWeight: 400
  compact:
    fontFamily: "Segoe UI"
    fontSize: "12px"
    fontWeight: 400
  label:
    fontFamily: "Segoe UI"
    fontSize: "11px"
    fontWeight: 600
rounded:
  item: "2px"
  control: "3px"
  thumbnail: "4px"
  panel: "9px"
spacing:
  xs: "4px"
  sm: "8px"
  md: "12px"
  lg: "16px"
  panel: "20px"
  section: "24px"
  page: "30px"
components:
  button-primary:
    backgroundColor: "{colors.dark-accent}"
    textColor: "{colors.dark-accent-text}"
    rounded: "{rounded.control}"
    padding: "8px 13px"
  button-primary-light:
    backgroundColor: "{colors.light-accent}"
    textColor: "{colors.light-accent-text}"
    rounded: "{rounded.control}"
    padding: "8px 13px"
  button-secondary:
    backgroundColor: "{colors.dark-raised}"
    textColor: "{colors.dark-text}"
    rounded: "{rounded.control}"
    padding: "8px 13px"
  button-play:
    backgroundColor: "{colors.dark-play}"
    textColor: "{colors.dark-play-text}"
    rounded: "{rounded.control}"
    padding: "13px 24px"
  button-play-light:
    backgroundColor: "{colors.light-play}"
    textColor: "{colors.light-play-text}"
    rounded: "{rounded.control}"
    padding: "13px 24px"
  input:
    backgroundColor: "{colors.dark-raised}"
    textColor: "{colors.dark-text}"
    rounded: "{rounded.control}"
    padding: "9px 12px"
  navigation:
    textColor: "{colors.dark-muted}"
    typography: "{typography.navigation}"
    padding: "10px 0px 12px"
  cover-card:
    rounded: "{rounded.item}"
    width: "154px"
  select:
    backgroundColor: "{colors.dark-raised}"
    textColor: "{colors.dark-text}"
    rounded: "{rounded.control}"
    height: "36px"
---

# Design System: LauncherLess

## Overview

**Creative North Star: "The Familiar PC Library"**

LauncherLess is a native Windows library with the familiar organization of Steam: a compact persistent game rail, artwork-led shelves, a wide game header, blue navigation and a green launch action. The visual character is practical, dense and calm. Segoe UI and WPF controls keep text and interaction at home on Windows.

Slate layers separate navigation, content and controls without cast shadows. Dark and light palettes preserve the same hierarchy and control templates. Artwork supplies the expressive color; interface chrome stays restrained so titles, copies and the next action remain legible.

**Key Characteristics:**

- Slate and blue-gray tonal layers.
- Compact persistent navigation and artwork-led browsing.
- Blue selection and focus; green launch action.
- Native Segoe UI and visible keyboard focus.

This document records the implemented WPF system. Sources are `src/LauncherLess.Desktop/App.xaml`, `MainWindow.xaml`, `MainWindow.xaml.cs`, `Models/Game.cs` and `Services/GameArtworkResolver.cs`. The approved reference and image provenance are recorded in `docs/STEAM_INTERFACE_STUDY.md`; the first-surface contract is in `.impeccable/surfaces/src-launcherless-desktop-mainwindow-xaml.md`.

## Colors

Cool slate neutrals carry the shell; clear blue marks orientation and setup, while leaf green marks play. Frontmatter tokens are normative. Theme prefixes map to the same WPF brush roles; theme changes replace those shared resources. Claro, Oscuro and Sistema are supported, with Sistema reading the Windows app theme preference.

### Primary

- **Library Blue** (`dark-accent` / `light-accent`): navigation selection, active tab underline, focus borders, links, progress and primary setup buttons.
- **Blue Contrast Ink** (`dark-accent-text` / `light-accent-text`): text on blue setup buttons.

### Secondary

- **Play Green** (`dark-play` / `light-play`): the prominent Jugar action.
- **Play White** (`dark-play-text` / `light-play-text`): the play label and triangle.

### Tertiary

- **Error Coral / Error Red** (`dark-error` / `light-error`): semantic error brush.

### Neutral

- **Canvas Slate / Cool Paper** (`*-canvas`): application content background.
- **Deep Rail / Pale Rail** (`*-sidebar`): top navigation and game rail.
- **Content Slate / White Panel** (`*-surface`): launch strip and information panels.
- **Raised Slate / Frosted Control** (`*-raised`): fields, buttons, artwork fallback and progress tracks.
- **Divider Slate / Cool Divider** (`*-line`): thin borders, dividers, splitter and scrollbar thumb.
- **Reading Ink** (`*-text`): primary interface text.
- **Quiet Ink** (`*-muted`): metadata, labels and inactive navigation.
- **Hover Layer** (`*-hover`): hovered list and popup entries.
- **Selection Layer** (`*-selected`): selected game and dropdown entry.

**The Launch Color Rule.** Reserve the green play treatment for launching a game; use blue for navigation, selection, focus and primary setup actions.

**The Readable Artwork Rule.** Keep title and source text outside portrait artwork, and retain the dark hero scrim with white title text in both themes.

## Typography

**Display Font:** Segoe UI, supplied by Windows.
**Body Font:** Segoe UI, supplied by Windows.

Text uses native WPF font rendering and device-independent units. The portable frontmatter uses px for those numeric sizes; it does not imply browser rendering. No explicit global line-height or tracking is set.

### Hierarchy

- **Display:** semibold (36), game title over the hero.
- **Headline:** semibold (30), profile, settings and connections headings.
- **Library heading:** light (28), library home title.
- **Title:** regular (19), shelf headings; supporting section titles also use semibold (17–19).
- **Navigation:** regular (18), uppercase application destinations with a blue selected underline.
- **Metric:** semibold (24), profile totals; detail statistics use (20).
- **Body:** regular (14), inherited window text and descriptions.
- **Compact:** regular or semibold (12), game rail, card titles and supporting labels.
- **Label:** semibold (11), section labels and metadata; connection state uses bold (10).

Trimming uses character ellipsis by default. Long descriptions and hero titles explicitly wrap; card and rail tooltips preserve access to full game titles.

## Layout

The desktop window starts at (1440 × 900) and enforces a minimum of (1080 × 700). These are native window constraints, not web breakpoints. There is no mobile layout. Layout rounding and pixel snapping are enabled.

The shell has a top navigation region (94); page content fills the remaining height without a persistent footer. The application version appears under the Settings heading. Profile and Settings keep their accessible icon buttons at the right of the navigation row. A persistent section rail occupies (240) when expanded and (64) when collapsed; its local `desktop.sidebarCollapsed` preference is loaded on startup. Library, Offers, Stores and Connections lead the rail, with Console Mode separated below them. When expanded, Collapse Navigation remains above a final action row with Downloads on the left and Add Game on the right, divided vertically. When collapsed, Collapse Navigation, Add Game and Downloads stack vertically. The library search and two filters sit above both the collection and game detail, and wrap when their available width is reduced.

The complete collection switches between a responsive, justified cover grid and a horizontal row list, with the selected view saved in `library.viewMode`. Grid columns adapt to the available width and the cover-size preference; artwork preserves the full portrait image. Recent games form a horizontal shelf with its own scrollbar; content pages scroll vertically. The section rail remains available on library home and game detail; card and row context menus retain the game organization actions.

Game detail uses a hero (250 high), followed by a launch strip with (30,20) padding, play action, time and a copy selector (200 wide). Detail tabs use a (330) high content area. Profile content is limited to (1120) wide; settings and connections to (900). Those pages use approximately (30) side margins. Spacing is a compact observed vocabulary rather than a strict universal grid.

## Elevation & Depth

Depth comes from darker navigation, the canvas, panel surfaces and raised controls. Thin borders organize controls and tabs. There are no cast-shadow tokens or drop-shadow effects in the shared styles. The hero uses a fixed dark slate gradient scrim; favorite cover ribbons use translucent dark slate. Those image treatments deliberately remain dark in the light theme.

**The Flat Layers Rule.** Separate surfaces with tonal steps and thin borders, without adding cast shadows.

Motion is restrained: control state changes are immediate. The native ComboBox popup uses WPF's built-in Fade animation; no custom duration or easing token is defined.

## Shapes

Library geometry is mostly square with small softened corners: list items and portrait covers (2), controls and scrollbar thumbs (3), compact profile thumbnails (4). Larger supporting profile, settings and connections panels use softer corners (9). Controls use thin borders (1); selected navigation and tabs use underlines (2). Artwork is clipped within its assigned frame and fills with `UniformToFill`.

## Components

### Buttons

Compact, direct controls use semibold text, a small radius and shared templates. Secondary buttons use raised surfaces and divider borders with padding (13,8). Primary setup actions use blue with theme-specific contrast text. Hover and press lower the button surface opacity to (0.8); disabled buttons use (0.42). Keyboard focus changes the border to the accent brush.

Jugar is the signature action: green, white text and a vector play triangle, padding (24,13), minimum width (168), with an (18) label inside a button whose default font size is (19). It sits beside real playtime and copy selection.

### Inputs / Fields

Text fields use raised surfaces, divider borders and a small control radius, with padding (12,9). Search overrides this to a compact height (36) and padding (10,6). Password input uses the same palette and host template with padding (12,8) and minimum height (38). Focus turns the border blue; disabled fields use opacity (0.45).

ComboBox uses a raised frame, vector chevron, minimum height (36), blue focus-within border and a themed popup with maximum height (320). Highlighted entries use the hover layer and selected entries the selection layer. Preserve the actual WPF content hosts and popup parts when extending templates.

### Navigation

Horizontal uppercase application buttons use muted text at rest and blue text with an underline when selected. The library rail contains home, search, filters, collection selection, game count and a compact virtualized list. Each game row carries an (18 × 18) icon, title and an optional vector favorite star. Selection uses a tonal fill; keyboard focus adds a blue border.

Detail tabs use muted inactive text, a selected underline and a raised hover background. Scrollbar tracks are transparent and use a thin divider-colored thumb (10 wide).

Ctrl+F returns to library home and focuses/selects search text. F5 refreshes; Alt+Left returns home. Search, filters, collection ordering, game cards and copy selection have accessible names. These implementation affordances do not establish that screen reader, high-contrast or DPI testing has passed.

### Cards / Containers

Portrait cards are buttons with no added panel chrome: artwork, title and store/copy metadata form one unit. Missing artwork exposes initials and the game title over the raised surface. Favorite artwork ribbons retain readable light text. Supporting information panels use the surface brush and generous internal padding (18–22).

No chip or pill component is implemented. Filters use native themed ComboBox controls.

### Artwork

Portraits identify games in shelves; wide heroes anchor game details; small icons support fast scanning in the rail; profile thumbnails repeat portrait artwork. New interface iconography is vector geometry, not raster imagery.

No new raster artwork is distributed with this redesign. Portraits prefer the user's `CoverPath`, Epic's cached portrait when present, then Steam's `library_600x900.jpg`. Heroes prefer a manual cover, then the selected Epic copy's cached landscape and compatible-copy alternatives, then Steam's `library_hero.jpg`. Steam images resolve from local `appcache/librarycache/<appid>/` first and otherwise from the public CDN. Rail icons prefer imported icon URLs, then the user's cover and Epic cached cover. Failed or absent imagery leaves readable titles/fallback content.

The Epic connection card reuses the settings panels, blue primary action, secondary buttons and muted status text. Sign-in is a separate local dialog with two ordered browser actions and a protected code input. Progress names the current stage without an invented percentage. Game detail uses green **Jugar** for a usable selected copy and blue **Abrir Epic** for an uninstalled selected Epic copy. Unknown hours read **Sin datos**, with a supporting explanation; stale counters retain their value and freshness label. These states preserve the established palette, typography and spacing.

Image decoding follows display classes (48 for rail icons, 320 for covers, 1400 for heroes) with weak-reference memory caching. Review images under `artifacts/review/` are development evidence from real WPF renders against a disposable 70-game library copy, not shipping assets or captures of Steam. They precede the final explicit window text-brush correction; the final source and targeted closeout are recorded in `artifacts/review/finish-verdict.md`. Steam's observed accessibility structure informed the reference; live Steam screenshot capture failed.

## Console mode

The fullscreen presentation is labeled **Modo consola** / **Console mode**. The library materializes one adaptive page: seven columns and two rows at 1920×1080, fewer columns on narrower viewports and one row below 700 logical pixels high. Page arrows and the counter stay at the lower right, above the controller-only footer. Home selection enlarges the focused cover by 25% over 100 ms, keeping its top edge fixed. Neighboring covers slide outward over the same interval to preserve every gap, then return when selection leaves the row. The shelf reserves room below for the enlarged artwork. The first cover grows rightward, the last leftward, and middle covers in both directions; library rows use the same anchors. Reduced motion applies the same size immediately.

The first extensible console settings surface follows the PS4 settings list structure while keeping LauncherLess's slate palette and ambient backgrounds. Categories open as successive pages. Options use broad rectangular rows, thin dividers, left-aligned vector icons, descriptions under labels and right-aligned values or square checks. The focused row uses a shared indicator configured as either a square-corner frame or a translucent background, in blue, white or gray. Only one style is active at a time; reinforced focus increases the frame thickness. The fixed controller footer continues to explain confirm and back.

Focus frames sit three logical pixels outside their target. Scroll viewports reserve four logical pixels of inner clearance so the complete outline remains visible at each edge. Focus requests include the frame extent; the Profile page adjusts its existing vertical scroll by only the amount needed to expose the outline. Content still clips at viewport boundaries.

Multi-option selectors open in compact, opaque popovers aligned to the focused indicator. They expand to the available side of the selected row, and use the same slate surface, border and configurable focus indicator as the console shell.

Console-mode accessibility preferences include text at 100%, 125% or 150%, bold text, high contrast, a configurable frame or background focus indicator in blue, white or gray, reduced motion, focused-cover enlargement, and an independent ambient-background animation toggle. High contrast replaces ambient imagery with an opaque black canvas and makes text, selection and borders explicit. Navigation repeat can be disabled or set to slow (600/220 ms), normal (380/120 ms) or fast (280/80 ms) for the initial delay and repeat interval. These local preferences apply to native console UI. Subsequent console surfaces should reuse the same row, selector, focus and palette resources.

Game actions use a three-dot button next to the primary action and a compact menu anchored below it, or above when space requires it. Search expands across the navigation area up to R1, with a separate keyboard at the bottom. Both library and offer searches use this presentation. Existing desktop keyboard shortcuts remain available without appearing in the console footer. These surfaces reuse the shared WPF brushes, vector icons and Segoe UI.

## Integrated stores

Console navigation uses the browser's back, forward and reload symbols, retaining accessible names and vector home/external controls. Selecting a cached but empty storefront finishes its shared initialization and navigates to the store home; failed hosts recover at the home page. The address bar shows the official home URL while initialization is pending, and existing web pages and payment popups remain intact when changing presentation.

The Tiendas surface extends the existing slate/blue WPF chrome with store selectors, browsing controls and a visible address above the original store website. Desktop uses the inherited body size; controller presentation uses larger native controls with the existing virtual pointer and keyboard conventions. The same surface is reparented between shells so changing presentation does not reconstruct a cart or payment popup. Website styling remains owned by each provider. Account connection and library synchronization stay in Conexiones, with dedicated authentication dialogs. Tiendas preserves shopping sessions independently; browsing and cookie changes do not suspend library synchronization. Google access for Epic uses the system browser with a manual authorization-code return. Runtime recovery returns to the store home without replaying a purchase. See `docs/INTEGRATED_STOREFRONTS.md` for the tested behavior and live-validation boundaries.

## Do's and Don'ts

### Do:

- **Do** reuse the shared dynamic brushes in both themes.
- **Do** keep green for Jugar and blue for selection, focus and setup actions.
- **Do** preserve the portrait, hero and icon artwork roles and readable missing-art fallbacks.
- **Do** retain visible keyboard focus and the existing Windows shortcuts.
- **Do** let collection tiles wrap while keeping the game rail available.

### Don't:

- **Don't** replace Segoe UI with a web or display font.
- **Don't** introduce pill-shaped controls or decorative cast shadows into the library.
- **Don't** bundle fetched Steam artwork or treat runtime image URLs as shipped assets.
- **Don't** invent mobile breakpoints or a browser layout for this WPF application.

