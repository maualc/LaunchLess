# LauncherLess 0.11.3

This release improves Console mode, fixes storefront startup and simplifies desktop navigation.

## Changes

- Rename controller mode to Console mode in English and Spanish.
- Adapt library pages to the viewport: 14 games in two rows of seven at 1920×1080, with fewer games on smaller screens.
- Move library pagination to the lower right and replace previous/next labels with arrows.
- Replace the library filter toolbar button with search and remove keyboard-only hints from the console footer.
- Enlarge the selected home cover by 25% over 100 ms, keeping its top edge fixed and sliding neighboring covers to preserve spacing. Respect reduced-motion preferences.
- Show game actions in a compact menu anchored to a three-dot button.
- Expand library and offer search in the navigation bar, with the keyboard at the bottom.
- Finish initializing cached empty storefront views and assign the official store URL, including when opening Steam in Console mode.
- Use the browser's back, forward and reload symbols in Console mode stores.
- Move desktop Profile and Settings to icon buttons at the upper right.
- Remove the persistent desktop footer and show the application version in Settings.

## Validation

- 431 deterministic checks passed.
- 111 controller, 51 storefront/WebView2, 9 startup and 15 localization checks passed using disposable libraries and local fixtures.
- Desktop header and Settings layouts were reviewed at 1080 and 1440 pixels wide; console library layouts were reviewed at 1280×720 and 1920×1080.
- Storefront checks verify navigation and page initialization with a local transport; live sign-in and purchases are not part of those checks.

## Windows installer

File: `LauncherLess-Setup-0.11.3.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
