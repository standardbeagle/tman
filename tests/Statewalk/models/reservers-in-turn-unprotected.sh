#!/bin/sh
# reservers-in-turn.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/reservers-in-turn.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "reservers-in-turn-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "reservers-in-turn-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "reservers-in-turn-unprotected: $name: fails on $invariant, as it must"
  else
    echo "reservers-in-turn-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# a large run that comes again is put ahead of a run that was there before it: a repeated job then holds the line for ever
variant keeps-its-place once-none-ahead-is-young-none-ever-is \
  'requires "s is NotThere"' \
  'requires "s is NotThere or s is Waits"'
# whoever reserves holds everybody, runs that joined before it included
variant any-reserver-holds a-later-reservation-holds-nobody \
  'requires "way is Clear and (l1 is AheadYoung or l2 is AheadYoung)"' \
  'requires "way is Clear and (l1 is AheadYoung or l2 is AheadYoung or l1 is Behind or l2 is Behind)"'
exit $failed
