#!/usr/bin/env sh
# tman installer: curl -fsSL https://raw.githubusercontent.com/standardbeagle/tman/main/install.sh | sh
set -eu

REPO="standardbeagle/tman"
DEST="${TMAN_INSTALL_DIR:-$HOME/.local/bin}"

OS="$(uname -s)"
ARCH="$(uname -m)"
case "$OS-$ARCH" in
  Linux-x86_64)  ASSET="tman-linux-x64.tar.gz" ;;
  Linux-aarch64) ASSET="tman-linux-arm64.tar.gz" ;;
  Darwin-x86_64) ASSET="tman-osx-x64.tar.gz" ;;
  Darwin-arm64)  ASSET="tman-osx-arm64.tar.gz" ;;
  *) echo "tman: unsupported platform $OS-$ARCH" >&2; exit 1 ;;
esac

VERSION="${TMAN_VERSION:-}"
if [ -z "$VERSION" ]; then
  VERSION="$(curl -fsSL "https://api.github.com/repos/$REPO/releases/latest" | grep '"tag_name"' | sed 's/.*"tag_name": *"//;s/".*//')"
fi
case "$VERSION" in v*) ;; *) VERSION="v$VERSION" ;; esac

URL="https://github.com/$REPO/releases/download/$VERSION/$ASSET"
echo "tman: downloading $URL"

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
curl -fsSL "$URL" -o "$TMP/$ASSET"
tar -xzf "$TMP/$ASSET" -C "$TMP"

case "$("$TMP/tman" --version 2>/dev/null || true)" in
  "tman "*) ;;
  *) echo "tman: not installed: the tman of $VERSION does not run here" >&2; exit 1 ;;
esac

mkdir -p "$DEST"
# runs go on through an install (tman help swap): the new tman is checked against the live store, and the old one put back when it fails.
# The installed tman does it where it can, since a download that does not work cannot be trusted to say so; else the new one; and where
# neither has `swap` yet, it is one rename
if [ -x "$DEST/tman" ] && "$DEST/tman" swap --oldest-shared >/dev/null 2>&1; then
  "$DEST/tman" swap "$TMP/tman" --at "$DEST/tman"
elif "$TMP/tman" swap --oldest-shared >/dev/null 2>&1; then
  "$TMP/tman" swap "$TMP/tman" --at "$DEST/tman"
else
  install -m 755 "$TMP/tman" "$DEST/.tman.next"
  mv -f "$DEST/.tman.next" "$DEST/tman"
fi
echo "tman: installed $VERSION to $DEST/tman"

case ":$PATH:" in
  *":$DEST:"*) ;;
  *) echo "tman: note - $DEST is not on your PATH" >&2 ;;
esac
