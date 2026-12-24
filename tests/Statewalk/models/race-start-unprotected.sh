#!/bin/sh
# race-start.kdl with the protection taken out must fail statewalk check on the invariant it exists for. A variant that passes means the model no longer tells the protected rule from the unprotected one.
set -u
here=$(dirname "$0")
model=$here/race-start.kdl
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
failed=0
# <name> <invariant it must break> <old text> <new text>, the last two repeated for a variant of several changes
variant() {
  name=$1; invariant=$2; shift 2
  python3 -c '
import sys
model, out, *pairs = sys.argv[1:]
s = open(model).read()
for old, new in zip(pairs[::2], pairs[1::2]):
    if old not in s: sys.exit("text not found in the model: " + old)
    s = s.replace(old, new)
open(out, "w").write(s)' "$model" "$tmp/$name.kdl" "$@" || { echo "race-start-unprotected: $name: not built" >&2; failed=1; return; }
  if out=$(statewalk check "$tmp/$name.kdl" --out "$tmp/out-$name" 2>&1); then
    echo "race-start-unprotected: $name: passed check without its protection" >&2; failed=1
  elif printf '%s' "$out" | grep -qF "$invariant"; then
    echo "race-start-unprotected: $name: fails on $invariant, as it must"
  else
    echo "race-start-unprotected: $name: failed, but not on $invariant:" >&2; printf '%s\n' "$out" >&2; failed=1
  fi
}
# the sweep ends the run on its record alone, which names no command
variant mark-names-no-command an-ended-runs-command-is-over \
  'move from="Orphan" to="Reaped"' 'move from="Orphan" to="Unowned"'
# a sweep while the run starts takes the mark with it, and then its runner dies
variant sweep-takes-the-mark an-ended-runs-command-is-over \
  'state "Orphan" observe-as' 'state "Unmarked" observe="starting, and no mark names its command"
    state "Orphan" observe-as' \
  'action "swept"' 'action "runnerKilledUnmarked" environment=#true description="the runner is SIGKILLed before the save" {
        move from="Unmarked" to="Unowned"
        roles "caller"
    }
    action "swept"' \
  'requires "r1 is Starting" bound=#true' 'requires "r1 is Starting" bound=#true
        effect instance="r1" from="Starting" to="Unmarked"'
exit $failed
