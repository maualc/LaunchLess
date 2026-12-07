#!/usr/bin/env bash
set -euo pipefail

# shellcheck source=package-common.sh
source "$(dirname -- "$BASH_SOURCE")/package-common.sh"
package_setup
archive="LaunchLess-$version-linux-x64.tar.gz"
require_artifact_slot "$archive"
payload="$staging/LaunchLess"
publish_linux "$payload"
install_package_metadata "$payload/share"
install -Dm644 "$repo_root/packaging/linux/gamescope/io.github.maualc.LaunchLess.Gamescope.desktop" \
  "$payload/share/wayland-sessions/io.github.maualc.LaunchLess.Gamescope.desktop"
install -m755 "$repo_root/packaging/linux/gamescope/launchless-gamescope-session" "$payload/launchless-gamescope-session"
printf 'LaunchLess Portable\n' > "$payload/portable.marker"
tar -czf "$staging/$archive" -C "$staging" LaunchLess
save_artifact "$archive"
