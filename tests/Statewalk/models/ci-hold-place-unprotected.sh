#!/bin/sh
# ci-hold-place.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/ci-hold-place.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "ci-hold-place-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "ci-hold-place-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "ci-hold-place-unprotected: $name: fails on $invariant, as it must"
  else
    echo "ci-hold-place-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the hold keeps its place from the starvation bound on
variant place-from-the-bound no-place-for-a-start-it-cannot-make \
  'requires "hold is Due"' 'requires "hold is Due or hold is TooFar"'
# the hold never has a place
variant no-place-at-all a-hold-that-can-start-goes-first \
  'hold is Due and not (hold is Due)' 'hold is Due'
# the hold starts whatever the run did
variant beside-the-run one-start-past-the-cores \
  'requires "not (run is Started)"' 'requires "not (run is Done)"'
exit $failed
