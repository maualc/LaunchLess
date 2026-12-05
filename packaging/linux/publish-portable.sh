#!/usr/bin/env bash
set -euo pipefail

# shellcheck source=package-common.sh
source "$(dirname -- "$BASH_SOURCE")/package-common.sh"
package_setup
archive="LaunchLess-$version-linux-x64.tar.gz"
require_artifact_slot "$archive"
payload="$staging/LaunchLess"
publish_linux "$payload"
printf 'LaunchLess Portable\n' > "$payload/portable.marker"
tar -czf "$staging/$archive" -C "$staging" LaunchLess
save_artifact "$archive"
