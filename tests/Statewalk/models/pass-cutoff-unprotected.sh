#!/bin/sh
# pass-cutoff.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/pass-cutoff.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "pass-cutoff-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "pass-cutoff-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "pass-cutoff-unprotected: $name: fails on $invariant, as it must"
  else
    echo "pass-cutoff-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before S2: whoever's history says it ends first passes, for as long as the head waits
variant no-cutoff once-clear-the-way-stays-clear \
  ' or c is Before)"' ' or c is Before or c is After)"'
# the cutoff kept for the first passer only
variant one-passer-exempt once-clear-the-way-stays-clear \
  '(size2 is Beside or c is Before)' '(size2 is Beside or size2 is InTheWay)'
exit $failed
