#!/bin/sh
# ci-hold-drains.kdl with a protection taken out: every variant must fail statewalk check on the invariant that protection exists for. A
# variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/ci-hold-drains.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; old=$3; new=$4
  grep -qF "$old" "$model" || { echo "ci-hold-drains-unprotected: $name: text not found in $model: $old" >&2; failed=1; return; }
  python3 -c 'import sys; m,o,n,out=sys.argv[1:]; s=open(m).read(); open(out,"w").write(s.replace(o,n))' "$model" "$old" "$new" "$tmp/$name.kdl"
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "ci-hold-drains-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "ci-hold-drains-unprotected: $name: fails on $invariant, as it must"
  else
    echo "ci-hold-drains-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# before: a hold drains for later holds only, and any run that fits passes it
variant drains-for-holds-only no-later-run-keeps-the-ci-hold-out \
  'requires "h is Started"' 'requires "h is Started or h is Waits"'
# no exception for the work the admitted job waits for
variant own-work-kept-behind deadlock \
  'requires "not (job is Ended)"' 'requires "h is Started"'
exit $failed
