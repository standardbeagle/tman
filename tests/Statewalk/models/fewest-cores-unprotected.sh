#!/bin/sh
# fewest-cores.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/fewest-cores.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "fewest-cores-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "fewest-cores-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "fewest-cores-unprotected: $name: fails on $invariant, as it must"
  else
    echo "fewest-cores-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
rule='(caps is Off or take is Spare or len is Short)'
# until 0.28.8: fitting beside the head's full cores was enough
variant full-cores-only no-passer-takes-the-heads-earliest-start "$rule" '(caps is Off or caps is On)'
# "it ends first" read against the full start alone: a passer that ends between the two starts takes the earlier one
variant ends-before-the-full-start no-passer-takes-the-heads-earliest-start "$rule" '(caps is Off or take is Spare or len is Short or len is Middle)'
exit $failed
