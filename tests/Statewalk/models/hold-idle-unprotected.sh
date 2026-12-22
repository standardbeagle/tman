#!/bin/sh
# hold-idle.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/hold-idle.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "hold-idle-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-idle-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "hold-idle-unprotected: $name: fails on $invariant, as it must"
  else
    echo "hold-idle-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the rule before runs were covered: an idle run keeps its cores booked
variant holds-only an-idle-run-keeps-no-cores 'set "share" "0" // protects: an idle run lends its cores' 'set "share" "1"'
variant wakes-uncharged a-working-run-is-charged 'set "share" "1" // protects: a run that works is charged' 'set "share" "0"'
variant unseen-is-idle an-unseen-run-is-charged 'set "share" "1" // protects: nothing seen is not nothing done' 'set "share" "0"'
# idle before anything sampled it: a run asleep in its first minutes would lose its booking
variant idle-when-young an-unseen-run-is-charged 'move from="Young" to="Working"' 'move from="Young" to="Young" { set "share" "0"; }'
# idle at the first reading, with nothing that measured its two hours: a guess
variant idle-unmeasured an-idle-run-was-measured 'move from="Young" to="Working"' 'move from="Young" to="Idle" { set "share" "0"; add "q.charged" "-1"; }'
exit $failed
