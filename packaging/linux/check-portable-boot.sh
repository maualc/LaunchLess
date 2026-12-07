#!/usr/bin/env bash
set -euo pipefail

packages=$(cd -- "$1" && pwd -P)
shopt -s nullglob
archives=("$packages"/LaunchLess-*-linux-x64.tar.gz)
if (( ${#archives[@]} != 1 )); then
    printf 'Expected one LaunchLess portable archive in %s\n' "$packages" >&2
    exit 1
fi

portable=$(basename -- "${archives[0]}")
appimage="${portable%-linux-x64.tar.gz}-x86_64.AppImage"
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT

cd -- "$packages"
sha256sum --check --strict -- "$portable.sha256" "$appimage.sha256"
tar -xzf "$portable" -C "$scratch"
install -m 755 -- "$appimage" "$scratch/$appimage"

export XDG_RUNTIME_DIR="$scratch/runtime"
export XDG_CONFIG_HOME="$scratch/config"
export XDG_STATE_HOME="$scratch/state"
export XDG_DATA_HOME="$scratch/data"
export XDG_CACHE_HOME="$scratch/cache"
install -d -m 700 -- "$XDG_RUNTIME_DIR"

assert_startup() {
    local name=$1 database=$2 command=$3 mode=$4 code=0
    local log="$scratch/$name-$mode.log"
    xvfb-run -a timeout -k 2 12 dbus-run-session -- "$command" "--$mode" --prefer-x11 --software-rendering \
        > "$log" 2>&1 || code=$?
    if [[ "$code" != 124 ]] || [[ ! -s "$database" ]]; then
        printf 'LaunchLess %s exited with status %s\n' "$name" "$code" >&2
        cat -- "$log" >&2
        return 1
    fi
    printf 'PASS %s %s startup\n' "$name" "$mode"
}

export APPIMAGE_EXTRACT_AND_RUN=1
for mode in console desktop; do
    export XDG_DATA_HOME="$scratch/data-$mode"
    assert_startup portable "$scratch/LaunchLess/Data/profiles.db" "$scratch/LaunchLess/LaunchLess.App.Avalonia" "$mode"
    assert_startup AppImage "$XDG_DATA_HOME/launchless/profiles.db" "$scratch/$appimage" "$mode"
done
