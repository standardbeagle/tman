#!/bin/sh
# starved-ci-hold.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/starved-ci-hold.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "starved-ci-hold-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "starved-ci-hold-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "starved-ci-hold-unprotected: $name: fails on $invariant, as it must"
  else
    echo "starved-ci-hold-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the other starved hold does not count: two start at one check
variant two-at-one-check one-starved-hold-at-a-time \
  'lease is Gone and not (h2 is Started) and' 'lease is Gone and'
# any hold counts as never-ending
variant lease-counts-as-never-ending only-beside-what-never-ends \
  'requires "lease is Gone and' 'requires "'
# started on the bookings alone, without a look at the memory really free
variant memory-not-read never-on-a-guess-at-the-memory \
  'free is Enough and reading is Fresh and not (' 'not ('
exit $failed
