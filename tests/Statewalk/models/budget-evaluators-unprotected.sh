#!/bin/sh
# budget-evaluators.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/budget-evaluators.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "budget-evaluators-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "budget-evaluators-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "budget-evaluators-unprotected: $name: fails on $invariant, as it must"
  else
    echo "budget-evaluators-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the fault of 2026-12-25: the CPUs the asking tman is held to, less the reserve, are its budget
variant the-askers-own-cpus nobody-is-left-waiting-by-who-asks 'room is Full" // protects: a wait is judged on the machine'"'"'s budget' 'room is Full or mask is Narrow"'
# the other way round: a narrow tman that left the machine's bookings out would start what nobody else does
variant past-the-machines-budget nobody-is-started-by-who-asks 'room is Fits" // protects: a start is judged on the machine'"'"'s budget' 'room is Fits or mask is Narrow"'
exit $failed
