#!/usr/bin/env bash
set -euo pipefail

# Optional Ubuntu 22.04 (glibc 2.35 baseline) reproducible container mode for wide distro compatibility.
if [[ "${LAUNCHLESS_APPIMAGE_CONTAINER:-0}" == "1" && "${1:-}" != --inside-container ]]; then
    repo="$(cd -- "$(dirname -- "$BASH_SOURCE")/../.." && pwd -P)"
    exec docker run --rm --platform linux/amd64 \
        --mount "type=bind,source=$repo,target=/workspace" \
        --env "LAUNCHLESS_REQUIRE_BUNDLED_TOOLS=${LAUNCHLESS_REQUIRE_BUNDLED_TOOLS:-0}" \
        --env "LAUNCHLESS_BUNDLE_LIBMPV=${LAUNCHLESS_BUNDLE_LIBMPV:-1}" \
        --env "LAUNCHLESS_BUNDLE_UMU=${LAUNCHLESS_BUNDLE_UMU:-0}" \
        --env "LAUNCHLESS_RID=${LAUNCHLESS_RID:-linux-x64}" \
        --workdir /workspace \
        mcr.microsoft.com/dotnet/sdk:10.0-jammy \
        bash -ec '
            export DEBIAN_FRONTEND=noninteractive
            apt-get update -qq
            apt-get install -y -qq --no-install-recommends appstream curl desktop-file-utils file libmpv1 librsvg2-bin >/dev/null
            bash packaging/linux/publish-appimage.sh --inside-container
        '
fi

# shellcheck source=package-common.sh
source "$(dirname -- "$BASH_SOURCE")/package-common.sh"
package_setup
filename="LaunchLess-$version-x86_64.AppImage"
require_artifact_slot "$filename"

appdir="$staging/LaunchLess.AppDir"
publish_linux "$appdir/usr/lib/launchless"
install_package_metadata "$appdir/usr/share"
mv -- "$appdir/usr/share/metainfo/$app_id.metainfo.xml" "$appdir/usr/share/metainfo/$app_id.appdata.xml"
ln -s -- "usr/share/applications/$app_id.desktop" "$appdir/$app_id.desktop"
ln -s -- "usr/share/icons/hicolor/256x256/apps/$app_id.png" "$appdir/$app_id.png"
ln -s -- "$app_id.png" "$appdir/.DirIcon"
install -m755 "$repo_root/packaging/linux/appimage/AppRun" "$appdir/AppRun"

appimagetool="$staging/appimagetool-x86_64.AppImage"
runtime="$staging/runtime-x86_64"
curl --fail --silent --show-error --location --retry 3 \
    https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage -o "$appimagetool"
curl --fail --silent --show-error --location --retry 3 \
    https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64 -o "$runtime"
printf '%s  %s\n' \
    ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0 "$appimagetool" \
    2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d "$runtime" | sha256sum --check --strict
chmod +x -- "$appimagetool"
appstreamcli validate --no-net "$appdir/usr/share/metainfo/$app_id.appdata.xml"
ARCH=x86_64 APPIMAGE_EXTRACT_AND_RUN=1 "$appimagetool" --no-appstream --runtime-file "$runtime" "$appdir" "$staging/$filename"
save_artifact "$filename"
