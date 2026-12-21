#!/bin/sh
# young-charge.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/young-charge.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "young-charge-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "young-charge-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "young-charge-unprotected: $name: fails on $invariant, as it must"
  else
    echo "young-charge-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the shown charge from the run's first moment, before its working set is seen
variant before-it-shows fresh-charged-its-booking 'requires "run is Shown and pred is None and fit is Under and kind is Plain"' 'requires "run in (Fresh, Shown) and pred is None and fit is Under"'
# the shown charge for a run that has a prediction too, in place of its curve
variant over-a-prediction a-prediction-is-charged-by-its-curve 'requires "run is Shown and pred is None and fit is Under and kind is Plain"' 'requires "run is Shown and fit is Under"'
# k x its peak alone, not the smaller of that and its booking
variant not-the-smaller never-over-its-booking 'requires "run is Shown and pred is None and fit is Under and kind is Plain"' 'requires "run is Shown and pred is None"'
# the first version (#99 before review): any run nothing predicts, nested or unsampled too
variant any-kind nested-and-unsampled-keep-their-booking 'requires "run is Shown and pred is None and fit is Under and kind is Plain"' 'requires "run is Shown and pred is None and fit is Under"'
exit $failed
