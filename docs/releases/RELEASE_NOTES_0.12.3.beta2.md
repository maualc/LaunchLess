# LauncherLess 0.12.3.beta2

This beta fixes the library cover download action and routes each game to an available installation destination.

## Changes

- Show a download action at the bottom-right of uninstalled covers in All and Recent, on hover and keyboard focus.
- Download supported Epic, GOG and Amazon copies with LauncherLess; offer a verified platform install or game page for other storefronts.
- Ask players to reconnect disconnected accounts and offer to edit local game sources.
- Keep the action hidden for installed games and show a platform choice when a game has multiple available copies.

## Validation

- Game installation routing checks passed (28 checks).
- Cover action UI checks passed for All and Recent in English/dark and Spanish/light themes, including hover, pointer entry, click, keyboard focus and installed-state behavior.
- Localization checks passed (18 checks).
- Windows x64 Release build completed successfully.

## Windows installer

File: `LauncherLess-Setup-0.12.3-beta2.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.

SHA-256: `16C0A68F9995E4C420400D62C149086CF627B542E8904AF9A96F46C7D02A1A41`
