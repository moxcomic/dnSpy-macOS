#!/usr/bin/env bash
# Fetch the prebuilt netcoredbg (arm64 macOS) for the CoreCLR DAP backend. Idempotent.
set -euo pipefail
cd "$(dirname "$0")/.."
DEST="engine/vendor/netcoredbg"
BIN="$DEST/netcoredbg"
URL="https://github.com/Samsung/netcoredbg/releases/download/3.2.0-1092/netcoredbg-osx-arm64.zip"

if [ -x "$BIN" ] && "$BIN" --version >/dev/null 2>&1; then
  echo "netcoredbg already present: $BIN"
  "$BIN" --version | head -1
  exit 0
fi

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
echo "downloading netcoredbg 3.2.0-1092 (osx-arm64)…"
curl -fL -o "$TMP/nc.zip" "$URL"
unzip -q "$TMP/nc.zip" -d "$TMP/unz"

# The zip contains a top-level dir with the binary + its sibling libs. Find the dir holding `netcoredbg`.
SRCDIR="$(dirname "$(find "$TMP/unz" -type f -name netcoredbg | head -1)")"
if [ -z "$SRCDIR" ] || [ ! -f "$SRCDIR/netcoredbg" ]; then
  echo "ERROR: netcoredbg binary not found in the zip; layout was:"; unzip -l "$TMP/nc.zip" | head -30
  exit 1
fi

rm -rf "$DEST"
mkdir -p "$DEST"
cp -R "$SRCDIR/." "$DEST/"
xattr -dr com.apple.quarantine "$DEST" 2>/dev/null || true
chmod +x "$BIN"

echo "installed → $BIN"
"$BIN" --version | head -1   # MUST print a version; fails the script (set -e) if it can't run
