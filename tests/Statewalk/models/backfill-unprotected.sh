#!/bin/sh
# backfill.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/backfill.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "backfill-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "backfill-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "backfill-unprotected: $name: fails on $invariant, as it must"
  else
    echo "backfill-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before 0.28 a lapsed reserver drained nothing: once lapsed, anyone who fits now passed it (both passers' rules)
variant lapsed-drains-nothing no-passer-keeps-the-head-out \
  'requires "h is Waits and a is Runs and start is Known and (len' \
  'requires "res is Lapsed and h is Waits or h is Waits and a is Runs and start is Known and (len'
# a head without a projected start passed anyway
variant unprojected-passed nobody-passes-a-head-without-a-projected-start \
  'requires "h is Waits and a is Runs and start is Known and (len' \
  'requires "h is Waits and a is Runs and (len'
# a service passed on the length of its earlier runs, and stayed
variant service-ends-first no-passer-keeps-the-head-out \
  'len1 is Short or (not' \
  'len1 is Short or len1 is Never or (not'
exit $failed
