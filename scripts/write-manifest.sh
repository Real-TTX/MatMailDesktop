#!/bin/sh
# Writes matmail-update.json for the packages in a folder: MatMail itself and MatLauncher find new versions by it.
#   scripts/write-manifest.sh <folder> <version> <channel> <build number>
set -eu
cd "$1"
sum() { sha256sum "$1" | cut -d' ' -f1; }
for file in MatMailSetup.exe MatMail-macOS-arm64.zip MatMail-macOS-x64.zip MatMail-macOS-arm64.dmg MatMail-macOS-x64.dmg MatMail-linux-x64.tar.gz; do [ -s "$file" ] || { echo "$file is missing" >&2; exit 1; }; done
cat > matmail-update.json <<JSON
{
  "version": "$2",
  "channel": "$3",
  "buildNumber": $4,
  "setup": "MatMailSetup.exe",
  "sha256": "$(sum MatMailSetup.exe)",
  "publishedAt": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "packages": {
    "win-x64": { "file": "MatMailSetup.exe", "sha256": "$(sum MatMailSetup.exe)" },
    "osx-arm64": { "file": "MatMail-macOS-arm64.zip", "sha256": "$(sum MatMail-macOS-arm64.zip)" },
    "osx-x64": { "file": "MatMail-macOS-x64.zip", "sha256": "$(sum MatMail-macOS-x64.zip)" },
    "linux-x64": { "file": "MatMail-linux-x64.tar.gz", "sha256": "$(sum MatMail-linux-x64.tar.gz)" }
  }
}
JSON
jq -e . matmail-update.json
