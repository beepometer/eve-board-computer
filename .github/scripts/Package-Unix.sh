#!/usr/bin/env bash
set -euo pipefail

rid=${1:?Usage: Package-Unix.sh RID VERSION OUTPUT}
version=${2:?Missing version}
output=${3:?Missing output directory}
case "$rid:$(uname -s)" in
    osx-arm64:Darwin) arch=arm64 ;;
    osx-x64:Darwin) arch=x86_64 ;;
    linux-x64:Linux) ;;
    *) echo "Unsupported runtime or build host: $rid on $(uname -s)" >&2; exit 2 ;;
esac
if [[ ! $version =~ ^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
    echo 'Version must use MAJOR.MINOR.PATCH' >&2
    exit 2
fi

mkdir -p "$output"
output=$(cd "$output" && pwd)
cd "$(dirname "$0")/../.."
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
asset="eve-board-computer-$rid"
icons=src/EveBoardComputer/Assets

if [[ $rid == osx-* ]]; then
    app="$stage/EVE Board Computer.app"
    resources="$app/Contents/Resources"
    frameworks="$app/Contents/Frameworks"
    macos="$app/Contents/MacOS"
    mkdir -p "$resources" "$frameworks" "$macos"
    publish=$resources
else
    publish="$stage/$asset"
    mkdir -p "$publish"
fi

"${EVEBC_DOTNET:-dotnet}" publish src/EveBoardComputer/EveBoardComputer.csproj \
    --configuration Release --runtime "$rid" --self-contained true \
    -p:PublishSingleFile=false -p:DebugType=none -p:Version="$version" \
    --output "$publish"
cp LICENSE packaging/COPYING NOTICE.md CHANGELOG.md "$publish/"
cp docs/{configuration,mac,linux}.md "$publish/"

if [[ $rid == osx-* ]]; then
    # Notification Center and SMAppService share this native bridge.
    test -f "$resources/libeveboard-mac.dylib"
    # The SDK requires an apphost for self-contained publish. Replace it with the bundle launcher.
    rm "$resources/eve-board-computer"
    cp docs/mac.md "$resources/README.md"
    plist="$app/Contents/Info.plist"
    cp packaging/macos/Info.plist "$plist"
    plutil -replace CFBundleShortVersionString -string "$version" "$plist"
    plutil -replace CFBundleVersion -string "$version" "$plist"
    minimum=$(plutil -extract LSMinimumSystemVersion raw "$plist")
    xcrun clang -Wall -Wextra -Werror -arch "$arch" -mmacosx-version-min="$minimum" \
        packaging/macos/launcher.c -o "$macos/eve-board-computer"

    python3 packaging/macos/make-icon.py "$icons" "$resources/AppIcon.icns"

    mv "$resources/createdump" "$macos/createdump"
    ln -s ../MacOS/createdump "$resources/createdump"
    ln -s ../MacOS/createdump "$frameworks/createdump"
    codesign --force --sign - "$macos/createdump"

    # .NET resolves native assets beside the managed entry assembly. Put their signed
    # code in Frameworks and leave relative links where the self-contained host probes.
    for library in "$resources"/*.dylib; do
        name=${library##*/}
        mv "$library" "$frameworks/$name"
        ln -s "../Frameworks/$name" "$library"
        # Strip vendor signatures before re-signing so codesign does not reuse their timestamp metadata.
        codesign --remove-signature "$frameworks/$name"
        codesign --sign - "$frameworks/$name"
    done
    codesign --force --sign - "$app"
    codesign --verify --deep --strict "$app"
    archive="$asset.zip"
    rm -f "$output/$archive"
    ditto -c -k --sequesterRsrc --keepParent "$app" "$output/$archive"
else
    cp docs/linux.md "$publish/README.md"
    cp packaging/linux/*.desktop "$publish/"
    cp "$icons/app-256.png" "$publish/io.github.beepometer.eve-board-computer.png"
    install -m 755 packaging/linux/install.sh "$publish/install.sh"
    archive="$asset.tar.gz"
    tar -C "$stage" -czf "$output/$archive" "$asset"
fi

cd "$output"
if [[ $rid == osx-* ]]; then
    shasum -a 256 "$archive" > "$archive.sha256"
else
    sha256sum "$archive" > "$archive.sha256"
fi
wc -c "$archive" "$archive.sha256"
