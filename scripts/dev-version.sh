#!/usr/bin/env bash
# The dev build's version, from git: <next patch>-dev.<height>, where height is the number of commits since the last
# stable v* tag (e.g. 0.76.3-dev.52 for the 52nd commit after v0.76.2). Prints key=value lines:
#   last_tag=v0.76.2  height=52  version=0.76.3-dev.52
# Fails if the commit is itself a stable release (height 0): the tag release already covers it.
#
# Usage: dev-version.sh [<commit-ish>]   (run inside a clone with tags and history)
set -euo pipefail

sha="$(git rev-parse --verify "${1:-HEAD}^{commit}")"
last_tag="$(git describe --tags --abbrev=0 --match 'v[0-9]*.[0-9]*.[0-9]*' --exclude 'v*-*' "$sha")"
height="$(git rev-list --count "${last_tag}..${sha}")"
[ "$height" -gt 0 ] || { echo "$sha is $last_tag itself: no dev build." >&2; exit 3; }

base="${last_tag#v}"
[[ "$base" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)$ ]] || { echo "'$last_tag' isn't a plain version tag." >&2; exit 1; }
next="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.$((BASH_REMATCH[3] + 1))"

printf 'last_tag=%s\nheight=%s\nversion=%s-dev.%s\n' "$last_tag" "$height" "$next" "$height"
