#!/usr/bin/env bash
set -euo pipefail

# Build a Fedora/RHEL .rpm package from the unified Linux publish output.
source "$(dirname -- "$BASH_SOURCE")/../../package-common.sh"
package_setup

rid="${LAUNCHLESS_RID:-linux-x64}"
rpm_arch="x86_64"
if [[ "$rid" == "linux-arm64" ]]; then rpm_arch="aarch64"; fi
rpm_version="${version//-/.}"
filename="launchless-${rpm_version}-1.${rpm_arch}.rpm"
require_artifact_slot "$filename"

rpm_top="$staging/rpmbuild"
mkdir -p "$rpm_top"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}
payload="$staging/payload"
publish_linux "$payload" bundle-native
install_package_metadata "$staging/share"

cat > "$rpm_top/SPECS/launchless.spec" <<EOF
Name:           launchless
Version:        ${rpm_version}
Release:        1
Summary:        Local-first game library with Desktop and Console modes
License:        MIT
URL:            https://github.com/maualc/LaunchLess
AutoReqProv:    no
Requires:       glibc, libstdc++, libicu, openssl-libs, fontconfig, mesa-libGL, libX11
Recommends:     mpv-libs, gamemode, mangohud, gamescope

%description
LaunchLess unifies Steam, Epic, GOG, Amazon, itch.io, local games, and emulators
with umu-launcher Proton support, PipeWire controls, and Gamescope Gaming Mode.

%install
mkdir -p %{buildroot}/opt/launchless %{buildroot}/usr/bin %{buildroot}/usr/share/wayland-sessions
cp -a "${payload}/." %{buildroot}/opt/launchless/
cp -a "${staging}/share/." %{buildroot}/usr/share/
install -Dm755 "${repo_root}/packaging/linux/gamescope/launchless-gamescope-session" %{buildroot}/usr/bin/launchless-gamescope-session
install -Dm644 "${repo_root}/packaging/linux/gamescope/io.github.maualc.LaunchLess.Gamescope.desktop" %{buildroot}/usr/share/wayland-sessions/io.github.maualc.LaunchLess.Gamescope.desktop
printf '#!/usr/bin/env bash\nexec /opt/launchless/LaunchLess.App.Avalonia "\$@"\n' > %{buildroot}/usr/bin/launchless
chmod 0755 %{buildroot}/usr/bin/launchless

%files
/opt/launchless
/usr/bin/launchless
/usr/bin/launchless-gamescope-session
/usr/share/applications/io.github.maualc.LaunchLess.desktop
/usr/share/metainfo/io.github.maualc.LaunchLess.metainfo.xml
/usr/share/icons/hicolor/*/apps/io.github.maualc.LaunchLess.*
/usr/share/wayland-sessions/io.github.maualc.LaunchLess.Gamescope.desktop
EOF

rpmbuild --define "_topdir $rpm_top" --target "$rpm_arch" -bb "$rpm_top/SPECS/launchless.spec"
cp -- "$rpm_top/RPMS/$rpm_arch/"*.rpm "$staging/$filename"
save_artifact "$filename"
