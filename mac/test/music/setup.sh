#!/bin/bash
# Installs the pretend Spotify on a test Mac (unless told "real") and lets scripts talk to Spotify. Only for GitHub's machines: it edits the permission list.
set -euo pipefail
[ -n "${GITHUB_ACTIONS:-}" ] || { echo "Only on GitHub Actions"; exit 1; }
A=/Applications/Spotify.app; H="$(cd "$(dirname "$0")" && pwd)"
if [ "${1:-}" != real ]; then
mkdir -p $A/Contents/{MacOS,Resources}
swiftc -target "$(uname -m)-apple-macos13.0" "$H/main.swift" -framework AppKit -framework AVFoundation -o $A/Contents/MacOS/Spotify
cp "$H/Spotify.sdef" $A/Contents/Resources/
/usr/libexec/PlistBuddy -c 'Add CFBundleIdentifier string com.spotify.client' -c 'Add CFBundleExecutable string Spotify' -c 'Add CFBundleName string Spotify' -c 'Add CFBundlePackageType string APPL' \
  -c 'Add NSAppleScriptEnabled bool true' -c 'Add OSAScriptingDefinition string Spotify.sdef' -c 'Add NSPrincipalClass string NSApplication' $A/Contents/Info.plist
codesign --force --sign - $A
fi
/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister -f $A
for db in "$HOME/Library/Application Support/com.apple.TCC/TCC.db" "/Library/Application Support/com.apple.TCC/TCC.db"; do
  sudo sqlite3 "$db" "create temp table t as select * from access where service='kTCCServiceAppleEvents'; update t set indirect_object_identifier='com.spotify.client', indirect_object_code_identity=null, auth_value=2; insert or ignore into access select distinct * from t; select client, indirect_object_identifier from access where service='kTCCServiceAppleEvents' limit 12;" || true
done
