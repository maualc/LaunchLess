# LauncherLess 0.11.7

This release adds customizable animated backgrounds to Console mode and improves English interface translations.

## Changes

- Choose Black waves, Blue waves or Starry black under Console Settings → Console background. Black waves is the default, and the selection is saved across restarts.
- Play each background continuously with seamless 48-second cycles on the Console screens that use the ambient background, including Offers.
- Draw backgrounds natively in WPF at the current screen size. Pause animation while hidden, inactive or minimized, and respect Reduced motion.
- Refresh game details when changing language and translate missing labels and dynamic messages across game actions, achievements, offers, browser controls, account connections and metadata management.
- Keep the English Offers and Connections navigation labels consistently capitalized.

## Validation

- Release compilation completed without warnings or errors.
- Native WPF rendering checks verified all three styles, animated frames, identical loop-boundary pixels after repeated cycles, default and invalid-preference fallback, hidden playback suspension and disposal.
- Inspected native renders of all three backgrounds.

## Windows installer

File: `LauncherLess-Setup-0.11.7.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
