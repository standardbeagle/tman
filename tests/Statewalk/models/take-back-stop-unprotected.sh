#!/bin/sh
# take-back-stop.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/take-back-stop.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "take-back-stop-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "take-back-stop-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "take-back-stop-unprotected: $name: fails on $invariant, as it must"
  else
    echo "take-back-stop-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the usual end of a supervised run is written first, and the run put back in line after it
variant final-state-first no-end-before-the-end \
  'move from="Running" to="Queued" {' \
  'move from="Running" to="EndedInBetween" {'
# back in line while the command still runs
variant tree-not-waited-for in-line-with-no-process \
  'order is Given and cmd is Stopped and not (kill is Asked)' \
  'order is Given and not (cmd is EndedItself) and not (kill is Asked)'
# only the root is waited for: what left the tree keeps its room, and the name of the run's scope
variant part-not-looked-for in-line-with-no-process \
  'order is Given and cmd is Stopped and not (kill is Asked)' \
  'order is Given and (cmd is Stopped or cmd is PartLives) and not (kill is Asked)'
# the kill came while the command was being stopped, and nobody looks for it
variant kill-not-looked-for a-kill-is-the-end \
  'sup is Up and not (kill is Asked) and kill is Asked' \
  'sup is Up and kill is Asked'
# the command had passed or failed by itself just before
variant end-not-looked-at a-result-stands \
  'order is Given and cmd is Stopped and cmd is EndedItself' \
  'order is Given and cmd is EndedItself'
# the project's slot is given back while it waits, and another run takes it
variant slot-given-back never-without-its-slot \
  'effect machine="Order" from="Given" to="Used"' \
  'effect machine="Order" from="Given" to="Used"
            effect machine="Bucket" from="Held" to="Free"'
# queued as if it had just come
variant new-place keeps-its-place \
  'effect machine="Order" from="Given" to="Used"' \
  'effect machine="Order" from="Given" to="Used"
            effect machine="Place" from="Old" to="New"'
# the order's file stays
variant order-stays an-order-stops-once \
  ' {
            effect machine="Order" from="Given" to="Used"
        }' \
  ''
exit $failed
