#!/usr/bin/env bash
set -euo pipefail

if [[ "${1:-}" != --container ]]; then
    repo="$(cd -- "$(dirname -- "$BASH_SOURCE")/../.." && pwd -P)"
    output="$repo/artifacts/linux-native/linux-x64"
    mkdir -p -- "$(dirname -- "$output")" "$repo/artifacts/staging"
    if [[ -e "$output" ]]; then
        printf 'The Linux native output already exists: %s\n' "$output" >&2
        exit 1
    fi
    staging="$(mktemp -d -- "$repo/artifacts/staging/linux-native.XXXXXXXX")"
    trap 'rm -rf -- "$staging"' EXIT
    docker run --rm --platform linux/amd64 \
        --mount "type=bind,source=$repo,target=/source,readonly" \
        --mount "type=bind,source=$staging,target=/output" \
        --env "LAUNCHLESS_BUILD_UID=$(id -u)" --env "LAUNCHLESS_BUILD_GID=$(id -g)" \
        ubuntu:22.04 bash /source/packaging/linux/build-sdl-linux.sh --container
    mv -T -- "$staging" "$output"
    printf 'Linux SDL3 controller library and SHA-256 manifest: %s\n' "$output"
    exit 0
fi

export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y --no-install-recommends ca-certificates cmake curl gcc libc6-dev libudev-dev make pkg-config libpipewire-0.3-dev libpulse-dev libasound2-dev >/dev/null
version=3.2.30
archive="SDL3-$version.tar.gz"
mkdir -p /build
cd /build
curl --silent --show-error --fail --location --retry 3 \
    "https://github.com/libsdl-org/SDL/releases/download/release-$version/$archive" -o "$archive"
printf '4c3b09330d866dc52eb65b66259a6684ad387252ca8c57901b3a2b534eb42e3d  %s\n' "$archive" | sha256sum --check --strict
tar -xf "$archive"
cmake -S "SDL3-$version" -B sdl-build -DCMAKE_BUILD_TYPE=Release \
    -DSDL_SHARED=ON -DSDL_STATIC=OFF -DSDL_TESTS=OFF -DSDL_TEST_LIBRARY=OFF \
    -DSDL_VIDEO=OFF -DSDL_RENDER=OFF -DSDL_GPU=OFF -DSDL_CAMERA=OFF -DSDL_UNIX_CONSOLE_BUILD=ON \
    -DSDL_AUDIO=ON -DSDL_PIPEWIRE=ON -DSDL_PIPEWIRE_SHARED=ON \
    -DSDL_PULSEAUDIO=ON -DSDL_PULSEAUDIO_SHARED=ON -DSDL_ALSA=ON -DSDL_ALSA_SHARED=ON
cmake --build sdl-build --parallel "$(nproc)"
install -m644 "sdl-build/libSDL3.so.0" /output/libSDL3.so.0
install -m644 "SDL3-$version/LICENSE.txt" /output/SDL3-LICENSE.txt
cd /output
sha256sum -- libSDL3.so.0 > SHA256SUMS
chown -R -- "$LAUNCHLESS_BUILD_UID:$LAUNCHLESS_BUILD_GID" /output
