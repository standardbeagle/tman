#!/bin/sh
# slot-turn-nested.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/slot-turn-nested.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "slot-turn-nested-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "slot-turn-nested-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "slot-turn-nested-unprotected: $name: fails on $invariant, as it must"
  else
    echo "slot-turn-nested-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before the rule: nested work takes the slot without leaving it to the older run first, whose clock then stands still
variant takes-at-once the-line-drains-before-a-fourth-passes \
  'add "old.aged" "1"' \
  ''
# with no bound: nested work leaves the slot until the older run has started, which waits for room its parent holds
variant waits-for-ever deadlock \
  'later is WaitedItsBound and old.passed < 4' \
  'later is WaitedItsBound and old.passed < 4 and old is Started'
exit $failed
