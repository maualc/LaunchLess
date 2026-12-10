#!/usr/bin/env bash

package_setup() {
    repo_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd -P)"
    cd -- "$repo_root"
    project="src/LaunchLess.App.Avalonia/LaunchLess.App.Avalonia.csproj"
    plugin_host_project="src/LaunchLess.PluginHost/LaunchLess.PluginHost.csproj"
    app_id="io.github.maualc.LaunchLess"
    brand="$repo_root/src/LaunchLess.Core/Assets/Brand/launchless-logo.svg"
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
    local native_mode="${2:-bundle-native}"
    local rid="${LAUNCHLESS_RID:-linux-x64}"
    dotnet publish "$project" --configuration Release --runtime "$rid" --self-contained true \
        --output "$payload" -p:DebugType=None -p:DebugSymbols=false

    # Publish the standalone lightweight LaunchLess.PluginHost executable alongside the app.
    local host_stage
    host_stage="$(mktemp -d -- "$staging/plugin-host.XXXXXXXX")"
    dotnet publish "$plugin_host_project" --configuration Release --runtime "$rid" --self-contained true \
        --output "$host_stage" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
        -p:DebugType=None -p:DebugSymbols=false
    install -m755 -- "$host_stage/LaunchLess.PluginHost" "$payload/LaunchLess.PluginHost"
    rm -rf -- "$host_stage"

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
    if [[ "$native_mode" == bundle-native ]]; then
        if [[ -f "$native/libSDL3.so.0" ]]; then
            (cd -- "$native" && sha256sum --check --strict SHA256SUMS)
            install -m644 -- "$native/libSDL3.so.0" "$native/SDL3-LICENSE.txt" "$payload/"
        elif [[ "${LAUNCHLESS_REQUIRE_BUNDLED_TOOLS:-0}" == "1" ]]; then
            printf 'Missing prebuilt libSDL3.so.0 under %s\n' "$native" >&2
            exit 1
        fi
        # Optional libmpv.so.2 fallback library (system libmpv is always preferred first by AppRun).
        if [[ -f "$native/libmpv.so.2" ]]; then
            install -Dm644 -- "$native/libmpv.so.2" "$payload/lib/libmpv.so.2"
        elif [[ "${LAUNCHLESS_BUNDLE_LIBMPV:-0}" == "1" ]]; then
            local host_mpv
            host_mpv="$(ldconfig -p 2>/dev/null | awk '/libmpv\.so\.2 /{print $NF; exit}' || true)"
            if [[ -n "$host_mpv" && -r "$host_mpv" ]]; then
                install -Dm644 -- "$host_mpv" "$payload/lib/libmpv.so.2"
            fi
        fi
        # Optional managed umu-run binary when pre-staged or requested.
        if [[ -x "$native/umu-run" ]]; then
            install -m755 -- "$native/umu-run" "$payload/umu-run"
        elif [[ "${LAUNCHLESS_BUNDLE_UMU:-0}" == "1" ]]; then
            local umu_tar="$staging/umu-launcher-1.4.4-zipapp.tar"
            curl --fail --silent --show-error --location --retry 3 \
                https://github.com/Open-Wine-Components/umu-launcher/releases/download/1.4.4/umu-launcher-1.4.4-zipapp.tar \
                -o "$umu_tar"
            printf '%s  %s\n' eb590691841f7fad3fc3ad8fd5db4ccb87849fe7948e62b28ece7a4ee48cc851 "$umu_tar" \
                | sha256sum --check --strict
            local umu_dir="$staging/umu-extract"
            mkdir -p -- "$umu_dir"
            tar -xf "$umu_tar" -C "$umu_dir" --strip-components=1
            install -m755 -- "$umu_dir/umu-run" "$payload/umu-run"
        fi
    fi
}

install_package_metadata() {
    local share="$1" size
    install -Dm644 "$repo_root/packaging/linux/flatpak/$app_id.desktop" "$share/applications/$app_id.desktop"
    install -Dm644 "$repo_root/packaging/linux/flatpak/$app_id.metainfo.xml" "$share/metainfo/$app_id.metainfo.xml"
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
