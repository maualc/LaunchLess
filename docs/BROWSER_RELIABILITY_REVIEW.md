# Browser reliability review

Reviewed the controller browser, its controller-input callbacks, window teardown, session persistence, and the shared store sign-in WebView host.

## Corrected defects

- Directional input could keep moving the section strip while the browser page was in pointer mode. The section strip now receives directional input only after browser toolbar mode is selected.
- Rebuilding the virtual keyboard reused its label while it still belonged to the previous panel. Reopening the keyboard or changing shift could throw on the UI thread. The label is detached before rebuilding; duplicate visibility messages no longer rebuild the keyboard.
- Closing an active tab disposed its WebView before switching away from it. Switching then accessed the disposed control to release the mouse or mute it. Mouse release and active-tab removal now precede disposal.
- Initialization could finish after tab closure, window closure, or browser reset. Tabs now track disposal, share their initialization task, check their generation after awaits, and cancel waiting when disposed. Each tab initialization has a timeout. Real-runtime testing exposed an initialization task that did not complete after control disposal.
- Async address navigation and controller input could let WebView/COM exceptions escape into WPF callbacks. These paths now enter a recoverable browser error state, with an explicit retry, and log diagnostics.
- Browser/renderer failures had no recovery UI. ProcessFailed now distinguishes browser-process failure from renderer failure. Browser-process failure requires rebuilding the controls; renderer failure offers reload. GPU/helper failures are logged without unnecessarily discarding the browser.
- Navigation completions could belong to an older navigation, and stopping a load could leave the loading card visible. Navigation IDs now disambiguate completion; cancellation clears loading without showing a connection error.
- Session writes could persist partially restored tabs. Writes are suppressed during restoration and delayed until events settle.
- Store sign-in initialization now checks disposal after asynchronous initialization steps, and ignores navigation events after disposal.

## Performance changes

- Bind the SDK's mouse-input delegate once per initialized tab instead of using MethodInfo.Invoke and allocating an argument array on every pointer event.
- Use a render transform for pointer movement, avoiding Canvas layout changes.
- Stop sending stationary pointer moves on every controller sample.
- Debounce session encryption and disk writes by 400 ms instead of writing on each source, completion, and selection event; flush on window shutdown.
- Reuse pending initialization and avoid redundant keyboard rebuilds.

These remove repeated work; no CPU, memory, or frame-time benchmark has been performed.

## Validation and limits

The controller UI checks include repeated keyboard rebuilding/reopening and last-tab closure. The opt-in `--browser-runtime` checks additionally initialize actual WebView2 with a new isolated profile, send pointer input, and close a tab during initialization. They do not visit external pages or use the user's browser profile.

Run: `.tools\dotnet\dotnet.exe run --project tests/LauncherLess.Checks/LauncherLess.Checks.csproj -- --browser-runtime`.

The available Windows crash events referenced older builds, so they do not establish the cause of every reported closure in 0.10.9. New failures are logged to `%LocalAppData%\LauncherLess\Logs\controller-browser.log`, with operation, exception type, HRESULT, and stack, without URLs or session contents. The file rotates at 1 MiB.

The WPF composition control does not publicly expose mouse injection. The implementation still binds a private method in the pinned SDK; SDK upgrades must run the real-runtime check. Long browsing sessions, GPU-driver failures, and all eight tabs under memory pressure still require interactive testing. Background-tab suspension is a possible follow-up, with explicit decisions needed for media playback and website background activity.

WebView2 recovery guidance: https://learn.microsoft.com/microsoft-edge/webview2/concepts/process-related-events
