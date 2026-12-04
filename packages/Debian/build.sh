#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
PKG_NAME="tickforge"
VERSION="1.0.0"
ARCH="amd64"

command -v dpkg-deb >/dev/null 2>&1 || {
  echo "error: dpkg-deb not found (run on Debian/Ubuntu or install dpkg)." >&2
  exit 1
}

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT

RESTORE_ARGS=()
if [ -f "$REPO_ROOT/src/TickForge.App/obj/project.assets.json" ]; then
  RESTORE_ARGS=(--no-restore)
fi

DOTNET_CLI_TELEMETRY_OPTOUT=1 dotnet publish \
  "$REPO_ROOT/src/TickForge.App/TickForge.App.csproj" \
  -c Release \
  "${RESTORE_ARGS[@]}" \
  -o "$STAGE/usr/lib/$PKG_NAME"

rm -f "$STAGE/usr/lib/$PKG_NAME/TickForge.App" "$STAGE/usr/lib/$PKG_NAME"/*.pdb
find "$STAGE/usr/lib/$PKG_NAME/runtimes" -mindepth 1 -maxdepth 1 ! -name 'linux-x64' -exec rm -rf {} +
chmod -R u=rwX,go=rX "$STAGE/usr/lib/$PKG_NAME"

install -dm755 "$STAGE/usr/bin" "$STAGE/DEBIAN"
printf '#!/bin/sh\nexec dotnet /usr/lib/%s/TickForge.App.dll "$@"\n' "$PKG_NAME" > "$STAGE/usr/bin/$PKG_NAME"
chmod 755 "$STAGE/usr/bin/$PKG_NAME"

install -Dm644 "$REPO_ROOT/packages/tickforge.desktop" "$STAGE/usr/share/applications/tickforge.desktop"
install -Dm644 "$REPO_ROOT/packages/tickforge.svg" "$STAGE/usr/share/icons/hicolor/scalable/apps/tickforge.svg"

cp "$SCRIPT_DIR/control" "$STAGE/DEBIAN/control"
INSTALLED_KB="$(du -sk "$STAGE/usr" | cut -f1)"
printf 'Installed-Size: %s\n' "$INSTALLED_KB" >> "$STAGE/DEBIAN/control"

OUT_DEB="$SCRIPT_DIR/${PKG_NAME}_${VERSION}_${ARCH}.deb"
dpkg-deb --build --root-owner-group "$STAGE" "$OUT_DEB"
echo "Built $OUT_DEB"
