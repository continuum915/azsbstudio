#!/usr/bin/env bash
# Builds the app with .NET included and packs it for one system.
# Usage: packaging/pack.sh <version> <win-x64|linux-x64|osx-arm64> <output folder>
# An output folder that already holds the last release also gets a small "delta" update from it.
set -euo pipefail

version=$1 rid=$2 out=$3
cd "$(dirname "$0")/.."
publish=$(mktemp -d)
trap 'rm -rf "$publish"' EXIT

args=()
case $rid in
  win-*) channel=win exe=AZBStudio.exe icon=src/AZBStudio.App/Assets/azbstudio.ico
         args=(--shortcuts StartMenuRoot) ;;
  linux-*) channel=linux exe=AZBStudio icon=packaging/azbstudio.png
         args=(--categories 'Development;') ;;
  osx-*) channel=osx exe=AZBStudio icon=packaging/azbstudio.icns ;;
  *) echo "Unknown system: $rid" >&2; exit 2 ;;
esac

dotnet tool restore
dotnet publish src/AZBStudio.App --configuration Release --runtime "$rid" --self-contained \
  -p:Version="$version" -p:PublishReadyToRun=true --output "$publish"
dotnet vpk pack --packId AZBStudio --packTitle AZBStudio --packAuthors 'AZBStudio contributors' \
  --packVersion "$version" --packDir "$publish" --mainExe "$exe" --icon "$icon" \
  --runtime "$rid" --channel "$channel" --outputDir "$out" "${args[@]}"
