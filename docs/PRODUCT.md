# Product

## Platform

windows, linux

## Stack

C# and .NET 10 LTS, local SQLite, WPF/XAML (Windows 10/11), and Avalonia UI with Skia, SDL3, libmpv, and D-Bus (Linux x64: Ubuntu, Fedora, CachyOS).

## Users

PC players who own games across multiple storefronts, keep games outside storefronts, or use emulators, and want one place to organize and start their collection.

## Product Purpose

LaunchLess brings a player's PC games into one locally controlled library, lets them choose which installed copy to launch, and summarizes their playtime and achievements.

## Capabilities and Constraints

- Initial deliveries focus on a local library and then add verified storefront integrations by phase.
- Integrated downloads are supported for Epic Games (`legendary`), GOG (`gogdl`), and Amazon Games (`nile`); for other storefronts, the official client remains responsible for installation, updates, authentication, and DRM where needed.
- Storefronts and emulators may expose different amounts of ownership, playtime, and achievement data.
- Equivalent editions can be grouped across stores; remasters and console versions remain separate by default.
- Aggregated playtime sums each copy's authoritative store counter, or locally tracked sessions when no store counter exists, without counting the same sessions twice.
- A game is platinum when one supported storefront's complete achievement set is unlocked. Achievement totals remain separated by store.
- Local multi-profile support with no LaunchLess account, cloud sync, or public profile required.
- Storefront credentials and local library data remain on the user's PC.
- Emulation features are strictly local-first: LaunchLess never bundles, hosts, links, or distributes ROMs, BIOS/firmware, encryption keys, DRM-circumvention tools, or third-party emulator binaries. Official open-source emulators are detected locally or installed via OS package managers (`winget` / Flathub) and official HTTPS websites.

## Brand Commitments

The desktop library should feel familiar to Steam and Epic Games users: a dark, artwork-led collection with clear navigation, search, filters, and a prominent launch action.

## Evidence on Hand

LaunchLess ships shared `.NET 10` / SQLite core services powering both the Windows WPF shell and the Linux Avalonia UI shell, validated by automated Windows, Core, Linux, and headless Avalonia test suites.
