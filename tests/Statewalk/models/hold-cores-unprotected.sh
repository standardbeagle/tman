#!/bin/sh
# hold-cores.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/hold-cores.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "hold-cores-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "hold-cores-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "hold-cores-unprotected: $name: fails on $invariant, as it must"
  else
    echo "hold-cores-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before the rule: whoever fits takes the slot, however long the older run has waited
# held although nobody judged the machine lately
variant unjudged held-only-on-a-judged-shortage 'requires "judged is Lately and cores is Short"' 'requires "cores is Short"'
# held already between the two marks
variant no-first-mark held-only-on-a-judged-shortage 'requires "judged is Lately and cores is Short"' 'requires "judged is Lately and not (cores is Free)"'
# let go as soon as the queue falls, which it does because of the limit
variant no-minute a-low-queue-in-the-first-minute-lets-nothing-go 'requires "judged is Not"' 'requires "judged is Not or cores is Free"'
# let go between the two marks
variant no-second-mark let-go-only-when-cores-are-free-or-unknown 'requires "judged is Not or cores is Free"' 'requires "judged is Not or not (cores is Short)"'
exit $failed
