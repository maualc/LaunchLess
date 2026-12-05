#!/usr/bin/env bash
set -euo pipefail

if [[ "${1:-}" != --container ]]; then
    repo="$(cd -- "$(dirname -- "$BASH_SOURCE")/../.." && pwd -P)"
    output="$repo/artifacts/linux-engines/linux-x64"
    mkdir -p -- "$(dirname -- "$output")" "$repo/artifacts/staging"
    if [[ -e "$output" ]]; then
        printf 'The Linux engine output already exists: %s\n' "$output" >&2
        exit 1
    fi
    staging="$(mktemp -d -- "$repo/artifacts/staging/linux-engines.XXXXXXXX")"
    trap 'rm -rf -- "$staging"' EXIT
    docker run --rm --platform linux/amd64 \
        --mount "type=bind,source=$repo,target=/source,readonly" \
        --mount "type=bind,source=$staging,target=/output" \
        --env "LAUNCHLESS_BUILD_UID=$(id -u)" --env "LAUNCHLESS_BUILD_GID=$(id -g)" \
        ubuntu:22.04 bash /source/packaging/linux/build-engines-linux.sh --container
    mv -T -- "$staging" "$output"
    printf 'Linux download engines and SHA-256 manifest: %s\n' "$output"
    exit 0
fi

export DEBIAN_FRONTEND=noninteractive PYTHONHASHSEED=0 SOURCE_DATE_EPOCH=1756684800
apt-get update -qq
apt-get install -y -qq --no-install-recommends ca-certificates binutils curl gcc libpython3.10 python3-dev python3-venv unzip >/dev/null
mkdir -p /build/sources /build/bin /build/spec /build/work
python3 -m venv /build/venv
export PATH="/build/venv/bin:$PATH"
python=/build/venv/bin/python
"$python" -m pip install --quiet --no-cache-dir 'pyinstaller==6.16.0' 'pyinstaller-hooks-contrib==2025.9' \
    'altgraph==0.17.4' 'packaging==25.0' 'requests==2.32.5' 'certifi==2025.8.3' \
    'charset-normalizer==3.4.3' 'idna==3.10' 'urllib3==2.5.0' 'filelock==3.19.1' \
    'protobuf==4.25.8' 'pycryptodome==3.23.0' 'pycryptodomex==3.23.0' 'zstandard==0.24.0' \
    'json5==0.12.1' 'platformdirs==4.4.0' 'setuptools==80.9.0' 'wheel==0.45.1' 'uv_build==0.11.4'

vendor=/source/src/LaunchLess.Desktop/engines
for archive in legendary-0.21.1-source.zip gogdl-1.3.0-source.zip nile-1.2.0-source.zip; do
    unzip -q -- "$vendor/sources/$archive" -d /build/sources
done
gogdl=/build/sources/heroic-gogdl-1.3.0
xdelta_revision=0525275fe4b553a10f38e455d30c60dc6ed9b45d
xdelta_archive="xdelta-$xdelta_revision.tar.gz"
curl --fail --silent --show-error --location --retry 3 \
    --output "/build/$xdelta_archive" "https://codeload.github.com/jmacd/xdelta/tar.gz/$xdelta_revision"
(cd /build && printf '%s  %s\n' 3f636e59b01e12fde61355e6f555467e873f4f00e3edc1aa65ae530eda3df554 "$xdelta_archive" | sha256sum --check --strict)
tar -xzf "/build/$xdelta_archive" -C "$gogdl/xdelta3" --strip-components=1

legendary=/build/sources/legendary-0.21.1
nile=/build/sources/nile-1.2.0
"$python" /source/packaging/nile/harden_nile.py "$nile"
PYTHONPATH="$nile" "$python" /source/packaging/nile/test_hardening.py
"$python" -m pip install --no-deps --no-build-isolation "$legendary" "$gogdl"

build_engine() {
    local name="$1"
    shift
    local entry="/build/$name-entry.py"
    printf 'from multiprocessing import freeze_support\nfreeze_support()\nfrom %s.cli import main\nmain()\n' "$name" > "$entry"
    "$python" -m PyInstaller --onefile --clean --noconfirm --log-level WARN "$@" \
        --name "$name" --distpath /build/bin --workpath /build/work --specpath /build/spec "$entry"
    /build/bin/"$name" --help >/dev/null
    install -m755 "/build/bin/$name" "/output/$name"
}

build_engine legendary --copy-metadata legendary-gl
build_engine gogdl --copy-metadata gogdl
build_engine nile --paths "$nile"
cp -- "$vendor"/*-GPL-3.0.txt "$vendor/THIRD_PARTY.md" /output/
mkdir /output/sources
cp -- "$vendor/sources/legendary-0.21.1-source.zip" "$vendor/sources/gogdl-1.3.0-source.zip" \
    "$vendor/sources/nile-1.2.0-launchless-source.zip" "/build/$xdelta_archive" /output/sources/
cd /output
sha256sum -- legendary gogdl nile > SHA256SUMS
chown -R -- "$LAUNCHLESS_BUILD_UID:$LAUNCHLESS_BUILD_GID" /output
