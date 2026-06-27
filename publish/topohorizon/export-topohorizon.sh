#!/usr/bin/env bash
# Export the Topo Horizon mod from this monorepo into the standalone public repo
# (the "maintained mirror" workflow, mirroring export-topographer.sh). The
# monorepo stays the source of truth; this mirrors the shared content into the
# public repo. Run it whenever topo-horizon/ changes, then commit in the target.
#
#   publish/topohorizon/export-topohorizon.sh [DEST]   (default: ~/var/repos/topohorizon)
#
# It mirrors ONLY the shared content: topo-horizon/. The public-repo-only files
# (root README.md, LICENSE, .gitignore) are maintained in the target repo and are
# NOT touched here. Build cruft is excluded; --delete keeps the mirror tight
# (removes files inside topo-horizon/ that no longer exist in source).
#
# Unlike Topographer there is NO reference surgery: TopoHorizon.csproj already
# builds against $(VINTAGE_STORY) only, so the mirrored copy builds as-is.
set -euo pipefail

SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"   # monorepo root (publish/topohorizon/ is two down)
DEST="${1:-$HOME/var/repos/topohorizon}"

if [[ ! -d "$DEST" ]]; then
  echo "DEST '$DEST' does not exist. Create it and 'git init' there first," >&2
  echo "or pass an existing target dir as \$1." >&2
  exit 1
fi

echo "Mirroring topo-horizon/  ->  $DEST"
rsync -a --delete \
  --exclude 'bin/' --exclude 'obj/' --exclude '*.zip' \
  --exclude '.vs/' --exclude '*.user' --exclude '*.swp' \
  "$SRC/topo-horizon" "$DEST/"

echo "Done."

# Remind about the public-only files the export deliberately does NOT manage.
missing=()
for f in README.md LICENSE .gitignore; do
  [[ -e "$DEST/$f" ]] || missing+=("$f")
done
if (( ${#missing[@]} )); then
  echo
  echo "NOTE: these public-repo-only files are missing in $DEST (create them once,"
  echo "      e.g. from publish/topohorizon/public-repo-template/):"
  printf '  - %s\n' "${missing[@]}"
fi

cat <<EOF

Next:
  cd "$DEST"
  VINTAGE_STORY=<game dir> \\
    dotnet build topo-horizon/TopoHorizon.csproj -c Release   # verify standalone build
  git add -A && git commit -m "Sync from monorepo"
EOF
