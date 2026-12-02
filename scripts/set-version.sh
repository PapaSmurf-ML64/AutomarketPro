#!/usr/bin/env bash
# Sets the plugin version everywhere it lives, derived from a release tag.
#
#   scripts/set-version.sh v1.4.2
#
# Writes AssemblyVersion 1.4.2.0 to AutomarketPro.json, AutomarketPro.yaml and repo.json,
# and points repo.json's download links at that tag's release asset with a fresh LastUpdate.
# The csproj reads the version from AutomarketPro.json, so the built DLL matches too.
set -euo pipefail

cd "$(dirname "$0")/.."

TAG="${1:-}"
if [[ ! "$TAG" =~ ^v([0-9]+)\.([0-9]+)\.([0-9]+)$ ]]; then
    echo "❌ Usage: $0 vMAJOR.MINOR.PATCH   (got '${TAG}')" >&2
    exit 1
fi
VERSION="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}.0"

command -v jq >/dev/null 2>&1 || { echo "❌ jq is required (install it with your package manager)" >&2; exit 1; }

# Dalamud only offers an update when the version goes up. Compare against the published feed
# (repo.json): the build manifests may already carry the upcoming version during development.
CURRENT=$(jq -r '.[0].AssemblyVersion' repo.json)
if [ "$(printf '%s\n%s\n' "$CURRENT" "$VERSION" | sort -V | tail -n1)" != "$VERSION" ] || [ "$CURRENT" = "$VERSION" ]; then
    echo "❌ New version $VERSION must be greater than current $CURRENT" >&2
    exit 1
fi

REPO_URL=$(jq -r '.[0].RepoUrl' repo.json)
DOWNLOAD_URL="$REPO_URL/releases/download/$TAG/AutomarketPro.zip"
TIMESTAMP=$(date +%s)

update() { # file, jq filter, args...
    local file="$1"; shift
    local filter="$1"; shift
    jq "$@" "$filter" "$file" > "$file.tmp" && mv "$file.tmp" "$file"
}

update AutomarketPro.json '.AssemblyVersion = $v' --arg v "$VERSION" --indent 4
# AutomarketPro.yaml is JSON-formatted despite its extension
update AutomarketPro.yaml '.AssemblyVersion = $v' --arg v "$VERSION"
update repo.json '.[0].AssemblyVersion = $v
    | .[0].LastUpdate = ($ts | tonumber)
    | .[0].DownloadLinkInstall = $url
    | .[0].DownloadLinkUpdate = $url
    | .[0].DownloadLinkTesting = $url' \
    --arg v "$VERSION" --arg ts "$TIMESTAMP" --arg url "$DOWNLOAD_URL"

echo "✅ Version $CURRENT → $VERSION (tag $TAG)"
echo "   Download URL: $DOWNLOAD_URL"
