#!/usr/bin/env bash
# Installs an older version, opens it, updates it to the packages in a folder, and opens it again.
# It installs AZBStudio for the current user, so it's meant for CI or a throwaway machine.
# Usage: packaging/test-update.sh <version in the folder> <win-x64|linux-x64|osx-arm64> <folder>
set -euo pipefail

version=$1 rid=$2 packages=$(cd "$3" && pwd)
old=0.0.1-0
work=$(mktemp -d)
"$(dirname "$0")/pack.sh" "$old" "$rid" "$work/old"

case $rid in
  win-*)
    "$work/old/AZBStudio-win-Setup.exe" --silent
    app="$LOCALAPPDATA/AZBStudio/current/AZBStudio.exe"
    data="$APPDATA/AZBStudio"
    packages=$(cygpath -w "$packages")
    installed() { grep -q "<version>$version</version>" "$LOCALAPPDATA/AZBStudio/current/sq.version"; }
    ;;
  linux-*)
    app="$work/AZBStudio.AppImage"
    cp "$work/old/AZBStudio.AppImage" "$app"
    data="${XDG_CONFIG_HOME:-$HOME/.config}/AZBStudio"
    export APPIMAGE_EXTRACT_AND_RUN=1 # CI machines have no FUSE.
    installed() { ! cmp -s "$app" "$work/old/AZBStudio.AppImage"; }
    ;;
  osx-*)
    ditto -xk "$work/old/AZBStudio-osx-Portable.zip" "$work/app"
    app="$work/app/AZBStudio.app/Contents/MacOS/AZBStudio"
    data="$HOME/Library/Application Support/AZBStudio"
    installed() { grep -q "<version>$version</version>" "$(dirname "$app")/sq.version"; }
    ;;
esac
log="$data/logs/azbstudio.log"

# Opens the app and checks that it's this version and still running a few seconds later.
opens() {
  local lines pid
  lines=$({ cat "$log" 2>/dev/null || true; } | wc -l)
  "$app" &
  pid=$!
  for _ in $(seq 30); do
    sleep 1
    if tail -n "+$((lines + 1))" "$log" 2>/dev/null | grep -q "AZBStudio $1 on"; then
      sleep 5
      if ! kill -0 "$pid" 2>/dev/null; then
        break
      fi
      echo "Version $1 opens."
      pkill -P "$pid" 2>/dev/null || true # An unpacked AppImage runs the app as a child.
      kill "$pid" 2>/dev/null || true
      wait "$pid" 2>/dev/null || true
      sleep 2
      return
    fi
  done
  echo "Version $1 didn't open. The log says:" >&2
  tail -n 50 "$log" >&2 || true
  exit 1
}

opens "$old"

AZBSTUDIO_UPDATE_SOURCE=$packages "$app" --update
for _ in $(seq 60); do
  if installed; then
    break
  fi
  sleep 1
done
sleep 2

opens "$version"
echo "Updated from $old to $version."
