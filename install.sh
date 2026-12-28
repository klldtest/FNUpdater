#!/usr/bin/env bash
set -euo pipefail

ARCH="$(uname -m)"
if [ "$ARCH" != "x86_64" ]; then
  echo "Error: FNUpdater requires 64-bit x86_64 Linux (detected: $ARCH)." >&2
  exit 1
fi

API="https://api.github.com/repos/klldtest/FNUpdater/releases/latest"
JSON="$(curl -fsSL "$API")"

if command -v apt-get >/dev/null 2>&1 && command -v dpkg >/dev/null 2>&1 && command -v sudo >/dev/null 2>&1; then
  URL="$(printf '%s' "$JSON" | grep -oE 'https://[^"]+linux-amd64\.deb' | head -n1 || true)"
  if [ -n "$URL" ]; then
    TMP="$(mktemp /tmp/fnupdater-XXXXXX.deb)"
    echo "Downloading FNUpdater (.deb)..."
    curl -fSL "$URL" -o "$TMP"
    if ! sudo apt-get install -y "$TMP"; then
      sudo apt-get update -qq
      sudo apt-get install -y "$TMP"
    fi
    rm -f "$TMP"
    echo "Done! Launch FNUpdater from your Applications menu or run: fnupdater"
    exit 0
  fi
fi

URL="$(printf '%s' "$JSON" | grep -oE 'https://[^"]+linux-x64\.tar\.gz' | head -n1 || true)"
if [ -z "$URL" ]; then
  echo "Error: Could not find a Linux release asset on GitHub." >&2
  exit 1
fi

APP_DIR="$HOME/.local/opt/fnupdater"
BIN_DIR="$HOME/.local/bin"
DESKTOP_DIR="$HOME/.local/share/applications"
ICON_DIR="$HOME/.local/share/icons/hicolor/256x256/apps"

echo "Downloading FNUpdater (linux-x64)..."
mkdir -p "$APP_DIR" "$BIN_DIR" "$DESKTOP_DIR" "$ICON_DIR"
curl -fSL "$URL" | tar -xz -C "$APP_DIR"
chmod +x "$APP_DIR/FNUpdater"
ln -sf "$APP_DIR/FNUpdater" "$BIN_DIR/fnupdater"

if [ -f "$APP_DIR/fnupdater.png" ]; then
  cp "$APP_DIR/fnupdater.png" "$ICON_DIR/fnupdater.png"
fi

cat > "$DESKTOP_DIR/fnupdater.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=FNUpdater
Comment=Lightweight Fortnite launcher and updater
Exec=$APP_DIR/FNUpdater
Icon=fnupdater
Terminal=false
Categories=Game;Utility;
EOF

if command -v update-desktop-database >/dev/null 2>&1; then
  update-desktop-database "$DESKTOP_DIR" >/dev/null 2>&1 || true
fi

echo "Done! Launch FNUpdater from your Applications menu or run: $APP_DIR/FNUpdater"
