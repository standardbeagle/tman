#!/bin/sh
# slot-turn.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/slot-turn.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "slot-turn-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "slot-turn-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "slot-turn-unprotected: $name: fails on $invariant, as it must"
  else
    echo "slot-turn-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before the rule: whoever fits takes the slot, however long the older run has waited
variant fits-so-takes nobody-who-passed-a-long-wait-keeps-the-slot-from-it \
  'wait is Long and len1 is Short' \
  'wait is Long'
# the same for the second of them alone
variant second-fits-so-takes nobody-who-passed-a-long-wait-keeps-the-slot-from-it \
  'wait is Long and len2 is Short' \
  'wait is Long'
exit $failed
