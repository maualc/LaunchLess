#!/usr/bin/env bash

package_setup() {
    repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
    cd -- "$repo_root"
    project="src/LaunchLess.App.Avalonia/LaunchLess.App.Avalonia.csproj"
    app_id="io.github.maualc.LaunchLess"
    brand="$repo_root/src/LaunchLess.Desktop/Assets/Brand/launchless-logo.svg"
    version="$(dotnet msbuild "$project" -getProperty:Version -nologo)"
    if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?([-+][A-Za-z0-9.+-]+)?$ ]]; then
        printf 'Invalid product version: %s\n' "$version" >&2
        exit 1
    fi

    output_dir="$repo_root/artifacts/installer"
    staging_dir="$repo_root/artifacts/staging"
    mkdir -p -- "$output_dir" "$staging_dir"
    staging="$(mktemp -d -- "$staging_dir/launchless-linux.XXXXXXXX")"
    trap 'rm -rf -- "$staging"' EXIT
}

publish_linux() {
    local payload="$1"
    local rid="${LAUNCHLESS_RID:-linux-x64}"
    dotnet publish "$project" --configuration Release --runtime "$rid" --self-contained true \
        --output "$payload" -p:DebugType=None -p:DebugSymbols=false
    cp -- "$repo_root/LICENSE" "$repo_root/THIRD-PARTY-NOTICES.md" "$payload/"
    local engines="$repo_root/artifacts/linux-engines/$rid"
    if [[ -d "$engines" ]]; then
        (cd -- "$engines" && sha256sum --check --strict SHA256SUMS)
        mkdir -p -- "$payload/engines/$rid"
        cp -a -- "$engines/." "$payload/engines/$rid/"
    elif [[ "${LAUNCHLESS_REQUIRE_BUNDLED_TOOLS:-0}" == "1" ]]; then
        printf 'Missing prebuilt download engines under %s\n' "$engines" >&2
        exit 1
    fi
    local native="$repo_root/artifacts/linux-native/$rid"
    if [[ "${2:-bundle-native}" == bundle-native ]]; then
        if [[ -f "$native/libSDL3.so.0" ]]; then
            (cd -- "$native" && sha256sum --check --strict SHA256SUMS)
            install -m644 -- "$native/libSDL3.so.0" "$native/SDL3-LICENSE.txt" "$payload/"
        elif [[ "${LAUNCHLESS_REQUIRE_BUNDLED_TOOLS:-0}" == "1" ]]; then
            printf 'Missing prebuilt libSDL3.so.0 under %s\n' "$native" >&2
            exit 1
        fi
    fi
}

install_package_metadata() {
    local share="$1" size
    install -Dm644 "$repo_root/packaging/linux/$app_id.desktop" "$share/applications/$app_id.desktop"
    install -Dm644 "$repo_root/packaging/linux/$app_id.metainfo.xml" "$share/metainfo/$app_id.metainfo.xml"
    install -Dm644 "$brand" "$share/icons/hicolor/scalable/apps/$app_id.svg"
    for size in 64 128 256 512; do
        mkdir -p "$share/icons/hicolor/${size}x${size}/apps"
        rsvg-convert --width "$size" --height "$size" "$brand" > "$share/icons/hicolor/${size}x${size}/apps/$app_id.png"
    done
}

require_artifact_slot() {
    local filename="$1"
    if [[ -e "$output_dir/$filename" || -e "$output_dir/$filename.sha256" ]]; then
        printf 'The versioned Linux artifact already exists: %s\n' "$output_dir/$filename" >&2
        exit 1
    fi
}

save_artifact() {
    local filename="$1"
    (cd -- "$staging" && sha256sum -- "$filename" > "$filename.sha256")
    ln -- "$staging/$filename.sha256" "$output_dir/$filename.sha256"
    if ! ln -- "$staging/$filename" "$output_dir/$filename"; then
        rm -- "$output_dir/$filename.sha256"
        return 1
    fi
    printf 'Linux package: %s\nSHA-256 manifest: %s\n' "$output_dir/$filename" "$output_dir/$filename.sha256"
}
