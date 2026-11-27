# LauncherLess 0.11.4

This release improves storefront browsing and gives secondary Console screens a quiet night-sky backdrop.

## Changes

- Add a near-black starfield to Console screens outside Inicio, Biblioteca and Ofertas, and show it on those main screens when no game is focused.
- Animate an occasional shooting star. The effect respects the reduced-motion setting and stops when the background is hidden or Console mode closes.
- Improve how Steam, Epic Games and GOG browser sessions are shared between desktop and Console presentations.
- Harden storefront sign-in WebView initialization, session handling and recovery.
- Update storefront behavior and regression fixtures to cover the revised shared browser flow.

## Validation

- Release build completed with .NET 10. Two existing nullable-reference warnings remain in `MetadataManagerWindow.xaml.cs`.
- Automated check suites were not run for this release candidate.

## Windows installer

File: `LauncherLess-Setup-0.11.4.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
