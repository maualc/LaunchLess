# LauncherLess 0.11.6

This release corrects the Console home layout, game menu actions and controller button mapping, and aligns navigation across screens.

## Changes

- Show eleven games on Console home and disable its horizontal scroll bar.
- Open the selected game's action menu from the three-dot button and controller options, including a direct **Ver descripción** action.
- Keep Cross/A as confirm and Circle/B as back throughout Console mode.
- Keep the Console top navigation in the same position in Tiendas and Navegador while preserving their wider web area.

## Validation

- Release build completed with .NET 10. Two nullable-reference warnings remain in `MetadataManagerWindow.xaml.cs`.
- Automated check suites were not rerun for this release.

## Windows installer

File: `LauncherLess-Setup-0.11.6.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
