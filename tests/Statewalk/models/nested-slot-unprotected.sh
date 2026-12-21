#!/bin/sh
# nested-slot.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/nested-slot.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "nested-slot-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "nested-slot-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "nested-slot-unprotected: $name: fails on $invariant, as it must"
  else
    echo "nested-slot-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before the refusal: a nested run booked the slot it lacked and waited for it whatever its parent held (both children)
variant waits-while-holding no-slot-holder-waits 'is None"' 'is None or slot1 is Holds or slot2 is Holds"'
# the same, with only the deadlock invariant left: the circular wait itself is reached
variant circular-wait no-circular-wait 'is None"' 'is None or slot1 is Holds or slot2 is Holds"' no-slot-holder-waits
exit $failed
