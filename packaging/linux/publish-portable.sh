#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd -- "$(dirname -- "$BASH_SOURCE")/../.." && pwd -P)"
cd -- "$repo_root"

project="src/LaunchLess.App.Avalonia/LaunchLess.App.Avalonia.csproj"
version="$(dotnet msbuild "$project" -getProperty:Version -nologo)"
if [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(\.[0-9]+)?([-+][A-Za-z0-9.+-]+)?$ ]]; then
    printf 'Invalid product version: %s\n' "$version" >&2
    exit 1
fi

archive="LaunchLess-$version-linux-x64.tar.gz"
output_dir="$repo_root/artifacts/installer"
staging_dir="$repo_root/artifacts/staging"
mkdir -p -- "$output_dir" "$staging_dir"
if [[ -e "$output_dir/$archive" || -e "$output_dir/$archive.sha256" ]]; then
    printf 'The versioned portable archive already exists: %s\n' "$output_dir/$archive" >&2
    exit 1
fi

staging="$(mktemp -d -- "$staging_dir/launchless-linux.XXXXXXXX")"
trap 'rm -rf -- "$staging"' EXIT

payload="$staging/LaunchLess"
dotnet publish "$project" --configuration Release --runtime linux-x64 --self-contained true \
    --output "$payload" -p:DebugType=None -p:DebugSymbols=false
printf 'LaunchLess Portable\n' > "$payload/portable.marker"
cp -- "$repo_root/LICENSE" "$repo_root/THIRD-PARTY-NOTICES.md" "$payload/"

tar -czf "$staging/$archive" -C "$staging" LaunchLess
(
    cd -- "$staging"
    sha256sum -- "$archive" > "$archive.sha256"
)

ln -- "$staging/$archive.sha256" "$output_dir/$archive.sha256"
if ! ln -- "$staging/$archive" "$output_dir/$archive"; then
    rm -- "$output_dir/$archive.sha256"
    exit 1
fi
printf 'Portable archive: %s\nSHA-256 manifest: %s\n' "$output_dir/$archive" "$output_dir/$archive.sha256"
