#!/bin/sh
# race-stop-goes-on.kdl with a protection taken out must fail statewalk check on the invariant it exists for. A variant that passes means
# the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/race-stop-goes-on.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>
variant() {
  name=$1; invariant=$2; shift 2
  python3 -c '
import sys
model, out, old, new = sys.argv[1:]
s = open(model).read()
if s.count(old) != 1: sys.exit("found %d times in the model: %s" % (s.count(old), old))
open(out, "w").write(s.replace(old, new))' "$model" "$tmp/$name.kdl" "$@" || { echo "race-stop-goes-on-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "race-stop-goes-on-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "race-stop-goes-on-unprotected: $name: fails on $invariant, as it must"
  else
    echo "race-stop-goes-on-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# it joins the line as if it had just come, behind r3
variant new-place a-stopped-run-goes-before-later-ones \
  'requires "r1 is Back and r3 is Queued" bound=#true
        effect instance="r1" from="Back" to="Again"' \
  'requires "r1 is Back and r3 is Queued" bound=#true
        effect instance="r3" from="Queued" to="Running"'
# the usual end of a supervised run is saved first, and put back in line after it: who waits for the run takes it for over
variant final-state-first over-only-when-its-tman-is \
  'move from="Running" to="Aside"
        roles "caller"
        requires "r2 is Absent" bound=#true' \
  'move from="Running" to="Killed"
        roles "caller"
        requires "r2 is Absent" bound=#true'
exit $failed
