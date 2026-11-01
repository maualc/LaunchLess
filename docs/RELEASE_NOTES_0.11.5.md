# LauncherLess 0.11.5

This release fixes Console input and navigation and improves storefront browsing and synchronization feedback.

## Changes

- Restrict the primary game action to the controller's confirm button and route game context actions to the selected game.
- Make the upper-right Console controls reachable and remove the selected-section underline.
- Keep achievement page controls at the lower right, outside the scrolling content.
- Compact the browser and store controls, expand the web page area and allow the virtual pointer to use browser and store navigation controls.
- Remove offer-feed counts from the Console catalogue.
- Show synchronization percentages across library and achievement sync flows.
- Increase the base size of games on the Console home screen by 10%.

## Validation

- Release build completed with .NET 10. Two nullable-reference warnings remain in `MetadataManagerWindow.xaml.cs`.
- Automated check suites were not rerun for this release.

## Windows installer

File: `LauncherLess-Setup-0.11.5.exe`. The installer is self-contained for Windows 10/11 x64 and is not code-signed. Install over the existing version to keep the local library.
