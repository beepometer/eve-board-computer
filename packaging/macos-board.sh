#!/bin/bash
# Package a published macOS apphost with its native libraries. Build on macOS.
set -euo pipefail
publish=${1:?Usage: macos-board.sh PUBLISH_DIRECTORY NEW_APP_PATH}
app=${2:?Supply the destination .app path}
[[ "$app" == *.app && ! -e "$app" && -x "$publish/eve-board-computer" && -f "$publish/libeveboard-mac.dylib" ]]
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
ditto "$publish" "$app/Contents/MacOS"
# macOS seals managed assemblies as resources. Relative links keep the .NET
# host's adjacent .deps.json, runtimeconfig and assembly lookup working.
for item in "$app/Contents/MacOS/"*; do
    name=${item##*/}
    if [[ -f "$item" ]] && file -b "$item" | grep -q 'Mach-O'; then
        # P/Invoke also probes the resolved managed assembly directory.
        [[ "$name" == eve-board-computer ]] || ln -s "../MacOS/$name" "$app/Contents/Resources/$name"
        continue
    fi
    mv "$item" "$app/Contents/Resources/$name"
    ln -s "../Resources/$name" "$item"
done
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.beepometer.eve-board-computer</string>
<key>CFBundleName</key><string>EVE Board Computer</string>
<key>CFBundleExecutable</key><string>eve-board-computer</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>1</string>
</dict></plist>
PLIST
# Sign nested Mach-O files before sealing the containing bundle.
while IFS= read -r -d '' binary; do
    if file -b "$binary" | grep -q 'Mach-O' && ! codesign --verify --strict "$binary" 2>/dev/null; then
        codesign --force --sign - "$binary"
    fi
done < <(find "$app/Contents" -type f -print0)
codesign --force --sign - "$app"
codesign --verify --deep --strict "$app"
