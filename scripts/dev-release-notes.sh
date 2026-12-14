#!/usr/bin/env bash
# The dev release's body: "Changes since v<last tag>:" then one line per pull request merged since, newest first,
# "- #1261 <the PR's title>". A squash merge's subject is "<PR title> (#1261)". A commit without a PR number keeps its
# subject as it is.
#
# Usage: dev-release-notes.sh <last-tag> [<commit-ish>]
set -euo pipefail

last_tag="${1:?usage: dev-release-notes.sh <last-tag> [<commit-ish>]}"
sha="$(git rev-parse --verify "${2:-HEAD}^{commit}")"

printf 'Changes since %s:\n\n' "$last_tag"
git rev-list --first-parent "${last_tag}..${sha}" | while IFS= read -r commit; do
  subject="$(git log -1 --format='%s' "$commit")"
  # A merge commit's subject is "Merge pull request #N from owner/branch"; the PR's title is the first line of its body.
  if [[ "$subject" =~ ^Merge\ pull\ request\ \#([0-9]+)\ from\  ]]; then
    title="$(git log -1 --format='%b' "$commit" | sed -n '/./{p;q}')"
    printf -- '- #%s %s\n' "${BASH_REMATCH[1]}" "${title:-$subject}"
  elif [[ "$subject" =~ ^(.*)\ \(#([0-9]+)\)$ ]]; then
    printf -- '- #%s %s\n' "${BASH_REMATCH[2]}" "${BASH_REMATCH[1]}"
  else
    printf -- '- %s\n' "$subject"
  fi
done
