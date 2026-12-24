#!/bin/sh
# vm-hold.kdl with its protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/vm-hold.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text> [an invariant to leave out]
variant() {
  name=$1; invariant=$2; old=$3; new=$4; drop=${5:-}
  grep -qF "$old" "$model" || { echo "vm-hold-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c '
import sys
m, o, n, out, drop = sys.argv[1:]
s = open(m).read().replace(o, n)
s = "\n".join(l for l in s.split("\n") if not (drop and l.startswith("invariant \"" + drop + "\"")))
open(out, "w").write(s)' "$model" "$old" "$new" "$tmp/$name.kdl" "$drop"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "vm-hold-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "vm-hold-unprotected: $name: fails on $invariant, as it must"
  else
    echo "vm-hold-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# read from the owner, as before: a machine with all its memory shows none of it, and is counted twice
variant read-from-the-owner a-machine-is-charged-once 'set "toCome" "0" // protects: read from the machine' 'set "toCome" "2"'
# by its peak: a machine started again takes the same memory a second time, and nobody expects it
variant by-its-peak a-restarted-machine-has-its-memory-still-to-take 'move from="Two" to="One"' 'move from="Two" to="One" { set "toCome" "0"; }'
# no reading taken for nothing more to come
variant not-found-is-nothing a-machine-not-found-keeps-its-booking 'set "toCome" "2" // protects: a machine not found keeps its booking' 'set "toCome" "0"'
exit $failed
