#!/usr/bin/env bash
# Publishes one platform group's files to the rolling dev release as soon as that group is built.
#
# Order, so a reader never finds a file missing: the CLI archive and its .sha256 first, then the desktop installers,
# then the update feed(s) that name them, and only then this platform's files of older versions are deleted. The dev
# release is created if it doesn't exist (a prerelease, never "latest"), its tag is moved to the built commit, and its
# title and body describe this version. Platforms may sit on different versions while a build runs.
#
# Usage: publish-dev-assets.sh <release-tag> <version> <commit> <notes-file> <assets-dir> <rid>...
#   <assets-dir> holds the downloaded release-<rid> and release-desktop-<rid> artifacts (merged into one folder).
# Env:   GH_TOKEN, GH_REPO (owner/name). DRY_RUN=1 prints every gh call instead of making it.
set -euo pipefail

release_tag="${1:?release tag}"; version="${2:?version}"; commit="${3:?commit}"; notes="${4:?notes file}"; dir="${5:?assets dir}"
shift 5
[ "$#" -gt 0 ] || { echo "No platform given." >&2; exit 2; }
repo="${GH_REPO:?GH_REPO must be owner/name}"
here="$(cd "$(dirname "$0")" && pwd)"

gh_() { if [ "${DRY_RUN:-}" = 1 ]; then echo "gh $*"; else gh "$@"; fi; }

# The ERE for each platform's desktop installers (after "Fleet-<version>-"), with their .sha256 / .blockmap.
desktop_suffix() {
  case "$1" in
    linux-x64) echo '(linux-amd64\.deb|linux-x86_64\.AppImage)' ;;
    osx-arm64) echo 'mac-arm64\.(dmg|zip)' ;;
    win-x64) echo 'win-x64-setup\.exe' ;;
    win-arm64) echo 'win-arm64-setup\.exe' ;;
    *) echo "Unknown platform $1" >&2; return 1 ;;
  esac
}
archive_ext() { case "$1" in win-*) echo zip ;; *) echo tar.gz ;; esac; }

# Names of the release's assets, one per line.
asset_names() { gh api --paginate "repos/${repo}/releases/tags/${release_tag}" --jq '.assets[].name' 2>/dev/null || true; }

delete_asset() {
  local name="$1" id
  id="$(gh api "repos/${repo}/releases/tags/${release_tag}" --jq ".assets[] | select(.name == \"${name}\") | .id" | head -1)"
  [ -n "$id" ] || return 0
  echo "Deleting older asset $name"
  gh_ api -X DELETE "repos/${repo}/releases/assets/${id}"
}

# Deletes this platform's assets of other versions: names matching $1 (ERE with the version as group 1) whose version isn't ours.
delete_older() {
  local pattern="$1" name
  while IFS= read -r name; do
    [ -n "$name" ] || continue
    if [[ "$name" =~ $pattern ]] && [ "${BASH_REMATCH[1]}" != "$version" ]; then
      delete_asset "$name"
    fi
  done < <(asset_names)
}

# ── The release, its tag, its title and body ────────────────────────────────────────────────────────────────────────
# Two platform groups can finish together and both find no release: whoever loses the create edits instead.
if [ "${DRY_RUN:-}" = 1 ] || gh api "repos/${repo}/releases/tags/${release_tag}" >/dev/null 2>&1 \
   || ! gh release create "$release_tag" --repo "$repo" --target "$commit" --prerelease --latest=false \
        --title "Dev build ${version}" --notes-file "$notes"; then
  gh_ release edit "$release_tag" --repo "$repo" --prerelease --latest=false --title "Dev build ${version}" --notes-file "$notes"
fi
# The tag follows the built commit. (A tag can't be moved by `release edit`.)
gh_ api -X PATCH "repos/${repo}/git/refs/tags/${release_tag}" -f sha="$commit" -F force=true >/dev/null

# ── Each platform ───────────────────────────────────────────────────────────────────────────────────────────────────
for rid in "$@"; do
  ext="$(archive_ext "$rid")"
  archive="fleet-v${version}-${rid}.${ext}"
  [ -f "$dir/$archive" ] && [ -f "$dir/$archive.sha256" ] || { echo "::error::$archive (with its .sha256) isn't in $dir"; exit 1; }
  gh_ release upload "$release_tag" --repo "$repo" --clobber "$dir/$archive" "$dir/$archive.sha256"
done

for rid in "$@"; do
  suffix="$(desktop_suffix "$rid")"
  shopt -s nullglob
  files=()
  for f in "$dir"/Fleet-"${version}"-*; do
    base="$(basename "$f")"
    [[ "$base" =~ ^Fleet-.+-${suffix}(\.sha256|\.blockmap)?$ ]] && files+=("$f")
  done
  [ "${#files[@]}" -gt 0 ] || { echo "::error::No desktop installers for $rid (Fleet-${version}-…) in $dir"; exit 1; }
  gh_ release upload "$release_tag" --repo "$repo" --clobber "${files[@]}"
done

# ── The update feeds, only after the installers they name ───────────────────────────────────────────────────────────
feeds=()
for rid in "$@"; do
  case "$rid" in
    linux-x64) feeds+=("$dir/latest-linux.yml") ;;
    osx-arm64) feeds+=("$dir/latest-mac.yml") ;;
  esac
done
# Both Windows builds land in the one latest.yml (x64 first: its installer is the feed's fallback `path`).
if [[ " $* " == *" win-x64 "* ]] || [[ " $* " == *" win-arm64 "* ]]; then
  [[ " $* " == *" win-x64 "* && " $* " == *" win-arm64 "* ]] || { echo "::error::The Windows feed needs both win-x64 and win-arm64."; exit 1; }
  node "$here/../desktop/scripts/merge-update-manifests.mjs" "$dir/latest.yml" "$dir/latest-win-x64.yml" "$dir/latest-win-arm64.yml"
  feeds+=("$dir/latest.yml")
fi
for feed in "${feeds[@]}"; do
  [ -f "$feed" ] || { echo "::error::$feed is missing"; exit 1; }
  grep -q "^version: ${version}\$" "$feed" || { echo "::error::$feed isn't for version ${version}"; exit 1; }
done
gh_ release upload "$release_tag" --repo "$repo" --clobber "${feeds[@]}"

# ── Older files of these platforms go last ──────────────────────────────────────────────────────────────────────────
for rid in "$@"; do
  ext="$(archive_ext "$rid")"
  delete_older "^fleet-v(.+)-${rid}\.${ext//./\\.}(\.sha256)?\$"
  delete_older "^Fleet-(.+)-$(desktop_suffix "$rid")(\.sha256|\.blockmap)?\$"
done
echo "Published ${version} for $*"
