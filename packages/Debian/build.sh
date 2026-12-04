#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
VERSION="1.0.0"

command -v dpkg-buildpackage >/dev/null 2>&1 || {
  echo "error: dpkg-buildpackage not found (run on Ubuntu/Debian or install dpkg-dev debhelper)." >&2
  exit 1
}

WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT
STAGE="$WORK/tickforge-${VERSION}"
mkdir -p "$STAGE/packages" "$STAGE/nupkgs"

cp "$REPO_ROOT/Directory.Build.props" "$REPO_ROOT/LICENSE" "$REPO_ROOT/TickForge.sln" "$STAGE/"
cp "$REPO_ROOT/packages/tickforge.desktop" "$REPO_ROOT/packages/tickforge.svg" "$STAGE/packages/"
cp -r --no-preserve=ownership "$REPO_ROOT/src" "$STAGE/src"
find "$STAGE/src" -maxdepth 2 \( -name bin -o -name obj \) -prune -exec rm -rf {} +
cp -r --no-preserve=ownership "$SCRIPT_DIR/debian" "$STAGE/debian"
chmod 755 "$STAGE/debian/rules"

DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 dotnet restore "$REPO_ROOT/src/TickForge.App/TickForge.App.csproj"

python3 -B - "$REPO_ROOT/src/TickForge.App/obj/project.assets.json" "$HOME/.nuget/packages" "$STAGE/nupkgs" << 'EOF'
import json, shutil, sys
from pathlib import Path

assets = json.loads(Path(sys.argv[1]).read_text())
nuget_root = Path(sys.argv[2])
out_dir = Path(sys.argv[3])
copied = 0
for info in assets.get("libraries", {}).values():
    if info.get("type") == "package":
        pkg_dir = nuget_root / info["path"]
        for nupkg in pkg_dir.glob("*.nupkg"):
            shutil.copy2(nupkg, out_dir / nupkg.name)
            copied += 1
asp_ref = nuget_root / "microsoft.aspnetcore.app.ref"
if asp_ref.exists():
    for nupkg in asp_ref.rglob("*.nupkg"):
        shutil.copy2(nupkg, out_dir / nupkg.name)
        copied += 1
if copied == 0:
    raise SystemExit("error: no .nupkg files found in NuGet cache")
print(f"Bundled {copied} .nupkg files into ./nupkgs")
EOF

(cd "$STAGE" && dpkg-buildpackage -S -sa)
find "$WORK" -maxdepth 1 -type f \( -name '*.dsc' -o -name '*.changes' -o -name '*.tar.*' -o -name '*.buildinfo' \) -exec cp -v {} "$SCRIPT_DIR/" \;
