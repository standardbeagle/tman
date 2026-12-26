#!/usr/bin/env bash
# Prints `true` when $2 (`ci` or `models`) has run and passed on exactly the files of commit $1: it is a merge, its files are those of
# its pull request's head, and that head's `merge-checks` (.github/workflows/merge.yml) says `$2: passed`. Prints `false` for anything
# else: a merge past the checks, a head that was behind main, a part that was not needed for that pull request (nothing says that the
# files it left alone were ever checked), and an answer GitHub did not give. Then the caller runs everything.
set -uo pipefail

commit=$1 part=$2
api() { gh api "repos/$GITHUB_REPOSITORY/$1" --jq "$2" 2>/dev/null; }
no() { echo "runs everything: $1" >&2; echo false; exit 0; }

read -r tree head < <(api "commits/$commit" '[.commit.tree.sha, .parents[1].sha // ""] | join(" ")')
[ -n "${head:-}" ] || no "not a merge commit, or GitHub did not say"
[ "$(api "commits/$head" '.commit.tree.sha')" = "$tree" ] || no "the merge's files are not its pull request's"
said=$(api "commits/$head/status" '.statuses[] | select(.context == "merge-checks" and .state == "success") | .description')
[[ ", $said," == *", $part: passed,"* ]] || no "$head has no merge-checks in which $part passed (${said:-none})"
echo "checked already: the files of $head, by its merge-checks" >&2
echo true
