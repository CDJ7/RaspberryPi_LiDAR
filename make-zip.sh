#!/usr/bin/env bash
# Builds the Canvas submission zip (Linux twin of make-zip.ps1):  ./make-zip.sh  ->  LidarAgv.zip
#
# Layout inside the zip (course requirement: one folder per program):
#   LidarAgv/LidarPi/   the Raspberry Pi program        LidarAgv/LidarPC/   the Windows GUI
#   LidarAgv/LidarAgv.sln, Directory.Build.props, README.md, WIRING.md, REQUIREMENTS_MAP.md,
#   deploy.ps1, deploy.sh, make-zip.ps1, make-zip.sh, .gitignore
# Left out on purpose: build output (bin/, obj/ - restored and rebuilt from the .csproj files),
# per-user IDE state, the simulator's config with a password hash (LidarPi/data/), and the
# development-only parts (tools/linux-viewer, CLAUDE.md, docs/ with the AI prompt and the
# proposal form, .vscode/).
set -euo pipefail
cd "$(dirname "$0")"

ZIP="LidarAgv.zip"
# Build first: a submission that does not compile is worse than a late one.
echo "==> Checking that the solution builds"
dotnet build LidarAgv.sln --nologo -v quiet -warnaserror

STAGE="$(mktemp -d)"
trap 'rm -rf "$STAGE"' EXIT
mkdir "$STAGE/LidarAgv"

echo "==> Collecting files"
for item in LidarPi LidarPC LidarAgv.sln Directory.Build.props README.md WIRING.md REQUIREMENTS_MAP.md \
            deploy.ps1 deploy.sh make-zip.ps1 make-zip.sh .gitignore; do
  cp -a "$item" "$STAGE/LidarAgv/"
done
find "$STAGE/LidarAgv" \( -name bin -o -name obj -o -name .vs -o -name data -o -name __pycache__ \) -type d -prune -exec rm -rf {} +
find "$STAGE/LidarAgv" \( -name '*.user' -o -name '*.suo' -o -name '*.rsuser' \) -type f -delete

rm -f "$ZIP"
(cd "$STAGE" && zip -qr -X "$OLDPWD/$ZIP" LidarAgv)
echo "==> $ZIP: $(unzip -l "$ZIP" | tail -1 | awk '{print $2}') files, $(du -h "$ZIP" | cut -f1)"
