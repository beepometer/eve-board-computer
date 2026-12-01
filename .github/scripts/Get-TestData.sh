#!/usr/bin/env bash
set -euo pipefail

# Use the same fixture revisions as Get-TestData.ps1.
build=3754864
folder="${EVEBC_FIXTURES_DIR:-${TMPDIR:-/tmp}/evebc-fixtures-$build}"
mkdir -p "$folder"
folder="$(cd "$folder" && pwd -P)"

staging="$(mktemp -d "$folder/.download.XXXXXX")"
trap 'rm -rf "$staging"' EXIT

download() {
    curl --fail --location --retry 3 --silent --show-error --output "$staging/$2" "$1"
}

is_expected_sde() {
    unzip -p "$1" _sde.jsonl | grep -E "\"buildNumber\"[[:space:]]*:[[:space:]]*${build}[[:space:]]*[,}]" >/dev/null
}

archive="$folder/sde.zip"
if [[ ! -f "$archive" ]] || ! is_expected_sde "$archive"; then
    download "https://data.everef.net/ccp/sde/2026/eve-online-static-data-${build}-jsonl.zip" sde.zip
    if ! is_expected_sde "$staging/sde.zip"; then
        echo "Unexpected SDE build in the downloaded archive." >&2
        exit 1
    fi
    mv "$staging/sde.zip" "$archive"
fi

export EVEBC_SDE_ZIP="$archive"
sde_only=false
if [[ ${1:-} == --sde-only ]]; then
    sde_only=true
    shift
fi
if ! "$sde_only"; then
    statics='https://raw.githubusercontent.com/exodus4d/pathfinder/62dc991760e3d0bfde078affde20a3fcc6ed2360/export/csv'
    wormholes='https://raw.githubusercontent.com/wormholesystems/wormholesystems/2209e82e4de9ba294a3a8d08c931089e47e6e7d0/data/static'
    for table in system_static.csv wormhole_systems.json wormholes.json wormhole_effects.json signatures.json; do
        if [[ ! -f "$folder/$table" ]]; then
            base="$wormholes"
            if [[ $table == system_static.csv ]]; then base="$statics"; fi
            download "$base/$table" "$table"
            mv "$staging/$table" "$folder/$table"
        fi
    done
    export EVEBC_WORMHOLES_CSV="$folder/system_static.csv"
    export EVEBC_WORMHOLES_DIR="$folder"
fi

if [[ $# -gt 0 ]]; then
    "$@"
else
    printf 'export EVEBC_SDE_ZIP=%q\n' "$EVEBC_SDE_ZIP"
    if ! "$sde_only"; then
        printf 'export EVEBC_WORMHOLES_CSV=%q\n' "$EVEBC_WORMHOLES_CSV"
        printf 'export EVEBC_WORMHOLES_DIR=%q\n' "$EVEBC_WORMHOLES_DIR"
    fi
fi
