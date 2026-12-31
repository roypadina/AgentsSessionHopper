#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_NAME="AgentsSessionHopper"
BUNDLE_ID="com.padina.agents-session-hopper"
VERSION="$(sed -n 's/.*static let version = "\(.*\)".*/\1/p' "$ROOT_DIR/Sources/SessionHopperCore/Snapshot.swift")"  # one source: HopperInfo.version
BUILD_NUMBER="60"
DIST_DIR="$ROOT_DIR/dist"
APP_DIR="$DIST_DIR/$APP_NAME.app"
CONTENTS_DIR="$APP_DIR/Contents"
SIGNING_IDENTITY="${ASH_SIGN_IDENTITY:-${CODE_SIGN_IDENTITY:-}}"
# RELEASE=1: also zip the app into dist/AgentsSessionHopper.zip for GitHub Releases and the Homebrew cask.
RELEASE="${RELEASE:-}"

cd "$ROOT_DIR"

# Universal binaries (Apple Silicon + Intel). The output dir differs per build system, so ask SwiftPM for it.
BUILD_ARGS=(-c release --arch arm64 --arch x86_64)
swift build "${BUILD_ARGS[@]}" --product AgentsSessionHopper
swift build "${BUILD_ARGS[@]}" --product sessionhopper
BIN_DIR="$(swift build "${BUILD_ARGS[@]}" --show-bin-path)"

rm -rf "$APP_DIR"
mkdir -p "$CONTENTS_DIR/MacOS" "$CONTENTS_DIR/Helpers" "$CONTENTS_DIR/Resources"

cp "$BIN_DIR/AgentsSessionHopper" "$CONTENTS_DIR/MacOS/$APP_NAME"
# Sparkle (in-app updates): the framework SwiftPM puts next to the binary; ditto keeps its symlinks.
mkdir -p "$CONTENTS_DIR/Frameworks"
ditto "$BIN_DIR/Sparkle.framework" "$CONTENTS_DIR/Frameworks/Sparkle.framework"
cp CHANGELOG.md "$CONTENTS_DIR/Resources/"
cp Assets/icons/menubar.png Assets/icons/menubar@2x.png "$CONTENTS_DIR/Resources/"
# The CLI lives in Helpers/, not MacOS/: the cask links it with a `binary` stanza.
cp "$BIN_DIR/sessionhopper" "$CONTENTS_DIR/Helpers/sessionhopper"
[[ -f Assets/icons/AppIcon.icns ]] && cp Assets/icons/AppIcon.icns "$CONTENTS_DIR/Resources/"

cat > "$CONTENTS_DIR/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key>
    <string>$APP_NAME</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleIdentifier</key>
    <string>$BUNDLE_ID</string>
    <key>CFBundleName</key>
    <string>$APP_NAME</string>
    <key>CFBundleDisplayName</key>
    <string>$APP_NAME</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>$VERSION</string>
    <key>CFBundleVersion</key>
    <string>$BUILD_NUMBER</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>LSUIElement</key>
    <true/>
    <!-- Sparkle updates: the feed is the appcast.xml asset of the latest GitHub release. No
         SUEnableAutomaticChecks on purpose: Sparkle asks once, since the app checks for updates only if you allow it. -->
    <key>SUFeedURL</key>
    <string>https://github.com/roypadina/AgentsSessionHopper/releases/latest/download/appcast.xml</string>
    <key>SUPublicEDKey</key>
    <string>qq4oZAVmJanKJ1bTAzGSO94WWX6cx+/5kCjBZxJXEm0=</string>
    <key>NSHumanReadableCopyright</key>
    <string>Copyright © 2026 Roy Padina</string>
</dict>
</plist>
PLIST

