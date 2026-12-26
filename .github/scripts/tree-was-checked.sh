#!/usr/bin/env bash
# Prints `true` when the commit $1 is a merge whose files are exactly those of a pull request's head that passed `merge-checks`
# (.github/workflows/merge.yml): everything that ran there has run on this very tree. Prints `false` for anything else, a merge past
# the checks, a head that was behind main, and an answer GitHub did not give: then the caller runs everything.
set -uo pipefail

commit=$1
api() { gh api "repos/$GITHUB_REPOSITORY/$1" --jq "$2" 2>/dev/null; }
no() { echo "runs everything: $1" >&2; echo false; exit 0; }

read -r tree head < <(api "commits/$commit" '[.commit.tree.sha, .parents[1].sha // ""] | join(" ")')
[ -n "${head:-}" ] || no "not a merge commit, or GitHub did not say"
[ "$(api "commits/$head" '.commit.tree.sha')" = "$tree" ] || no "the merge's files are not its pull request's"
[ "$(api "commits/$head/status" '.statuses[] | select(.context == "merge-checks") | .state')" = success ] || no "$head has no passed merge-checks"
echo "checked already: the files of $head, by its merge-checks" >&2
echo true
