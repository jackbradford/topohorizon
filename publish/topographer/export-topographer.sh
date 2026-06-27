#!/usr/bin/env bash
# Export the Topographer mod + pipeline from this monorepo into the standalone
# public repo (the "maintained mirror" workflow). The monorepo stays the source
# of truth; this mirrors the shared content into the public repo. Run it whenever
# topo/ or pipeline/ change, then commit in the target repo.
#
#   publish/export-topographer.sh [DEST]   (default: ~/var/repos/topographer)
#
# It mirrors ONLY the shared content: topo/ and pipeline/. The public-repo-only
# files (root README.md, LICENSE, .gitignore) are maintained in the target repo
# and are NOT touched here. Build cruft is excluded; --delete keeps the mirror
# tight (removes files inside topo/ and pipeline/ that no longer exist in source).
set -euo pipefail

SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"   # monorepo root (publish/ is one level down)
DEST="${1:-$HOME/var/repos/topographer}"

# Include the HeightmapParity/ridges dev tools? Off by default for a clean first
# publish (see publish/standalone-repo.md). Set INCLUDE_TOOLS=1 to ship them.
INCLUDE_TOOLS="${INCLUDE_TOOLS:-0}"
TOOLS_EXCLUDE=( --exclude 'tools/' )
[[ "$INCLUDE_TOOLS" == "1" ]] && TOOLS_EXCLUDE=()

if [[ ! -d "$DEST" ]]; then
  echo "DEST '$DEST' does not exist. Create it and 'git init' there first," >&2
  echo "or pass an existing target dir as \$1." >&2
  exit 1
fi

echo "Mirroring topo/ + pipeline/  ->  $DEST"
rsync -a --delete \
  --exclude 'bin/' --exclude 'obj/' --exclude '*.zip' \
  --exclude '.venv/' --exclude '__pycache__/' --exclude '*.pyc' \
  --exclude '*.user' \
  "${TOOLS_EXCLUDE[@]}" \
  "$SRC/topo" "$SRC/pipeline" "$DEST/"

echo "Done."

# Remind about the public-only files the export deliberately does NOT manage.
missing=()
for f in README.md LICENSE .gitignore; do
  [[ -e "$DEST/$f" ]] || missing+=("$f")
done
if (( ${#missing[@]} )); then
  echo
  echo "NOTE: these public-repo-only files are missing in $DEST (create them once):"
  printf '  - %s\n' "${missing[@]}"
fi

cat <<EOF

Next:
  cd "$DEST"
  IWRW_CORE=<folder with IWantRealisticWorlds.dll> VINTAGE_STORY=<game dir> \\
    dotnet build topo/Topo.csproj -c Release    # verify standalone build
  git add -A && git commit -m "Sync from monorepo"
EOF
