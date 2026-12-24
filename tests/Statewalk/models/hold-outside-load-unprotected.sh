#!/bin/sh
# hold-outside-load.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/hold-outside-load.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "hold-outside-load-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-outside-load-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "hold-outside-load-unprotected: $name: fails on $invariant, as it must"
  else
    echo "hold-outside-load-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the hold waits for the load, as before: it has no place, and the later run starts beside that same load
variant waits-for-the-load a-startable-hold-is-not-passed 'and memory is Free and not (load is There or load is Eased)" // protects: the hold keeps its place' 'and memory is Free and load is There"'
# past the bookings too, which is how holds piled up to 22 cores on 6
variant past-the-bookings holds-stay-within-the-budget 'and other is Larger and not (other is Larger)" // protects: within the bookings' 'and other is Larger"'
# without asking what is free
variant on-a-guess never-on-a-guess-at-the-memory 'memory is Short and not (memory is Short)" // protects: only into free memory' 'memory is Short"'
exit $failed
