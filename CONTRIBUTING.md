# Contributing to LaunchLess

Thank you for your interest in **LaunchLess**!

## About This Project

LaunchLess is a **personal project** that continues to receive updates and improvements little by little over time. Because it is maintained independently in spare time, there are no strict release schedules or guaranteed response times for issues and pull requests—everything moves forward steadily at a sustainable pace.

Your feedback, bug reports, ideas, and pull requests are always welcome.

---

## Reporting Bugs & Suggesting Ideas (Issues)

If you run into a bug or have an idea for an improvement, please open a GitHub Issue:

- **Bug reports:** Include your operating system (Windows 10/11 or Linux distro + desktop environment / Wayland or X11), LaunchLess version, clear steps to reproduce, and what you expected vs. what happened.
- **Feature requests:** Describe the use case and how it fits into LaunchLess's local-first Desktop or Console workflow.
- **Privacy reminder:** Never paste API keys, session tokens, cookies, credentials, or personal database files (`profiles.db` / `library.db`) into issues or logs.

---

## Contributing Code (Pull Requests)

1. **Fork the repository** and create your branch from `development`.
2. **Keep changes focused** and consistent with the existing architecture:
   - Local-first, zero telemetry, and no mandatory cloud accounts.
   - Custom in-app dialogs matching LaunchLess's theme and keyboard/gamepad navigation.
   - Emulation remains strictly legal-by-design (never bundle or link ROMs, BIOS/firmware, keys, or third-party emulator binaries).
3. **Verify locally before opening a PR:**
   ```bash
   dotnet build LaunchLess.slnx --configuration Release
   dotnet run --project tests/LaunchLess.Core.Checks --configuration Release --no-build
   ```
   - On **Windows**, also run `tests/LaunchLess.Desktop.Wpf.Checks`.
   - On **Linux**, also run `tests/LaunchLess.Linux.Checks` and `tests/LaunchLess.Avalonia.Checks`.
4. **Open a Pull Request** targeting `development` with a clear summary of what changed and how you tested it.
   - For larger features or architectural changes, opening an issue first is recommended so we can align on the approach before you invest time implementing it.

---

## Other Ways to Help

- Test new releases on different Windows setups, Linux distributions, Wayland/X11 sessions, and gamepads.
- Report UI glitches, localization issues (English / Spanish), or packaging edge cases.
- Share feedback on Desktop and Console usability.
