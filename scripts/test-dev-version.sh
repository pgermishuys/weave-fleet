#!/usr/bin/env bash
# Checks dev-version.sh and dev-release-notes.sh on a throwaway repository.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(mktemp -d)"
trap 'rm -rf "$repo"' EXIT
cd "$repo"
git init -q -b main
git config user.email t@example.com; git config user.name t
git commit -q --allow-empty -m "first"
git tag v0.9.0
git commit -q --allow-empty -m "feat(a): old thing (#10)"
git tag v0.9.1
git commit -q --allow-empty -m "fix(b): Sessions keep their scroll (#11)"
git commit -q --allow-empty -m "docs: no number"
git tag v0.9.2-rc.1   # a pre-release tag is not a base
git commit -q --allow-empty -m "fix(c): newest one (#12)"

check() { [ "$2" = "$3" ] || { echo "FAIL $1: expected '$3', got '$2'"; exit 1; }; }

check version "$("$here/dev-version.sh" | tr '\n' ' ')" "last_tag=v0.9.1 height=3 version=0.9.2-dev.3 "
check notes "$("$here/dev-release-notes.sh" v0.9.1)" "Changes since v0.9.1:

- #12 fix(c): newest one
- docs: no number
- #11 fix(b): Sessions keep their scroll"

git tag v0.9.2
if "$here/dev-version.sh" 2>/dev/null; then echo "FAIL: a tagged commit got a dev version"; exit 1; fi
echo "dev version tests passed"
