#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

command -v rpmbuild >/dev/null 2>&1 || {
  echo "error: rpmbuild not found (run on Fedora/RHEL or install rpm-build)." >&2
  exit 1
}

TOPDIR="$(mktemp -d)"
trap 'rm -rf "$TOPDIR"' EXIT
mkdir -p "$TOPDIR"/{BUILD,RPMS,SOURCES,SPECS,SRPMS}

rpmbuild -bb \
  --define "_topdir $TOPDIR" \
  --define "repo_root $REPO_ROOT" \
  "$SCRIPT_DIR/tickforge.spec"

find "$TOPDIR/RPMS" -name '*.rpm' -exec cp -v {} "$SCRIPT_DIR/" \;
