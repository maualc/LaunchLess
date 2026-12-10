#!/usr/bin/env bash
set -euo pipefail

# Build a Debian/Ubuntu .deb package from the unified Linux publish output.
source "$(dirname -- "$BASH_SOURCE")/../../package-common.sh"
package_setup

rid="${LAUNCHLESS_RID:-linux-x64}"
deb_arch="amd64"
if [[ "$rid" == "linux-arm64" ]]; then deb_arch="arm64"; fi
filename="launchless_${version}_${deb_arch}.deb"
require_artifact_slot "$filename"

pkg_root="$staging/deb"
install -d -m755 "$pkg_root/DEBIAN" "$pkg_root/opt/launchless" "$pkg_root/usr/bin" \
    "$pkg_root/usr/share/wayland-sessions"

publish_linux "$pkg_root/opt/launchless" bundle-native
install_package_metadata "$pkg_root/usr/share"
install -Dm755 "$repo_root/packaging/linux/gamescope/launchless-gamescope-session" "$pkg_root/usr/bin/launchless-gamescope-session"
install -Dm644 "$repo_root/packaging/linux/gamescope/io.github.maualc.LaunchLess.Gamescope.desktop" \
    "$pkg_root/usr/share/wayland-sessions/io.github.maualc.LaunchLess.Gamescope.desktop"

cat > "$pkg_root/usr/bin/launchless" <<'EOF'
#!/usr/bin/env bash
exec /opt/launchless/LaunchLess.App.Avalonia "$@"
EOF
chmod 0755 "$pkg_root/usr/bin/launchless"

cat > "$pkg_root/DEBIAN/control" <<EOF
Package: launchless
Version: ${version}
Section: games
Priority: optional
Architecture: ${deb_arch}
Depends: libc6, libstdc++6, libicu74 | libicu72 | libicu70, libssl3, libfontconfig1, libgl1, libx11-6
Recommends: libmpv2, gamemode, mangohud, gamescope
Maintainer: LaunchLess <https://github.com/maualc/LaunchLess>
Description: Local-first cross-platform game library with Desktop and Console modes
 Unified game library for Steam, Epic, GOG, Amazon, itch.io, local games,
 and emulators with Proton/umu-launcher, PipeWire audio mixer, and Gamescope session.
EOF

dpkg-deb --build --root-owner-group "$pkg_root" "$staging/$filename"
save_artifact "$filename"
