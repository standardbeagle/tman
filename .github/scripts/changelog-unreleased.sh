#!/usr/bin/env bash
# Fails when a change adds a CHANGELOG.md line outside "## [Unreleased]".
#
# A rebase onto a release commit can carry a pull request's entry into the section just released: git
# merges it cleanly into whichever section now holds its context, and nothing else notices (#99's entry
# landed under [0.28.0] after 0.28.1 was cut). A released section is what shipped, so an added line
# there is almost always that slip. A new version heading ("## [x.y.z] ...") is allowed; a deliberate
# edit to released text is labelled "changelog-edit-released", which ci.yml checks before calling this.
#
# Usage: changelog-unreleased.sh <base-rev> [<head-rev>]   (head defaults to HEAD)
set -euo pipefail
base=$1; head=${2:-HEAD}
file=CHANGELOG.md

# the [start, end) line range of the Unreleased section in the head revision
read -r start end < <(git show "$head:$file" | awk '
  /^## \[Unreleased\]/ { s = NR; next }
  s && !e && /^## \[/ { e = NR }
  END { if (!s) { print "0 0"; exit } print s, (e ? e : NR + 1) }')
if [ "$start" = 0 ]; then
  echo "::error file=$file::no \"## [Unreleased]\" section"; exit 1
fi

# every added line of the diff, as "<line number in head>\t<text>"
bad=$(git diff -U0 "$base" "$head" -- "$file" | awk -v s="$start" -v e="$end" '
  /^@@/ { split($3, a, ","); n = substr(a[1], 2) + 0; next }
  /^\+\+\+/ { next }
  /^\+/ { t = substr($0, 2)
          if (t ~ /[^[:space:]]/ && t !~ /^## \[/ && (n <= s || n >= e)) printf "%d\t%s\n", n, t
          n++; next }')
if [ -z "$bad" ]; then
  echo "CHANGELOG.md: every added line is under [Unreleased] (lines $start-$((end - 1)))"; exit 0
fi
while IFS=$'\t' read -r n t; do
  echo "::error file=$file,line=$n::added outside [Unreleased] (lines $start-$((end - 1))): ${t:0:100}"
done <<< "$bad"
echo "Move these entries under ## [Unreleased]. If the change edits released text on purpose, label the PR changelog-edit-released."
exit 1
