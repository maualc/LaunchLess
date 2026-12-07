#!/usr/bin/env bash
set -euo pipefail

# shellcheck source=package-common.sh
source "$(dirname -- "$BASH_SOURCE")/package-common.sh"
package_setup
filename="LaunchLess-$version-x86_64.flatpak"
require_artifact_slot "$filename"

publish_linux "$staging/payload/lib/launchless" runtime-native
install -Dm755 "$repo_root/packaging/linux/flatpak/launchless-flatpak" "$staging/payload/bin/launchless"
install_package_metadata "$staging/payload/share"
manifest="$staging/$app_id.yml"
cp -- "$repo_root/packaging/linux/flatpak/$app_id.yml" "$manifest"

flatpak-builder --disable-rofiles-fuse --arch=x86_64 --state-dir="$staging/flatpak-builder" --repo="$staging/repo" \
    "$staging/build" "$manifest"
if command -v flatpak-builder-lint >/dev/null 2>&1; then
    if [[ "${LAUNCHLESS_STRICT_LINT:-0}" == "1" ]]; then
        flatpak-builder-lint manifest "$manifest"
        flatpak-builder-lint repo "$staging/repo"
    else
        flatpak-builder-lint manifest "$manifest" || true
        flatpak-builder-lint repo "$staging/repo" || true
    fi
fi
flatpak build-bundle --arch=x86_64 --runtime-repo=https://flathub.org/repo/flathub.flatpakrepo \
    "$staging/repo" "$staging/$filename" "$app_id" stable
save_artifact "$filename"
