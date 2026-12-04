#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
VERSION="1.0.0"

command -v rpmbuild >/dev/null 2>&1 || {
  echo "error: rpmbuild not found (run on Fedora/RHEL or install rpm-build)." >&2
  exit 1
}

TOPDIR="$(mktemp -d)"
trap 'rm -rf "$TOPDIR"' EXIT
mkdir -p "$TOPDIR"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}

tar -czf "$TOPDIR/SOURCES/v${VERSION}.tar.gz" \
  --transform "s,^,TickForge-${VERSION}/," \
  --exclude='.git' \
  --exclude='bin' \
  --exclude='obj' \
  --exclude='Quantower.exe' \
  --exclude='packages/Pacman/src' \
  --exclude='packages/Pacman/pkg' \
  -C "$REPO_ROOT" \
  Directory.Build.props LICENSE TickForge.sln src packages

rpmbuild -ba \
  --define "_topdir $TOPDIR" \
  "$SCRIPT_DIR/tickforge.spec"

find "$TOPDIR/SRPMS" "$TOPDIR/RPMS" -name '*.rpm' -exec cp -v {} "$SCRIPT_DIR/" \;
