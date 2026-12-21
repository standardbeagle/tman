#!/bin/sh
# starving-beside-holds.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists
# for. A variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/starving-beside-holds.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "starving-beside-holds-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "starving-beside-holds-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "starving-beside-holds-unprotected: $name: fails on $invariant, as it must"
  else
    echo "starving-beside-holds-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before 0.28.2 a hold kept no place behind any starving finite run, whether or not the starvation rule could start it (both holds' rules)
variant starving-always-exempt no-later-hold-delays-a-starving-run \
  'budget is Over) and (len' \
  'budget is Over) or (len'
exit $failed