# Relay for Report a Bug + usage data: release builds only, never committed, so forks and source builds post nowhere.
if [[ -n "${FEEDBACK_ENDPOINT:-}" ]]; then
    case "$FEEDBACK_ENDPOINT" in https://*) ;; *) echo "FEEDBACK_ENDPOINT must start with https://" >&2; exit 1;; esac
    /usr/libexec/PlistBuddy -c "Add :FeedbackEndpoint string '$FEEDBACK_ENDPOINT'" "$CONTENTS_DIR/Info.plist"
fi
echo "FeedbackEndpoint: ${FEEDBACK_ENDPOINT:-none (reports open GitHub in the browser, no usage data)}"

chmod +x "$CONTENTS_DIR/MacOS/$APP_NAME" "$CONTENTS_DIR/Helpers/sessionhopper"

# The maintainer's stable identity first, so macOS permissions survive updates; then any local one.
STABLE_ID="KeyLayoutSwitcher Dev"
if [[ -z "$SIGNING_IDENTITY" ]] && security find-identity -v -p codesigning 2>/dev/null | grep -q "\"$STABLE_ID\""; then
    SIGNING_IDENTITY="$STABLE_ID"
fi
if [[ -z "$SIGNING_IDENTITY" ]]; then
    SIGNING_IDENTITY="$(
        security find-identity -v -p codesigning 2>/dev/null \
            | awk -F '"' '/valid identities found/ { next } /".+"/ { print $2; exit }'
    )"
fi
SIGN="${SIGNING_IDENTITY:--}"
[[ "$SIGN" == "-" ]] && echo "note: no code-signing identity found; ad hoc signing" >&2
# Nested code first, then the bundle (no --deep: it is deprecated and signs nested code in the wrong order).
codesign --force --sign "$SIGN" --identifier "$BUNDLE_ID.cli" "$CONTENTS_DIR/Helpers/sessionhopper"
find "$CONTENTS_DIR/Frameworks" -depth \( -name '*.framework' -o -name '*.xpc' -o -name '*.app' -o -name '*.dylib' \
    -o \( -name Autoupdate -type f \) \) | while read -r nested; do
    codesign --force --preserve-metadata=identifier,entitlements,flags --sign "$SIGN" "$nested"
done
codesign --force --sign "$SIGN" --identifier "$BUNDLE_ID" "$APP_DIR"
codesign --verify --deep --strict "$APP_DIR"

if [[ -n "$RELEASE" ]]; then
    ZIP="$DIST_DIR/$APP_NAME.zip"
    rm -f "$ZIP"
    ditto -c -k --norsrc --noextattr --keepParent "$APP_DIR" "$ZIP"
    shasum -a 256 "$ZIP"

    # Sparkle feed for this release only (uploaded next to the zip; the app reads the latest release's
    # appcast.xml). Only with the key whose public half the app ships; any other key makes a feed every
    # copy refuses.
    SPARKLE=.build/artifacts/sparkle/Sparkle/bin
    if [[ "$("$SPARKLE/generate_keys" -p 2>/dev/null || true)" == "$(/usr/libexec/PlistBuddy -c 'Print SUPublicEDKey' "$CONTENTS_DIR/Info.plist")" ]]; then
        FEED_DIR=$(mktemp -d)
        cp "$ZIP" "$FEED_DIR/"
        # Include this version and older sections so each app can show the changes it missed.
        awk -v v="## [$VERSION]" '($0 == v || index($0, v " - ") == 1) {f=1} f' CHANGELOG.md > "$FEED_DIR/$APP_NAME.md"
        rm -f "$DIST_DIR/appcast.xml"  # generate_appcast merges into an existing file
        "$SPARKLE/generate_appcast" --embed-release-notes \
            --download-url-prefix "https://github.com/roypadina/AgentsSessionHopper/releases/download/v$VERSION/" \
            -o "$DIST_DIR/appcast.xml" "$FEED_DIR"
        rm -rf "$FEED_DIR"
        echo "$DIST_DIR/appcast.xml"
    else
        echo "Sparkle signing key (matching SUPublicEDKey) not in the keychain: no appcast.xml"
    fi
fi

echo "$APP_DIR"
