#!/bin/sh
# class-ceiling.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/class-ceiling.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "class-ceiling-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "class-ceiling-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "VIOLATION invariant $invariant"; then
    echo "class-ceiling-unprotected: $name: fails on $invariant, as it must"
  else
    echo "class-ceiling-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the ceiling check taken out: a member is admitted on the host's room alone, as before the class existed
variant no-ceiling class-charge-within-ceiling \
  'requires "m1 is Waits and m2 is Waits"' \
  'requires "b is Waits"'
# a member its class holds keeps its place in the queue's line: the non-member behind it waits for it, the queue having room
variant head-of-line nonmember-not-held-by-class \
  'requires "q is Full"' \
  'requires "q is Full or (b is Waits and (m1 is Admitted or m2 is Admitted))"'
exit $failed
