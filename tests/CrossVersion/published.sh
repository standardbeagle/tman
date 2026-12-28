#!/usr/bin/env bash
# The two newest published tmans (pre-releases left out) for this Linux machine, each at <dir>/<version>/tman; prints the two paths,
# the newest first. GH_TOKEN is used when it is set: without one GitHub answers 60 requests an hour for a whole address.
set -euo pipefail
dir=${1:?usage: published.sh <dir>}
repo=${GITHUB_REPOSITORY:-standardbeagle/tman}
case $(uname -s)-$(uname -m) in
  Linux-x86_64) asset=tman-linux-x64.tar.gz ;;
  Linux-aarch64) asset=tman-linux-arm64.tar.gz ;;
  *) echo "published.sh: no published tman for $(uname -s) $(uname -m) is run here" >&2; exit 4 ;;
esac
auth=()
[ -z "${GH_TOKEN:-}" ] || auth=(-H "Authorization: Bearer $GH_TOKEN")
mapfile -t tags < <(curl -fsSL "${auth[@]}" "https://api.github.com/repos/$repo/releases?per_page=30" |
  python3 -c 'import json,sys
for r in [r for r in json.load(sys.stdin) if not r["prerelease"] and not r["draft"]][:2]: print(r["tag_name"])')
[ "${#tags[@]}" -eq 2 ] || { echo "published.sh: found ${#tags[@]} published releases, not 2" >&2; exit 4; }
for tag in "${tags[@]}"; do
  to=$dir/${tag#v}
  mkdir -p "$to"
  [ -x "$to/tman" ] || curl -fsSL "https://github.com/$repo/releases/download/$tag/$asset" | tar -xz -C "$to" tman
  echo "$to/tman"
done
