# Controller interface

The controller shell uses labelled vector destinations, including a dedicated achievements destination. Settings uses a symmetric eight-tooth gear; menus and offers use the same stroke weight and normalized geometry.

Keyboard and gamepad focus share an animated outline. Focus does not change the button border thickness, avoiding layout jumps. Cover scale and hero fades use short transitions; the controller's reduced-motion preference and Windows client-area animation setting disable these transitions. The outline follows layout and scrolling and is hidden when focus enters a non-button control.

The trophy library reads the complete local game library, excludes hidden games and pages twelve games at a time. Per-game achievements keep the selected store copy, filters, ordering, search and synchronization. They open as a controller page and Back returns to the selected game. Synchronization is disabled when the selected copy cannot synchronize.

Counts, dates, rarity and trophy categories use existing stored achievement data. Bronze, silver, gold and platinum breakdowns appear only for verified provider categories. Steam achievements without categories retain their original artwork and progress; categories are not inferred from rarity. The existing LauncherLess completion label is displayed separately from provider trophy categories.

The supplied screenshot informed the navigation and trophy presentation. The supplied YouTube URL could not be retrieved in this environment, so its contents were not used as evidence.

Validation uses `dotnet run --project tests/LauncherLess.Checks -- --controller`. The fixture opens WPF at 1280×720 and 1920×1080, exercises navigation, full-page achievements, provider tier counts, Back, moving focus and reduced motion, and writes review images under ignored `artifacts/controller-ui/`. Achievement sample data exists only in this disposable test fixture. Physical gamepad hardware was not exercised.
